using Jellyfin.Plugin.TvCatchup.Sources;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TvCatchup.Configuration;

/// <summary>
/// Admin-only helpers backing the plugin settings page.
/// </summary>
[ApiController]
[Route("Catchup")]
[Authorize(Policy = Policies.RequiresElevation)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CatchupDetectionController(LiveTvSourceDiscovery discovery) : ControllerBase
{
    /// <summary>
    /// Runs Live TV tuner discovery and returns the sources and channel mappings it
    /// would configure. The response is a preview: nothing is persisted until the
    /// settings page saves the plugin configuration.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The detected catch-up configuration.</returns>
    [HttpPost("DetectSources")]
    [ProducesResponseType(typeof(CatchupConfiguration), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<CatchupConfiguration>> DetectSources(CancellationToken cancellationToken)
    {
        var detected = await discovery.DetectAsync(cancellationToken).ConfigureAwait(false);
        if (detected is null)
        {
            return Problem(
                "Source discovery failed. Check that Live TV settings contain an M3U tuner with a playlist URL and an XMLTV guide URL, then review the server log.",
                statusCode: StatusCodes.Status502BadGateway);
        }

        return detected;
    }
}
