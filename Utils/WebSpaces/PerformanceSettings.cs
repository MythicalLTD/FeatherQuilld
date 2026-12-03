using System.Text.Json.Serialization;

namespace FeatherQuilld.Utils.WebSpaces;

/// <summary>
/// Per-WebSpace delivery settings pushed by the panel (<c>performance_settings</c>): on-the-fly WebP/AVIF images and
/// browser cache headers for static assets. Everything is off unless the panel turns it on, and every value is
/// re-validated by <see cref="PerformanceSettingsSanitizer"/> on the node.
/// </summary>
public sealed class PerformanceSettings
{
    [JsonPropertyName("images")] public ImageOptimizationSettings Images { get; set; } = new();
    [JsonPropertyName("static_cache")] public StaticCacheSettings StaticCache { get; set; } = new();

    [JsonIgnore]
    public bool AnyEnabled => Images.Enabled || StaticCache.Enabled;
}

public sealed class ImageOptimizationSettings
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("webp")] public bool Webp { get; set; } = true;
    [JsonPropertyName("avif")] public bool Avif { get; set; }
    [JsonPropertyName("webp_quality")] public int WebpQuality { get; set; } = 80;
    [JsonPropertyName("avif_quality")] public int AvifQuality { get; set; } = 55;
    /// <summary>Images wider than this are scaled down (never up). 0 = keep the original width.</summary>
    [JsonPropertyName("max_width")] public int MaxWidth { get; set; } = 2560;
    /// <summary>Allow <c>?w=</c> resizing, snapped to <see cref="PerformanceSettingsSanitizer.WidthLadder"/>.</summary>
    [JsonPropertyName("resize")] public bool Resize { get; set; } = true;
    /// <summary>Originals bigger than this are served untouched.</summary>
    [JsonPropertyName("max_source_mb")] public int MaxSourceMb { get; set; } = 15;
    [JsonPropertyName("cache_max_mb")] public int CacheMaxMb { get; set; } = 512;
    /// <summary>Converted images unused for this many days are removed.</summary>
    [JsonPropertyName("cache_ttl_days")] public int CacheTtlDays { get; set; } = 30;
}

public sealed class StaticCacheSettings
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    /// <summary>CSS, JS, fonts and media.</summary>
    [JsonPropertyName("assets_ttl")] public int AssetsTtl { get; set; } = 604800;
    [JsonPropertyName("images_ttl")] public int ImagesTtl { get; set; } = 2592000;
    /// <summary>Fingerprinted file names (app.3f9a1c2b.js) get one year + <c>immutable</c>.</summary>
    [JsonPropertyName("immutable_hashed")] public bool ImmutableHashed { get; set; } = true;
    /// <summary>When set, HTML pages without their own Cache-Control get <c>no-cache</c>.</summary>
    [JsonPropertyName("html_no_cache")] public bool HtmlNoCache { get; set; }
}

public static class PerformanceSettingsSanitizer
{
    public const int MaxTtlSeconds = 31536000;
    public static readonly int[] WidthLadder = [320, 480, 640, 768, 1024, 1280, 1536, 1920, 2560, 3840];

    public static PerformanceSettings Sanitize(PerformanceSettings? input)
    {
        var s = new PerformanceSettings();
        if (input is null)
            return s;

        var i = input.Images ?? new ImageOptimizationSettings();
        s.Images = new ImageOptimizationSettings
        {
            Enabled = i.Enabled && (i.Webp || i.Avif),
            Webp = i.Webp,
            Avif = i.Avif,
            WebpQuality = Math.Clamp(i.WebpQuality, 30, 95),
            AvifQuality = Math.Clamp(i.AvifQuality, 25, 90),
            MaxWidth = i.MaxWidth <= 0 ? 0 : Math.Clamp(i.MaxWidth, 320, 3840),
            Resize = i.Resize,
            MaxSourceMb = Math.Clamp(i.MaxSourceMb, 1, 50),
            CacheMaxMb = Math.Clamp(i.CacheMaxMb, 16, 10240),
            CacheTtlDays = Math.Clamp(i.CacheTtlDays, 1, 365),
        };

        var c = input.StaticCache ?? new StaticCacheSettings();
        s.StaticCache = new StaticCacheSettings
        {
            Enabled = c.Enabled,
            AssetsTtl = Math.Clamp(c.AssetsTtl, 60, MaxTtlSeconds),
            ImagesTtl = Math.Clamp(c.ImagesTtl, 60, MaxTtlSeconds),
            ImmutableHashed = c.ImmutableHashed,
            HtmlNoCache = c.HtmlNoCache,
        };
        return s;
    }
}
