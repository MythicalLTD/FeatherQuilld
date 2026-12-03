using System.Globalization;
using System.Text;
using FeatherQuilld.Utils.WebSpaces;

namespace FeatherQuilld.Utils.Proxy.ImageOptimizer;

/// <summary>
/// Caddyfile / nginx snippets for the per-WebSpace performance settings. Nothing is emitted for a site that has
/// them off, so existing configs stay byte-for-byte identical. Cache headers never replace a Cache-Control the
/// site's own app already sends.
/// </summary>
public static class PerformanceProxyDirectives
{
    private const string HashedRe = @"(?i)(?:[.-][0-9a-f]{8,}\.(?:js|mjs|css|woff2?|ttf|otf|eot|svg|png|jpe?g|gif|webp|avif|ico)$|^/_next/static/)";
    private const string AssetsRe = @"(?i)\.(?:css|js|mjs|woff2?|ttf|otf|eot|svg|ico|mp4|webm|mp3|ogg|wasm)$";
    private const string ImagesRe = @"(?i)\.(?:jpe?g|png|gif|webp|avif|bmp)$";
    private const string HtmlRe = @"(?i)(?:\.html?|/)$";
    private const string AcceptRe = @"(?i)image/(?:avif|webp)";

    public static string Id(WebSpace space) => space.Uuid.ToString("N");

    private static string Seconds(int ttl) => ttl.ToString(CultureInfo.InvariantCulture);

    public static bool StaticCacheOn(WebSpace space) => space.Performance?.StaticCache.Enabled == true;

    // ---- Caddy --------------------------------------------------------------------------------------------------

    public static void AppendCaddyHeaders(StringBuilder sb, WebSpace space, bool imagesRouted)
    {
        var perf = space.Performance;
        if (perf is null)
            return;

        if (perf.StaticCache.Enabled)
        {
            // Defaults go through a deferred `header` with a 2xx/304 response matcher, so an error page for a
            // hashed asset must not be cached for a year. A Cache-Control the site's own app sends is kept (`?`).
            var c = perf.StaticCache;
            if (c.ImmutableHashed)
            {
                sb.AppendLine($"\t@fq_hashed path_regexp {HashedRe}");
                AppendCaddyDefaultHeader(sb, "@fq_hashed", "public, max-age=31536000, immutable");
            }

            sb.AppendLine("\t@fq_assets {");
            sb.AppendLine($"\t\tpath_regexp {AssetsRe}");
            if (c.ImmutableHashed)
                sb.AppendLine($"\t\tnot path_regexp {HashedRe}");
            sb.AppendLine("\t}");
            AppendCaddyDefaultHeader(sb, "@fq_assets", $"public, max-age={Seconds(c.AssetsTtl)}");

            sb.AppendLine("\t@fq_images {");
            sb.AppendLine($"\t\tpath_regexp {ImagesRe}");
            if (c.ImmutableHashed)
                sb.AppendLine($"\t\tnot path_regexp {HashedRe}");
            sb.AppendLine("\t}");
            AppendCaddyDefaultHeader(sb, "@fq_images", $"public, max-age={Seconds(c.ImagesTtl)}");

            if (c.HtmlNoCache)
            {
                sb.AppendLine($"\t@fq_html path_regexp {HtmlRe}");
                AppendCaddyDefaultHeader(sb, "@fq_html", "no-cache");
            }
        }

        if (imagesRouted)
        {
            // Originals of convertible images must say they depend on Accept, or a shared cache could hand a
            // WebP/AVIF body to a browser that cannot show it (the optimizer sets Vary on its own responses).
            sb.AppendLine("\t@fq_img_orig {");
            sb.AppendLine($"\t\tpath_regexp {ImageRequestPolicy.PathPattern}");
            sb.AppendLine($"\t\tnot header_regexp Accept {AcceptRe}");
            sb.AppendLine("\t}");
            sb.AppendLine("\theader @fq_img_orig +Vary Accept");
        }
    }

    private static void AppendCaddyDefaultHeader(StringBuilder sb, string matcher, string value)
    {
        // A deferred `header` runs after the response is produced and never re-runs the handler chain (unlike
        // `intercept`, which sends the request downstream a second time). The `?` default keeps a Cache-Control
        // the origin already sent; the response matcher limits the default to 2xx/304.
        sb.AppendLine($"\theader {matcher} {{");
        sb.AppendLine("\t\t@fq_default status 2xx 304");
        sb.AppendLine($"\t\t?Cache-Control \"{value}\"");
        sb.AppendLine("\t\tdefer");
        sb.AppendLine("\t}");
    }

    /// <summary>
    /// Image route, written before the site's own reverse_proxy/file_server (same directive, so Caddy keeps the
    /// order and every WAF/suspension rule ahead of it still applies). App sites fall back to their own backend
    /// when the optimizer is not reachable.
    /// </summary>
    public static void AppendCaddyImageRoute(StringBuilder sb, WebSpace space, string optimizerHost, int optimizerPort,
        string siteToken, string? backendUpstream)
    {
        sb.AppendLine("\t@fq_img {");
        sb.AppendLine("\t\tmethod GET HEAD");
        sb.AppendLine($"\t\tpath_regexp {ImageRequestPolicy.PathPattern}");
        sb.AppendLine($"\t\theader_regexp Accept {AcceptRe}");
        sb.AppendLine("\t}");
        var upstreams = backendUpstream is null
            ? $"{optimizerHost}:{optimizerPort}"
            : $"{optimizerHost}:{optimizerPort} {backendUpstream}";
        sb.AppendLine($"\treverse_proxy @fq_img {upstreams} {{");
        sb.AppendLine($"\t\theader_up {ImageOptimizerHeaders.Space} {space.Uuid:D}");
        sb.AppendLine($"\t\theader_up {ImageOptimizerHeaders.Token} {siteToken}");
        if (backendUpstream is not null)
        {
            sb.AppendLine("\t\tlb_policy first");
            sb.AppendLine("\t\tlb_retries 1");
            sb.AppendLine("\t\tfail_duration 10s");
        }

        sb.AppendLine("\t\theader_down -Server");
        sb.AppendLine("\t\theader_down -X-Powered-By");
        sb.AppendLine("\t}");
    }

    /// <summary>
    /// Static sites have no backend to fall back to: when the optimizer is down, serve the file itself. Written into
    /// the site's single <c>handle_errors</c> block (see <c>CaddyWafBuilder</c>), since a second block would replace
    /// the first.
    /// </summary>
    public static void AppendCaddyImageErrorHandlers(StringBuilder sb)
    {
            sb.AppendLine("\t\t@fq_img_err {");
            sb.AppendLine("\t\t\texpression `{http.error.status_code} in [502, 503, 504]`");
            sb.AppendLine("\t\t\tmethod GET HEAD");
            sb.AppendLine($"\t\t\tpath_regexp {ImageRequestPolicy.PathPattern}");
            sb.AppendLine($"\t\t\theader_regexp Accept {AcceptRe}");
            sb.AppendLine("\t\t}");
            sb.AppendLine("\t\troute @fq_img_err {");
            sb.AppendLine("\t\t\t@fq_img_missing not file");
            sb.AppendLine("\t\t\trespond @fq_img_missing 404");
            // The optimizer route matched on Accept, so the original served here must vary on Accept as well.
            sb.AppendLine("\t\t\theader +Vary Accept");
            sb.AppendLine("\t\t\tfile_server {");
            sb.AppendLine("\t\t\t\tstatus 200");
            sb.AppendLine("\t\t\t}");
            sb.AppendLine("\t\t}");
        }

    // ---- nginx --------------------------------------------------------------------------------------------------

    /// <summary>http-level maps/upstreams (the generated file is included from the http block).</summary>
    public static void AppendNginxHttpLevel(StringBuilder sb, IEnumerable<WebSpace> spaces,
        Func<WebSpace, bool> imagesRouted, string optimizerHost, int optimizerPort, Func<WebSpace, string?> backend)
    {
        var list = spaces.ToList();
        var routed = list.Where(imagesRouted).ToList();
        if (routed.Count > 0)
        {
            sb.AppendLine("map \"$request_method:$http_accept:$uri\" $fq_img_candidate {");
            sb.AppendLine("    default 0;");
            sb.AppendLine("    \"~*^(?:GET|HEAD):.*image/(?:avif|webp).*\\.(?:jpe?g|png)$\" 1;");
            sb.AppendLine("}");
            sb.AppendLine("map \"$http_accept:$uri\" $fq_img_vary {");
            sb.AppendLine("    default \"\";");
            sb.AppendLine("    \"~*image/(?:avif|webp).*:.*\\.(?:jpe?g|png)$\" \"\";");
            sb.AppendLine("    \"~*\\.(?:jpe?g|png)$\" \"Accept\";");
            sb.AppendLine("}");
            sb.AppendLine();
        }

        foreach (var space in routed)
        {
            var be = backend(space);
            if (be is null)
                continue;
            sb.AppendLine($"upstream fq_img_{Id(space)} {{");
            sb.AppendLine($"    server {optimizerHost}:{optimizerPort} max_fails=1 fail_timeout=10s;");
            sb.AppendLine($"    server {be} backup;");
            sb.AppendLine("}");
            sb.AppendLine();
        }

        foreach (var space in list.Where(StaticCacheOn))
        {
            var c = space.Performance!.StaticCache;
            // Key "<upstream Cache-Control>|<uri>": only an empty upstream value (nothing set by the app) matches.
            sb.AppendLine($"map \"$upstream_http_cache_control|$uri\" $fq_cc_{Id(space)} {{");
            sb.AppendLine("    default \"\";");
            if (c.ImmutableHashed)
            {
                sb.AppendLine("    \"~^\\|.*[.-][0-9a-fA-F]{8,}\\.(?:js|mjs|css|woff2?|ttf|otf|eot|svg|png|jpe?g|gif|webp|avif|ico)$\" \"public, max-age=31536000, immutable\";");
                sb.AppendLine("    \"~^\\|/_next/static/\" \"public, max-age=31536000, immutable\";");
            }

            sb.AppendLine($"    \"~*^\\|.*\\.(?:css|js|mjs|woff2?|ttf|otf|eot|svg|ico|mp4|webm|mp3|ogg|wasm)$\" \"public, max-age={Seconds(c.AssetsTtl)}\";");
            sb.AppendLine($"    \"~*^\\|.*\\.(?:jpe?g|png|gif|webp|avif|bmp)$\" \"public, max-age={Seconds(c.ImagesTtl)}\";");
            if (c.HtmlNoCache)
                sb.AppendLine("    \"~*^\\|.*(?:\\.html?|/)$\" \"no-cache\";");
            sb.AppendLine("}");
            sb.AppendLine();
        }
    }

    /// <summary>server-level headers (inherited by every location that has no add_header of its own).</summary>
    public static void AppendNginxServerHeaders(StringBuilder sb, WebSpace space, bool imagesRouted)
    {
        if (StaticCacheOn(space))
            sb.AppendLine($"    add_header Cache-Control $fq_cc_{Id(space)};");
        if (imagesRouted)
            sb.AppendLine("    add_header Vary $fq_img_vary;");
    }

    /// <summary>Lines inside <c>location /</c> that hand eligible image requests to the named location.</summary>
    public static void AppendNginxImageDivert(StringBuilder sb, WebSpace space, bool hasBackend = true)
    {
        if (!hasBackend)
        {
            // The 418 divert is itself an error redirect; without this nginx ignores the
            // @fq_file error_page inside the image location when the optimizer is down.
            sb.AppendLine("        recursive_error_pages on;");
        }

        sb.AppendLine($"        error_page 418 = @fq_img_{Id(space)};");
        sb.AppendLine("        if ($fq_img_candidate) { return 418; }");
    }

    public static void AppendNginxImageLocation(StringBuilder sb, WebSpace space, string optimizerHost, int optimizerPort,
        string siteToken, bool hasBackend)
    {
        var id = Id(space);
        sb.AppendLine($"    location @fq_img_{id} {{");
        sb.AppendLine(hasBackend
            ? $"        proxy_pass http://fq_img_{id};"
            : $"        proxy_pass http://{optimizerHost}:{optimizerPort};");
        sb.AppendLine("        proxy_set_header Host $host;");
        sb.AppendLine("        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;");
        sb.AppendLine("        proxy_set_header X-Forwarded-Proto $scheme;");
        sb.AppendLine($"        proxy_set_header {ImageOptimizerHeaders.Space} {space.Uuid:D};");
        sb.AppendLine($"        proxy_set_header {ImageOptimizerHeaders.Token} {siteToken};");
        sb.AppendLine("        proxy_next_upstream error timeout;");
        sb.AppendLine("        proxy_hide_header X-Powered-By;");
        if (!hasBackend)
        {
            sb.AppendLine("        proxy_intercept_errors on;");
            sb.AppendLine($"        error_page 502 503 504 = @fq_file_{id};");
        }

        sb.AppendLine("    }");
        if (!hasBackend)
        {
            sb.AppendLine($"    location @fq_file_{id} {{");
            sb.AppendLine("        add_header Vary Accept;");
            sb.AppendLine("        try_files $uri =404;");
            sb.AppendLine("    }");
        }
    }
}
