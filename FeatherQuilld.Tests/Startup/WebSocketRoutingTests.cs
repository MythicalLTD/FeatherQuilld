using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using FeatherQuilld.Controllers;
using FeatherQuilld.Middleware;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using AppConfig = FeatherQuilld.Utils.Config.Config;

namespace FeatherQuilld.Tests.Startup;

/// <summary>
/// HTTP/2 browsers (RFC 8441) open WebSockets with an extended CONNECT request, HTTP/1.1
/// uses GET. The WebSocket routes must answer both.
/// </summary>
public sealed class WebSocketRoutingTests
{
    [Theory]
    [InlineData(typeof(WebSpacesController), "ConsoleWs")]
    [InlineData(typeof(SystemController), "PackageWs")]
    public void Daemon_websocket_actions_accept_get_and_connect(Type controller, string action)
    {
        var method = controller.GetMethod(action);
        Assert.NotNull(method);

        var verbs = method!.GetCustomAttributes<HttpMethodAttribute>(inherit: true)
            .SelectMany(a => a.HttpMethods)
            .ToArray();

        Assert.Contains("GET", verbs);
        Assert.Contains("CONNECT", verbs);
    }

    [Fact]
    public void Every_ws_route_in_the_daemon_uses_the_websocket_attribute()
    {
        var wsActions = typeof(SystemController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttributes<HttpMethodAttribute>(inherit: true)
                .Any(a => a.Template is { } template && (template == "ws" || template.EndsWith("/ws", StringComparison.Ordinal))))
            .ToList();

        Assert.NotEmpty(wsActions);
        foreach (var action in wsActions)
        {
            Assert.True(
                action.GetCustomAttributes<HttpWebSocketAttribute>(inherit: true).Any(),
                $"{action.DeclaringType!.Name}.{action.Name} is a /ws route and must use [HttpWebSocket].");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Anonymous_ws_route_upgrades_without_a_bearer(bool http2)
    {
        await using var host = await TestHost.StartAsync();

        using var socket = await host.ConnectAsync("/test/open/ws", http2);

        Assert.Equal(WebSocketState.Open, socket.State);
        Assert.Equal("hello", await ReceiveTextAsync(socket));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bearer_ws_route_upgrades_with_the_query_token(bool http2)
    {
        await using var host = await TestHost.StartAsync();

        using var socket = await host.ConnectAsync(
            "/test/protected/ws?token=" + Uri.EscapeDataString(host.Config.BearerToken), http2);

        Assert.Equal(WebSocketState.Open, socket.State);
        Assert.Equal("hello", await ReceiveTextAsync(socket));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bearer_ws_route_upgrades_with_the_authorization_header(bool http2)
    {
        await using var host = await TestHost.StartAsync();

        using var socket = await host.ConnectAsync(
            "/test/protected/ws", http2, o => o.SetRequestHeader("Authorization", "Bearer " + host.Config.BearerToken));

        Assert.Equal(WebSocketState.Open, socket.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bearer_ws_route_rejects_a_missing_or_wrong_token(bool http2)
    {
        await using var host = await TestHost.StartAsync();

        var missing = await Assert.ThrowsAsync<WebSocketException>(() => host.ConnectAsync("/test/protected/ws", http2));
        Assert.Contains("401", missing.Message, StringComparison.Ordinal);

        var wrong = await Assert.ThrowsAsync<WebSocketException>(() => host.ConnectAsync("/test/protected/ws?token=nope", http2));
        Assert.Contains("401", wrong.Message, StringComparison.Ordinal);
    }

    private static async Task<string> ReceiveTextAsync(WebSocket socket)
    {
        var buffer = new byte[64];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await socket.ReceiveAsync(buffer, cts.Token);
        return System.Text.Encoding.UTF8.GetString(buffer, 0, result.Count);
    }

    private sealed class TestHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly int _http1Port;
        private readonly int _http2Port;

        public AppConfig Config { get; }

        private TestHost(WebApplication app, AppConfig config, int http1Port, int http2Port)
        {
            _app = app;
            Config = config;
            _http1Port = http1Port;
            _http2Port = http2Port;
        }

        public static async Task<TestHost> StartAsync()
        {
            var config = new AppConfig();
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            // Cleartext HTTP/2 needs prior knowledge, so each protocol gets its own listener.
            builder.WebHost.ConfigureKestrel(o =>
            {
                o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http1);
                o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2);
            });
            builder.Services.AddSingleton(config);
            builder.Services
                .AddAuthentication("Bearer")
                .AddScheme<AuthenticationSchemeOptions, BearerTokenAuthenticationHandler>("Bearer", null);
            builder.Services.AddAuthorization(o =>
            {
                o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
            });
            builder.Services.AddControllers()
                .ConfigureApplicationPartManager(m =>
                {
                    m.ApplicationParts.Clear();
                    m.ApplicationParts.Add(new Microsoft.AspNetCore.Mvc.ApplicationParts.AssemblyPart(typeof(WebSocketRoutingTests).Assembly));
                });

            var app = builder.Build();
            app.UseWebSockets();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapControllers();
            await app.StartAsync();

            var ports = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
                .Addresses.Select(a => new Uri(a).Port).ToArray();
            return new TestHost(app, config, ports[0], ports[1]);
        }

        public async Task<WebSocket> ConnectAsync(string pathAndQuery, bool http2, Action<ClientWebSocketOptions>? configure = null)
        {
            var socket = new ClientWebSocket();
            socket.Options.HttpVersion = http2 ? HttpVersion.Version20 : HttpVersion.Version11;
            socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
            configure?.Invoke(socket.Options);

            var uri = new Uri($"ws://127.0.0.1:{(http2 ? _http2Port : _http1Port)}{pathAndQuery}");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                if (http2)
                    await socket.ConnectAsync(uri, new HttpMessageInvoker(new SocketsHttpHandler()), cts.Token);
                else
                    await socket.ConnectAsync(uri, cts.Token);
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            return socket;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}

[ApiController]
[Route("test")]
public sealed class WebSocketRoutingTestController : ControllerBase
{
    [AllowAnonymous]
    [HttpWebSocket("open/ws")]
    public Task Open() => Accept();

    [Authorize]
    [HttpWebSocket("protected/ws")]
    public Task Protected() => Accept();

    private async Task Accept()
    {
        using var socket = await HttpContext.WebSockets.AcceptWebSocketAsync();
        await socket.SendAsync("hello"u8.ToArray(), WebSocketMessageType.Text, true, HttpContext.RequestAborted);
        await Task.Delay(200, HttpContext.RequestAborted).ContinueWith(_ => { });
    }
}
