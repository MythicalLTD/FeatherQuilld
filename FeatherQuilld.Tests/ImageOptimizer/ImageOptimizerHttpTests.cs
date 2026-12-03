using System.Net;
using FeatherQuilld.Utils.Proxy.ImageOptimizer;
using FeatherQuilld.Utils.WebSpaces;

namespace FeatherQuilld.Tests.ImageOptimizer;

/// <summary>Real HTTP requests against a running optimizer listener (loopback), for static and app-backed sites.</summary>
public class ImageOptimizerHttpTests : IDisposable
{
    private readonly string _root = ImageTestSupport.TempRoot();
    private readonly int _optPort = ImageTestSupport.FreePort();

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* ignore */ }
    }

    private string PublicDir(Guid uuid)
    {
        var dir = Path.Combine(_root, "data", uuid.ToString(), "public");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task<ImageOptimizerService> StartAsync(ImageOptimizerService svc, params WebSpace[] spaces)
    {
        await svc.StartAsync(CancellationToken.None);
        svc.Sync(spaces);
        return svc;
    }

    private static string Status(HttpResponseMessage r) =>
        r.Headers.TryGetValues(ImageRequestPolicy.StatusHeader, out var v) ? string.Join(",", v) : "";

    [Fact]
    public async Task Static_ConvertsToWebpAndAvif_CachesOnDisk_AndPurges()
    {
        var uuid = Guid.NewGuid();
        var pub = PublicDir(uuid);
        var jpeg = ImageTestSupport.Jpeg(1600, 1000);
        await File.WriteAllBytesAsync(Path.Combine(pub, "photo.jpg"), jpeg);
        var space = ImageTestSupport.Space(uuid, "static.test");

        using var svc = await StartAsync(new ImageOptimizerService(ImageTestSupport.Config(_root, _optPort)), space);
        Assert.True(svc.IsListening);
        using var http = new HttpClient();
        var token = svc.SiteToken(uuid);

        var webp = await http.SendAsync(ImageTestSupport.Get(_optPort, "/photo.jpg", uuid, token, "static.test", "image/webp,*/*"));
        Assert.Equal(HttpStatusCode.OK, webp.StatusCode);
        Assert.Equal("image/webp", webp.Content.Headers.ContentType?.MediaType);
        Assert.Equal("miss", Status(webp));
        Assert.Contains("Accept", webp.Headers.Vary);
        Assert.True((await webp.Content.ReadAsByteArrayAsync()).Length < jpeg.Length);
        var etag = webp.Headers.ETag!.Tag;

        var again = await http.SendAsync(ImageTestSupport.Get(_optPort, "/photo.jpg", uuid, token, "static.test", "image/webp,*/*"));
        Assert.Equal("hit", Status(again));

        var avif = await http.SendAsync(ImageTestSupport.Get(_optPort, "/photo.jpg", uuid, token, "static.test"));
        Assert.Equal("image/avif", avif.Content.Headers.ContentType?.MediaType);

        // No modern format accepted → original bytes.
        var orig = await http.SendAsync(ImageTestSupport.Get(_optPort, "/photo.jpg", uuid, token, "static.test", "image/jpeg"));
        Assert.Equal("image/jpeg", orig.Content.Headers.ContentType?.MediaType);
        Assert.Equal(jpeg, await orig.Content.ReadAsByteArrayAsync());

        // Conditional request → 304.
        var cond = ImageTestSupport.Get(_optPort, "/photo.jpg", uuid, token, "static.test", "image/webp");
        cond.Headers.TryAddWithoutValidation("If-None-Match", etag);
        Assert.Equal(HttpStatusCode.NotModified, (await http.SendAsync(cond)).StatusCode);

        // ?w= is snapped to the ladder and shrinks the image.
        var small = await http.SendAsync(ImageTestSupport.Get(_optPort, "/photo.jpg?w=500", uuid, token, "static.test", "image/webp"));
        using (var img = NetVips.Image.NewFromBuffer(await small.Content.ReadAsByteArrayAsync()))
            Assert.Equal(640, img.Width);

        // Wrong token / other site → refused.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await http.SendAsync(ImageTestSupport.Get(_optPort, "/photo.jpg", uuid, "nope", "static.test"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await http.SendAsync(ImageTestSupport.Get(_optPort, "/photo.jpg", Guid.NewGuid(), token, "static.test"))).StatusCode);

        // Traversal is refused.
        Assert.Equal(HttpStatusCode.NotFound,
            (await http.SendAsync(ImageTestSupport.Get(_optPort, "/..%2f..%2fetc%2fpasswd.jpg", uuid, token, "static.test"))).StatusCode);

        var site = svc.Cache.Site(uuid);
        Assert.True(site.Files >= 3, $"files={site.Files}");
        Assert.Equal(site.Files, svc.Purge(uuid, null));
        Assert.Equal(0, svc.Cache.Site(uuid).Files);
    }

    [Fact]
    public async Task Static_ChangedSourceIsReconverted_AndSymlinkEscapeIsRefused()
    {
        var uuid = Guid.NewGuid();
        var pub = PublicDir(uuid);
        var path = Path.Combine(pub, "a.jpg");
        await File.WriteAllBytesAsync(path, ImageTestSupport.Jpeg(800, 600));
        var outside = Path.Combine(_root, "secret.jpg");
        await File.WriteAllBytesAsync(outside, ImageTestSupport.Jpeg(100, 100));
        File.CreateSymbolicLink(Path.Combine(pub, "link.jpg"), outside);
        var space = ImageTestSupport.Space(uuid, "static.test");

        using var svc = await StartAsync(new ImageOptimizerService(ImageTestSupport.Config(_root, _optPort)), space);
        using var http = new HttpClient();
        var token = svc.SiteToken(uuid);

        var first = await http.SendAsync(ImageTestSupport.Get(_optPort, "/a.jpg", uuid, token, "static.test", "image/webp"));
        Assert.Equal("miss", Status(first));

        await Task.Delay(1100);
        await File.WriteAllBytesAsync(path, ImageTestSupport.Jpeg(300, 200));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        var changed = await http.SendAsync(ImageTestSupport.Get(_optPort, "/a.jpg", uuid, token, "static.test", "image/webp"));
        Assert.Equal("miss", Status(changed));
        using (var img = NetVips.Image.NewFromBuffer(await changed.Content.ReadAsByteArrayAsync()))
            Assert.Equal(300, img.Width);

        var link = await http.SendAsync(ImageTestSupport.Get(_optPort, "/link.jpg", uuid, token, "static.test", "image/webp"));
        Assert.Equal(HttpStatusCode.NotFound, link.StatusCode);
    }

    [Fact]
    public async Task Static_PixelBombAndOversizedSourcesAreServedAsOriginal()
    {
        var uuid = Guid.NewGuid();
        var pub = PublicDir(uuid);
        var bomb = ImageTestSupport.HugePngHeader(50000, 50000);
        await File.WriteAllBytesAsync(Path.Combine(pub, "bomb.png"), bomb);
        var big = ImageTestSupport.Jpeg(3000, 2000);
        await File.WriteAllBytesAsync(Path.Combine(pub, "big.jpg"), big);
        var space = ImageTestSupport.Space(uuid, "static.test", images: i => i.MaxSourceMb = 5);
        Assert.True(big.Length > 5 * 1024 * 1024, $"big={big.Length}");
        var padded = big;

        using var svc = await StartAsync(new ImageOptimizerService(ImageTestSupport.Config(_root, _optPort)), space);
        using var http = new HttpClient();
        var token = svc.SiteToken(uuid);

        var b = await http.SendAsync(ImageTestSupport.Get(_optPort, "/bomb.png", uuid, token, "static.test"));
        Assert.Equal(HttpStatusCode.OK, b.StatusCode);
        Assert.Equal("image/png", b.Content.Headers.ContentType?.MediaType);
        Assert.Equal("original", Status(b));
        Assert.Equal(bomb, await b.Content.ReadAsByteArrayAsync());

        var o = await http.SendAsync(ImageTestSupport.Get(_optPort, "/big.jpg", uuid, token, "static.test"));
        Assert.Equal("image/jpeg", o.Content.Headers.ContentType?.MediaType);
        Assert.Equal(padded, await o.Content.ReadAsByteArrayAsync());
        Assert.Equal(0, svc.Cache.Site(uuid).Files);
    }

    [Fact]
    public async Task Upstream_ConvertsPublicImages_ButRelaysPrivateAndRangedResponses()
    {
        var uuid = Guid.NewGuid();
        var jpeg = ImageTestSupport.Jpeg(1400, 900);
        using var backend = new ImageTestSupport.FakeBackend((path, inm) =>
        {
            var headers = new Dictionary<string, string> { ["ETag"] = "\"v1\"" };
            if (path == "/cond.jpg" && inm == "\"v1\"")
                return (304, "image/jpeg", headers, Array.Empty<byte>());
            if (path == "/private.jpg")
                headers["Cache-Control"] = "private";
            if (path == "/cookie.jpg")
                headers["Set-Cookie"] = "sid=1";
            return (200, path == "/page.html" ? "text/html" : "image/jpeg", headers, jpeg);
        });
        var port = backend.Port;

        {
            var space = ImageTestSupport.Space(uuid, "app.test", backend.Port);
            using var svc = await StartAsync(new ImageOptimizerService(ImageTestSupport.Config(_root, _optPort)), space);
            using var http = new HttpClient();
            var token = svc.SiteToken(uuid);

            var miss = await http.SendAsync(ImageTestSupport.Get(_optPort, "/pub.jpg", uuid, token, "app.test", "image/webp"));
            Assert.True(miss.Content.Headers.ContentType?.MediaType == "image/webp", $"status={miss.StatusCode} type={miss.Content.Headers.ContentType} opt={Status(miss)} body={await miss.Content.ReadAsStringAsync()}");
            Assert.Equal("miss", Status(miss));

            var cond = await http.SendAsync(ImageTestSupport.Get(_optPort, "/cond.jpg", uuid, token, "app.test", "image/webp"));
            Assert.Equal("miss", Status(cond));
            var before = backend.Hits;
            var cond2 = await http.SendAsync(ImageTestSupport.Get(_optPort, "/cond.jpg", uuid, token, "app.test", "image/webp"));
            Assert.Equal("hit", Status(cond2));
            Assert.Equal("image/webp", cond2.Content.Headers.ContentType?.MediaType);
            Assert.Equal(before + 1, backend.Hits);

            foreach (var p in new[] { "/private.jpg", "/cookie.jpg", "/page.html" })
            {
                var r = await http.SendAsync(ImageTestSupport.Get(_optPort, p, uuid, token, "app.test", "image/webp"));
                Assert.Equal(p == "/page.html" ? "text/html" : "image/jpeg", r.Content.Headers.ContentType?.MediaType);
                Assert.Equal(jpeg, await r.Content.ReadAsByteArrayAsync());
            }

            var priv = await http.SendAsync(ImageTestSupport.Get(_optPort, "/private.jpg", uuid, token, "app.test", "image/webp"));
            Assert.Contains("private", priv.Headers.CacheControl?.ToString() ?? "");

            var ranged = ImageTestSupport.Get(_optPort, "/pub.jpg", uuid, token, "app.test", "image/webp");
            ranged.Headers.TryAddWithoutValidation("Range", "bytes=0-10");
            Assert.Equal("bypass", Status(await http.SendAsync(ranged)));

            var post = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{_optPort}/pub.jpg");
            post.Headers.TryAddWithoutValidation(ImageOptimizerHeaders.Space, uuid.ToString("D"));
            post.Headers.TryAddWithoutValidation(ImageOptimizerHeaders.Token, token);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await http.SendAsync(post)).StatusCode);
        }
    }
}
