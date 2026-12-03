using System.Net;
using FeatherQuilld.Utils.Proxy.ImageOptimizer;
using FeatherQuilld.Utils.WebSpaces;

namespace FeatherQuilld.Tests.ImageOptimizer;

/// <summary>Behaviour added after the review of the image optimizer.</summary>
public class ImageOptimizerReviewTests : IDisposable
{
    private readonly string _root = ImageTestSupport.TempRoot();
    private readonly int _optPort = ImageTestSupport.FreePort();

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* ignore */ }
    }

    private static string Status(HttpResponseMessage r) =>
        r.Headers.TryGetValues(ImageRequestPolicy.StatusHeader, out var v) ? string.Join(",", v) : "";

    [Fact]
    public async Task Upstream_QueryStringIsPartOfCacheIdentity_AndVaryIsKept()
    {
        var uuid = Guid.NewGuid();
        var a = ImageTestSupport.Jpeg(1400, 900);
        var b = ImageTestSupport.Png(700, 1400);
        using var backend = new ImageTestSupport.FakeBackend((path, _) =>
        {
            var headers = new Dictionary<string, string> { ["ETag"] = "\"same\"" };
            if (path.StartsWith("/vary.jpg"))
                headers["Vary"] = "Accept-Language";
            if (path.StartsWith("/lang.jpg"))
                headers["Vary"] = "Accept-Encoding";
            var body = path.Contains("w=600") ? b : a;
            return (200, path.Contains("w=600") ? "image/png" : "image/jpeg", headers, body);
        });

        var space = ImageTestSupport.Space(uuid, "app.test", backend.Port);
        var svc = new ImageOptimizerService(ImageTestSupport.Config(_root, _optPort));
        await svc.StartAsync(CancellationToken.None);
        svc.Sync([space]);
        using (svc)
        {
            using var http = new HttpClient();
            var token = svc.SiteToken(uuid);

            // Same ETag, ?w=500 and ?w=600 snap to the same output width, but the backend gets different URIs and
            // returns different images: the second must not reuse the first one's variant.
            var ra = await http.SendAsync(ImageTestSupport.Get(_optPort, "/crop.jpg?w=500", uuid, token, "app.test", "image/webp"));
            Assert.Equal("miss", Status(ra));
            var rb = await http.SendAsync(ImageTestSupport.Get(_optPort, "/crop.jpg?w=600", uuid, token, "app.test", "image/webp"));
            Assert.Equal("image/webp", rb.Content.Headers.ContentType?.MediaType);
            Assert.Equal("miss", Status(rb));
            using (var img = NetVips.Image.NewFromBuffer(await rb.Content.ReadAsByteArrayAsync()))
                Assert.True(img.Height > img.Width, $"expected the portrait crop, got {img.Width}x{img.Height}");
            var ra2 = await http.SendAsync(ImageTestSupport.Get(_optPort, "/crop.jpg?w=500", uuid, token, "app.test", "image/webp"));
            Assert.Equal("hit", Status(ra2));

            var la = await http.SendAsync(ImageTestSupport.Get(_optPort, "/lang.jpg?w=640", uuid, token, "app.test", "image/webp"));
            Assert.Equal("image/webp", la.Content.Headers.ContentType?.MediaType);
            Assert.Contains("Accept-Encoding", la.Headers.Vary);
            Assert.Contains("Accept", la.Headers.Vary);

            // Vary on something the optimizer does not model → untouched original.
            var v = await http.SendAsync(ImageTestSupport.Get(_optPort, "/vary.jpg", uuid, token, "app.test", "image/webp"));
            Assert.Equal("image/jpeg", v.Content.Headers.ContentType?.MediaType);
            Assert.Equal("bypass", Status(v));
        }
    }

    [Fact]
    public async Task Upstream_NotModifiedWithNewPrivatePolicy_RelaysOriginal()
    {
        var uuid = Guid.NewGuid();
        var jpeg = ImageTestSupport.Jpeg(1400, 900);
        var makePrivate = 0;
        using var backend = new ImageTestSupport.FakeBackend((path, inm) =>
        {
            var headers = new Dictionary<string, string> { ["ETag"] = "\"v1\"" };
            var priv = Volatile.Read(ref makePrivate) == 1;
            if (priv)
                headers["Cache-Control"] = "private";
            if (inm == "\"v1\"")
                return (304, "image/jpeg", headers, Array.Empty<byte>());
            return (200, "image/jpeg", headers, jpeg);
        });

        var space = ImageTestSupport.Space(uuid, "app.test", backend.Port);
        var svc = new ImageOptimizerService(ImageTestSupport.Config(_root, _optPort));
        await svc.StartAsync(CancellationToken.None);
        svc.Sync([space]);
        using (svc)
        {
            using var http = new HttpClient();
            var token = svc.SiteToken(uuid);

            var first = await http.SendAsync(ImageTestSupport.Get(_optPort, "/p.jpg", uuid, token, "app.test", "image/webp"));
            Assert.Equal("miss", Status(first));

            Volatile.Write(ref makePrivate, 1);
            var second = await http.SendAsync(ImageTestSupport.Get(_optPort, "/p.jpg", uuid, token, "app.test", "image/webp"));
            Assert.Equal("image/jpeg", second.Content.Headers.ContentType?.MediaType);
            Assert.Equal(jpeg, await second.Content.ReadAsByteArrayAsync());
            Assert.Contains("private", second.Headers.CacheControl?.ToString() ?? "");
        }
    }

    [Fact]
    public async Task Upstream_NotModifiedWithoutContentType_KeepsCachedHit()
    {
        var uuid = Guid.NewGuid();
        var jpeg = ImageTestSupport.Jpeg(1400, 900);
        using var backend = new ImageTestSupport.FakeBackend((path, inm) =>
        {
            var headers = new Dictionary<string, string> { ["ETag"] = "\"v1\"" };
            if (inm == "\"v1\"")
                return (304, "", headers, Array.Empty<byte>());
            return (200, "image/jpeg", headers, jpeg);
        });

        var space = ImageTestSupport.Space(uuid, "app.test", backend.Port);
        var svc = new ImageOptimizerService(ImageTestSupport.Config(_root, _optPort));
        await svc.StartAsync(CancellationToken.None);
        svc.Sync([space]);
        using (svc)
        {
            using var http = new HttpClient();
            var token = svc.SiteToken(uuid);
            var first = await http.SendAsync(ImageTestSupport.Get(_optPort, "/p.jpg", uuid, token, "app.test", "image/webp"));
            Assert.Equal("miss", Status(first));
            var second = await http.SendAsync(ImageTestSupport.Get(_optPort, "/p.jpg", uuid, token, "app.test", "image/webp"));
            Assert.Equal("hit", Status(second));
            Assert.Equal("image/webp", second.Content.Headers.ContentType?.MediaType);
        }
    }

    [Fact]
    public async Task Upstream_VaryAcceptAndAcceptEncoding_IsPreserved()
    {
        var uuid = Guid.NewGuid();
        var jpeg = ImageTestSupport.Jpeg(1400, 900);
        using var backend = new ImageTestSupport.FakeBackend((path, _) =>
            (200, "image/jpeg", new Dictionary<string, string> { ["Vary"] = "Accept, Accept-Encoding" }, jpeg));

        var space = ImageTestSupport.Space(uuid, "app.test", backend.Port);
        var svc = new ImageOptimizerService(ImageTestSupport.Config(_root, _optPort));
        await svc.StartAsync(CancellationToken.None);
        svc.Sync([space]);
        using (svc)
        {
            using var http = new HttpClient();
            var token = svc.SiteToken(uuid);
            var r = await http.SendAsync(ImageTestSupport.Get(_optPort, "/p.jpg", uuid, token, "app.test", "image/webp"));
            Assert.Equal("image/webp", r.Content.Headers.ContentType?.MediaType);
            var vary = r.Headers.Vary.Select(v => v.Trim()).ToList();
            Assert.Contains("Accept-Encoding", vary);
            Assert.Contains("Accept", vary);
        }
    }

    [Fact]
    public async Task Upstream_ConditionalHit_KeepsStoredVary_When304OmitsIt()
    {
        var uuid = Guid.NewGuid();
        var jpeg = ImageTestSupport.Jpeg(1400, 900);
        using var backend = new ImageTestSupport.FakeBackend((path, inm) =>
        {
            var headers = new Dictionary<string, string> { ["ETag"] = "\"v1\"" };
            if (inm == "\"v1\"")
                return (304, "", headers, Array.Empty<byte>());
            headers["Vary"] = "Accept, Accept-Encoding";
            return (200, "image/jpeg", headers, jpeg);
        });

        var space = ImageTestSupport.Space(uuid, "app.test", backend.Port);
        var svc = new ImageOptimizerService(ImageTestSupport.Config(_root, _optPort));
        await svc.StartAsync(CancellationToken.None);
        svc.Sync([space]);
        using (svc)
        {
            using var http = new HttpClient();
            var token = svc.SiteToken(uuid);
            var first = await http.SendAsync(ImageTestSupport.Get(_optPort, "/p.jpg", uuid, token, "app.test", "image/webp"));
            Assert.Equal("miss", Status(first));
            var second = await http.SendAsync(ImageTestSupport.Get(_optPort, "/p.jpg", uuid, token, "app.test", "image/webp"));
            Assert.Equal("hit", Status(second));
            var vary = second.Headers.Vary.Select(v => v.Trim()).ToList();
            Assert.Contains("Accept-Encoding", vary);
            Assert.Contains("Accept", vary);
        }
    }

    [Fact]
    public void Cache_SkipMarkersAreBounded_AndConcurrentStoresCountOnce()
    {
        var cache = new ImageVariantCache(Path.Combine(_root, "cache"));
        var uuid = Guid.NewGuid();
        var pathKey = ImageVariantCache.PathKey("/x.jpg");

        Parallel.For(0, 16, i =>
        {
            var file = cache.VariantFile(uuid, pathKey, "v" + i, ImageOutputFormat.Webp);
            cache.Store(uuid, file, new byte[1024], long.MaxValue, 0);
        });
        var site = cache.Site(uuid);
        Assert.Equal(16, site.Files);
        Assert.Equal(16 * 1024, site.Bytes);

        // One marker per distinct request path: every marker also creates its own path directory.
        for (var i = 0; i < ImageVariantCache.MaxSkipMarkersPerSite + 50; i++)
            cache.MarkSkipped(uuid, cache.SkipFile(uuid, ImageVariantCache.PathKey("/p" + i + ".jpg"), "s" + i));
        cache.Rescan(uuid);
        Assert.True(cache.Site(uuid).Skips <= ImageVariantCache.MaxSkipMarkersPerSite,
            $"skips={cache.Site(uuid).Skips}");
        var dirs = Directory.EnumerateDirectories(cache.SiteDir(uuid), "*", SearchOption.AllDirectories).Count();
        Assert.True(dirs <= ImageVariantCache.MaxSkipMarkersPerSite + 256, $"dirs={dirs}");
    }

    [Theory]
    [InlineData("Accept", true)]
    [InlineData("Accept-Encoding, Accept", true)]
    [InlineData("Accept-Language", false)]
    [InlineData("*", false)]
    public void VaryPolicy(string vary, bool allowed) =>
        Assert.Equal(allowed, ImageRequestPolicy.VaryAllowsConversion(
            vary.Split(',', StringSplitOptions.TrimEntries)));
}
