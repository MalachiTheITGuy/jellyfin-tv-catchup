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
    /// Runs Live TV tuner discovery and returns the sources, channel mappings, and discovery
    /// diagnostics. The response is a preview: nothing is persisted until the settings page
    /// saves the plugin configuration.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The detected sources and the discovery steps behind them.</returns>
    [HttpPost("DetectSources")]
    [ProducesResponseType(typeof(CatchupDetectionResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<CatchupDetectionResult>> DetectSources(CancellationToken cancellationToken)
    {
        try
        {
            return await discovery.DetectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client went away; ASP.NET Core finalizes the response.
            throw;
        }
        catch (Exception failure)
        {
            return Problem(
                "Source discovery failed: " + failure.Message,
                statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
