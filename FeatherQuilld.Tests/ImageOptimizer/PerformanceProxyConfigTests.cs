using FeatherQuilld.Utils.Proxy;
using FeatherQuilld.Utils.Proxy.ImageOptimizer;
using FeatherQuilld.Utils.WebSpaces;

namespace FeatherQuilld.Tests.ImageOptimizer;

public class PerformanceProxyConfigTests : IDisposable
{
    private readonly string _root = ImageTestSupport.TempRoot();
    private readonly int _optPort = ImageTestSupport.FreePort();

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* ignore */ }
    }

    private static string? Caddy() =>
        new[] { "/workspace/feat-quilld-imgcache/tools/caddy", "/usr/bin/caddy", "/usr/local/bin/caddy" }.FirstOrDefault(File.Exists);

    [Theory]
    [InlineData("caddy")]
    [InlineData("nginx")]
    public void OffByDefault_ConfigUnchanged(string provider)
    {
        var config = ImageTestSupport.Config(_root, _optPort, provider);
        using var images = new ImageOptimizerService(config);
        var plain = new WebSpace { Uuid = Guid.NewGuid(), Domains = ["plain.test"], DocumentRoot = "public" };
        var withoutService = new ReverseProxyManager(config) { ReloadEnabled = false }.BuildConfig([plain]);
        var withService = new ReverseProxyManager(config, images: images) { ReloadEnabled = false }.BuildConfig([plain]);
        Assert.Equal(withoutService, withService);
        Assert.DoesNotContain("fq_", withService);
    }

    [Theory]
    [InlineData("caddy")]
    [InlineData("nginx")]
    public void Enabled_RoutesImagesToOptimizer_WithPerSiteToken(string provider)
    {
        var config = ImageTestSupport.Config(_root, _optPort, provider);
        using var images = new ImageOptimizerService(config);
        var on = ImageTestSupport.Space(Guid.NewGuid(), "on.test", staticCache: true);
        var off = new WebSpace { Uuid = Guid.NewGuid(), Domains = ["off.test"], DocumentRoot = "public", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(1) };
        var mgr = new ReverseProxyManager(config, images: images) { ReloadEnabled = false };

        mgr.Rebuild([on, off]);
        Assert.True(images.IsListening);
        var cfg = mgr.BuildConfig([on, off]);

        Assert.Contains($"@fq_img_{PerformanceProxyDirectives.Id(on)}", cfg.Replace("\t@fq_img {", $"\t@fq_img_{PerformanceProxyDirectives.Id(on)} {{"));
        Assert.Contains(images.SiteToken(on.Uuid), cfg);
        Assert.DoesNotContain(images.SiteToken(off.Uuid), cfg);
        Assert.Contains($":{_optPort}", cfg);
        Assert.Contains("immutable", cfg);

        if (Caddy() is { } caddy && provider == "caddy")
        {
            var file = Path.Combine(_root, "Caddyfile");
            File.WriteAllText(file, cfg);
            var (code, output) = Run(caddy, $"validate --adapter caddyfile --config \"{file}\"");
            Assert.True(code == 0, output);
        }

        // Turning it off again drops the listener and the routes.
        on.Performance = null;
        mgr.Rebuild([on, off]);
        Assert.False(images.IsListening);
        Assert.DoesNotContain("fq_img", mgr.BuildConfig([on, off]));
    }

    [Fact]
    public void Traefik_IsLeftAlone()
    {
        var config = ImageTestSupport.Config(_root, _optPort, "traefik");
        using var images = new ImageOptimizerService(config);
        var on = ImageTestSupport.Space(Guid.NewGuid(), "on.test", backendPort: 20500, staticCache: true);
        var mgr = new ReverseProxyManager(config, images: images) { ReloadEnabled = false };
        mgr.Rebuild([on]);
        Assert.False(images.IsListening);
        Assert.DoesNotContain("fq_", mgr.BuildConfig([on]));
    }

    [Theory]
    [InlineData("caddy")]
    [InlineData("nginx")]
    public void StaticSite_FallsBackToFile_WhenOptimizerIsDown(string provider)
    {
        var config = ImageTestSupport.Config(_root, _optPort, provider);
        using var images = new ImageOptimizerService(config);
        var on = ImageTestSupport.Space(Guid.NewGuid(), "on.test", staticCache: true);
        var mgr = new ReverseProxyManager(config, images: images) { ReloadEnabled = false };
        mgr.Rebuild([on]);
        var cfg = mgr.BuildConfig([on]);

        if (provider == "caddy")
        {
            Assert.Contains("handle_errors {", cfg);
            Assert.Contains("respond @fq_img_missing 404", cfg);
            if (Caddy() is { } caddy)
            {
                var file = Path.Combine(_root, "Caddyfile");
                File.WriteAllText(file, cfg);
                var (code, output) = Run(caddy, $"validate --adapter caddyfile --config \"{file}\"");
                Assert.True(code == 0, output);
            }
        }
        else
        {
            Assert.Contains("recursive_error_pages on;", cfg);
            Assert.Contains("proxy_intercept_errors on;", cfg);
        }
    }

    [Fact]
    public void Caddy_StaticSiteWithWafBlockPage_HasOneHandleErrors_WithImageFallbackFirst()
    {
        var config = ImageTestSupport.Config(_root, _optPort, "caddy");
        using var images = new ImageOptimizerService(config);
        var on = ImageTestSupport.Space(Guid.NewGuid(), "on.test", staticCache: true);
        on.WafEnabled = true;
        on.WafSettings = new WafSettings { Mode = "block" };
        var mgr = new ReverseProxyManager(config, images: images) { ReloadEnabled = false };
        mgr.Rebuild([on]);
        var cfg = mgr.BuildConfig([on]);

        Assert.Equal(1, Count(cfg, "handle_errors {"));
        var img = cfg.IndexOf("@fq_img_err {", StringComparison.Ordinal);
        Assert.True(img > 0);
        var page = cfg.IndexOf("@fq_page", StringComparison.Ordinal);
        if (page > 0)
            Assert.True(img < page, "image fallback must run before the WAF block page");
        if (Caddy() is { } caddy)
        {
            var file = Path.Combine(_root, "Caddyfile");
            File.WriteAllText(file, cfg);
            var (code, output) = Run(caddy, $"validate --adapter caddyfile --config \"{file}\"");
            Assert.True(code == 0, output);
        }
    }

    [Fact]
    public void Caddy_CacheControlDefaults_OnlyForSuccessResponses()
    {
        var config = ImageTestSupport.Config(_root, _optPort, "caddy");
        using var images = new ImageOptimizerService(config);
        var on = ImageTestSupport.Space(Guid.NewGuid(), "on.test", staticCache: true);
        var mgr = new ReverseProxyManager(config, images: images) { ReloadEnabled = false };
        var cfg = mgr.BuildConfig([on]);
        Assert.DoesNotContain("intercept", cfg);
        Assert.Contains("header @fq_assets {", cfg);
        Assert.Contains("@fq_default status 2xx 304", cfg);
        Assert.Contains("\t\tdefer", cfg);
    }

    private static int Count(string haystack, string needle)
    {
        var n = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0;
             i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
            n++;
        return n;
    }

    internal static (int Code, string Output) Run(string exe, string args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(exe, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(60_000);
        return (p.ExitCode, o);
    }
}
