using System.Text.Json.Serialization;
using FeatherQuilld.Utils.Proxy.ImageOptimizer;
using FeatherQuilld.Utils.WebSpaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace FeatherQuilld.Controllers;

/// <summary>Image optimization status and cache purge for one WebSpace.</summary>
[Tags("WebSpaces")]
[Authorize]
[ApiController]
[Route("api/webspaces/{uuid:guid}/image-cache")]
[Produces("application/json")]
public sealed class WebSpaceImageCacheController : ControllerBase
{
    private const int MaxPurgePaths = 500;
    private readonly WebSpaceStore _spaces;
    private readonly ImageOptimizerService _images;

    public WebSpaceImageCacheController(WebSpaceStore spaces, ImageOptimizerService images)
    {
        _spaces = spaces;
        _images = images;
    }

    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Get(Guid uuid)
    {
        var space = _spaces.Get(uuid);
        if (space is null)
            return NotFound(new { error = "WebSpace not found." });
        return Ok(_images.Status(space));
    }

    /// <summary>Drop converted images: all of them, or only the listed request paths (e.g. <c>/img/hero.jpg</c>).</summary>
    [HttpPost("purge")]
    [EnableRateLimiting("expensive")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Purge(Guid uuid, [FromBody] PurgeImageCacheBody? body)
    {
        if (_spaces.Get(uuid) is null)
            return NotFound(new { error = "WebSpace not found." });

        var paths = body?.Paths?.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList() ?? [];
        if (paths.Count > MaxPurgePaths)
            return BadRequest(new { error = $"At most {MaxPurgePaths} paths per purge." });

        var removed = _images.Purge(uuid, paths);
        return Ok(new { purged = removed, scope = paths.Count == 0 ? "all" : "paths" });
    }
}

public sealed class PurgeImageCacheBody
{
    [JsonPropertyName("paths")]
    public List<string>? Paths { get; set; }
}
