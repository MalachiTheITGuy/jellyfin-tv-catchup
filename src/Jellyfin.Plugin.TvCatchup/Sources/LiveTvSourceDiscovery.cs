using System.Globalization;
using System.Text.Json;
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
    IApplicationPaths paths,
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
        var tuners = options.TunerHosts.Where(tuner => string.Equals(tuner.Type, "m3u", StringComparison.OrdinalIgnoreCase)).ToArray();
        logger.LogInformation("Catch-up discovery found {TunerCount} M3U tuners and {ChannelCount} indexed Live TV channel IDs.",
            tuners.Length, channels.Count);
        for (var ordinal = 0; ordinal < tuners.Length; ordinal++)
        {
            var tuner = tuners[ordinal];
            var number = ordinal + 1;
            if (!SourceAddress.TryParse(tuner.Url, out var playlist))
            {
                logger.LogInformation("Catch-up tuner {TunerNumber}: expected an HTTP or HTTPS M3U URL.", number);
                continue;
            }

            var guides = options.ListingProviders.Where(guide =>
                string.Equals(guide.Type, "xmltv", StringComparison.OrdinalIgnoreCase)
                && (guide.EnableAllTuners || guide.EnabledTuners.Contains(tuner.Id, StringComparer.OrdinalIgnoreCase))
                && SourceAddress.TryParse(guide.Path, out _)).ToArray();
            if (guides.Length != 1)
            {
                logger.LogInformation("Catch-up tuner {TunerNumber}: found {GuideCount} assigned HTTP or HTTPS XMLTV guides; expected one.", number, guides.Length);
                continue;
            }

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                using var request = new HttpRequestMessage(HttpMethod.Get, playlist);
                if (!string.IsNullOrWhiteSpace(tuner.UserAgent))
                {
                    request.Headers.UserAgent.TryParseAdd(tuner.UserAgent);
                }

                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await response.Content.LoadIntoBufferAsync(8 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
                var rejections = new Dictionary<string, int>(StringComparer.Ordinal);
                var entries = CatchupPlaylist.Read(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false), playlist, playlist,
                    reason => rejections[reason] = rejections.GetValueOrDefault(reason) + 1);
                // Jellyfin 12.4 derives the M3U external ID from both the tuner URL and the stream URL.
                var prefix = "m3u_" + tuner.Url.GetMD5().ToString("N", CultureInfo.InvariantCulture);
                var mappings = new List<CatchupChannelMapping>();
                var cacheMatches = 0;
                ILookup<string, CachedTunerChannel>? cachedChannels = null;
                foreach (var (tvgId, entry) in entries)
                {
                    var externalId = prefix + entry.StreamUrl.GetMD5().ToString("N", CultureInfo.InvariantCulture);
                    var matches = channels[externalId].Take(2).ToArray();
                    if (matches.Length == 0 && Uri.TryCreate(playlist, entry.StreamUrl, out var absolute))
                    {
                        externalId = prefix + absolute.AbsoluteUri.GetMD5().ToString("N", CultureInfo.InvariantCulture);
                        matches = channels[externalId].Take(2).ToArray();
                    }

                    if (matches.Length == 0)
                    {
                        cachedChannels ??= await ReadCachedChannelsAsync(tuner.Id, timeout.Token).ConfigureAwait(false);
                        var cachedMatches = cachedChannels[tvgId].Take(2).ToArray();
                        if (cachedMatches.Length == 1)
                        {
                            externalId = cachedMatches[0].Id;
                            matches = channels[externalId].Take(2).ToArray();
                            if (matches.Length == 1)
                            {
                                cacheMatches++;
                            }
                        }
                    }

                    if (matches.Length == 1)
                    {
                        var overrides = guides[0].ChannelMappings;
                        var guideId = overrides.FirstOrDefault(mapping => string.Equals(mapping.Name, externalId, StringComparison.OrdinalIgnoreCase))?.Value
                            ?? overrides.FirstOrDefault(mapping => string.Equals(mapping.Name, tvgId, StringComparison.OrdinalIgnoreCase))?.Value;
                        mappings.Add(new CatchupChannelMapping { TvgId = tvgId, ChannelId = matches[0].Id, GuideChannelId = guideId });
                    }
                }

                logger.LogInformation(
                    "Catch-up tuner {TunerNumber}: {SupportedCount} supported playlist entries, {MappedCount} matched to Jellyfin ({CacheMatches} via tuner cache), skipped: {Reasons}.",
                    number, entries.Count, mappings.Count, cacheMatches, rejections.Count == 0 ? "none" :
                    string.Join(", ", rejections.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}={pair.Value}")));

                if (mappings.Count > 0)
                {
                    sources.Add(new CatchupSourceConfiguration
                    {
                        Id = "livetv-" + tuner.Id,
                        PlaylistUrl = tuner.Url,
                        PlaylistUserAgent = tuner.UserAgent,
                        GuideUrl = guides[0].Path,
                        ChannelMappings = mappings.ToArray()
                    });
                }
            }
            catch (Exception failure) when (!cancellationToken.IsCancellationRequested
                && failure is IOException or InvalidDataException or HttpRequestException or OperationCanceledException)
            {
                failed = true;
                logger.LogWarning("Catch-up could not read existing M3U tuner {TunerNumber} ({ErrorType}).", number, failure.GetType().Name);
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

    private async Task<ILookup<string, CachedTunerChannel>> ReadCachedChannelsAsync(
        string tunerId, CancellationToken cancellationToken)
    {
        // Jellyfin stores the channel IDs from the playlist it used to build the guide.
        // Tvg IDs can remain stable when the provider rotates stream addresses.
        if (!string.IsNullOrEmpty(tunerId) && tunerId == Path.GetFileName(tunerId))
        {
            try
            {
                var path = Path.Combine(paths.CachePath, tunerId + "_channels");
                await using var stream = File.OpenRead(path);
                return await ReadCachedChannelsAsync(stream, tunerId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogDebug("Catch-up could not read the Jellyfin tuner channel cache ({ErrorType}).", failure.GetType().Name);
            }
        }

        return Array.Empty<CachedTunerChannel>().ToLookup(channel => channel.TunerChannelId, StringComparer.Ordinal);
    }

    private static async Task<ILookup<string, CachedTunerChannel>> ReadCachedChannelsAsync(
        Stream stream, string tunerId, CancellationToken cancellationToken)
    {
        var channels = await JsonSerializer.DeserializeAsync<CachedTunerChannel[]>(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return (channels ?? [])
            .Where(channel => channel is not null && string.Equals(channel.TunerHostId, tunerId, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(channel.Id) && !string.IsNullOrEmpty(channel.TunerChannelId))
            .ToLookup(channel => channel.TunerChannelId, StringComparer.Ordinal);
    }

    private sealed record CachedTunerChannel(string Id, string TunerChannelId, string TunerHostId);
}
