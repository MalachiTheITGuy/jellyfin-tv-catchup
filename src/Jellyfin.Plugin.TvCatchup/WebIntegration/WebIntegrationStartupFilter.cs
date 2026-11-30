using System.Text.Encodings.Web;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.TvCatchup.WebIntegration;

internal sealed class WebIntegrationStartupFilter(IApplicationPaths paths, IConfigurationManager configuration, IServerApplicationHost host) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, forward) =>
        {
            if (Plugin.Instance?.Configuration.DisableWebIntegration != false
                || !HttpMethods.IsGet(context.Request.Method))
            {
                await forward(context).ConfigureAwait(false);
                return;
            }

            var network = configuration.GetNetworkConfiguration();
            if (network.RequireHttps && host.ListenWithHttps && !context.Request.IsHttps)
            {
                await forward(context).ConfigureAwait(false);
                return;
            }

            var configuredBase = network.BaseUrl.TrimEnd('/');
            var remaining = context.Request.Path;
            var prefix = context.Request.PathBase;
            if (!string.IsNullOrEmpty(configuredBase))
            {
                var value = new PathString(configuredBase);
                if (remaining.StartsWithSegments(value, out var rest))
                {
                    remaining = rest;
                    prefix = prefix.Add(value);
                }
                else if (prefix.Value?.EndsWith(configuredBase, StringComparison.OrdinalIgnoreCase) != true)
                {
                    await forward(context).ConfigureAwait(false);
                    return;
                }
            }

            // Leave Jellyfin's redirect from /web to /web/ in place for relative Web assets.
            if (!remaining.Equals("/web/", StringComparison.OrdinalIgnoreCase)
                && !remaining.Equals("/web/index.html", StringComparison.OrdinalIgnoreCase))
            {
                await forward(context).ConfigureAwait(false);
                return;
            }

            var index = Path.Combine(paths.WebPath, "index.html");
            if (!File.Exists(index))
            {
                await forward(context).ConfigureAwait(false);
                return;
            }

            var html = await File.ReadAllTextAsync(index, context.RequestAborted).ConfigureAwait(false);
            var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
            if (end < 0)
            {
                await forward(context).ConfigureAwait(false);
                return;
            }

            var asset = HtmlEncoder.Default.Encode(prefix.Add(new PathString("/Catchup/WebIntegration/app.js")).ToUriComponent());
            var script = $"<script type=\"module\" src=\"{asset}\"></script>";
            context.Response.Headers.CacheControl = "no-store";
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync(html.Insert(end, script), context.RequestAborted).ConfigureAwait(false);
        });
        next(app);
    };
}
