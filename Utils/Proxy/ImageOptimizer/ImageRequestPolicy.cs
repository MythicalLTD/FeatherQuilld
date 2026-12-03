using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FeatherQuilld.Utils.Proxy.ImageOptimizer;

public enum ImageOutputFormat
{
    None,
    Webp,
    Avif,
}

public enum SourceImageKind
{
    Unknown,
    Jpeg,
    Png,
    AnimatedPng,
}

/// <summary>Headers carrying the WebSpace id + per-site token from the proxy to the optimizer.</summary>
public static class ImageOptimizerHeaders
{
    public const string Space = "X-FQ-WebSpace";
    public const string Token = "X-FQ-Proxy-Token";
}

/// <summary>Pure request/response rules for the image layer (no I/O, unit tested).</summary>
public static partial class ImageRequestPolicy
{
    public const string StatusHeader = "X-Image-Optimizer";

    /// <summary>Request paths the proxy hands to the image layer.</summary>
    public const string PathPattern = @"\.(?:[jJ][pP][eE]?[gG]|[pP][nN][gG])$";

    [GeneratedRegex(PathPattern, RegexOptions.CultureInvariant)]
    private static partial Regex ImagePathRegex();

    public static bool IsImagePath(string? path) =>
        !string.IsNullOrEmpty(path) && ImagePathRegex().IsMatch(path);

    /// <summary>Best format the client accepts out of the enabled ones (AVIF beats WebP).</summary>
    public static ImageOutputFormat Negotiate(string? accept, bool webp, bool avif)
    {
        if (string.IsNullOrWhiteSpace(accept))
            return ImageOutputFormat.None;

        var hasAvif = false;
        var hasWebp = false;
        foreach (var raw in accept.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = raw.Split(';', StringSplitOptions.TrimEntries);
            var type = parts[0].ToLowerInvariant();
            var q = 1.0;
            foreach (var p in parts.Skip(1))
            {
                if (p.StartsWith("q=", StringComparison.OrdinalIgnoreCase) &&
                    double.TryParse(p[2..], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                    q = parsed;
            }

            if (q <= 0)
                continue;
            if (type == "image/avif")
                hasAvif = true;
            else if (type == "image/webp")
                hasWebp = true;
        }

        if (avif && hasAvif)
            return ImageOutputFormat.Avif;
        if (webp && hasWebp)
            return ImageOutputFormat.Webp;
        return ImageOutputFormat.None;
    }

    /// <summary>
    /// Output width: <c>?w=</c> snapped up to the fixed ladder (so random widths cannot fill the cache), capped by
    /// <paramref name="maxWidth"/>. 0 = keep the source width (still capped by maxWidth at conversion time).
    /// </summary>
    public static int TargetWidth(string? requested, bool resizeAllowed, int maxWidth, IReadOnlyList<int> ladder)
    {
        var width = 0;
        if (resizeAllowed && int.TryParse(requested, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var w) && w > 0)
        {
            width = ladder.FirstOrDefault(l => l >= w);
            if (width == 0)
                width = ladder[^1];
        }

        if (maxWidth > 0 && width > maxWidth)
            width = maxWidth;
        return width;
    }

    /// <summary>Content sniffing: only real JPEG/PNG bytes are ever handed to the decoder.</summary>
    public static SourceImageKind Sniff(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return SourceImageKind.Jpeg;

        ReadOnlySpan<byte> pngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (data.Length < 8 || !data[..8].SequenceEqual(pngSig))
            return SourceImageKind.Unknown;

        // Walk chunks until IDAT: an acTL chunk before it means APNG, which would lose its animation.
        var pos = 8;
        while (pos + 8 <= data.Length)
        {
            var len = (data[pos] << 24) | (data[pos + 1] << 16) | (data[pos + 2] << 8) | data[pos + 3];
            if (len < 0)
                break;
            var type = data.Slice(pos + 4, 4);
            if (type.SequenceEqual("acTL"u8))
                return SourceImageKind.AnimatedPng;
            if (type.SequenceEqual("IDAT"u8))
                break;
            var next = (long)pos + 12 + len;
            if (next > data.Length)
                break;
            pos = (int)next;
        }

        return SourceImageKind.Png;
    }

    /// <summary>
    /// URL path → path relative to the document root, or null when it could escape it or name something odd.
    /// </summary>
    public static string? SafeRelativePath(string? urlPath)
    {
        if (string.IsNullOrEmpty(urlPath) || urlPath[0] != '/' || urlPath.Length > 1024)
            return null;

        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(urlPath);
        }
        catch
        {
            return null;
        }

        if (decoded.Contains('\0') || decoded.Contains('\\'))
            return null;

        var segments = decoded.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return null;
        foreach (var seg in segments)
        {
            if (seg is "." or ".." || seg.Any(char.IsControl))
                return null;
        }

        return string.Join('/', segments);
    }

    public static string ContentType(ImageOutputFormat format) => format switch
    {
        ImageOutputFormat.Avif => "image/avif",
        ImageOutputFormat.Webp => "image/webp",
        _ => "application/octet-stream",
    };

    public static string Extension(ImageOutputFormat format) => format switch
    {
        ImageOutputFormat.Avif => "avif",
        ImageOutputFormat.Webp => "webp",
        _ => "bin",
    };

    public static bool IsEligibleSourceContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return false;
        var mt = contentType.Split(';')[0].Trim().ToLowerInvariant();
        return mt is "image/jpeg" or "image/jpg" or "image/pjpeg" or "image/png";
    }

    /// <summary>Upstream responses meant for one visitor are never converted or cached.</summary>
    public static bool IsSharedCacheable(string? cacheControl, bool hasSetCookie, bool hasVaryCookieOrAuth)
    {
        if (hasSetCookie || hasVaryCookieOrAuth)
            return false;
        if (string.IsNullOrWhiteSpace(cacheControl))
            return true;
        var cc = cacheControl.ToLowerInvariant();
        // no-transform forbids changing the content, so such a response is relayed as the origin sent it.
        return !cc.Contains("private") && !cc.Contains("no-store") && !cc.Contains("no-transform");
    }

    /// <summary>
    /// The optimizer answers with <c>Vary: Accept</c> (plus Accept-Encoding when the proxy adds it). A response that
    /// the origin selects on anything else (Accept-Language, User-Agent, ...) is relayed untouched.
    /// </summary>
    public static bool VaryAllowsConversion(IEnumerable<string> varyFields) =>
        varyFields.All(v => v.Length == 0
                           || string.Equals(v, "Accept", StringComparison.OrdinalIgnoreCase)
                           || string.Equals(v, "Accept-Encoding", StringComparison.OrdinalIgnoreCase));

    public static string Hash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static string Etag(string variantKey) => "\"fq-" + Hash(variantKey)[..32] + "\"";

    public static bool IfNoneMatchHits(string? ifNoneMatch, string etag)
    {
        if (string.IsNullOrWhiteSpace(ifNoneMatch))
            return false;
        foreach (var tag in ifNoneMatch.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var t = tag.StartsWith("W/", StringComparison.Ordinal) ? tag[2..] : tag;
            if (t == "*" || string.Equals(t, etag, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}
