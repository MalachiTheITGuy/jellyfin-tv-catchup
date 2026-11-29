using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TvCatchup.ArchivePage;

[AllowAnonymous]
[Route("Catchup/Archive")]
public sealed class ArchivePageController : ControllerBase
{
    [HttpGet]
    public IActionResult Index()
    {
        if (Request.Path.Value?.EndsWith('/') == true)
        {
            return LocalRedirect(Request.PathBase.Add(new PathString("/Catchup/Archive")).Value!);
        }

        Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        return ViewResource("index.html", "text/html; charset=utf-8");
    }

    [HttpGet("app.js")]
    public IActionResult Script() => ViewResource("app.js", "text/javascript; charset=utf-8");

    [HttpGet("style.css")]
    public IActionResult Styles() => ViewResource("style.css", "text/css; charset=utf-8");

    private FileStreamResult ViewResource(string name, string type)
    {
        var resource = typeof(ArchivePageController).Assembly.GetManifestResourceStream(
            $"Jellyfin.Plugin.TvCatchup.ArchivePage.{name}")!;
        return File(resource, type);
    }
}
