using NetVips;

namespace FeatherQuilld.Utils.Proxy.ImageOptimizer;

public enum TranscodeOutcome
{
    Ok,
    /// <summary>The converted file was not smaller than the original.</summary>
    NotSmaller,
    TooManyPixels,
    Unsupported,
    TimedOut,
    Failed,
}

public sealed record TranscodeResult(TranscodeOutcome Outcome, byte[]? Data = null, string? Error = null);

/// <summary>
/// JPEG/PNG → WebP/AVIF with libvips. Bytes are sniffed before decoding, the pixel count is read from the header
/// before any pixel is decoded, untrusted loaders are blocked and every conversion has a deadline.
/// </summary>
public static class ImageTranscoder
{
    private static readonly object InitGate = new();
    private static bool _initialized;
    private static bool _available;
    private static string _initError = "";

    public static bool Available
    {
        get
        {
            EnsureInitialized();
            return _available;
        }
    }

    public static string InitError
    {
        get
        {
            EnsureInitialized();
            return _initError;
        }
    }

    public static bool AvifSupported { get; private set; }

    private static void EnsureInitialized()
    {
        if (_initialized)
            return;
        lock (InitGate)
        {
            if (_initialized)
                return;
            try
            {
                _available = ModuleInitializer.VipsInitialized;
                if (_available)
                {
                    // No operation cache: every request decodes fresh bytes, caching only grows memory.
                    Cache.Max = 0;
                    Cache.MaxFiles = 0;
                    Cache.MaxMem = 0;
                    // Loaders libvips marks untrusted (svg, pdf, magick, ...) can never run.
                    global::NetVips.NetVips.BlockUntrusted = true;
                    global::NetVips.NetVips.Concurrency = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
                    AvifSupported = HasOperation("heifsave_buffer");
                }
                else
                {
                    _initError = ModuleInitializer.Exception?.Message ?? "libvips could not be loaded";
                }
            }
            catch (Exception ex)
            {
                _available = false;
                _initError = ex.Message;
            }
            finally
            {
                _initialized = true;
            }
        }
    }

    private static bool HasOperation(string name)
    {
        try
        {
            return global::NetVips.NetVips.TypeFind("VipsOperation", name) != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    /// <param name="source">Whole original file.</param>
    /// <param name="maxWidth">0 = keep width; otherwise scale down (never up).</param>
    public static TranscodeResult Transcode(
        byte[] source,
        ImageOutputFormat format,
        int quality,
        int maxWidth,
        long maxPixels,
        TimeSpan timeout)
    {
        if (!Available)
            return new TranscodeResult(TranscodeOutcome.Failed, Error: InitError);
        if (format == ImageOutputFormat.None)
            return new TranscodeResult(TranscodeOutcome.Unsupported);
        if (format == ImageOutputFormat.Avif && !AvifSupported)
            return new TranscodeResult(TranscodeOutcome.Unsupported, Error: "AVIF encoder not available");

        var kind = ImageRequestPolicy.Sniff(source);
        if (kind is not (SourceImageKind.Jpeg or SourceImageKind.Png))
            return new TranscodeResult(TranscodeOutcome.Unsupported);

        using var cts = new CancellationTokenSource(timeout);
        try
        {
            // Header only: libvips is lazy, no pixels are decoded here.
            int width, height;
            using (var header = kind == SourceImageKind.Jpeg
                       ? Image.JpegloadBuffer(source, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error)
                       : Image.PngloadBuffer(source, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error))
            {
                width = header.Width;
                height = header.Height;
            }

            if (width <= 0 || height <= 0 || (long)width * height > maxPixels)
                return new TranscodeResult(TranscodeOutcome.TooManyPixels);

            // The bounding box is square-sided, so portrait images are also limited by maxWidth.
            var limit = maxWidth > 0 && maxWidth < Math.Max(width, height) ? maxWidth : Math.Max(width, height);
            // thumbnail shrinks on load for JPEG and applies EXIF orientation.
            using var image = Image.ThumbnailBuffer(source, limit, height: limit, size: Enums.Size.Down,
                failOn: Enums.FailOn.Error);
            image.SetProgress(new Progress<int>(_ => { }), cts.Token);

            byte[] output = format == ImageOutputFormat.Avif
                ? image.HeifsaveBuffer(q: quality, compression: Enums.ForeignHeifCompression.Av1, effort: 2,
                    keep: Enums.ForeignKeep.Icc)
                : image.WebpsaveBuffer(q: quality, effort: 4, keep: Enums.ForeignKeep.Icc);

            if (cts.IsCancellationRequested)
                return new TranscodeResult(TranscodeOutcome.TimedOut);
            if (output.Length == 0)
                return new TranscodeResult(TranscodeOutcome.Failed, Error: "empty output");
            if (output.Length >= source.Length && limit >= Math.Max(width, height))
                return new TranscodeResult(TranscodeOutcome.NotSmaller);
            return new TranscodeResult(TranscodeOutcome.Ok, output);
        }
        catch (VipsException ex)
        {
            if (cts.IsCancellationRequested)
                return new TranscodeResult(TranscodeOutcome.TimedOut);
            return new TranscodeResult(TranscodeOutcome.Failed, Error: ex.Message);
        }
        catch (Exception ex)
        {
            return new TranscodeResult(TranscodeOutcome.Failed, Error: ex.Message);
        }
    }
}
