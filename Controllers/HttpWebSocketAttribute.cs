using Microsoft.AspNetCore.Mvc.Routing;

namespace FeatherQuilld.Controllers;

/// <summary>
/// Route attribute for WebSocket endpoints. HTTP/1.1 opens a WebSocket with
/// <c>GET</c>; HTTP/2 (RFC 8441, used by browsers over TLS) opens it with an
/// extended <c>CONNECT</c>. A plain <c>[HttpGet]</c> route does not match the
/// <c>CONNECT</c> form, so the request fell through to the authentication
/// fallback (401) or to a 405 response. This attribute accepts both methods.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class HttpWebSocketAttribute : HttpMethodAttribute
{
    private static readonly string[] Methods = ["GET", "CONNECT"];

    public HttpWebSocketAttribute(string template)
        : base(Methods, template)
    {
    }
}
