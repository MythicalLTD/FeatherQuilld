using System.Net;
using System.Text;
using FeatherQuilld.Utils.Remote;

namespace FeatherQuilld.Tests.Remote;

public class AdminPanelResolveApiClientTests
{
    private const string PublicKey = "fp_pub_abcdefgh";

    [Fact]
    public async Task UsesThePrivateKey_AndFindsTheKeyOnALaterPage()
    {
        var info = await ResolveAsync(path => path switch
        {
            "/api/user/session" => """{"success":true,"data":{"user_info":{"username":"nay","email":"nay@example.com"}}}""",
            "/api/user/api-clients?page=1&limit=100" =>
                """{"success":true,"data":{"api_clients":[{"id":1,"public_key_preview":"fp_pub_zzzz"},{"id":2,"public_key_preview":"fp_pub_abcd"}],"pagination":{"has_next":true}}}""",
            "/api/user/api-clients?page=2&limit=100" =>
                """{"success":true,"data":{"api_clients":[{"id":3,"public_key_preview":"fp_pub_abcd"}],"pagination":{"has_next":false}}}""",
            "/api/user/api-clients/2" => """{"success":true,"data":{"id":2,"name":"Other","public_key":"fp_pub_abcdOTHER"}}""",
            "/api/user/api-clients/3" => """{"success":true,"data":{"id":3,"name":"Setup","public_key":"fp_pub_abcdefgh"}}""",
            _ => null,
        });

        Assert.Equal(new AdminApiClientInfo(3, "Setup", "nay", "nay@example.com"), info);
    }

    [Fact]
    public async Task FailedKeyLookup_DoesNotFailSetup()
    {
        var info = await ResolveAsync(path => path == "/api/user/session"
            ? """{"success":true,"data":{"user_info":{"username":"nay","email":"nay@example.com"}}}"""
            : null);

        Assert.Equal(0, info.Id);
        Assert.Equal("nay", info.Username);
    }

    [Fact]
    public async Task RejectedKey_Throws() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => ResolveAsync(_ => null));

    private static async Task<AdminApiClientInfo> ResolveAsync(Func<string, string?> respond)
    {
        using var http = new HttpClient(new StubHandler(request =>
        {
            Assert.Equal("Bearer private-key", request.Headers.Authorization!.ToString());
            return respond(request.RequestUri!.PathAndQuery)
                ?? """{"success":false,"error_message":"nope","error_code":"NOPE"}""";
        }));
        using var client = new AdminPanelClient("https://panel.example.com", "private-key", http: http);
        return await client.ResolveApiClientAsync(PublicKey);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, string> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respond(request), Encoding.UTF8, "application/json"),
            });
    }
}
