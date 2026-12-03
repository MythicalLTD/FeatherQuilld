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
    public async Task Upstream_VaryAnnouncedOn304_IsStored_ForLater304WithoutVary()
    {
        var uuid = Guid.NewGuid();
        var jpeg = ImageTestSupport.Jpeg(1400, 900);
        var calls = 0;
        using var backend = new ImageTestSupport.FakeBackend((_, inm) =>
        {
            var n = Interlocked.Increment(ref calls);
            var headers = new Dictionary<string, string> { ["ETag"] = "\"v1\"" };
            if (inm != "\"v1\"")
            {
                headers["Vary"] = "Accept";
                return (200, "image/jpeg", headers, jpeg);
            }

            if (n == 2)
                headers["Vary"] = "Accept, Accept-Encoding";
            return (304, "", headers, Array.Empty<byte>());
        });

        var space = ImageTestSupport.Space(uuid, "app.test", backend.Port);
        var svc = new ImageOptimizerService(ImageTestSupport.Config(_root, _optPort));
        await svc.StartAsync(CancellationToken.None);
        svc.Sync([space]);
        using (svc)
        {
            using var http = new HttpClient();
            var token = svc.SiteToken(uuid);
            var first = await http.SendAsync(ImageTestSupport.Get(_optPort, "/v.jpg", uuid, token, "app.test", "image/webp"));
            Assert.Equal("miss", Status(first));
            Assert.Equal(["Accept"], VaryTokens(first));

            // 304 that announces Accept-Encoding as well.
            var second = await http.SendAsync(ImageTestSupport.Get(_optPort, "/v.jpg", uuid, token, "app.test", "image/webp"));
            Assert.Equal("hit", Status(second));
            Assert.Equal(["Accept", "Accept-Encoding"], VaryTokens(second));

            // 304 without Vary: keep the list announced by the previous 304.
            var third = await http.SendAsync(ImageTestSupport.Get(_optPort, "/v.jpg", uuid, token, "app.test", "image/webp"));
            Assert.Equal("hit", Status(third));
            Assert.Equal(["Accept", "Accept-Encoding"], VaryTokens(third));
        }
    }

    private static List<string> VaryTokens(HttpResponseMessage r) =>
        r.Headers.Vary.Select(v => v.Trim()).Where(v => v.Length > 0).OrderBy(v => v, StringComparer.OrdinalIgnoreCase).ToList();

    [Fact]
    public async Task StaticFile_ThatGrewAfterAdmission_IsNotBufferedBeyondTheAdmittedSize()
    {
        var path = Path.Combine(_root, "grown.jpg");
        var data = ImageTestSupport.Jpeg(400, 300);
        await File.WriteAllBytesAsync(path, data);
        var same = await ImageOptimizerService.ReadFileBoundedAsync(path, data.Length, CancellationToken.None);
        Assert.Equal(data, same);

        await File.AppendAllBytesAsync(path, new byte[4096]);
        Assert.Null(await ImageOptimizerService.ReadFileBoundedAsync(path, data.Length, CancellationToken.None));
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

    private static SemaphoreSlim ConvertGate(ImageOptimizerService svc) =>
        (SemaphoreSlim)typeof(ImageOptimizerService).GetField("_convertGate",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(svc)!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BusyConversion_FinishesItsJob_AndReleasesInflightKeyAndBufferBudget(bool upstream)
    {
        var uuid = Guid.NewGuid();
        var jpeg = ImageTestSupport.Jpeg(800, 600);
        using var backend = new ImageTestSupport.FakeBackend((_, _) => (200, "image/jpeg", new Dictionary<string, string>(), jpeg));
        var space = ImageTestSupport.Space(uuid, "busy.test", upstream ? backend.Port : 0);
        var dir = Path.Combine(_root, "data", uuid.ToString(), "public");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "a.jpg"), jpeg);

        var svc = new ImageOptimizerService(ImageTestSupport.Config(_root, _optPort));
        await svc.StartAsync(CancellationToken.None);
        svc.Sync([space]);
        using (svc)
        {
            using var http = new HttpClient();
            var token = svc.SiteToken(uuid);
            var gate = ConvertGate(svc);
            var held = gate.CurrentCount;
            // Occupy every conversion slot for longer than the 2 s admission wait.
            for (var i = 0; i < held; i++)
                Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(5)));
            try
            {
                var busy = await http.SendAsync(ImageTestSupport.Get(_optPort, "/a.jpg", uuid, token, "busy.test", "image/webp"));
                Assert.Equal("image/jpeg", busy.Content.Headers.ContentType?.MediaType);
                Assert.Equal("busy", Status(busy));
            }
            finally
            {
                gate.Release(held);
            }

            // No worker was started: the job, its key and the buffer reservation must be gone.
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && (svc.InflightConversions > 0 || svc.BufferedSourceBytes > 0))
                await Task.Delay(50);
            Assert.Equal(0, svc.InflightConversions);
            Assert.Equal(0, svc.BufferedSourceBytes);
            Assert.Equal(held, svc.FreeConversionSlots);

            var retry = await http.SendAsync(ImageTestSupport.Get(_optPort, "/a.jpg", uuid, token, "busy.test", "image/webp"));
            Assert.Equal("image/webp", retry.Content.Headers.ContentType?.MediaType);
            Assert.Equal("miss", Status(retry));
        }
    }

    [Fact]
    public void Cache_ConcurrentStoresAndPurges_KeepCountersAndStayWithinQuota()
    {
        var cache = new ImageVariantCache(Path.Combine(_root, "cache"));
        var uuid = Guid.NewGuid();
        const long quota = 40_000;
        var paths = Enumerable.Range(0, 8).Select(i => "/p" + i + ".jpg").ToArray();
        var stored = 0;

        Parallel.For(0, 600, i =>
        {
            var path = paths[i % paths.Length];
            if (i % 7 == 6)
            {
                cache.Purge(uuid, [path]);
                return;
            }

            var file = cache.VariantFile(uuid, ImageVariantCache.PathKey(path), "v" + (i % 3), ImageOutputFormat.Webp);
            if (cache.Store(uuid, file, new byte[3000 + (i % 5) * 1000], quota, 0))
                Interlocked.Increment(ref stored);
        });

        // After all writers stop, the counters must match the files on disk and the site must be within quota.
        var site = cache.Site(uuid);
        lock (site.Gate)
        {
            var onDisk = Directory.Exists(cache.SiteDir(uuid))
                ? new DirectoryInfo(cache.SiteDir(uuid)).EnumerateFiles("*", SearchOption.AllDirectories)
                    .Where(f => f.Extension is ".webp" or ".avif").ToList()
                : [];
            Assert.True(stored > 0, "no store succeeded");
            Assert.Equal(onDisk.Count, site.Files);
            Assert.Equal(onDisk.Sum(f => f.Length), site.Bytes);
            Assert.True(site.Bytes <= quota, $"bytes={site.Bytes} quota={quota}");
        }
    }

    [Fact]
    public async Task Upstream_NoTransform_IsRelayedUntouched()
    {
        var uuid = Guid.NewGuid();
        var jpeg = ImageTestSupport.Jpeg(800, 600);
        using var backend = new ImageTestSupport.FakeBackend((_, _) =>
            (200, "image/jpeg", new Dictionary<string, string> { ["Cache-Control"] = "public, no-transform" }, jpeg));
        var space = ImageTestSupport.Space(uuid, "app.test", backend.Port);
        var svc = new ImageOptimizerService(ImageTestSupport.Config(_root, _optPort));
        await svc.StartAsync(CancellationToken.None);
        svc.Sync([space]);
        using (svc)
        {
            using var http = new HttpClient();
            var r = await http.SendAsync(ImageTestSupport.Get(_optPort, "/n.jpg", uuid, svc.SiteToken(uuid), "app.test", "image/webp"));
            Assert.Equal("image/jpeg", r.Content.Headers.ContentType?.MediaType);
            Assert.Equal(jpeg, await r.Content.ReadAsByteArrayAsync());
        }
    }

    [Fact]
    public async Task Upstream_AcceptValue_IsPartOfCacheIdentity()
    {
        var uuid = Guid.NewGuid();
        var a = ImageTestSupport.Jpeg(1200, 800);
        var b = ImageTestSupport.Png(600, 1200);
        // An origin that picks the image by the Accept header and only has Last-Modified as validator.
        using var backend = new ImageTestSupport.FakeBackend((_, _, accept) =>
        {
            var headers = new Dictionary<string, string>
            {
                ["Last-Modified"] = "Wed, 02 Dec 2026 10:00:00 GMT",
                ["Vary"] = "Accept",
            };
            var first = accept is null || !accept.Contains("image/*", StringComparison.Ordinal);
            return (200, first ? "image/jpeg" : "image/png", headers, first ? a : b);
        });

        var space = ImageTestSupport.Space(uuid, "app.test", backend.Port);
        var svc = new ImageOptimizerService(ImageTestSupport.Config(_root, _optPort));
        await svc.StartAsync(CancellationToken.None);
        svc.Sync([space]);
        using (svc)
        {
            using var http = new HttpClient();
            var token = svc.SiteToken(uuid);
            var ra = await http.SendAsync(ImageTestSupport.Get(_optPort, "/a.jpg", uuid, token, "app.test", "image/webp"));
            Assert.Equal("miss", Status(ra));
            Assert.True(IsLandscape(await ra.Content.ReadAsByteArrayAsync()));

            var rb = await http.SendAsync(ImageTestSupport.Get(_optPort, "/a.jpg", uuid, token, "app.test", "image/webp,image/*;q=0.8"));
            Assert.Equal("miss", Status(rb));
            Assert.False(IsLandscape(await rb.Content.ReadAsByteArrayAsync()), "the second Accept must not reuse the first image");
        }
    }

    private static bool IsLandscape(byte[] data)
    {
        using var img = NetVips.Image.NewFromBuffer(data);
        return img.Width > img.Height;
    }

    [Fact]
    public void ListenerPort_StaysAtTheBoundPort_AfterARuntimeConfigChange()
    {
        var config = ImageTestSupport.Config(_root, _optPort);
        var svc = new ImageOptimizerService(config);
        var space = ImageTestSupport.Space(Guid.NewGuid(), "p.test");
        svc.Sync([space]);
        using (svc)
        {
            Assert.True(svc.IsListening);
            Assert.Equal(_optPort, svc.Port);
            config.System.Proxy.ImageOptimizer.Port = _optPort + 1;
            svc.Sync([space]);
            Assert.Equal(_optPort, svc.Port);
        }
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
