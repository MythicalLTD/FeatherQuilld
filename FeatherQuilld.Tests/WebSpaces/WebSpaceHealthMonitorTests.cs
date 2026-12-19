using System.Net;
using System.Net.Sockets;
using System.Text;
using FeatherQuilld.Utils.Config;
using FeatherQuilld.Utils.Docker;
using FeatherQuilld.Utils.Proxy;
using FeatherQuilld.Utils.Remote;
using FeatherQuilld.Utils.Sftp;
using FeatherQuilld.Utils.WebSpaces;
using AppConfig = FeatherQuilld.Utils.Config.Config;

namespace FeatherQuilld.Tests.WebSpaces;

public sealed class WebSpaceHealthMonitorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("fq-health-").FullName;
    private readonly AppConfig _config;
    private readonly TcpListener _site = new(IPAddress.Loopback, 0);
    private readonly int _port;
    private string _request = "";

    public WebSpaceHealthMonitorTests()
    {
        _config = new AppConfig
        {
            System =
            {
                RootDirectory = _root,
                Data = Path.Combine(_root, "volumes"),
                VmountDirectory = Path.Combine(_root, "vmounts"),
                TmpDirectory = Path.Combine(_root, "tmp"),
                DiskLimiterMode = "none",
            },
        };
        _config.System.Quotas.Enabled = false;
        _config.System.Proxy.Enabled = false;
        _config.Docker.RuntimeReconciliation.Enabled = false;
        Directory.CreateDirectory(_config.System.Data);
        Directory.CreateDirectory(_config.System.VmountDirectory);
        _site.Start();
        _port = ((IPEndPoint)_site.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        _site.Stop();
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(302, true)]
    [InlineData(404, true)]
    [InlineData(500, false)]
    [InlineData(503, false)]
    public async Task RunningSite_IsJudgedByItsHttpStatus(int code, bool ok)
    {
        Serve(code);
        var entry = await CheckAsync(_ => { });

        Assert.Equal(ok, entry.Ok);
        Assert.Equal(code, entry.HttpCode);
        Assert.Equal(ok ? null : "http_error", entry.Error);
        Assert.NotNull(entry.ResponseTimeMs);
        Assert.Contains("Host: php.example.test\r\n", _request);
    }

    [Fact]
    public async Task Json_HasTheFieldNamesThePanelReads()
    {
        Serve(200);
        var json = System.Text.Json.JsonSerializer.SerializeToNode(
            await CheckAsync(_ => { }), System.Text.Json.JsonSerializerOptions.Web)!.AsObject();
        Assert.Equal(
            ["uuid", "status", "suspended", "expected_state", "container_state", "ok", "http_code",
                "response_time_ms", "error", "checked_at"],
            json.Select(p => p.Key));
    }

    [Fact]
    public async Task SiteThatDoesNotAnswer_TimesOut()
    {
        var entry = await CheckAsync(_ => { }); // accepts the connection, never replies
        Assert.False(entry.Ok);
        Assert.Equal("timeout", entry.Error);
    }

    [Fact]
    public async Task ClosedPort_IsDown()
    {
        _site.Stop();
        var entry = await CheckAsync(_ => { });
        Assert.False(entry.Ok);
        Assert.Equal("connection_refused", entry.Error);
    }

    [Fact]
    public async Task CrashedContainer_IsDown()
    {
        var entry = await CheckAsync(_ => { }, container: WebSpaceState.Stopped);
        Assert.False(entry.Ok);
        Assert.Equal("container_stopped", entry.Error);
        Assert.Equal(WebSpaceState.Running, entry.ExpectedState);
    }

    public static TheoryData<Action<WebSpace>> NotChecked => new()
    {
        space => space.ExpectedState = WebSpaceState.Stopped,
        space => space.Suspended = true,
        space => space.Status = WebSpaceStatus.Installing,
        space => { space.Runtime = "static"; space.BackendPort = 0; },
    };

    [Theory]
    [MemberData(nameof(NotChecked))]
    public async Task SiteThatShouldNotAnswer_IsNotReportedDown(Action<WebSpace> change)
    {
        var entry = await CheckAsync(change, container: WebSpaceState.Stopped);
        Assert.Null(entry.Ok);
        Assert.Null(entry.Error);
    }

    [Fact]
    public void ExpectedState_SurvivesARestart_AndOlderSitesKeepTheirState()
    {
        var space = CreateSite(CreateStore());
        var meta = Directory.GetFiles(_root, "webspace.json", SearchOption.AllDirectories).Single();
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(meta))!.AsObject();
        var state = json.ContainsKey("state") ? "state" : "State";

        json[state] = "stopped";
        json["expected_state"] = "running";
        File.WriteAllText(meta, json.ToJsonString());
        Assert.Equal("running", CreateStore().Get(space.Uuid)!.ExpectedState);

        json[state] = "running";
        json.Remove("expected_state");
        File.WriteAllText(meta, json.ToJsonString());
        Assert.Equal("running", CreateStore().Get(space.Uuid)!.ExpectedState);
    }

    private async Task<WebSpaceHealthEntry> CheckAsync(
        Action<WebSpace> change, string container = WebSpaceState.Running)
    {
        var store = CreateStore();
        var space = CreateSite(store);
        space.ExpectedState = WebSpaceState.Running;
        change(space);
        using var monitor = new WebSpaceHealthMonitor(
            _config, store, (_, _) => Task.FromResult<string?>(container), timeout: TimeSpan.FromSeconds(1));
        Assert.Empty(monitor.Latest);
        await monitor.CheckAllAsync();
        return Assert.Single(monitor.Latest);
    }

    private void Serve(int code) => _ = Task.Run(async () =>
    {
        using var client = await _site.AcceptTcpClientAsync();
        var buffer = new byte[4096];
        var read = await client.GetStream().ReadAsync(buffer);
        _request = Encoding.ASCII.GetString(buffer, 0, read);
        await client.GetStream().WriteAsync(
            Encoding.ASCII.GetBytes($"HTTP/1.1 {code} X\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
    });

    private WebSpace CreateSite(WebSpaceStore store) => store.CreateFromPanel(new CreateWebSpaceRequest
    {
        Uuid = Guid.NewGuid(),
        SkipScripts = true,
    });

    private WebSpaceStore CreateStore() =>
        new(
            _config,
            new MutablePanel
            {
                Config = new PanelWebSpaceConfig
                {
                    Name = "php-site",
                    Domains = ["php.example.test"],
                    BackendPort = _port,
                    Webplate = new PanelWebPlateRef { Id = "php81", Runtime = "php", DockerImage = "featherquilld/php:8.1" },
                    Build = new PanelWebSpaceBuild { DiskSpace = 100 },
                    Meta = new PanelWebSpaceMeta { DocumentRoot = "public" },
                },
            },
            new ReverseProxyManager(_config),
            new PortAllocator(_config.System.Proxy),
            new WebSpaceInstaller(_config.Docker),
            new WebSpaceRuntime(_config.Docker));

    private sealed class MutablePanel : IPanelClient
    {
        public PanelWebSpaceConfig Config { get; set; } = new();
        public List<(Guid Uuid, bool Successful, bool Reinstall)> InstallReports { get; } = [];

        public Task<AppConfig> FetchRuntimeConfigAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AppConfig());

        public Task<string> FetchRuntimeConfigYamlAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(string.Empty);

        public Task<PanelHealthResponse> FetchHealthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PanelHealthResponse { Success = true });

        public Task<PanelWebSpaceConfig> FetchWebSpaceAsync(Guid uuid, CancellationToken cancellationToken = default)
        {
            Config.Uuid = uuid;
            return Task.FromResult(Config);
        }

        public Task<PanelInstallScript> FetchWebSpaceInstallAsync(Guid uuid, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PanelInstallScript { Script = "" });

        public Task ReportWebSpaceInstallAsync(
            Guid uuid,
            bool successful,
            bool reinstall = false,
            CancellationToken cancellationToken = default)
        {
            InstallReports.Add((uuid, successful, reinstall));
            return Task.CompletedTask;
        }

        public Task SyncWebSpaceStateAsync(
            Guid uuid,
            int backendPort,
            string state,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ReportTransferAsync(Guid uuid, bool successful, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ReportActivitiesAsync(
            IReadOnlyList<PanelActivityEntry> entries,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<SftpAuthResult?> AuthenticateSftpAsync(
            string type,
            string username,
            string password,
            string? publicKey = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<SftpAuthResult?>(null);

        public Task AcmeDnsAsync(
            Guid uuid,
            string action,
            string name,
            string content,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
