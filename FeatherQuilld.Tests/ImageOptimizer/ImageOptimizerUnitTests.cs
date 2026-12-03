using FeatherQuilld.Utils.Proxy.ImageOptimizer;
using FeatherQuilld.Utils.WebSpaces;

namespace FeatherQuilld.Tests.ImageOptimizer;

public class ImageOptimizerUnitTests
{
    [Theory]
    [InlineData("image/avif,image/webp,*/*", true, true, ImageOutputFormat.Avif)]
    [InlineData("image/avif,image/webp,*/*", true, false, ImageOutputFormat.Webp)]
    [InlineData("image/webp,*/*", true, true, ImageOutputFormat.Webp)]
    [InlineData("image/avif;q=0,image/webp", true, true, ImageOutputFormat.Webp)]
    [InlineData("image/png,image/*;q=0.8", true, true, ImageOutputFormat.None)]
    [InlineData("", true, true, ImageOutputFormat.None)]
    [InlineData(null, true, true, ImageOutputFormat.None)]
    [InlineData("image/webp", false, true, ImageOutputFormat.None)]
    public void Negotiate_PicksBestEnabledFormat(string? accept, bool webp, bool avif, ImageOutputFormat expected) =>
        Assert.Equal(expected, ImageRequestPolicy.Negotiate(accept, webp, avif));

    [Theory]
    [InlineData(null, true, 2560, 0)]
    [InlineData("500", true, 2560, 640)]
    [InlineData("640", true, 2560, 640)]
    [InlineData("99999", true, 2560, 2560)]
    [InlineData("1000", true, 800, 800)]
    [InlineData("500", false, 2560, 0)]
    [InlineData("-5", true, 2560, 0)]
    [InlineData("abc", true, 2560, 0)]
    public void TargetWidth_SnapsToLadder(string? w, bool resize, int max, int expected) =>
        Assert.Equal(expected, ImageRequestPolicy.TargetWidth(w, resize, max, PerformanceSettingsSanitizer.WidthLadder));

    [Theory]
    [InlineData("/img/a.jpg", "img/a.jpg")]
    [InlineData("/img/my%20photo.PNG", "img/my photo.PNG")]
    [InlineData("/../etc/passwd.jpg", null)]
    [InlineData("/img/%2e%2e/%2e%2e/x.jpg", null)]
    [InlineData("/img/..%2fsecret.jpg", null)]
    [InlineData("/a%00.jpg", null)]
    [InlineData("/a%5c..%5cb.jpg", null)]
    [InlineData("relative.jpg", null)]
    [InlineData("/", null)]
    public void SafeRelativePath_RejectsEscapes(string path, string? expected) =>
        Assert.Equal(expected, ImageRequestPolicy.SafeRelativePath(path));

    [Theory]
    [InlineData("/a.jpg", true)]
    [InlineData("/a.JPEG", true)]
    [InlineData("/a.Png", true)]
    [InlineData("/a.gif", false)]
    [InlineData("/a.jpg.php", false)]
    public void IsImagePath(string path, bool expected) => Assert.Equal(expected, ImageRequestPolicy.IsImagePath(path));

    [Fact]
    public void Sniff_DetectsRealFormatsOnly()
    {
        Assert.Equal(SourceImageKind.Jpeg, ImageRequestPolicy.Sniff(ImageTestSupport.Jpeg(16, 16)));
        Assert.Equal(SourceImageKind.Png, ImageRequestPolicy.Sniff(ImageTestSupport.Png(16, 16)));
        Assert.Equal(SourceImageKind.Unknown, ImageRequestPolicy.Sniff("<svg xmlns='http://www.w3.org/2000/svg'/>"u8));
        Assert.Equal(SourceImageKind.Unknown, ImageRequestPolicy.Sniff([]));
    }

    [Fact]
    public void Sniff_FlagsAnimatedPng()
    {
        var png = ImageTestSupport.Png(8, 8);
        // Insert an acTL chunk right after IHDR (8 sig + 25 IHDR chunk).
        var actl = new byte[] { 0, 0, 0, 8, (byte)'a', (byte)'c', (byte)'T', (byte)'L', 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0 };
        var apng = png.Take(33).Concat(actl).Concat(png.Skip(33)).ToArray();
        Assert.Equal(SourceImageKind.AnimatedPng, ImageRequestPolicy.Sniff(apng));
    }

    [Theory]
    [InlineData(null, false, false, true)]
    [InlineData("public, max-age=60", false, false, true)]
    [InlineData("private, max-age=60", false, false, false)]
    [InlineData("no-store", false, false, false)]
    [InlineData(null, true, false, false)]
    [InlineData(null, false, true, false)]
    public void SharedCacheable(string? cc, bool cookie, bool vary, bool expected) =>
        Assert.Equal(expected, ImageRequestPolicy.IsSharedCacheable(cc, cookie, vary));

    [Fact]
    public void IfNoneMatch_HandlesListsAndWeak()
    {
        var etag = ImageRequestPolicy.Etag("k");
        Assert.True(ImageRequestPolicy.IfNoneMatchHits($"\"x\", W/{etag}", etag));
        Assert.True(ImageRequestPolicy.IfNoneMatchHits("*", etag));
        Assert.False(ImageRequestPolicy.IfNoneMatchHits("\"other\"", etag));
        Assert.False(ImageRequestPolicy.IfNoneMatchHits(null, etag));
    }

    [Fact]
    public void Sanitizer_DefaultsOffAndClamps()
    {
        var off = PerformanceSettingsSanitizer.Sanitize(null);
        Assert.False(off.Images.Enabled);
        Assert.False(off.StaticCache.Enabled);
        Assert.False(off.AnyEnabled);

        var s = PerformanceSettingsSanitizer.Sanitize(new PerformanceSettings
        {
            Images = new ImageOptimizationSettings
            {
                Enabled = true,
                WebpQuality = 500,
                AvifQuality = -1,
                MaxWidth = 99999,
                MaxSourceMb = 9999,
                CacheMaxMb = 1,
                CacheTtlDays = 0,
            },
            StaticCache = new StaticCacheSettings { Enabled = true, AssetsTtl = 1, ImagesTtl = int.MaxValue },
        });
        Assert.True(s.Images.Enabled);
        Assert.Equal(95, s.Images.WebpQuality);
        Assert.Equal(25, s.Images.AvifQuality);
        Assert.Equal(3840, s.Images.MaxWidth);
        Assert.Equal(50, s.Images.MaxSourceMb);
        Assert.Equal(16, s.Images.CacheMaxMb);
        Assert.Equal(1, s.Images.CacheTtlDays);
        Assert.Equal(60, s.StaticCache.AssetsTtl);
        Assert.Equal(PerformanceSettingsSanitizer.MaxTtlSeconds, s.StaticCache.ImagesTtl);

        var noFormats = PerformanceSettingsSanitizer.Sanitize(new PerformanceSettings
        {
            Images = new ImageOptimizationSettings { Enabled = true, Webp = false, Avif = false },
        });
        Assert.False(noFormats.Images.Enabled);
    }

    [Fact]
    public void Transcoder_JpegToWebpAndAvif()
    {
        Assert.True(ImageTranscoder.Available, ImageTranscoder.InitError);
        var jpeg = ImageTestSupport.Jpeg(800, 600);

        var webp = ImageTranscoder.Transcode(jpeg, ImageOutputFormat.Webp, 80, 0, 40_000_000, TimeSpan.FromSeconds(30));
        Assert.Equal(TranscodeOutcome.Ok, webp.Outcome);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(webp.Data!, 0, 4));
        Assert.Equal("WEBP", System.Text.Encoding.ASCII.GetString(webp.Data!, 8, 4));
        Assert.True(webp.Data!.Length < jpeg.Length);

        Assert.True(ImageTranscoder.AvifSupported);
        var avif = ImageTranscoder.Transcode(jpeg, ImageOutputFormat.Avif, 55, 0, 40_000_000, TimeSpan.FromSeconds(30));
        Assert.Equal(TranscodeOutcome.Ok, avif.Outcome);
        Assert.Equal("ftypavif", System.Text.Encoding.ASCII.GetString(avif.Data!, 4, 8));
    }

    [Fact]
    public void Transcoder_ResizesDownNeverUp()
    {
        var jpeg = ImageTestSupport.Jpeg(1200, 600);
        var small = ImageTranscoder.Transcode(jpeg, ImageOutputFormat.Webp, 80, 640, 40_000_000, TimeSpan.FromSeconds(30));
        Assert.Equal(TranscodeOutcome.Ok, small.Outcome);
        using (var img = NetVips.Image.NewFromBuffer(small.Data!))
        {
            Assert.Equal(640, img.Width);
            Assert.Equal(320, img.Height);
        }

        var same = ImageTranscoder.Transcode(jpeg, ImageOutputFormat.Webp, 80, 4000, 40_000_000, TimeSpan.FromSeconds(30));
        using var img2 = NetVips.Image.NewFromBuffer(same.Data!);
        Assert.Equal(1200, img2.Width);
    }

    [Fact]
    public void Transcoder_RefusesPixelBombsAndNonImages()
    {
        var bomb = ImageTestSupport.HugePngHeader(60000, 60000);
        var r = ImageTranscoder.Transcode(bomb, ImageOutputFormat.Webp, 80, 0, 40_000_000, TimeSpan.FromSeconds(10));
        Assert.Equal(TranscodeOutcome.TooManyPixels, r.Outcome);

        var svg = "<svg xmlns='http://www.w3.org/2000/svg' width='10' height='10'/>"u8.ToArray();
        Assert.Equal(TranscodeOutcome.Unsupported,
            ImageTranscoder.Transcode(svg, ImageOutputFormat.Webp, 80, 0, 40_000_000, TimeSpan.FromSeconds(10)).Outcome);

        var truncated = ImageTestSupport.Jpeg(400, 400)[..200];
        var t = ImageTranscoder.Transcode(truncated, ImageOutputFormat.Webp, 80, 0, 40_000_000, TimeSpan.FromSeconds(10));
        Assert.NotEqual(TranscodeOutcome.Ok, t.Outcome);
    }

    [Fact]
    public void Transcoder_PixelLimitUsesHeaderOnly()
    {
        var jpeg = ImageTestSupport.Jpeg(1000, 1000);
        var r = ImageTranscoder.Transcode(jpeg, ImageOutputFormat.Webp, 80, 0, 999_999, TimeSpan.FromSeconds(10));
        Assert.Equal(TranscodeOutcome.TooManyPixels, r.Outcome);
    }

    [Fact]
    public void Cache_QuotaEvictsLeastRecentlyUsed()
    {
        var root = ImageTestSupport.TempRoot();
        try
        {
            var cache = new ImageVariantCache(root);
            var space = Guid.NewGuid();
            var files = new List<string>();
            for (var i = 0; i < 10; i++)
            {
                var f = cache.VariantFile(space, ImageVariantCache.PathKey($"/p{i}.jpg"), $"v{i}", ImageOutputFormat.Webp);
                Assert.True(cache.Store(space, f, new byte[1000], long.MaxValue, 0));
                File.SetLastAccessTimeUtc(f, DateTime.UtcNow.AddHours(-10 + i));
                files.Add(f);
            }

            Assert.Equal(10_000, cache.Site(space).Bytes);
            var extra = cache.VariantFile(space, ImageVariantCache.PathKey("/new.jpg"), "new", ImageOutputFormat.Webp);
            Assert.True(cache.Store(space, extra, new byte[1000], 10_000, 0));

            // Over quota → trimmed to 90 %: the oldest entries went first, the newest stayed.
            Assert.True(cache.Site(space).Bytes <= 9000);
            Assert.False(File.Exists(files[0]));
            Assert.False(File.Exists(files[1]));
            Assert.True(File.Exists(files[9]));
            Assert.True(File.Exists(extra));

            Assert.Equal(1, cache.Purge(space, ["/new.jpg"]));
            Assert.False(File.Exists(extra));
            Assert.True(File.Exists(files[9]));

            File.SetLastAccessTimeUtc(files[9], DateTime.UtcNow.AddDays(-40));
            File.SetLastWriteTimeUtc(files[9], DateTime.UtcNow.AddDays(-40));
            cache.Expire(space, TimeSpan.FromDays(30));
            Assert.False(File.Exists(files[9]));

            cache.Purge(space);
            Assert.False(Directory.Exists(cache.SiteDir(space)));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* ignore */ }
        }
    }
}
