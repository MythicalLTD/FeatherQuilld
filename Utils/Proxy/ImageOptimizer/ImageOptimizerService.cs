using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using FeatherQuilld.Utils.Config.System;
using FeatherQuilld.Utils.IO;
using FeatherQuilld.Utils.Logger;
using FeatherQuilld.Utils.WebSpaces;
using FeatherQuilld.Utils.WebSpaces.Disk;
using Microsoft.AspNetCore.StaticFiles;
using AppConfig = FeatherQuilld.Utils.Config.Config;
using AppLogger = FeatherQuilld.Utils.Logger.Logger;

namespace FeatherQuilld.Utils.Proxy.ImageOptimizer;

/// <summary>
/// Loopback HTTP endpoint the reverse proxy sends JPEG/PNG requests to when a WebSpace has image optimization on and
/// the visitor's browser accepts WebP or AVIF. Static sites are read from disk; app runtimes are fetched from the
/// site's own backend (so .htaccess rules, auth and rewrites still apply) and only public responses are converted.
/// Anything that cannot or should not be converted is served exactly as the site would have served it.
/// </summary>
public sealed class ImageOptimizerService : IHostedService, IDisposable
{
    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Transfer-Encoding", "TE", "Trailer", "Upgrade",
        "Proxy-Authenticate", "Proxy-Authorization",
    };

    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    private readonly AppConfig _config;
    private readonly AppLogger? _logger;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<Guid, WebSpace> _spaces = new();
    private readonly ConcurrentDictionary<Guid, SiteStats> _stats = new();
    private readonly ConcurrentDictionary<Guid, RateWindow> _rate = new();
    private readonly ConcurrentDictionary<string, UpstreamMeta> _meta = new();
    private readonly ConcurrentDictionary<string, InflightJob> _inflight = new();

    /// <summary>Test hooks: state of the shared conversion slots, the buffer budget and the in-flight jobs.</summary>
    internal int FreeConversionSlots => _convertGate.CurrentCount;
    internal long BufferedSourceBytes { get { lock (_bufferGate) return _bufferedBytes; } }
    internal int InflightConversions => _inflight.Count;
    private readonly SemaphoreSlim _convertGate;
    private const int ReadChunkBytes = 81920;
    private readonly object _bufferGate = new();
    private long _bufferedBytes;
    private readonly HttpClient _http;
    private readonly ImageVariantCache _cache;
    private WebApplication? _app;
    private Timer? _sweeper;
    private string? _token;
    private bool _disposed;

    public ImageOptimizerService(AppConfig config, AppLogger? logger = null)
    {
        _config = config;
        _logger = logger;
        var node = Node;
        var concurrency = node.MaxConcurrency > 0
            ? node.MaxConcurrency
            : Math.Max(1, Environment.ProcessorCount / 2);
        _convertGate = new SemaphoreSlim(concurrency, concurrency);
        _cache = new ImageVariantCache(string.IsNullOrWhiteSpace(node.CacheDirectory)
            ? Path.Combine(_config.System.RootDirectory, "image-cache")
            : node.CacheDirectory);
        _http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(5),
        })
        {
            Timeout = TimeSpan.FromSeconds(60),
        };
    }

    private ImageOptimizerConfig Node => _config.System.Proxy.ImageOptimizer ?? new ImageOptimizerConfig();

    public ImageVariantCache Cache => _cache;

    /// <summary>True while the loopback listener is up; the proxy only routes images here when it is.</summary>
    public bool IsListening { get; private set; }

    /// <summary>
    /// The port the listener is bound to (the configured port before it starts). A runtime config change of the
    /// optimizer port takes effect after a daemon restart; the generated proxy routes use this value so they always
    /// point at the running listener.
    /// </summary>
    public int Port => _boundPort ?? Node.Port;
    private int? _boundPort;

    /// <summary>Shared secret the generated proxy config sends, so nothing else on the host can use the endpoint.</summary>
    public string ProxyToken
    {
        get
        {
            if (_token is not null)
                return _token;
            lock (_gate)
            {
                _token ??= LoadOrCreateToken();
                return _token;
            }
        }
    }

    /// <summary>
    /// Per-site proxy credential: HMAC of the node secret and the WebSpace id. The proxy may fall back to the site's
    /// own backend with this header still set, so it only ever authorizes requests for that same site.
    /// </summary>
    public string SiteToken(Guid space) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(ProxyToken),
            Encoding.UTF8.GetBytes(space.ToString("D")))).ToLowerInvariant()[..40];

    /// <summary>Proxy providers the image layer and cache headers are generated for.</summary>
    public static bool ProviderSupported(string provider) => provider is "caddy" or "nginx";

    public bool ShouldRoute(WebSpace space) =>
        IsListening && space.Performance?.Images.Enabled == true && !space.IsSuspended() && !space.IsBandwidthOverQuota();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sweeper = new Timer(_ => Sweep(), null, TimeSpan.FromMinutes(5), TimeSpan.FromHours(1));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _sweeper?.Dispose();
        await StopListenerAsync().ConfigureAwait(false);
    }

    /// <summary>Called on every proxy rebuild: start/stop the listener and drop caches of sites that turned it off.</summary>
    public void Sync(IEnumerable<WebSpace> spaces)
    {
        if (_disposed)
            return;

        var list = spaces.ToList();
        var provider = (_config.System.Proxy.Provider ?? "caddy").Trim().ToLowerInvariant();
        var wanted = Node.Enabled && _config.System.Proxy.Enabled && ProviderSupported(provider)
                     && list.Any(s => s.Performance?.Images.Enabled == true);

        lock (_gate)
        {
            _spaces.Clear();
            foreach (var s in list)
                _spaces[s.Uuid] = s;

            if (wanted && !IsListening)
                StartListener();
            else if (!wanted && IsListening)
                StopListenerAsync().GetAwaiter().GetResult();
        }

        var enabled = list.Where(s => s.Performance?.Images.Enabled == true).Select(s => s.Uuid).ToHashSet();
        foreach (var cached in _cache.CachedSites().ToList())
        {
            if (!enabled.Contains(cached))
            {
                _cache.Purge(cached);
                _stats.TryRemove(cached, out _);
            }
        }
    }

    public object Status(WebSpace space)
    {
        var provider = (_config.System.Proxy.Provider ?? "caddy").Trim().ToLowerInvariant();
        var images = space.Performance?.Images ?? new ImageOptimizationSettings();
        var site = images.Enabled ? _cache.Site(space.Uuid) : new ImageVariantCache.SiteState();
        var stats = _stats.GetOrAdd(space.Uuid, _ => new SiteStats());
        return new
        {
            provider,
            supported = ProviderSupported(provider) && Node.Enabled,
            node_enabled = Node.Enabled,
            listening = IsListening,
            encoder_available = ImageTranscoder.Available,
            avif_available = ImageTranscoder.Available && ImageTranscoder.AvifSupported,
            // Caddy serves HTTP/3 on every HTTPS site out of the box; nginx/Traefik need host-level setup.
            http3 = provider == "caddy" ? "automatic" : "unsupported",
            images_enabled = images.Enabled,
            static_cache_enabled = space.Performance?.StaticCache.Enabled == true,
            cache = new
            {
                files = site.Files,
                bytes = site.Bytes,
                quota_bytes = QuotaBytes(images),
            },
            counters = new
            {
                hits = Interlocked.Read(ref stats.Hits),
                conversions = Interlocked.Read(ref stats.Conversions),
                originals = Interlocked.Read(ref stats.Originals),
                failures = Interlocked.Read(ref stats.Failures),
                bytes_saved = Interlocked.Read(ref stats.BytesSaved),
            },
        };
    }

    public int Purge(Guid space, IReadOnlyCollection<string>? paths)
    {
        var normalized = paths?
            .Select(p => ImageVariantCache.CanonicalPath(p.StartsWith('/') ? p : "/" + p, rejectUnsafe: true))
            .Where(p => p is not null)
            .Select(p => p!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (paths is { Count: > 0 } && (normalized is null || normalized.Count == 0))
            return 0;

        foreach (var key in _meta.Keys.Where(k => k.StartsWith(space.ToString("D"), StringComparison.Ordinal)).ToList())
            _meta.TryRemove(key, out _);
        return _cache.Purge(space, normalized);
    }

    private long QuotaBytes(ImageOptimizationSettings images) =>
        Math.Min(images.CacheMaxMb, Math.Max(16, Node.MaxCacheMbPerSite)) * 1024L * 1024L;

    private long MaxSourceBytes(ImageOptimizationSettings images) =>
        Math.Min(images.MaxSourceMb, Math.Max(1, Node.MaxSourceMb)) * 1024L * 1024L;

    private TimeSpan UpstreamIdleTimeout() => TimeSpan.FromSeconds(Math.Clamp(Node.UpstreamIdleTimeoutSeconds, 1, 600));

    /// <summary>Reserves part of the node-wide in-memory budget for buffered source images.</summary>
    /// <summary>
    /// A reservation of the node-wide buffer budget. It is released once every owner (the request that read the
    /// body, and the conversion worker if one was started) has let go of it.
    /// </summary>
    private sealed class BufferLease
    {
        public long Bytes;
        public int Owners = 1;
    }

    private bool TryReserveBuffer(long bytes)
    {
        var budget = Math.Max(1, Node.MaxBufferedSourceMb) * 1024L * 1024L;
        lock (_bufferGate)
        {
            if (_bufferedBytes + bytes > budget)
                return false;
            _bufferedBytes += bytes;
            return true;
        }
    }

    /// <summary>Drops one owner of a lease; the budget is returned when the last owner lets go.</summary>
    private void ReleaseLease(BufferLease lease)
    {
        if (Interlocked.Decrement(ref lease.Owners) == 0)
            ReleaseBuffer(lease.Bytes);
    }

    private void ReleaseBuffer(long bytes)
    {
        lock (_bufferGate)
            _bufferedBytes = Math.Max(0, _bufferedBytes - bytes);
    }

    /// <summary>A stalled upstream after the status line was sent: close the connection so the client sees a failure.</summary>
    private void AbortResponse(HttpContext ctx)
    {
        _logger?.Debug(LoggerTypes.Proxy, $"Image optimizer: upstream body stalled for {ctx.Request.Path}");
        if (!ctx.Response.HasStarted)
        {
            GatewayTimeout(ctx);
            return;
        }

        ctx.Abort();
    }

    /// <summary>
    /// A 504 generated by the optimizer itself: drop every header copied from the origin (its Cache-Control could
    /// make the gateway error cacheable) and mark it non-cacheable.
    /// </summary>
    private static void GatewayTimeout(HttpContext ctx)
    {
        var res = ctx.Response;
        res.Headers.Clear();
        res.StatusCode = StatusCodes.Status504GatewayTimeout;
        res.Headers.CacheControl = "no-store";
        res.Headers[ImageRequestPolicy.StatusHeader] = "bypass";
        res.ContentLength = 0;
    }

    private void StartListener()
    {
        try
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o =>
            {
                o.Listen(BackendHostResolver.ResolveBindAddress(_config.System.Proxy), Node.Port);
                o.Limits.MaxRequestBodySize = 0;
                o.Limits.MaxConcurrentConnections = 2048;
                o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
                o.AddServerHeader = false;
            });
            var app = builder.Build();
            app.Run(HandleAsync);
            app.StartAsync().GetAwaiter().GetResult();
            _app = app;
            _boundPort ??= Node.Port;
            IsListening = true;
            _logger?.Info(LoggerTypes.Proxy,
                $"Image optimizer listening on {BackendHostResolver.ResolveBindHost(_config.System.Proxy)}:{Node.Port}" +
                (ImageTranscoder.Available ? "" : $" (encoder unavailable: {ImageTranscoder.InitError}; originals only)"));
        }
        catch (Exception ex)
        {
            IsListening = false;
            _app = null;
            _logger?.Warning(LoggerTypes.Proxy, $"Image optimizer could not listen on :{Node.Port}: {ex.Message}");
        }
    }

    private async Task StopListenerAsync()
    {
        WebApplication? app;
        lock (_gate)
        {
            app = _app;
            _app = null;
            IsListening = false;
        }

        if (app is null)
            return;
        try
        {
            await app.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.Debug(LoggerTypes.Proxy, $"Image optimizer stop: {ex.Message}");
        }
    }

    private string LoadOrCreateToken()
    {
        var path = Path.Combine(_config.System.RootDirectory, "proxy", "image-optimizer.token");
        try
        {
            if (File.Exists(path))
            {
                var existing = File.ReadAllText(path).Trim();
                if (existing.Length >= 32)
                    return existing;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            File.WriteAllText(path, token);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return token;
        }
        catch (Exception ex)
        {
            _logger?.Warning(LoggerTypes.Proxy, $"Image optimizer token: {ex.Message}");
            return Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        }
    }

    internal async Task HandleAsync(HttpContext ctx)
    {
        if (!Guid.TryParse(ctx.Request.Headers[ImageOptimizerHeaders.Space].ToString(), out var uuid))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var token = ctx.Request.Headers[ImageOptimizerHeaders.Token].ToString();
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(SiteToken(uuid))))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (!_spaces.TryGetValue(uuid, out var space))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!IsReadMethod(ctx.Request.Method))
        {
            ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            ctx.Response.Headers.Allow = "GET, HEAD";
            return;
        }

        try
        {
            if (space.BackendPort > 0)
                await HandleUpstreamAsync(ctx, space).ConfigureAwait(false);
            else
                await HandleDiskAsync(ctx, space).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            // visitor went away
        }
        catch (Exception ex)
        {
            Stats(space.Uuid).Inc(ref Stats(space.Uuid).Failures);
            _logger?.Warning(LoggerTypes.Proxy, $"Image optimizer {space.Uuid} {ctx.Request.Path}: {ex.Message}");
            if (!ctx.Response.HasStarted)
                ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
        }
    }

    // ---- static sites: read from the document root ---------------------------------------------------------------

    private static bool IsReadMethod(string method) => HttpMethods.IsGet(method) || HttpMethods.IsHead(method);

    private async Task HandleDiskAsync(HttpContext ctx, WebSpace space)
    {
        var rel = ImageRequestPolicy.SafeRelativePath(ctx.Request.Path.Value);
        var file = rel is null ? null : ResolveDiskFile(space, ctx.Request.Host.Host, rel);
        if (file is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var images = space.Performance?.Images ?? new ImageOptimizationSettings();
        var format = Negotiate(ctx, images);
        if (format == ImageOutputFormat.None || file.Length > MaxSourceBytes(images) || !ImageTranscoder.Available)
        {
            await ServeOriginalFileAsync(ctx, space, file, "bypass").ConfigureAwait(false);
            return;
        }

        var width = ImageRequestPolicy.TargetWidth(ctx.Request.Query["w"].ToString(), images.Resize, images.MaxWidth,
            PerformanceSettingsSanitizer.WidthLadder);
        var quality = format == ImageOutputFormat.Avif ? images.AvifQuality : images.WebpQuality;
        var pathKey = ImageVariantCache.PathKey(ImageVariantCache.CanonicalPath(ctx.Request.Path.Value ?? "/"));
        var variantKey = string.Join('|', "disk", file.FullName, file.LastWriteTimeUtc.Ticks, file.Length,
            format, width, quality, images.MaxWidth);
        var variant = _cache.VariantFile(space.Uuid, pathKey, variantKey, format);
        var etag = ImageRequestPolicy.Etag(variantKey);

        var hit = _cache.TryGet(variant);
        if (hit is not null)
        {
            Stats(space.Uuid).Inc(ref Stats(space.Uuid).Hits);
            await ServeVariantFileAsync(ctx, hit, format, etag, file.LastWriteTimeUtc, null, "hit").ConfigureAwait(false);
            return;
        }

        var skip = _cache.SkipFile(space.Uuid, pathKey, variantKey);
        if (_cache.IsSkipped(skip) || !TakeRateSlot(space.Uuid))
        {
            await ServeOriginalFileAsync(ctx, space, file, "original").ConfigureAwait(false);
            return;
        }

        // Static files are buffered in memory for conversion too, so they share the node-wide budget (the result
        // array plus the one-byte probe).
        if (!TryReserveBuffer(file.Length + 1))
        {
            await ServeOriginalFileAsync(ctx, space, file, "busy").ConfigureAwait(false);
            return;
        }

        var lease = new BufferLease { Bytes = file.Length + 1 };
        try
        {
            // Read the path again, bounded to the size that was admitted: if the file grew or was replaced in
            // between, it is served as-is instead of being buffered beyond the reservation or the source limit.
            var source = await ReadFileBoundedAsync(file.FullName, file.Length, ctx.RequestAborted).ConfigureAwait(false);
            if (source is null)
            {
                file.Refresh();
                if (file.Exists)
                    await ServeOriginalFileAsync(ctx, space, file, "original").ConfigureAwait(false);
                else
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await ConvertDiskAsync(ctx, space, file, source, variantKey, variant, etag, skip, format, quality,
                width > 0 ? width : images.MaxWidth, lease).ConfigureAwait(false);
        }
        finally
        {
            ReleaseLease(lease);
        }
    }

    private async Task ConvertDiskAsync(HttpContext ctx, WebSpace space, FileInfo file, byte[] source, string variantKey,
        string variant, string etag, string skip, ImageOutputFormat format, int quality, int maxWidth, BufferLease lease)
    {
        var result = await ConvertAsync(variantKey, source, format, quality, maxWidth, lease)
            .ConfigureAwait(false);
        if (result is null)
        {
            await ServeOriginalFileAsync(ctx, space, file, "busy").ConfigureAwait(false);
            return;
        }

        if (result.Outcome != TranscodeOutcome.Ok || result.Data is null)
        {
            Remember(space, skip, result);
            await ServeOriginalFileAsync(ctx, space, file, "original").ConfigureAwait(false);
            return;
        }

        StoreVariant(space, variant, result.Data, source.Length);
        await ServeVariantBytesAsync(ctx, result.Data, format, etag, file.LastWriteTimeUtc, null, "miss")
            .ConfigureAwait(false);
    }

    private FileInfo? ResolveDiskFile(WebSpace space, string host, string rel)
    {
        var root = ContentRoot(space, host);
        if (!Directory.Exists(root))
            return null;
        var resolvedRoot = RootedPath.CanonicalizeRoot(RootedPath.ResolveExisting(root));
        var full = Path.GetFullPath(Path.Combine(root, rel));
        if (!File.Exists(full))
            return null;
        var resolved = RootedPath.ResolveExisting(full);
        if (!RootedPath.IsUnderRoot(resolvedRoot, resolved))
            return null;
        var fi = new FileInfo(resolved);
        return fi.Exists ? fi : null;
    }

    internal string ContentRoot(WebSpace space, string host)
    {
        var basePath = _config.System.EffectiveDiskLimiterMode == DiskLimiterModeKind.FuseQuota
            ? FuseQuotaLimiter.GetMountPath(_config.System, space.Uuid)
            : Path.Combine(_config.System.Data, space.Uuid.ToString());
        var route = space.DomainRoutes.FirstOrDefault(r =>
            string.Equals(r.Domain, host, StringComparison.OrdinalIgnoreCase));
        var rel = route is not null && !string.IsNullOrWhiteSpace(route.DocumentRoot)
            ? route.DocumentRoot
            : space.DocumentRoot;
        return WebSpaceStore.ResolveContentRootPath(basePath, rel);
    }

    private static async Task ServeOriginalFileAsync(HttpContext ctx, WebSpace space, FileInfo file, string status)
    {
        var etag = $"\"{file.LastWriteTimeUtc.Ticks:x}-{file.Length:x}\"";
        var res = ctx.Response;
        res.Headers[ImageRequestPolicy.StatusHeader] = status;
        res.Headers.Vary = "Accept";
        res.Headers.ETag = etag;
        res.Headers.LastModified = file.LastWriteTimeUtc.ToString("R");
        if (NotModified(ctx, etag, file.LastWriteTimeUtc))
        {
            res.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        res.ContentType = ContentTypes.TryGetContentType(file.Name, out var ct) ? ct : "application/octet-stream";
        res.ContentLength = file.Length;
        if (HttpMethods.IsHead(ctx.Request.Method))
            return;
        await res.SendFileAsync(file.FullName, ctx.RequestAborted).ConfigureAwait(false);
    }

    // ---- app runtimes: fetch from the site's own backend --------------------------------------------------------

    private async Task HandleUpstreamAsync(HttpContext ctx, WebSpace space)
    {
        var images = space.Performance?.Images ?? new ImageOptimizationSettings();
        var format = Negotiate(ctx, images);
        var onlyW = ctx.Request.Query.Keys.All(k => k == "w");
        var eligibleRequest = format != ImageOutputFormat.None
                              && onlyW
                              && ImageTranscoder.Available
                              && !ctx.Request.Headers.ContainsKey("Range")
                              && !ctx.Request.Headers.ContainsKey("Authorization");

        if (!eligibleRequest)
        {
            using var passthrough = BuildUpstreamRequest(ctx, space, conversion: false, null);
            await RelayAsync(ctx, passthrough, "bypass").ConfigureAwait(false);
            return;
        }

        var width = ImageRequestPolicy.TargetWidth(ctx.Request.Query["w"].ToString(), images.Resize, images.MaxWidth,
            PerformanceSettingsSanitizer.WidthLadder);
        var quality = format == ImageOutputFormat.Avif ? images.AvifQuality : images.WebpQuality;
        var path = ctx.Request.Path.Value ?? "/";
        var host = ctx.Request.Host.Host.ToLowerInvariant();
        // Same canonical form as a purge (percent-decoded, repeated slashes collapsed), so a purge by path finds it.
        var pathKey = ImageVariantCache.PathKey(ImageVariantCache.CanonicalPath(path));
        // The backend receives the query string unchanged and may vary the image on it (crop, signature), so the
        // forwarded query is part of the identity; the snapped output width is a separate parameter.
        var upstreamQuery = ctx.Request.QueryString.HasValue ? ctx.Request.QueryString.Value! : "";
        // The client's Accept is forwarded unchanged, and an origin with `Vary: Accept` can pick a different image
        // for it; include it so two Accept values never share metadata or a variant.
        var acceptKey = ctx.Request.Headers.Accept.ToString().Trim();
        var metaKey = $"{space.Uuid:D}|{host}|{path}{upstreamQuery}|accept={acceptKey}";

        string VariantKey(string validator) =>
            string.Join('|', "up", host, path, upstreamQuery, acceptKey, validator, format, width, quality,
                images.MaxWidth);

        // Known validator + cached variant → conditional request; a 304 means the cached variant is still right.
        _meta.TryGetValue(metaKey, out var known);
        FileInfo? candidate = null;
        if (known is not null)
            candidate = _cache.TryGet(_cache.VariantFile(space.Uuid, pathKey, VariantKey(known.Validator), format));

        using var request = BuildUpstreamRequest(ctx, space, conversion: true, candidate is not null ? known : null);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotModified && candidate is not null && known is not null)
        {
            // A 304 may carry an updated Cache-Control: honour the current policy, and if reuse is no longer
            // allowed fetch the original without our conditional validator and relay it untouched.
            var policyHeaders = MergeNotModifiedHeaders(known.CacheControl, response);
            // A 304 need not repeat Vary; fall back to the fields stored with the original response.
            var varyFields = VaryFields(response.Headers);
            if (varyFields.Count == 0 && known.Vary is not null)
                varyFields = known.Vary;
            if (IsEligibleResponseHeaders(response.Content.Headers, policyHeaders, response.Headers.Contains("Set-Cookie"),
                    varyFields, MaxSourceBytes(images), notModified: true))
            {
                var cacheControl = response.Headers.CacheControl?.ToString() ?? known.CacheControl;
                // Remember the Vary fields this 304 announced, so a later 304 without Vary does not fall back
                // to an older list.
                var announced = VaryFields(response.Headers).Count > 0;
                if (announced || !string.Equals(cacheControl, known.CacheControl, StringComparison.Ordinal))
                {
                    // Never write back the list this request read at the start: a concurrent request may have
                    // stored a newer announced list meanwhile. Only a Vary this 304 announced replaces it.
                    _meta.AddOrUpdate(metaKey,
                        _ => known with { CacheControl = cacheControl, Vary = announced ? varyFields : known.Vary },
                        (_, current) => current with
                        {
                            CacheControl = cacheControl,
                            Vary = announced ? varyFields : current.Vary,
                        });
                }
                Stats(space.Uuid).Inc(ref Stats(space.Uuid).Hits);
                await ServeVariantFileAsync(ctx, candidate, format, ImageRequestPolicy.Etag(VariantKey(known.Validator)),
                    known.LastModified, cacheControl, "hit", varyFields).ConfigureAwait(false);
                return;
            }

            response.Dispose();
            using var refetch = BuildUpstreamRequest(ctx, space, conversion: true, null);
            using var fresh = await _http.SendAsync(refetch, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted)
                .ConfigureAwait(false);
            await CopyResponseAsync(ctx, fresh, null, "bypass").ConfigureAwait(false);
            return;
        }

        if (response.StatusCode != HttpStatusCode.OK || !IsEligibleResponse(response, MaxSourceBytes(images)))
        {
            await CopyResponseAsync(ctx, response, null, "bypass").ConfigureAwait(false);
            return;
        }

        var max = MaxSourceBytes(images);
        var expected = response.Content.Headers.ContentLength ?? 0;
        // A known length is reserved for the exact array plus the small probe buffer. Without one the body is
        // collected in one buffer capped at the source limit plus one chunk, and copied once: the reservation
        // covers both.
        var reservation = expected > 0 ? expected + ReadChunkBytes : 2 * max + 2L * ReadChunkBytes;
        if (!TryReserveBuffer(reservation))
        {
            await CopyResponseAsync(ctx, response, null, "busy").ConfigureAwait(false);
            return;
        }

        var lease = new BufferLease { Bytes = reservation };
        byte[] body;
        bool complete;
        var idle = UpstreamIdleTimeout();
        try
        {
            try
            {
                (body, complete) = await ReadBoundedAsync(response, max, idle, ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                AbortResponse(ctx);
                return;
            }

            if (!complete)
            {
                // Chunked body larger than the source limit: relay the prefix and the rest of the stream.
                await CopyResponseAsync(ctx, response, body, "bypass").ConfigureAwait(false);
                return;
            }

            await ProcessBufferedUpstreamAsync(ctx, space, response, body, images, format, quality, width, upstreamQuery,
                pathKey, metaKey, lease).ConfigureAwait(false);
        }
        finally
        {
            // The body stays in memory until this request and any conversion worker that still reads it are done.
            ReleaseLease(lease);
        }
    }

    private async Task ProcessBufferedUpstreamAsync(HttpContext ctx, WebSpace space, HttpResponseMessage response, byte[] body,
        ImageOptimizationSettings images, ImageOutputFormat format, int quality, int width, string upstreamQuery,
        string pathKey, string metaKey, BufferLease lease)
    {
        var path = ctx.Request.Path.Value ?? "/";
        var host = ctx.Request.Host.Host.ToLowerInvariant();
        var acceptKey = ctx.Request.Headers.Accept.ToString().Trim();
        string VariantKey(string validator) =>
            string.Join('|', "up", host, path, upstreamQuery, acceptKey, validator, format, width, quality,
                images.MaxWidth);

        var validator = response.Headers.ETag?.ToString()
                        ?? response.Content.Headers.LastModified?.ToString("R")
                        ?? "sha:" + Convert.ToHexString(SHA256.HashData(body));
        var meta = new UpstreamMeta(validator, response.Content.Headers.LastModified?.UtcDateTime,
            response.Headers.CacheControl?.ToString(), VaryFields(response.Headers));
        if (_meta.Count > 50_000)
            _meta.Clear();
        _meta[metaKey] = meta;

        var variantKey = VariantKey(validator);
        var etag = ImageRequestPolicy.Etag(variantKey);
        var variant = _cache.VariantFile(space.Uuid, pathKey, variantKey, format);
        var hit = _cache.TryGet(variant);
        if (hit is not null)
        {
            Stats(space.Uuid).Inc(ref Stats(space.Uuid).Hits);
            await ServeVariantFileAsync(ctx, hit, format, etag, meta.LastModified, meta.CacheControl, "hit",
                VaryFields(response.Headers)).ConfigureAwait(false);
            return;
        }

        var skip = _cache.SkipFile(space.Uuid, pathKey, variantKey);
        if (_cache.IsSkipped(skip) || !TakeRateSlot(space.Uuid))
        {
            await CopyResponseAsync(ctx, response, body, "original").ConfigureAwait(false);
            return;
        }

        var result = await ConvertAsync(variantKey, body, format, quality, width > 0 ? width : images.MaxWidth, lease)
            .ConfigureAwait(false);
        if (result is null)
        {
            await CopyResponseAsync(ctx, response, body, "busy").ConfigureAwait(false);
            return;
        }

        if (result.Outcome != TranscodeOutcome.Ok || result.Data is null)
        {
            Remember(space, skip, result);
            await CopyResponseAsync(ctx, response, body, "original").ConfigureAwait(false);
            return;
        }

        StoreVariant(space, variant, result.Data, body.Length);
        await ServeVariantBytesAsync(ctx, result.Data, format, etag, meta.LastModified, meta.CacheControl, "miss",
            VaryFields(response.Headers)).ConfigureAwait(false);
    }

    private static bool IsEligibleResponse(HttpResponseMessage response, long maxBytes) =>
        IsEligibleResponseHeaders(response.Content.Headers, response.Headers.CacheControl?.ToString(),
            response.Headers.Contains("Set-Cookie"), VaryFields(response.Headers), maxBytes);

    /// <param name="notModified">
    /// A 304 carries no representation, so it often has no Content-Type or Content-Length; those checks only apply
    /// when the header is present.
    /// </param>
    private static bool IsEligibleResponseHeaders(System.Net.Http.Headers.HttpContentHeaders content, string? cacheControl,
        bool hasSetCookie, IReadOnlyList<string> varyFields, long maxBytes, bool notModified = false)
    {
        var mediaType = content.ContentType?.MediaType;
        if (!(notModified && mediaType is null) && !ImageRequestPolicy.IsEligibleSourceContentType(mediaType))
            return false;
        if (content.ContentEncoding.Any(e => !string.Equals(e, "identity", StringComparison.OrdinalIgnoreCase)))
            return false;
        if (content.ContentLength is > 0 && content.ContentLength > maxBytes)
            return false;
        return ImageRequestPolicy.IsSharedCacheable(cacheControl, hasSetCookie,
            !ImageRequestPolicy.VaryAllowsConversion(varyFields));
    }

    private static IReadOnlyList<string> VaryFields(System.Net.Http.Headers.HttpHeaders headers) =>
        headers.TryGetValues("Vary", out var values)
            ? values.SelectMany(v => v.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).ToList()
            : [];

    /// <summary>Cache-Control of a 304: the 304's own value when it sends one, otherwise the stored one.</summary>
    private static string? MergeNotModifiedHeaders(string? stored, HttpResponseMessage notModified) =>
        notModified.Headers.CacheControl?.ToString() ?? stored;

    /// <summary>Adds Accept to a Vary list unless it (or *) is already there; null when nothing changes.</summary>
    private static string? WithVaryAccept(string? vary)
    {
        var fields = (vary ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        if (fields.Any(f => f == "*"))
            return null;
        if (fields.Any(f => string.Equals(f, "Accept", StringComparison.OrdinalIgnoreCase)))
            return string.Join(", ", fields);
        return fields.Count == 0 ? "Accept" : string.Join(", ", fields) + ", Accept";
    }

    private HttpRequestMessage BuildUpstreamRequest(HttpContext ctx, WebSpace space, bool conversion, UpstreamMeta? conditional)
    {
        var req = ctx.Request;
        var host = string.IsNullOrWhiteSpace(space.BackendHost)
            ? BackendHostResolver.ResolveBindHost(_config.System.Proxy)
            : ProxyRouteSanitizer.NormalizeBackendHost(space.BackendHost);
        if (host is "0.0.0.0" or "*" or "::")
            host = "127.0.0.1";
        var uri = new UriBuilder("http", host, space.BackendPort)
        {
            Path = req.Path.Value ?? "/",
            Query = req.QueryString.HasValue ? req.QueryString.Value![1..] : "",
        }.Uri;

        var msg = new HttpRequestMessage(new HttpMethod(conversion ? "GET" : req.Method), uri);
        foreach (var (name, values) in req.Headers)
        {
            if (HopByHop.Contains(name) || name.StartsWith("X-FQ-", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Host", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase))
                continue;
            if (conversion && (name.StartsWith("If-", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(name, "Range", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(name, "Accept-Encoding", StringComparison.OrdinalIgnoreCase)))
                continue;
            msg.Headers.TryAddWithoutValidation(name, values.ToArray());
        }

        msg.Headers.Host = req.Host.Value;
        if (conditional is not null)
        {
            if (conditional.Validator.StartsWith('"') || conditional.Validator.StartsWith("W/", StringComparison.Ordinal))
                msg.Headers.TryAddWithoutValidation("If-None-Match", conditional.Validator);
            else if (conditional.LastModified is not null)
                msg.Headers.TryAddWithoutValidation("If-Modified-Since", conditional.LastModified.Value.ToString("R"));
        }

        return msg;
    }

    private async Task RelayAsync(HttpContext ctx, HttpRequestMessage request, string status)
    {
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted)
            .ConfigureAwait(false);
        await CopyResponseAsync(ctx, response, null, status).ConfigureAwait(false);
    }

    private Task CopyResponseAsync(HttpContext ctx, HttpResponseMessage response, byte[]? prefix, string status) =>
        CopyResponseCoreAsync(ctx, response, prefix, status, UpstreamIdleTimeout());

    private static async Task CopyResponseCoreAsync(HttpContext ctx, HttpResponseMessage response, byte[]? prefix, string status,
        TimeSpan idle)
    {
        var res = ctx.Response;
        res.StatusCode = (int)response.StatusCode;
        foreach (var (name, values) in response.Headers)
        {
            if (!HopByHop.Contains(name))
                res.Headers[name] = values.ToArray();
        }

        foreach (var (name, values) in response.Content.Headers)
            res.Headers[name] = values.ToArray();

        res.Headers.Remove("Server");
        res.Headers.Remove("X-Powered-By");
        res.Headers[ImageRequestPolicy.StatusHeader] = status;
        var vary = res.Headers.Vary.ToString();
        if (!HasVaryToken(vary, "Accept") && !HasVaryToken(vary, "*"))
            res.Headers.Vary = string.IsNullOrEmpty(vary) ? "Accept" : vary + ", Accept";

        if (HttpMethods.IsHead(ctx.Request.Method) || res.StatusCode is 204 or 304)
            return;

        if (prefix is not null)
            await res.Body.WriteAsync(prefix, ctx.RequestAborted).ConfigureAwait(false);
        // The response owner disposes the content stream; here it is only read (it may already hold a prefix).
        var stream = await response.Content.ReadAsStreamAsync(ctx.RequestAborted).ConfigureAwait(false);
        try
        {
            await CopyWithIdleTimeoutAsync(stream, res.Body, idle, ctx.RequestAborted).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (ctx.Response.HasStarted)
                ctx.Abort();
            else
            {
                GatewayTimeout(ctx);
            }
        }
    }

    private static bool HasVaryToken(string vary, string token) =>
        vary.Split(',', StringSplitOptions.TrimEntries).Any(v => string.Equals(v, token, StringComparison.OrdinalIgnoreCase));

    /// <returns>Bytes read; <c>complete</c> is false when the body is larger than <paramref name="max"/>.</returns>
    /// <exception cref="TimeoutException">The upstream made no progress for <paramref name="idle"/>.</exception>
    private static async Task<(byte[] Body, bool Complete)> ReadBoundedAsync(HttpResponseMessage response, long max,
        TimeSpan idle, CancellationToken ct)
    {
        var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var known = response.Content.Headers.ContentLength ?? -1;
        // Allocated only when needed, so the known-length path does not pay for it.
        byte[]? probe = null;
        if (known > 0 && known <= max)
        {
            // Read straight into the exact array: no second copy and no buffer growth.
            var exact = new byte[known];
            var filled = 0;
            while (filled < exact.Length)
            {
                var n = await ReadWithIdleTimeoutAsync(stream, exact.AsMemory(filled), idle, ct).ConfigureAwait(false);
                if (n == 0)
                    return (exact[..filled], true);
                filled += n;
            }

            // More data than announced: treat it like an oversized chunked body.
            probe = new byte[ReadChunkBytes];
            var extra = await ReadWithIdleTimeoutAsync(stream, probe, idle, ct).ConfigureAwait(false);
            return (exact, extra == 0);
        }

        // One buffer that never grows past max + one chunk (no doubling, so no second buffer), plus the final
        // exact copy: at most 2 * (max + chunk) in total.
        var chunk = (int)Math.Min(ReadChunkBytes, Math.Max(1, max));
        var data = new byte[max + chunk];
        var length = 0;
        while (true)
        {
            if (length == data.Length)
                return (data, false); // more than max + chunk: relay the prefix and the rest of the stream
            var read = await ReadWithIdleTimeoutAsync(stream, data.AsMemory(length, Math.Min(chunk, data.Length - length)),
                idle, ct).ConfigureAwait(false);
            if (read == 0)
                return (length == data.Length ? data : data[..length], true);
            length += read;
            if (length > max)
                return (length == data.Length ? data : data[..length], false);
        }
    }

    /// <summary>
    /// Reads a static file into one exact array of at most <paramref name="admitted"/> bytes, without a second
    /// copy. Null when the file is larger than that (it grew or was replaced since its size was checked).
    /// </summary>
    internal static async Task<byte[]?> ReadFileBoundedAsync(string path, long admitted, CancellationToken ct)
    {
        // bufferSize 0 disables the FileStream's own buffer, so only the result array (and one probe byte) is held.
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            0, useAsync: true);
        var length = fs.Length; // captured once: the check and the allocation use the same value
        if (length > admitted)
            return null;
        var data = new byte[length];
        try
        {
            await fs.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            return null; // truncated while reading: treat it like a changed source
        }

        var one = new byte[1];
        return await fs.ReadAsync(one, ct).ConfigureAwait(false) == 0 ? data : null;
    }

    /// <summary>Reads once; throws <see cref="TimeoutException"/> when no data arrives within <paramref name="idle"/>.</summary>
    private static async Task<int> ReadWithIdleTimeoutAsync(Stream stream, Memory<byte> buffer, TimeSpan idle, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(idle);
        try
        {
            return await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("upstream body read stalled");
        }
    }

    private static async Task CopyWithIdleTimeoutAsync(Stream from, Stream to, TimeSpan idle, CancellationToken ct)
    {
        var buffer = new byte[81920];
        while (true)
        {
            var read = await ReadWithIdleTimeoutAsync(from, buffer, idle, ct).ConfigureAwait(false);
            if (read == 0)
                return;
            await to.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
    }

    // ---- shared -------------------------------------------------------------------------------------------------

    private ImageOutputFormat Negotiate(HttpContext ctx, ImageOptimizationSettings images) =>
        ImageRequestPolicy.Negotiate(ctx.Request.Headers.Accept.ToString(), images.Webp,
            images.Avif && ImageTranscoder.Available && ImageTranscoder.AvifSupported);

    /// <summary>
    /// Bounded conversion: identical concurrent requests share one job, the node-wide semaphore caps parallel work,
    /// and a request that cannot get a slot within 2 s gets the original instead of queueing. Null = busy.
    /// </summary>
    private async Task<TranscodeResult?> ConvertAsync(string key, byte[] source, ImageOutputFormat format, int quality, int maxWidth,
        BufferLease? lease = null)
    {
        var job = _inflight.GetOrAdd(key, _ => new InflightJob());
        if (lease is not null)
            job.AddLease(lease);
        var lazy = job.Start(() => new Lazy<Task<TranscodeResult>>(async () =>
        {
            if (!await _convertGate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
            {
                // No worker was started: finish the job here so its key and buffer budget are released.
                job.Done.TrySetResult();
                return new TranscodeResult(TranscodeOutcome.Failed, Error: "busy");
            }
            var workerDone = job.Done;
            var permitOwnedByWorker = false;
            try
            {
                var timeout = TimeSpan.FromSeconds(Math.Clamp(Node.TimeoutSeconds, 1, 120));
                var sw = Stopwatch.StartNew();
                var work = Task.Run(() => ImageTranscoder.Transcode(source, format, quality, maxWidth,
                    Math.Max(1, Node.MaxPixels), timeout));
                // Hard stop for the request even if the encoder ignores the kill flag. The permit (and the
                // in-flight key) stay with the worker until it really exits, so a timed-out encode still counts
                // against MaxConcurrency and identical requests keep sharing it.
                var finished = await Task.WhenAny(work, Task.Delay(timeout + TimeSpan.FromSeconds(2))).ConfigureAwait(false);
                if (finished != work)
                {
                    permitOwnedByWorker = true;
                    work.ContinueWith(_ =>
                    {
                        _convertGate.Release();
                        workerDone.TrySetResult();
                    }, TaskScheduler.Default);
                    return new TranscodeResult(TranscodeOutcome.TimedOut);
                }

                var r = await work.ConfigureAwait(false);
                _logger?.Debug(LoggerTypes.Proxy, $"Image {format} q={quality} w={maxWidth} {r.Outcome} in {sw.ElapsedMilliseconds} ms");
                return r;
            }
            finally
            {
                if (!permitOwnedByWorker)
                {
                    _convertGate.Release();
                    workerDone.TrySetResult();
                }
            }
        }));

        // Only forget the job once its worker is done; a timed-out worker keeps its key while it runs. The
        // buffer budget of every request whose body the worker reads is released at the same point.
        _ = job.Done.Task.ContinueWith(_ =>
        {
            _inflight.TryRemove(new KeyValuePair<string, InflightJob>(key, job));
            foreach (var l in job.TakeLeases())
                ReleaseLease(l);
        }, TaskScheduler.Default);

        var result = await lazy.Value.ConfigureAwait(false);
        return result is { Outcome: TranscodeOutcome.Failed, Error: "busy" } ? null : result;
    }

    /// <summary>One shared conversion: its result, when its worker really ends, and the buffer budget it holds.</summary>
    private sealed class InflightJob
    {
        private Lazy<Task<TranscodeResult>>? _result;
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<BufferLease> _leases = [];

        /// <summary>The worker takes one owner on each lease; a lease is only added while the worker still runs.</summary>
        public void AddLease(BufferLease lease)
        {
            lock (this)
            {
                if (Done.Task.IsCompleted)
                    return;
                Interlocked.Increment(ref lease.Owners);
                _leases.Add(lease);
            }
        }

        public List<BufferLease> TakeLeases()
        {
            lock (this)
            {
                var list = new List<BufferLease>(_leases);
                _leases.Clear();
                return list;
            }
        }

        public Lazy<Task<TranscodeResult>> Start(Func<Lazy<Task<TranscodeResult>>> factory)
        {
            lock (this)
                return _result ??= factory();
        }
    }

    private void Remember(WebSpace space, string skipFile, TranscodeResult result)
    {
        var stats = Stats(space.Uuid);
        if (result.Outcome is TranscodeOutcome.Failed or TranscodeOutcome.TimedOut)
        {
            stats.Inc(ref stats.Failures);
            _logger?.Debug(LoggerTypes.Proxy, $"Image optimizer {space.Uuid}: {result.Outcome} {result.Error}");
        }
        else
        {
            stats.Inc(ref stats.Originals);
        }

        _cache.MarkSkipped(space.Uuid, skipFile);
    }

    private void StoreVariant(WebSpace space, string variant, byte[] data, long originalLength)
    {
        var images = space.Performance?.Images ?? new ImageOptimizationSettings();
        var stats = Stats(space.Uuid);
        stats.Inc(ref stats.Conversions);
        Interlocked.Add(ref stats.BytesSaved, Math.Max(0, originalLength - data.Length));
        _cache.Store(space.Uuid, variant, data, QuotaBytes(images), Math.Max(0, Node.MinFreeDiskMb) * 1024L * 1024L);
    }

    private bool TakeRateSlot(Guid space)
    {
        var limit = Math.Max(1, Node.ConversionsPerMinute);
        var minute = Environment.TickCount64 / 60_000;
        var window = _rate.GetOrAdd(space, _ => new RateWindow());
        lock (window)
        {
            if (window.Minute != minute)
            {
                window.Minute = minute;
                window.Count = 0;
            }

            if (window.Count >= limit)
                return false;
            window.Count++;
            return true;
        }
    }

    private static bool NotModified(HttpContext ctx, string etag, DateTime? lastModified)
    {
        var inm = ctx.Request.Headers.IfNoneMatch.ToString();
        if (!string.IsNullOrEmpty(inm))
            return ImageRequestPolicy.IfNoneMatchHits(inm, etag);
        if (lastModified is not null &&
            DateTimeOffset.TryParse(ctx.Request.Headers.IfModifiedSince.ToString(), out var since))
            return lastModified.Value.ToUniversalTime() <= since.UtcDateTime.AddSeconds(1);
        return false;
    }

    private static void VariantHeaders(HttpContext ctx, ImageOutputFormat format, string etag, DateTime? lastModified,
        string? cacheControl, string status, IReadOnlyList<string>? upstreamVary = null)
    {
        var res = ctx.Response;
        res.Headers[ImageRequestPolicy.StatusHeader] = status;
        res.Headers.Vary = WithVaryAccept(upstreamVary is null ? null : string.Join(", ", upstreamVary)) ?? "Accept";
        res.Headers.ETag = etag;
        if (lastModified is not null)
            res.Headers.LastModified = lastModified.Value.ToUniversalTime().ToString("R");
        if (!string.IsNullOrWhiteSpace(cacheControl))
            res.Headers.CacheControl = cacheControl;
        res.ContentType = ImageRequestPolicy.ContentType(format);
    }

    private static async Task ServeVariantFileAsync(HttpContext ctx, FileInfo file, ImageOutputFormat format, string etag,
        DateTime? lastModified, string? cacheControl, string status, IReadOnlyList<string>? upstreamVary = null)
    {
        VariantHeaders(ctx, format, etag, lastModified, cacheControl, status, upstreamVary);
        if (NotModified(ctx, etag, lastModified))
        {
            ctx.Response.StatusCode = StatusCodes.Status304NotModified;
            ctx.Response.ContentType = null;
            return;
        }

        ctx.Response.ContentLength = file.Length;
        if (HttpMethods.IsHead(ctx.Request.Method))
            return;
        await ctx.Response.SendFileAsync(file.FullName, ctx.RequestAborted).ConfigureAwait(false);
    }

    private static async Task ServeVariantBytesAsync(HttpContext ctx, byte[] data, ImageOutputFormat format, string etag,
        DateTime? lastModified, string? cacheControl, string status, IReadOnlyList<string>? upstreamVary = null)
    {
        VariantHeaders(ctx, format, etag, lastModified, cacheControl, status, upstreamVary);
        ctx.Response.ContentLength = data.Length;
        if (HttpMethods.IsHead(ctx.Request.Method))
            return;
        await ctx.Response.Body.WriteAsync(data, ctx.RequestAborted).ConfigureAwait(false);
    }

    private SiteStats Stats(Guid space) => _stats.GetOrAdd(space, _ => new SiteStats());

    private void Sweep()
    {
        try
        {
            foreach (var space in _spaces.Values.Where(s => s.Performance?.Images.Enabled == true).ToList())
            {
                var images = space.Performance!.Images;
                _cache.Expire(space.Uuid, TimeSpan.FromDays(images.CacheTtlDays));
                _cache.Evict(space.Uuid, QuotaBytes(images));
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(LoggerTypes.Proxy, $"Image cache sweep: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _sweeper?.Dispose();
        StopListenerAsync().GetAwaiter().GetResult();
        _http.Dispose();
        _convertGate.Dispose();
    }

    private sealed record UpstreamMeta(string Validator, DateTime? LastModified, string? CacheControl,
        IReadOnlyList<string>? Vary = null);

    private sealed class RateWindow
    {
        public long Minute;
        public int Count;
    }

    private sealed class SiteStats
    {
        public long Hits;
        public long Conversions;
        public long Originals;
        public long Failures;
        public long BytesSaved;

        public void Inc(ref long field) => Interlocked.Increment(ref field);
    }
}
