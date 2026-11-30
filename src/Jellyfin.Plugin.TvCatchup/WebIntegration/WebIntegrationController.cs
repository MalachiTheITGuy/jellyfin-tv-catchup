using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TvCatchup.WebIntegration;

[AllowAnonymous]
[Route("Catchup/WebIntegration")]
public sealed class WebIntegrationController : ControllerBase
{
    [HttpGet("app.js")]
    public IActionResult Script() => GetResource("app.js", "text/javascript; charset=utf-8");

    [HttpGet("style.css")]
    public IActionResult Styles() => GetResource("style.css", "text/css; charset=utf-8");

    [HttpGet("hls.light.min.js")]
    public IActionResult Hls() => GetResource("hls.light.min.js", "text/javascript; charset=utf-8");

    private IActionResult GetResource(string name, string type)
    {
        if (Plugin.Instance?.Configuration.DisableWebIntegration != false)
        {
            return NotFound();
        }

        var resource = typeof(WebIntegrationController).Assembly.GetManifestResourceStream(
            $"Jellyfin.Plugin.TvCatchup.WebIntegration.{name}")!;
        return File(resource, type);
    }
}
