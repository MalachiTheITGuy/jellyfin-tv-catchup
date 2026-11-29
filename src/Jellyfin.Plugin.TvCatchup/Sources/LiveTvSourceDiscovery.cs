using System.Globalization;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvCatchup.Sources;

public sealed class LiveTvSourceDiscovery(
    IConfigurationManager configuration,
    ILibraryManager library,
    IHttpClientFactory clients,
    ILogger<LiveTvSourceDiscovery> logger)
{
    public async Task<CatchupConfiguration?> DetectAsync(CancellationToken cancellationToken)
    {
        var options = configuration.GetConfiguration<LiveTvOptions>("livetv");
        var channels = library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.LiveTvChannel] })
            .OfType<LiveTvChannel>()
            .Where(channel => !string.IsNullOrEmpty(channel.ExternalId))
            .ToLookup(channel => channel.ExternalId, StringComparer.OrdinalIgnoreCase);
        var sources = new List<CatchupSourceConfiguration>();
        var failed = false;
        using var client = clients.CreateClient(CatchupHistory.HttpClientName);
        foreach (var tuner in options.TunerHosts.Where(tuner => string.Equals(tuner.Type, "m3u", StringComparison.OrdinalIgnoreCase)))
        {
            if (!SourceAddress.TryParse(tuner.Url, out var playlist))
            {
                continue;
            }

            var guides = options.ListingProviders.Where(guide =>
                string.Equals(guide.Type, "xmltv", StringComparison.OrdinalIgnoreCase)
                && (guide.EnableAllTuners || guide.EnabledTuners.Contains(tuner.Id, StringComparer.OrdinalIgnoreCase))
                && SourceAddress.TryParse(guide.Path, out _)).ToArray();
            if (guides.Length != 1)
            {
                logger.LogInformation("Catch-up auto-configuration needs one XMLTV source assigned to each M3U tuner.");
                continue;
            }

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                using var response = await client.GetAsync(playlist, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await response.Content.LoadIntoBufferAsync(8 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
                var entries = CatchupPlaylist.Read(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false), playlist);
                // Jellyfin 12.4 derives the M3U external ID from both the tuner URL and the stream URL.
                var prefix = "m3u_" + tuner.Url.GetMD5().ToString("N", CultureInfo.InvariantCulture);
                var mappings = new List<CatchupChannelMapping>();
                foreach (var (tvgId, entry) in entries)
                {
                    var externalId = prefix + entry.StreamUrl.GetMD5().ToString("N", CultureInfo.InvariantCulture);
                    var matches = channels[externalId].Take(2).ToArray();
                    if (matches.Length == 1)
                    {
                        var overrides = guides[0].ChannelMappings;
                        var guideId = overrides.FirstOrDefault(mapping => string.Equals(mapping.Name, externalId, StringComparison.OrdinalIgnoreCase))?.Value
                            ?? overrides.FirstOrDefault(mapping => string.Equals(mapping.Name, tvgId, StringComparison.OrdinalIgnoreCase))?.Value;
                        mappings.Add(new CatchupChannelMapping { TvgId = tvgId, ChannelId = matches[0].Id, GuideChannelId = guideId });
                    }
                }

                if (mappings.Count > 0)
                {
                    sources.Add(new CatchupSourceConfiguration
                    {
                        Id = "livetv-" + tuner.Id,
                        PlaylistUrl = tuner.Url,
                        GuideUrl = guides[0].Path,
                        ChannelMappings = mappings.ToArray()
                    });
                }
            }
            catch (Exception failure) when (!cancellationToken.IsCancellationRequested
                && failure is IOException or InvalidDataException or HttpRequestException or OperationCanceledException)
            {
                failed = true;
                logger.LogWarning("Catch-up could not read one existing M3U tuner ({ErrorType}).", failure.GetType().Name);
            }
        }

        if (failed)
        {
            return null;
        }

        logger.LogInformation("Catch-up detected {SourceCount} existing Live TV sources and {ChannelCount} archive channels.",
            sources.Count, sources.Sum(source => source.ChannelMappings.Length));
        return new CatchupConfiguration { Sources = sources.ToArray() };
    }
}
