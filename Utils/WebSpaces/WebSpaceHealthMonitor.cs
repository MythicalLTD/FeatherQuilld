using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using FeatherQuilld.Utils.Docker;
using FeatherQuilld.Utils.Logger;
using FeatherQuilld.Utils.Proxy;
using Microsoft.Extensions.Hosting;
using AppConfig = FeatherQuilld.Utils.Config.Config;
using AppLogger = FeatherQuilld.Utils.Logger.Logger;

namespace FeatherQuilld.Utils.WebSpaces;

/// <param name="Ok">Null when the site was not checked: stopped on purpose, suspended, installing, or nothing to probe.</param>
/// <param name="ContainerState">Null for sites without a container, or when Docker did not answer.</param>
/// <param name="Error">container_stopped, http_error, timeout, connection_refused or connection_failed.</param>
public sealed record WebSpaceHealthEntry(
    Guid Uuid,
    string Status,
    bool Suspended,
    [property: JsonPropertyName("expected_state")] string ExpectedState,
    [property: JsonPropertyName("container_state")] string? ContainerState,
    bool? Ok,
    [property: JsonPropertyName("http_code")] int? HttpCode,
    [property: JsonPropertyName("response_time_ms")] int? ResponseTimeMs,
    string? Error,
    [property: JsonPropertyName("checked_at")] DateTimeOffset CheckedAt);

/// <summary>
/// Checks every WebSpace in the background (container state plus a local HTTP request) and keeps
/// the latest result, so the panel can read the health of the whole node in one quick call.
/// </summary>
public sealed class WebSpaceHealthMonitor : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
    private const int MaxParallel = 8;

    private readonly AppConfig _config;
    private readonly WebSpaceStore _store;
    private readonly Func<Guid, CancellationToken, Task<string?>> _inspect;
    private readonly AppLogger? _logger;
    private readonly HttpClient _http;
    private volatile IReadOnlyList<WebSpaceHealthEntry> _latest = [];

    public WebSpaceHealthMonitor(
        AppConfig config,
        WebSpaceStore store,
        Func<Guid, CancellationToken, Task<string?>> inspect,
        AppLogger? logger = null,
        TimeSpan? timeout = null)
    {
        _config = config;
        _store = store;
        _inspect = inspect;
        _logger = logger;
        _http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.Zero,
        })
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(5),
        };
    }

    /// <summary>Results of the last finished round; empty until the first one is done.</summary>
    public IReadOnlyList<WebSpaceHealthEntry> Latest => _latest;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                try
                {
                    await CheckAllAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger?.Warning(LoggerTypes.WebSpaces, $"WebSpace health check failed: {ex.Message}");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // shut down
        }
    }

    public async Task CheckAllAsync(CancellationToken ct = default)
    {
        var results = new ConcurrentBag<WebSpaceHealthEntry>();
        await Parallel.ForEachAsync(
            _store.List(),
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = ct },
            async (space, token) => results.Add(await CheckAsync(space, token).ConfigureAwait(false)))
            .ConfigureAwait(false);
        _latest = [.. results];
    }

    private async Task<WebSpaceHealthEntry> CheckAsync(WebSpace space, CancellationToken ct)
    {
        var entry = new WebSpaceHealthEntry(
            space.Uuid, space.Status, space.Suspended, space.ExpectedState ?? space.State,
            ContainerState: null, Ok: null, HttpCode: null, ResponseTimeMs: null, Error: null,
            CheckedAt: DateTimeOffset.UtcNow);

        if (WebSpaceRuntime.NeedsContainer(space.Runtime))
            entry = entry with { ContainerState = await _inspect(space.Uuid, ct).ConfigureAwait(false) };

        if (space.Suspended || space.Status != WebSpaceStatus.Installed || entry.ExpectedState != WebSpaceState.Running)
            return entry;
        if (entry.ContainerState == WebSpaceState.Stopped)
            return entry with { Ok = false, Error = "container_stopped" };
        // Caddy and nginx serve static sites from disk, so there is no backend to ask.
        if (space.BackendPort <= 0)
            return entry;

        return await ProbeAsync(space, entry, ct).ConfigureAwait(false);
    }

    private async Task<WebSpaceHealthEntry> ProbeAsync(WebSpace space, WebSpaceHealthEntry entry, CancellationToken ct)
    {
        // The port is bound on this host; the proxy's upstream name may only resolve inside Docker.
        var address = BackendHostResolver.ResolveBindAddress(_config.System.Proxy);
        if (address.Equals(IPAddress.Any))
            address = IPAddress.Loopback;

        using var request = new HttpRequestMessage(
            HttpMethod.Get, new UriBuilder("http", address.ToString(), space.BackendPort, "/").Uri);
        request.Headers.TryAddWithoutValidation("User-Agent", "FeatherQuilld-HealthCheck");
        if (space.Domains.FirstOrDefault(WebSpaceValidation.IsValidDomain) is { } domain)
            request.Headers.Host = domain.Trim().TrimEnd('.');
        // Same header the proxy sends; without it many apps only answer with a redirect to https.
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", space.Ssl ? "https" : "http");

        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            var code = (int)response.StatusCode;
            return entry with
            {
                Ok = code < 500,
                HttpCode = code,
                ResponseTimeMs = (int)watch.ElapsedMilliseconds,
                Error = code < 500 ? null : "http_error",
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return entry with { Ok = false, Error = "timeout" };
        }
        catch (HttpRequestException ex)
        {
            var refused = ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused };
            return entry with { Ok = false, Error = refused ? "connection_refused" : "connection_failed" };
        }
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
}
