using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FeatherQuilld.Utils.Auth;
using FeatherQuilld.Utils.Docker;
using FeatherQuilld.Utils.Proxy;
using FeatherQuilld.Utils.WebSpaces;
using FeatherQuilld.Utils.WebSpaces.Malware;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace FeatherQuilld.Controllers;

/// <summary>
/// WebSpaces on this node. Create is Wings-style: panel sends uuid; daemon pulls config/install from panel.
/// </summary>
[Tags("WebSpaces")]
[Authorize]
[ApiController]
[Route("api/webspaces")]
[Produces("application/json")]
public sealed class WebSpacesController : ControllerBase
{
    private static readonly JsonSerializerOptions WsJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly WebSpaceStore _spaces;
    private readonly ConsoleJwtValidator _consoleJwt;
    private readonly WebSpaceWsHub _wsHub;
    private readonly WebSpaceUtilizationService _utilization;

    public WebSpacesController(
        WebSpaceStore spaces,
        ConsoleJwtValidator consoleJwt,
        WebSpaceWsHub wsHub,
        WebSpaceUtilizationService utilization)
    {
        _spaces = spaces;
        _consoleJwt = consoleJwt;
        _wsHub = wsHub;
        _utilization = utilization;
    }

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<WebSpaceResponse>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<WebSpaceResponse>> List() =>
        Ok(_spaces.List().Select(_spaces.ToResponse).ToList());

    /// <summary>Latest background health check of every WebSpace, for the panel's uptime monitoring.</summary>
    [HttpGet("health")]
    [ProducesResponseType(typeof(IReadOnlyList<WebSpaceHealthEntry>), StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<WebSpaceHealthEntry>> Health([FromServices] WebSpaceHealthMonitor monitor) =>
        Ok(monitor.Latest);

    [HttpGet("{uuid:guid}")]
    [ProducesResponseType(typeof(WebSpaceResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<WebSpaceResponse> Get(Guid uuid)
    {
        var space = _spaces.Get(uuid);
        if (space is null)
            return NotFound(new { error = "WebSpace not found." });

        return Ok(_spaces.ToResponse(space));
    }

    [HttpGet("{uuid:guid}/status")]
    [ProducesResponseType(typeof(WebSpaceStatusResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<WebSpaceStatusResponse> Status(Guid uuid)
    {
        try
        {
            return Ok(_spaces.Status(uuid));
        }
        catch (InvalidOperationException)
        {
            return NotFound(new { error = "WebSpace not found." });
        }
    }

    [HttpGet("{uuid:guid}/logs")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Logs(
        Guid uuid,
        [FromQuery] int lines = 100,
        [FromQuery] string? q = null,
        [FromQuery] bool regex = false,
        [FromQuery] int scan_lines = 10_000)
    {
        try
        {
            var text = _spaces.GetRuntimeLogs(uuid, lines, q, regex, scan_lines);
            var truncated = !string.IsNullOrWhiteSpace(q) && text.Split('\n').Length >= lines;
            return Ok(new { data = text, truncated, search = string.IsNullOrWhiteSpace(q) ? null : q.Trim() });
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(new { error = ex.Message });
        }
    }

    [HttpGet("{uuid:guid}/proxy-logs")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult ProxyLogs(
        Guid uuid,
        [FromQuery] string? domain = null,
        [FromQuery] int lines = 200,
        [FromQuery] int days = 0,
        [FromQuery] string? q = null,
        [FromQuery] bool regex = false,
        [FromQuery] int scan_lines = ProxyAccessLogs.DefaultSearchScanLines)
    {
        try
        {
            return Ok(_spaces.GetProxyLogs(uuid, domain, lines, days, q, regex, scan_lines));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException)
        {
            return NotFound(new { error = "WebSpace not found." });
        }
    }

    [HttpGet("{uuid:guid}/waf/stats")]
    [EnableRateLimiting("expensive")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult WafStats(Guid uuid, [FromQuery] string? range = "24h", [FromQuery] int events = 50)
    {
        try
        {
            return Ok(_spaces.GetWafStats(uuid, range, events));
        }
        catch (InvalidOperationException)
        {
            return NotFound(new { error = "WebSpace not found." });
        }
    }

    [HttpPost("{uuid:guid}/proxy-logs/rotate")]
    [EnableRateLimiting("expensive")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult RotateProxyLogs(Guid uuid, [FromQuery] string? domain = null)
    {
        try
        {
            _spaces.RotateProxyLogs(uuid, domain);
            return Ok(new { ok = true, domain = string.IsNullOrWhiteSpace(domain) ? null : domain.Trim().ToLowerInvariant() });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException)
        {
            return NotFound(new { error = "WebSpace not found." });
        }
    }

    [HttpPost("{uuid:guid}/exec")]
    [EnableRateLimiting("expensive")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Exec(Guid uuid, [FromBody] ExecWebSpaceBody? body, CancellationToken cancellationToken)
    {
        var command = body?.Command?.Trim() ?? "";
        if (command.Length == 0)
            return BadRequest(new { error = "command is required." });

        try
        {
            var (exitCode, output) = await _spaces.ExecCommandAsync(uuid, command, cancellationToken);
            return Ok(new { exit_code = exitCode, output });
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("{uuid:guid}/logs/install")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult InstallLogs(Guid uuid)
    {
        try
        {
            var text = _spaces.GetInstallLogs(uuid);
            return Ok(new { data = text });
        }
        catch (InvalidOperationException)
        {
            return NotFound(new { error = "WebSpace not found." });
        }
    }

    [HttpGet("{uuid:guid}/ssl")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Ssl(Guid uuid)
    {
        try
        {
            return Ok(_spaces.GetSslStatus(uuid));
        }
        catch (InvalidOperationException)
        {
            return NotFound(new { error = "WebSpace not found." });
        }
    }

    [HttpPost("{uuid:guid}/ssl/renew")]
    [EnableRateLimiting("expensive")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RenewSsl(Guid uuid, CancellationToken cancellationToken)
    {
        try
        {
            var status = await _spaces.RenewSslAsync(uuid, cancellationToken);
            return Ok(status);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("{uuid:guid}/redis")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetRedis(Guid uuid)
    {
        try
        {
            return Ok(_spaces.GetRedis(uuid));
        }
        catch (InvalidOperationException)
        {
            return NotFound(new { error = "WebSpace not found." });
        }
    }

    [HttpPut("{uuid:guid}/redis")]
    [EnableRateLimiting("expensive")]
    [ProducesResponseType(typeof(WebSpaceResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<WebSpaceResponse> PutRedis(Guid uuid, [FromBody] RedisWebSpaceBody? body)
    {
        try
        {
            var space = _spaces.SetRedis(uuid, body?.Enabled ?? false);
            return Ok(_spaces.ToResponse(space));
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("{uuid:guid}/ssl/custom")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult CustomSsl(Guid uuid)
    {
        try
        {
            return Ok(_spaces.GetCustomSslStatus(uuid));
        }
        catch (InvalidOperationException)
        {
            return NotFound(new { error = "WebSpace not found." });
        }
    }

    [HttpPut("{uuid:guid}/ssl/custom")]
    [EnableRateLimiting("expensive")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> PutCustomSsl(Guid uuid, CancellationToken cancellationToken)
    {
        if (!Request.HasFormContentType)
            return BadRequest(new { error = "Expected multipart form with cert and key files." });

        var form = await Request.ReadFormAsync(cancellationToken);
        var cert = form.Files.GetFile("cert");
        var key = form.Files.GetFile("key");
        if (cert is null || key is null)
            return BadRequest(new { error = "Both cert and key files are required." });

        try
        {
            await using var certStream = cert.OpenReadStream();
            await using var keyStream = key.OpenReadStream();
            return Ok(_spaces.PutCustomSsl(uuid, certStream, keyStream));
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpDelete("{uuid:guid}/ssl/custom")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult DeleteCustomSsl(Guid uuid)
    {
        try
        {
            return Ok(_spaces.DeleteCustomSsl(uuid));
        }
        catch (InvalidOperationException)
        {
            return NotFound(new { error = "WebSpace not found." });
        }
    }

    /// <summary>
    /// Interactive console WebSocket. Browser clients auth via first message
    /// <c>{"event":"auth","args":["&lt;jwt&gt;"]}</c>; panel proxies may pass node bearer via
    /// Authorization / <c>?token=</c> and skip the JWT event. After auth, clients may send
    /// <c>{"event":"send command","args":["&lt;line&gt;"]}</c>.
    /// </summary>
    [AllowAnonymous]
    [HttpWebSocket("{uuid:guid}/ws")]
    public async Task ConsoleWs(Guid uuid, CancellationToken cancellationToken)
    {
        if (!HttpContext.WebSockets.IsWebSocketRequest)
        {
            HttpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
            await HttpContext.Response.WriteAsJsonAsync(new { error = "Expected WebSocket upgrade." }, cancellationToken);
            return;
        }

        if (_spaces.Get(uuid) is null)
        {
            HttpContext.Response.StatusCode = StatusCodes.Status404NotFound;
            await HttpContext.Response.WriteAsJsonAsync(new { error = "WebSpace not found." }, cancellationToken);
            return;
        }

        using var socket = await HttpContext.WebSockets.AcceptWebSocketAsync();

        IReadOnlyList<string> permissions = [ConsolePermissions.Wildcard];
        var bearerOk = User.Identity?.IsAuthenticated == true;
        if (!bearerOk)
        {
            var (ok, jwtPermissions) = await TryAuthenticateConsoleJwtAsync(socket, uuid, cancellationToken);
            if (!ok)
            {
                if (socket.State == WebSocketState.Open)
                {
                    await socket.CloseAsync(
                        WebSocketCloseStatus.PolicyViolation,
                        "auth failed",
                        CancellationToken.None);
                }

                return;
            }

            permissions = jwtPermissions;
        }

        if (!ConsolePermissions.Allows(permissions, ConsolePermissions.Output))
        {
            if (socket.State == WebSocketState.Open)
            {
                await socket.CloseAsync(
                    WebSocketCloseStatus.PolicyViolation,
                    "missing console.output",
                    CancellationToken.None);
            }

            return;
        }

        await SendWsEventAsync(socket, "auth success", Array.Empty<string>(), cancellationToken);

        var space = _spaces.Get(uuid);
        if (space is not null)
        {
            var statusPayload = space.Status is WebSpaceStatus.Installing or WebSpaceStatus.Reinstalling
                ? space.Status
                : space.State;
            await SendWsEventAsync(socket, "status", [statusPayload], cancellationToken);
            if (space.Status is WebSpaceStatus.Installing or WebSpaceStatus.Reinstalling)
            {
                await SendWsEventAsync(socket, "install started", Array.Empty<string>(), cancellationToken);
                var installLog = _spaces.GetInstallLogs(uuid);
                if (!string.IsNullOrWhiteSpace(installLog) && installLog != "(no install log captured)\n")
                    await SendWsEventAsync(socket, "install output", [installLog], cancellationToken);
            }
            else
            {
                // Container WebSpaces stream their process output; static WebSpaces have no
                // process, so the same view carries the web server log for their domains.
                await SendRuntimeLogHistoryAsync(socket, uuid, cancellationToken);
            }
        }

        var socketId = _wsHub.Register(uuid, socket);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var canSend = ConsolePermissions.Allows(permissions, ConsolePermissions.Send);
        var followTask = FollowAndSendAsync(socket, uuid, linked.Token);
        var statsTask = PushStatsLoopAsync(socket, uuid, linked.Token);
        var recvTask = ReceiveLoopAsync(socket, uuid, canSend, linked.Token);

        try
        {
            await recvTask;
        }
        finally
        {
            linked.Cancel();
            _wsHub.Unregister(uuid, socketId);
            try { await Task.WhenAll(followTask, statsTask); } catch { /* cancelled */ }
        }

        if (socket.State == WebSocketState.Open)
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
    }

    private async Task<(bool Ok, IReadOnlyList<string> Permissions)> TryAuthenticateConsoleJwtAsync(
        WebSocket socket,
        Guid uuid,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));

        string? text;
        try
        {
            text = await ReceiveTextMessageAsync(socket, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            return (false, Array.Empty<string>());
        }
        catch (WebSocketException)
        {
            return (false, Array.Empty<string>());
        }

        if (string.IsNullOrWhiteSpace(text))
            return (false, Array.Empty<string>());

        string? jwt = null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var evt = root.TryGetProperty("event", out var eventEl)
                ? eventEl.GetString()
                : null;
            if (!string.Equals(evt, "auth", StringComparison.OrdinalIgnoreCase))
                return (false, Array.Empty<string>());

            if (!root.TryGetProperty("args", out var argsEl) || argsEl.ValueKind != JsonValueKind.Array)
                return (false, Array.Empty<string>());

            if (argsEl.GetArrayLength() < 1)
                return (false, Array.Empty<string>());

            jwt = argsEl[0].GetString();
        }
        catch (JsonException)
        {
            return (false, Array.Empty<string>());
        }

        if (!_consoleJwt.TryValidate(jwt ?? "", uuid, out _, out var permissions))
            return (false, Array.Empty<string>());

        return (true, permissions);
    }

    private static async Task<string?> ReceiveTextMessageAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();

        while (socket.State == WebSocketState.Open)
        {
            var result = await socket.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;

            if (result.MessageType != WebSocketMessageType.Text)
                continue;

            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                break;
        }

        if (ms.Length == 0)
            return null;

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>Panel create body: <c>{ "uuid": "...", "start_on_completion": false, "skip_scripts": false }</c>.</summary>
    [HttpPost]
    [ProducesResponseType(typeof(WebSpaceResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(WebSpaceResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public ActionResult<WebSpaceResponse> Create([FromBody] CreateWebSpaceBody body)
    {
        try
        {
            var space = _spaces.CreateFromPanel(new CreateWebSpaceRequest
            {
                Uuid = body.Uuid,
                StartOnCompletion = body.StartOnCompletion,
                SkipScripts = body.SkipScripts,
            });

            var response = _spaces.ToResponse(space);
            if (string.Equals(space.Status, WebSpaceStatus.Installing, StringComparison.OrdinalIgnoreCase))
                return Accepted(response);

            return CreatedAtAction(nameof(Get), new { uuid = space.Uuid }, response);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new { error = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("{uuid:guid}/power")]
    [ProducesResponseType(typeof(WebSpaceResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<WebSpaceResponse> Power(Guid uuid, [FromBody] PowerWebSpaceBody body)
    {
        try
        {
            var space = _spaces.Power(uuid, body.Action ?? "");
            return Ok(_spaces.ToResponse(space));
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound(new { error = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("{uuid:guid}/reinstall")]
    [ProducesResponseType(typeof(WebSpaceResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(WebSpaceResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<WebSpaceResponse> Reinstall(Guid uuid, [FromBody] ReinstallWebSpaceBody? body)
    {
        try
        {
            var space = _spaces.Reinstall(
                uuid,
                wipeFiles: body?.WipeFiles ?? true,
                startOnCompletion: body?.StartOnCompletion ?? false);
            if (space.Status is WebSpaceStatus.Reinstalling)
                return Accepted(_spaces.ToResponse(space));
            return Ok(_spaces.ToResponse(space));
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("{uuid:guid}/install/abort")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult AbortInstall(Guid uuid)
    {
        if (!_spaces.AbortInstall(uuid))
            return NotFound(new { error = "No install in progress for this WebSpace." });

        return Ok(new { aborted = true });
    }

    [HttpPost("{uuid:guid}/sync")]
    [ProducesResponseType(typeof(WebSpaceResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<WebSpaceResponse> Sync(Guid uuid)
    {
        try
        {
            var space = _spaces.ApplyConfigFromPanel(uuid);
            return Ok(_spaces.ToResponse(space));
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound(new { error = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("{uuid:guid}/recreate-runtime")]
    [EnableRateLimiting("expensive")]
    [ProducesResponseType(typeof(WebSpaceResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<WebSpaceResponse> RecreateRuntime(Guid uuid)
    {
        try
        {
            var space = _spaces.RecreateRuntime(uuid);
            return Ok(_spaces.ToResponse(space));
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>List backups for a WebSpace.</summary>
    [HttpGet("{uuid:guid}/backups")]
    [Tags("Backups")]
    public IActionResult ListBackups(Guid uuid, [FromServices] WebSpaceBackupService backups)
    {
        try { return Ok(backups.List(uuid)); }
        catch (InvalidOperationException) { return NotFound(new { error = "WebSpace not found." }); }
    }

    /// <summary>Create a backup (sync or async job).</summary>
    [HttpPost("{uuid:guid}/backup")]
    [Tags("Backups")]
    [EnableRateLimiting("expensive")]
    public IActionResult CreateBackup(Guid uuid, [FromBody] CreateBackupBody? body, [FromServices] WebSpaceBackupService backups)
    {
        try
        {
            var async = body?.Async ?? true;
            if (async)
            {
                var job = backups.StartCreateAsync(uuid, stopDuringBackup: body?.StopDuringBackup ?? false);
                return Accepted(new
                {
                    job_id = job.JobId,
                    phase = job.Phase.ToString().ToLowerInvariant(),
                    operation = job.Operation,
                });
            }

            return Ok(backups.Create(uuid, stopDuringBackup: body?.StopDuringBackup ?? false));
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>Get status of an async backup/restore job.</summary>
    [HttpGet("{uuid:guid}/backups/jobs/{jobId:guid}")]
    [Tags("Backups")]
    public IActionResult GetBackupJob(Guid uuid, Guid jobId, [FromServices] WebSpaceBackupService backups)
    {
        var job = backups.GetJob(jobId);
        if (job is null || job.WebSpaceUuid != uuid)
            return NotFound(new { error = "Backup job not found." });

        return Ok(new
        {
            job_id = job.JobId,
            webspace_uuid = job.WebSpaceUuid,
            operation = job.Operation,
            phase = job.Phase.ToString().ToLowerInvariant(),
            backup_uuid = job.BackupUuid,
            bytes = job.Bytes,
            checksum = job.Checksum,
            message = job.Message,
            updated_at = job.UpdatedAt,
        });
    }

    [HttpGet("{uuid:guid}/utilization")]
    public IActionResult Utilization(
        Guid uuid,
        [FromServices] WebSpaceUtilizationService utilization,
        [FromServices] WebSpaceBandwidthMeter bandwidthMeter)
    {
        try
        {
            bandwidthMeter.Sync(uuid);
            var stats = utilization.Get(uuid);
            return Ok(new
            {
                uuid = stats.Uuid,
                disk_limit_bytes = stats.DiskLimitBytes,
                disk_used_bytes = stats.DiskUsedBytes,
                cpu_percent = stats.CpuPercent,
                memory_used_bytes = stats.MemoryUsedBytes,
                memory_limit_bytes = stats.MemoryLimitBytes,
                network_rx_bytes = stats.NetworkRxBytes,
                network_tx_bytes = stats.NetworkTxBytes,
                bandwidth_limit_bytes = stats.BandwidthLimitBytes,
                bandwidth_used_bytes = stats.BandwidthUsedBytes,
                bandwidth_over_quota = stats.BandwidthOverQuota,
                state = stats.State,
            });
        }
        catch (InvalidOperationException)
        {
            return NotFound(new { error = "WebSpace not found." });
        }
    }

    /// <summary>Utilization samples (one per minute, last 24h kept in memory) for usage graphs.</summary>
    [HttpGet("{uuid:guid}/utilization/history")]
    public IActionResult UtilizationHistory(
        Guid uuid,
        [FromServices] WebSpaceStore spaces,
        [FromServices] WebSpaceUsageHistory history,
        [FromQuery] int minutes = 60)
    {
        if (spaces.Get(uuid) is null)
            return NotFound(new { error = "WebSpace not found." });
        minutes = Math.Clamp(minutes, 1, 1440);
        var since = DateTimeOffset.UtcNow.AddMinutes(-minutes);
        return Ok(new
        {
            uuid,
            minutes,
            samples = history.Get(uuid, since).Select(s => new
            {
                at = s.At.ToUnixTimeSeconds(),
                cpu_percent = s.CpuPercent,
                memory_used_bytes = s.MemoryUsedBytes,
                disk_used_bytes = s.DiskUsedBytes,
                network_rx_bytes = s.NetworkRxBytes,
                network_tx_bytes = s.NetworkTxBytes,
                bandwidth_used_bytes = s.BandwidthUsedBytes,
            }),
        });
    }

    [HttpPost("{uuid:guid}/bandwidth/reset")]
    public IActionResult ResetBandwidth(Guid uuid, [FromServices] WebSpaceBandwidthMeter bandwidthMeter)
    {
        try
        {
            bandwidthMeter.Sync(uuid);
            var space = _spaces.Get(uuid) ?? throw new InvalidOperationException($"WebSpace {uuid} not found.");
            space.BandwidthUsedBytes = 0;
            space.BandwidthPeriodStart = WebSpaceBandwidthMeter.CurrentPeriodStart().ToString("yyyy-MM-dd");
            space.UpdatedAt = DateTimeOffset.UtcNow;
            _spaces.PersistPublic(space);
            bandwidthMeter.Sync(uuid);
            return Ok(new
            {
                uuid,
                bandwidth_used_bytes = space.BandwidthUsedBytes,
                bandwidth_period_start = space.BandwidthPeriodStart,
            });
        }
        catch (InvalidOperationException)
        {
            return NotFound(new { error = "WebSpace not found." });
        }
    }

    /// <summary>Delete a backup archive.</summary>
    [HttpDelete("{uuid:guid}/backups/{backupUuid:guid}")]
    [Tags("Backups")]
    public IActionResult DeleteBackup(Guid uuid, Guid backupUuid, [FromServices] WebSpaceBackupService backups)
    {
        try
        {
            return backups.Delete(uuid, backupUuid)
                ? NoContent()
                : NotFound(new { error = "Backup not found." });
        }
        catch (InvalidOperationException)
        {
            return NotFound(new { error = "WebSpace not found." });
        }
    }

    /// <summary>Download a backup archive as gzip.</summary>
    [HttpGet("{uuid:guid}/backups/{backupUuid:guid}/download")]
    [Tags("Backups")]
    public async Task<IActionResult> DownloadBackup(
        Guid uuid,
        Guid backupUuid,
        [FromServices] WebSpaceBackupService backups,
        CancellationToken cancellationToken)
    {
        try
        {
            var stream = backups.OpenDownload(uuid, backupUuid);
            if (stream is null)
                return NotFound(new { error = "Backup not found." });
            return File(stream, "application/gzip", $"{backupUuid}.tar.gz");
        }
        catch (InvalidOperationException)
        {
            return NotFound(new { error = "WebSpace not found." });
        }
    }

    /// <summary>List files inside a backup archive (immediate children of directory).</summary>
    [HttpGet("{uuid:guid}/backups/{backupUuid:guid}/files")]
    [Tags("Backups")]
    public IActionResult ListBackupFiles(
        Guid uuid,
        Guid backupUuid,
        [FromServices] WebSpaceBackupService backups,
        [FromQuery] string? directory = "/")
    {
        try
        {
            return Ok(backups.ListBackupFiles(uuid, backupUuid, directory ?? "/"));
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(new { error = ex.Message });
        }
    }

    /// <summary>Restore a backup into the WebSpace filesystem.</summary>
    [HttpPost("{uuid:guid}/backups/{backupUuid:guid}/restore")]
    [Tags("Backups")]
    [EnableRateLimiting("expensive")]
    public IActionResult RestoreBackup(
        Guid uuid,
        Guid backupUuid,
        [FromBody] RestoreBackupBody? body,
        [FromServices] WebSpaceBackupService backups)
    {
        try
        {
            var async = body?.Async ?? true;
            var paths = body?.Paths;
            if (async)
            {
                var job = backups.StartRestoreAsync(uuid, backupUuid, paths);
                return Accepted(new
                {
                    job_id = job.JobId,
                    phase = job.Phase.ToString().ToLowerInvariant(),
                    operation = job.Operation,
                });
            }

            backups.Restore(uuid, backupUuid, paths);
            return Ok(new { ok = true });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>Import an uploaded tar.gz archive as a new backup.</summary>
    [HttpPost("{uuid:guid}/backups/import")]
    [Tags("Backups")]
    [EnableRateLimiting("expensive")]
    [RequestSizeLimit(1024L * 1024L * 1024L * 5L)]
    public async Task<IActionResult> ImportBackup(
        Guid uuid,
        [FromServices] WebSpaceBackupService backups,
        CancellationToken cancellationToken)
    {
        Stream bodyStream;
        if (Request.HasFormContentType && Request.Form.Files.Count > 0)
        {
            var file = Request.Form.Files.GetFile("archive") ?? Request.Form.Files[0];
            bodyStream = file.OpenReadStream();
        }
        else
        {
            bodyStream = Request.Body;
        }

        try
        {
            await using (bodyStream)
            {
                var result = backups.Import(uuid, bodyStream);
                return Ok(result);
            }
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>Rebuild local sidecar backup index from the remote provider (restic/PBS).</summary>
    [HttpPost("{uuid:guid}/backups/reconcile")]
    [Tags("Backups")]
    public async Task<IActionResult> ReconcileBackups(
        Guid uuid,
        [FromServices] WebSpaceBackupService backups,
        CancellationToken cancellationToken)
    {
        try
        {
            var count = await backups.ReconcileAsync(uuid, cancellationToken);
            return Ok(new { reconciled = count });
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>ClamAV availability on this node.</summary>
    [HttpGet("malware-scan/probe")]
    [Tags("Malware")]
    public IActionResult MalwareScanProbe([FromServices] WebSpaceMalwareScanService malware) =>
        Ok(malware.ProbeStatus());

    /// <summary>Last malware scan result for a WebSpace.</summary>
    [HttpGet("{uuid:guid}/malware-scan/last")]
    [Tags("Malware")]
    public IActionResult MalwareScanLast(Guid uuid, [FromServices] WebSpaceMalwareScanService malware)
    {
        try
        {
            var last = malware.GetLastResult(uuid);
            return Ok(new { last });
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound(new { error = ex.Message });
        }
    }

    /// <summary>Run a filesystem malware scan (async job).</summary>
    [HttpPost("{uuid:guid}/malware-scan")]
    [Tags("Malware")]
    [EnableRateLimiting("expensive")]
    public IActionResult MalwareScan(Guid uuid, [FromBody] MalwareScanBody? body, [FromServices] WebSpaceMalwareScanService malware)
    {
        try
        {
            if (body?.Async == false)
            {
                var result = malware.Scan(uuid);
                return Ok(new
                {
                    files_scanned = result.FilesScanned,
                    infected_count = result.InfectedCount,
                    infections = result.Infections,
                    scanned_at = result.ScannedAt,
                });
            }

            var job = malware.StartScanAsync(uuid);
            return Accepted(new
            {
                job_id = job.JobId,
                phase = job.Phase.ToString().ToLowerInvariant(),
            });
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>Get status of an async malware scan job.</summary>
    [HttpGet("{uuid:guid}/malware-scan/jobs/{jobId:guid}")]
    [Tags("Malware")]
    public IActionResult MalwareScanJob(Guid uuid, Guid jobId, [FromServices] WebSpaceMalwareScanService malware)
    {
        var job = malware.GetJob(jobId);
        if (job is null || job.WebSpaceUuid != uuid)
            return NotFound(new { error = "Malware scan job not found." });

        return Ok(new
        {
            job_id = job.JobId,
            webspace_uuid = job.WebSpaceUuid,
            phase = job.Phase.ToString().ToLowerInvariant(),
            files_scanned = job.FilesScanned,
            infected_count = job.InfectedCount,
            infections = job.Infections,
            message = job.Message,
            updated_at = job.UpdatedAt,
        });
    }

    /// <summary>Outgoing transfer to another Quilld node.</summary>
    [HttpPost("{uuid:guid}/transfer")]
    [EnableRateLimiting("expensive")]
    public async Task<IActionResult> Transfer(
        Guid uuid,
        [FromBody] TransferWebSpaceBody? body,
        [FromServices] WebSpaceTransferService transfers,
        CancellationToken cancellationToken)
    {
        if (body is null || string.IsNullOrWhiteSpace(body.Url) || string.IsNullOrWhiteSpace(body.Token))
            return BadRequest(new { error = "url and token are required." });

        try
        {
            await transfers.OutgoingAsync(
                uuid,
                body.Url.Trim(),
                body.Token.Trim(),
                startOnCompletion: body.StartOnCompletion,
                includeBackups: body.IncludeBackups,
                cancellationToken);
            return Ok(new { ok = true });
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpDelete("{uuid:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Delete(Guid uuid) =>
        _spaces.Delete(uuid) ? NoContent() : NotFound(new { error = "WebSpace not found." });

    private async Task SendRuntimeLogHistoryAsync(WebSocket socket, Guid uuid, CancellationToken cancellationToken)
    {
        var installLog = _spaces.GetInstallLogs(uuid);
        if (!string.IsNullOrWhiteSpace(installLog)
            && installLog != "(no install log captured)\n"
            && installLog != "(install log temporarily unavailable)\n")
        {
            await SendWsEventAsync(socket, "console output", ["--- install log ---"], cancellationToken);
            await SendMultilineConsoleAsync(socket, installLog, cancellationToken);
        }

        try
        {
            var runtimeLogs = _spaces.GetRuntimeLogs(uuid, lines: 300);
            if (!string.IsNullOrWhiteSpace(runtimeLogs))
                await SendMultilineConsoleAsync(socket, runtimeLogs, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            await SendWsEventAsync(socket, "console output", [$"[runtime logs unavailable: {ex.Message}]"], cancellationToken);
        }
    }

    private static async Task SendMultilineConsoleAsync(WebSocket socket, string text, CancellationToken cancellationToken)
    {
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
            await SendWsEventAsync(socket, "console output", [line], cancellationToken);
    }

    private async Task FollowAndSendAsync(WebSocket socket, Guid uuid, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            var space = _spaces.Get(uuid);
            if (space?.Status is WebSpaceStatus.Installing or WebSpaceStatus.Reinstalling)
            {
                await Task.Delay(500, ct);
                continue;
            }

            try
            {
                await foreach (var line in _spaces.FollowRuntimeLogsAsync(uuid, sinceLines: 0, ct))
                {
                    if (socket.State != WebSocketState.Open || ct.IsCancellationRequested)
                        return;

                    await SendWsEventAsync(socket, "console output", [line], ct);
                }

                // Container stopped or log stream ended stay connected and retry.
                await TrySendStatusAsync(socket, uuid, ct);
                await Task.Delay(1500, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (InvalidOperationException ex)
            {
                if (socket.State != WebSocketState.Open || ct.IsCancellationRequested)
                    return;

                try
                {
                    await TrySendStatusAsync(socket, uuid, ct);
                    await SendWsEventAsync(
                        socket,
                        "console output",
                        [$"[console paused: {ex.Message}]"],
                        CancellationToken.None);
                }
                catch { /* ignore */ }

                await Task.Delay(1500, ct);
            }
        }
    }

    private async Task TrySendStatusAsync(WebSocket socket, Guid uuid, CancellationToken ct)
    {
        var space = _spaces.Get(uuid);
        if (space is null || socket.State != WebSocketState.Open)
            return;

        var statusPayload = space.Status is WebSpaceStatus.Installing or WebSpaceStatus.Reinstalling
            ? space.Status
            : space.State;
        await SendWsEventAsync(socket, "status", [statusPayload], ct);
    }

    private async Task ReceiveLoopAsync(WebSocket socket, Guid uuid, bool canSend, CancellationToken ct)
    {
        try
        {
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var text = await ReceiveTextMessageAsync(socket, ct);
                if (text is null)
                    break;
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                if (TryParseSendStats(text))
                {
                    await SendUtilizationStatsAsync(socket, uuid, CancellationToken.None);
                    continue;
                }

                if (!TryParseSendCommand(text, out var command))
                    continue;

                if (!canSend)
                {
                    if (socket.State == WebSocketState.Open)
                    {
                        try
                        {
                            await SendWsEventAsync(
                                socket,
                                "console output",
                                ["Permission denied: console.send required."],
                                CancellationToken.None);
                        }
                        catch { /* ignore */ }
                    }

                    continue;
                }

                try
                {
                    var (exitCode, output) = await _spaces.ExecCommandAsync(uuid, command, ct);
                    if (!string.IsNullOrWhiteSpace(output))
                        await SendMultilineConsoleAsync(socket, output, CancellationToken.None);
                    if (exitCode != 0 && socket.State == WebSocketState.Open)
                    {
                        await SendWsEventAsync(
                            socket,
                            "console output",
                            [$"[exit {exitCode}]"],
                            CancellationToken.None);
                    }
                }
                catch (InvalidOperationException ex)
                {
                    if (socket.State == WebSocketState.Open)
                    {
                        try
                        {
                            await SendWsEventAsync(socket, "console output", [ex.Message], CancellationToken.None);
                        }
                        catch { /* ignore */ }
                    }
                }
                catch (Exception ex)
                {
                    if (socket.State == WebSocketState.Open)
                    {
                        try
                        {
                            await SendWsEventAsync(
                                socket,
                                "console output",
                                [$"Failed to send command: {ex.Message}"],
                                CancellationToken.None);
                        }
                        catch { /* ignore */ }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException)
        {
        }
    }

    /// <summary>Parse Wings-shaped <c>send stats</c> events.</summary>
    internal static bool TryParseSendStats(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var evt = root.TryGetProperty("event", out var eventEl)
                ? eventEl.GetString()
                : null;
            return string.Equals(evt, "send stats", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(evt, "send_stats", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task PushStatsLoopAsync(WebSocket socket, Guid uuid, CancellationToken ct)
    {
        var lastState = (string?)null;
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                lastState = await SendUtilizationStatsAsync(socket, uuid, lastState, ct);
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<string?> SendUtilizationStatsAsync(
        WebSocket socket,
        Guid uuid,
        string? lastState,
        CancellationToken ct)
    {
        if (socket.State != WebSocketState.Open)
            return lastState;

        try
        {
            var stats = _utilization.GetFresh(uuid);
            var json = WebSpaceUtilizationService.ToWsStatsJson(stats);
            await SendWsEventAsync(socket, "stats", [json], ct);

            if (!string.IsNullOrWhiteSpace(stats.State)
                && !string.Equals(stats.State, lastState, StringComparison.OrdinalIgnoreCase))
            {
                await SendWsEventAsync(socket, "status", [stats.State], ct);
                return stats.State;
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (Exception)
        {
            // ignore transient stats failures
        }

        return lastState;
    }

    private Task SendUtilizationStatsAsync(WebSocket socket, Guid uuid, CancellationToken ct) =>
        SendUtilizationStatsAsync(socket, uuid, null, ct);

    /// <summary>Parse Wings-shaped <c>send command</c> events. Returns false for other events.</summary>
    internal static bool TryParseSendCommand(string json, out string command)
    {
        command = "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var evt = root.TryGetProperty("event", out var eventEl)
                ? eventEl.GetString()
                : null;
            if (!string.Equals(evt, "send command", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(evt, "send_command", StringComparison.OrdinalIgnoreCase))
                return false;

            if (!root.TryGetProperty("args", out var argsEl) || argsEl.ValueKind != JsonValueKind.Array)
                return false;
            if (argsEl.GetArrayLength() < 1)
                return false;

            command = argsEl[0].GetString() ?? "";
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task SendWsEventAsync(
        WebSocket socket,
        string eventName,
        string[] args,
        CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new { Event = eventName, Args = args }, WsJson);
        var bytes = Encoding.UTF8.GetBytes(payload);
        await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
    }
}

public sealed class ExecWebSpaceBody
{
    public string? Command { get; set; }
}

public sealed class RedisWebSpaceBody
{
    public bool Enabled { get; set; }
}

public sealed class CreateWebSpaceBody
{
    public Guid Uuid { get; set; }

    [JsonPropertyName("start_on_completion")]
    public bool StartOnCompletion { get; set; }

    [JsonPropertyName("skip_scripts")]
    public bool SkipScripts { get; set; }
}

public sealed class PowerWebSpaceBody
{
    public string? Action { get; set; }
}

public sealed class ReinstallWebSpaceBody
{
    [JsonPropertyName("wipe_files")]
    public bool WipeFiles { get; set; } = true;

    [JsonPropertyName("start_on_completion")]
    public bool StartOnCompletion { get; set; }
}

public sealed class CreateBackupBody
{
    [JsonPropertyName("stop_during_backup")]
    public bool StopDuringBackup { get; set; }

    [JsonPropertyName("async")]
    public bool Async { get; set; } = true;
}

public sealed class MalwareScanBody
{
    [JsonPropertyName("async")]
    public bool Async { get; set; } = true;
}

public sealed class RestoreBackupBody
{
    [JsonPropertyName("async")]
    public bool Async { get; set; } = true;

    /// <summary>When set, restore only these archive paths (no full wipe).</summary>
    [JsonPropertyName("paths")]
    public List<string>? Paths { get; set; }
}

public sealed class TransferWebSpaceBody
{
    /// <summary>Destination upload URL, e.g. https://dest:8989/api/transfers</summary>
    public string? Url { get; set; }

    /// <summary>Destination node bearer token (token_id.token).</summary>
    public string? Token { get; set; }

    [JsonPropertyName("start_on_completion")]
    public bool StartOnCompletion { get; set; } = true;

    [JsonPropertyName("include_backups")]
    public bool IncludeBackups { get; set; }

    [JsonPropertyName("stop_during_backup")]
    public bool StopDuringBackup { get; set; } = true;
}
