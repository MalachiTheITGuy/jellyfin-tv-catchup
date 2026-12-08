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
    /// <summary>
    /// Reads the Live TV tuner configuration and returns the catch-up sources it implies,
    /// together with the discovery steps (diagnostics) that explain every gate the detection
    /// passed or failed. Nothing is persisted here; the settings page saves the preview.
    /// </summary>
    public async Task<CatchupDetectionResult> DetectAsync(CancellationToken cancellationToken)
    {
        var options = configuration.GetConfiguration<LiveTvOptions>("livetv");
        var channels = library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.LiveTvChannel] })
            .OfType<LiveTvChannel>()
            .Where(channel => !string.IsNullOrEmpty(channel.ExternalId))
            .ToLookup(channel => channel.ExternalId, channel => channel.Id, StringComparer.OrdinalIgnoreCase);
        using var client = clients.CreateClient(CatchupHistory.HttpClientName);
        return await DiscoverAsync(
            options,
            (address, userAgent, token) => FetchPlaylistAsync(client, address, userAgent, token),
            channels,
            tunerId => ReadCachedChannelIdsAsync(tunerId, cancellationToken),
            logger,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Discovery core. The playlist is supplied through a delegate so the gate chain (tuner
    /// URL, guide assignment, fetch, parse, channel matching) runs against canned data in
    /// unit tests. Every skipped tuner appends a human-readable step, so a failed auto-detect
    /// reports which gate found nothing instead of a generic "no sources" message.
    /// </summary>
    internal static async Task<CatchupDetectionResult> DiscoverAsync(
        LiveTvOptions? options,
        Func<Uri, string?, CancellationToken, Task<string>> fetchPlaylist,
        ILookup<string, Guid> channelsByExternalId,
        Func<string, Task<IReadOnlyDictionary<string, string>>> readChannelCache,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var steps = new List<string>();
        var sources = new List<CatchupSourceConfiguration>();
        if (options is null)
        {
            steps.Add("Live TV settings could not be read.");
            return new CatchupDetectionResult([], [.. steps]);
        }

        var tuners = (options.TunerHosts ?? [])
            .Where(tuner => tuner is not null && string.Equals(tuner.Type, "m3u", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        logger.LogInformation("Catch-up discovery found {TunerCount} M3U tuners and {ChannelCount} indexed Live TV channel IDs.",
            tuners.Length, channelsByExternalId.Count);
        if (tuners.Length == 0)
        {
            steps.Add("Live TV settings contain no M3U tuner.");
        }

        for (var ordinal = 0; ordinal < tuners.Length; ordinal++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var number = ordinal + 1;
            var tuner = tuners[ordinal];

            if (!SourceAddress.TryParse(tuner.Url, out var playlist))
            {
                steps.Add($"tuner {number}: the playlist URL is not an HTTP or HTTPS URL without embedded credentials ({tuner.Url}).");
                continue;
            }

            var xmltv = (options.ListingProviders ?? [])
                .Where(guide => guide is not null && string.Equals(guide.Type, "xmltv", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (xmltv.Length == 0)
            {
                steps.Add($"tuner {number}: no XMLTV guide provider is configured in Live TV settings.");
                continue;
            }

            var assigned = xmltv
                .Where(guide => guide.EnableAllTuners || guide.EnabledTuners?.Contains(tuner.Id, StringComparer.OrdinalIgnoreCase) == true)
                .ToArray();
            if (assigned.Length == 0)
            {
                steps.Add($"tuner {number}: an XMLTV guide exists but is not enabled for this tuner (enable it for all tuners, or select this tuner).");
                continue;
            }

            var usable = assigned.Where(guide => SourceAddress.TryParse(guide.Path, out _)).ToArray();
            if (usable.Length == 0)
            {
                steps.Add($"tuner {number}: the XMLTV guide path is a local file — this plugin needs an HTTP(S) XMLTV URL in Live TV settings.");
                continue;
            }

            if (usable.Length > 1)
            {
                steps.Add($"tuner {number}: {usable.Length} XMLTV guides are assigned to this tuner — using the first ({usable[0].Path}).");
            }

            var guide = usable[0];
            string playlistText;
            try
            {
                playlistText = await fetchPlaylist(playlist, tuner.UserAgent, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception failure)
            {
                steps.Add($"tuner {number}: the playlist could not be fetched ({Describe(failure)}).");
                logger.LogWarning("Catch-up tuner {TunerNumber}: playlist fetch failed ({ErrorType}).", number, failure.GetType().Name);
                continue;
            }

            Dictionary<string, PlaylistMappingEntry> entries;
            var rejections = new Dictionary<string, int>(StringComparer.Ordinal);
            try
            {
                entries = CatchupPlaylist.ReadEntries(
                    playlistText,
                    reason => rejections[reason] = rejections.GetValueOrDefault(reason) + 1);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception failure) when (failure is InvalidDataException or IOException)
            {
                steps.Add($"tuner {number}: the playlist could not be parsed ({failure.Message}).");
                logger.LogWarning("Catch-up tuner {TunerNumber}: playlist parse failed ({ErrorType}).", number, failure.GetType().Name);
                continue;
            }

            // Only catchup/timeshift entries survive the strict reader at refresh time, so the
            // capability count must match its two accepted forms, not just the catchup attribute.
            var catchupCount = entries.Values.Count(entry => entry.HasCatchup || entry.HasTimeshift);
            var readStep = $"tuner {number}: playlist read — {entries.Count} mappable entries, {catchupCount} carrying catch-up metadata (catchup/timeshift)";
            if (rejections.Count > 0)
            {
                readStep += "; skipped " + string.Join(", ", rejections
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => $"{pair.Key}={pair.Value}"));
            }

            steps.Add(readStep + ".");

            // A playlist without catch-up metadata refreshes to an empty snapshot and the mirror
            // never fires — say so here, where the user is already looking, instead of letting the
            // mapping summary below read as healthy (issue #12).
            if (entries.Count > 0 && catchupCount == 0)
            {
                steps.Add($"tuner {number}: NO channel carries catch-up metadata (catchup/timeshift) — " +
                    "Refresh IPTV catch-up history will reject every channel and mirror nothing; " +
                    "this playlist cannot serve catch-up as-is.");
                logger.LogWarning(
                    "Catch-up tuner {TunerNumber}: playlist carries no catch-up metadata ({Entries} mappable entries) — the strict refresh will reject every channel.",
                    number, entries.Count);
            }

            // Providers whose catch-up URLs live on a different host than the playlist would be
            // rejected channel-by-channel by the strict reader at refresh time. Recording the
            // dominant archive origin here lets that source refresh to a real snapshot instead
            // of an empty one (the same-origin gate in CatchupSources.Read accepts it).
            var archiveOrigin = DominantArchiveOrigin(entries, playlist);
            if (archiveOrigin is not null)
            {
                steps.Add($"tuner {number}: catch-up URLs are served from {archiveOrigin} while the playlist is on " +
                    $"{playlist.GetLeftPart(UriPartial.Authority)} — the source records {archiveOrigin} as its archive origin.");
            }

            var cache = await readChannelCache(tuner.Id).ConfigureAwait(false);
            var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (guide.ChannelMappings is not null)
            {
                foreach (var mapping in guide.ChannelMappings)
                {
                    if (!string.IsNullOrEmpty(mapping.Name) && !overrides.ContainsKey(mapping.Name))
                    {
                        overrides[mapping.Name] = mapping.Value;
                    }
                }
            }

            var match = MatchChannels(
                entries,
                playlist,
                "m3u_" + tuner.Url.GetMD5().ToString("N", CultureInfo.InvariantCulture),
                channelsByExternalId,
                cache,
                overrides);
            steps.Add($"tuner {number}: {match.Mapped} of {entries.Count} entries matched to indexed Jellyfin channels " +
                $"(direct {match.Direct}, via tuner cache {match.Cached}, duplicate channel items {match.Duplicates}).");
            if (entries.Count > 0 && match.Mapped == 0)
            {
                steps.Add($"tuner {number}: no playlist entry matched an indexed channel — run Live TV → Refresh guide so the " +
                    "channels are indexed, then use the source below to map channels manually.");
            }

            sources.Add(new CatchupSourceConfiguration
            {
                Id = "livetv-" + tuner.Id,
                PlaylistUrl = tuner.Url,
                PlaylistUserAgent = tuner.UserAgent,
                GuideUrl = guide.Path,
                ArchiveOrigin = archiveOrigin,
                ChannelMappings = match.Mappings
            });
        }

        // "channel mappings" — the count is the mapping rows, not catch-up capability; calling
        // them archive channels made a metadata-less playlist read as fully healthy (issue #12).
        logger.LogInformation("Catch-up detected {SourceCount} existing Live TV sources and {ChannelCount} channel mappings.",
            sources.Count, sources.Sum(source => source.ChannelMappings.Length));
        return new CatchupDetectionResult(sources.ToArray(), [.. steps]);
    }

    /// <summary>
    /// The dominant origin of a playlist's catch-up-source templates when it differs from the
    /// playlist's own origin, or null. Strict playback validation rejects cross-origin archive
    /// URLs channel-by-channel, so without this a cross-origin provider refreshes to an empty
    /// snapshot. Only a bare, parseable origin is ever recorded; anything else is left to the
    /// refresh's rejection log.
    /// </summary>
    private static string? DominantArchiveOrigin(
        IReadOnlyDictionary<string, PlaylistMappingEntry> entries,
        Uri playlist)
    {
        var dominant = entries.Values
            .Select(entry => entry.ArchiveOrigin)
            .Where(origin => !string.IsNullOrWhiteSpace(origin))
            .Cast<string>()
            .GroupBy(origin => origin, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count())
            .FirstOrDefault();
        if (dominant is null
            || !SourceAddress.TryParse(dominant.Key, out var archive)
            || SourceAddress.SameOrigin(archive, playlist))
        {
            return null;
        }

        return dominant.Key;
    }

    /// <summary>
    /// Matches playlist entries to indexed Live TV channels: by Jellyfin 12.4's external ID
    /// (m3u_ + tuner URL hash + stream URL hash), by the absolutized stream URL, and finally
    /// through Jellyfin's tuner channel cache (tvg-id → external ID). Mapping rows keep the
    /// first match and count duplicates instead of dropping the entry.
    /// </summary>
    private static MatchStats MatchChannels(
        IReadOnlyDictionary<string, PlaylistMappingEntry> entries,
        Uri playlistAddress,
        string prefix,
        ILookup<string, Guid> channelsByExternalId,
        IReadOnlyDictionary<string, string> cachedExternalIds,
        IReadOnlyDictionary<string, string> guideOverrides)
    {
        var mappings = new List<CatchupChannelMapping>();
        var direct = 0;
        var cached = 0;
        var duplicates = 0;
        foreach (var (tvgId, entry) in entries)
        {
            var externalId = prefix + entry.StreamUrl.GetMD5().ToString("N", CultureInfo.InvariantCulture);
            var matches = channelsByExternalId[externalId].Take(2).ToArray();
            if (matches.Length == 0 && Uri.TryCreate(playlistAddress, entry.StreamUrl, out var absolute))
            {
                externalId = prefix + absolute.AbsoluteUri.GetMD5().ToString("N", CultureInfo.InvariantCulture);
                matches = channelsByExternalId[externalId].Take(2).ToArray();
            }

            var viaCache = false;
            if (matches.Length == 0 && cachedExternalIds.TryGetValue(tvgId, out var cachedId))
            {
                var byCache = channelsByExternalId[cachedId].Take(2).ToArray();
                if (byCache.Length > 0)
                {
                    matches = byCache;
                    externalId = cachedId;
                    viaCache = true;
                }
            }

            if (matches.Length == 0)
            {
                continue;
            }

            if (viaCache)
            {
                cached++;
            }
            else
            {
                direct++;
            }

            if (matches.Length > 1)
            {
                duplicates++;
            }

            if (!guideOverrides.TryGetValue(externalId, out var guideId))
            {
                guideOverrides.TryGetValue(tvgId, out guideId);
            }

            mappings.Add(new CatchupChannelMapping { TvgId = tvgId, ChannelId = matches[0], GuideChannelId = guideId });
        }

        return new MatchStats(mappings.ToArray(), direct, cached, duplicates);
    }

    private static string Describe(Exception failure) => failure switch
    {
        HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
        TaskCanceledException => "timed out",
        _ => failure.GetType().Name
    };

    private static async Task<string> FetchPlaylistAsync(HttpClient client, Uri address, string? userAgent, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        if (!string.IsNullOrWhiteSpace(userAgent))
        {
            request.Headers.UserAgent.TryParseAdd(userAgent);
        }

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(8 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
    }

    private async Task<IReadOnlyDictionary<string, string>> ReadCachedChannelIdsAsync(string tunerId, CancellationToken cancellationToken)
    {
        var cache = await ReadCachedChannelsAsync(tunerId, cancellationToken).ConfigureAwait(false);
        var externalIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in cache)
        {
            externalIds[group.Key] = group.First().Id;
        }

        return externalIds;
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

    private sealed record MatchStats(CatchupChannelMapping[] Mappings, int Direct, int Cached, int Duplicates)
    {
        public int Mapped => Direct + Cached;
    }

    private sealed record CachedTunerChannel(string Id, string TunerChannelId, string TunerHostId);
}
