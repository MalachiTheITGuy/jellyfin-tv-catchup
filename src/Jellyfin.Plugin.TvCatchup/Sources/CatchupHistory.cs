using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvCatchup.Sources;

public sealed class CatchupHistory(
    IApplicationPaths paths,
    IHttpClientFactory clients,
    TimeProvider clock,
    ILogger<CatchupHistory> logger) : IDisposable
{
    public const string HttpClientName = "CatchupSources";

    private const int MaxPlaylistBytes = 8 * 1024 * 1024;

    private readonly SemaphoreSlim _refreshLock = new(1);
    private readonly ConcurrentDictionary<string, SourceSnapshot> _snapshots = new();

    private CatchupConfiguration _detectedSources = new();

    internal void UseDetectedSources(CatchupConfiguration configuration) =>
        Volatile.Write(ref _detectedSources, configuration);

    internal CatchupConfiguration GetEffectiveConfiguration(CatchupConfiguration configuration) =>
        configuration.Sources.Length > 0 ? configuration : Volatile.Read(ref _detectedSources);

    public async Task RefreshAsync(CatchupConfiguration configuration, CancellationToken cancellationToken)
    {
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            using var client = clients.CreateClient(HttpClientName);
            var effective = GetEffectiveConfiguration(configuration);
            var drops = new List<string>();
            var sources = CatchupSources.Read(effective, drops.Add).ToArray();
            foreach (var reason in drops)
            {
                logger.LogWarning("Catch-up refresh skipped {Reason}", reason);
            }

            if (sources.Length == 0)
            {
                if (drops.Count > 0)
                {
                    logger.LogWarning(
                        "Catch-up refresh: none of the {Configured} configured sources are readable ({Dropped} skipped — see the warnings above)",
                        effective.Sources.Length,
                        drops.Count);
                }
                else
                {
                    logger.LogDebug("Catch-up refresh: no catch-up sources are configured yet");
                }
            }

            foreach (var source in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    var previous = GetSnapshot(source);
                    var next = await FetchSnapshotAsync(client, source, previous, timeout.Token);
                    await SaveSnapshotAsync(source, next, cancellationToken);
                }
                catch (Exception failure) when (
                    !cancellationToken.IsCancellationRequested
                    && failure is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or XmlException or OperationCanceledException)
                {
                    if (failure is XmlException xml)
                    {
                        logger.LogWarning("Catch-up XMLTV could not be parsed at line {Line}, column {Column}.", xml.LineNumber, xml.LinePosition);
                    }
                    else
                    {
                        logger.LogWarning("Catch-up refresh failed for one configured source ({ErrorType}).", failure.GetType().Name);
                    }
                    await RemoveExpiredAsync(source, cancellationToken);
                }
            }
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public IReadOnlyList<CatchupProgramme> GetProgrammes(
        CatchupConfiguration configuration,
        IReadOnlySet<Guid> channelIds,
        DateTimeOffset start,
        DateTimeOffset end) =>
        ReadAvailable(configuration)
            .Where(programme => channelIds.Contains(programme.ChannelId) && programme.End > start && programme.Start < end)
            .OrderBy(programme => programme.Start)
            .ThenBy(programme => programme.ChannelId)
            .ToArray();

    public CatchupProgramme? GetProgramme(CatchupConfiguration configuration, Guid id)
    {
        var now = clock.GetUtcNow();
        foreach (var source in CatchupSources.Read(GetEffectiveConfiguration(configuration)))
        {
            if (GetSnapshot(source).ById.TryGetValue(id, out var programme)
                && programme.End <= now && IsRetained(programme, now))
            {
                return programme;
            }
        }

        return null;
    }

    public DateTimeOffset? GetWindowStart(CatchupConfiguration configuration, IReadOnlySet<Guid>? channelIds = null) =>
        ReadAvailable(configuration)
            .Where(programme => channelIds is null || channelIds.Contains(programme.ChannelId))
            .Min(programme => (DateTimeOffset?)programme.Start);

    public void Dispose() => _refreshLock.Dispose();

    private IEnumerable<CatchupProgramme> ReadAvailable(CatchupConfiguration configuration)
    {
        var now = clock.GetUtcNow();
        foreach (var source in CatchupSources.Read(GetEffectiveConfiguration(configuration)))
        {
            foreach (var programme in GetSnapshot(source).Programmes)
            {
                if (programme.End <= now && IsRetained(programme, now))
                {
                    yield return programme;
                }
            }
        }
    }

    private async Task<SourceSnapshot> FetchSnapshotAsync(
        HttpClient client,
        ConfiguredSource source,
        SourceSnapshot previous,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, source.Playlist);
        if (!string.IsNullOrWhiteSpace(source.PlaylistUserAgent))
        {
            request.Headers.UserAgent.TryParseAdd(source.PlaylistUserAgent);
        }

        using var playlistResponse = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        EnsureFullResponse(playlistResponse);
        await playlistResponse.Content.LoadIntoBufferAsync(MaxPlaylistBytes, cancellationToken);
        var rejections = new Dictionary<string, int>(StringComparer.Ordinal);
        var playlist = CatchupPlaylist.Read(
            await playlistResponse.Content.ReadAsStringAsync(cancellationToken),
            source.Playlist,
            source.ArchiveOrigin,
            reason => rejections[reason] = rejections.GetValueOrDefault(reason) + 1);
        var mappedChannels = source.Mappings.Keys.Where(playlist.ContainsKey).ToHashSet(StringComparer.Ordinal);
        if (mappedChannels.Count == 0)
        {
            // The single most important diagnostic in the refresh: mappings exist but the strict
            // reader accepted none of them, which yields an empty snapshot and a mirror that
            // never fires. Name the rejection reasons so the fix is visible without a debugger.
            var breakdown = rejections.Count > 0
                ? string.Join(", ", rejections.OrderByDescending(pair => pair.Value).Select(pair => $"{pair.Key}={pair.Value}"))
                : "the playlist's tvg-ids do not contain any mapped tvg-id";
            logger.LogWarning(
                "Catch-up refresh {Source}: the playlist reader accepted 0 of {Mapped} mapped channels ({Breakdown})",
                source.Id,
                source.Mappings.Count,
                breakdown);
        }

        using var guideResponse = await client.GetAsync(source.Guide, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        EnsureFullResponse(guideResponse);
        await using var guideStream = await guideResponse.Content.ReadAsStreamAsync(cancellationToken);
        var guideMappings = mappedChannels.ToLookup(id => source.GuideIds.GetValueOrDefault(id, id), StringComparer.OrdinalIgnoreCase);
        var guideIds = guideMappings.Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var extension = Path.GetExtension(source.Guide.AbsolutePath);
        var gzip = extension.Equals(".gz", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".gzip", StringComparison.OrdinalIgnoreCase)
            || guideResponse.Content.Headers.ContentEncoding.Contains("gzip", StringComparer.OrdinalIgnoreCase)
            || guideResponse.Content.Headers.ContentType?.MediaType is "application/gzip" or "application/x-gzip";
        await using var decompressed = gzip ? new GZipStream(guideStream, CompressionMode.Decompress, leaveOpen: true) : null;
        var read = await CatchupXmlTv.ReadAsync(decompressed ?? guideStream, guideIds, cancellationToken);
        var entries = read.Programmes;
        if (entries.Count == 0 && mappedChannels.Count > 0)
        {
            // Mappings exist and the playlist parsed, but no XMLTV channel id matched: the
            // guide and the playlist disagree on channel ids (set a guide channel id per row
            // in the settings, or point the guide at the matching provider feed). The offered
            // ids are exactly what such an override would have to name.
            logger.LogWarning(
                "Catch-up refresh {Source}: the guide matched 0 of {Mapped} mapped channels (expected ids like {Expected}; the XMLTV offers {Offered} channel ids such as {Actual})",
                source.Id,
                mappedChannels.Count,
                string.Join(", ", guideIds.Take(3)),
                read.ChannelIds.Count,
                read.ChannelIds.Count == 0 ? "none" : string.Join(", ", read.ChannelIds.Take(3)));
        }

        var now = clock.GetUtcNow();
        var channels = mappedChannels.ToDictionary(tvgId => source.Mappings[tvgId], tvgId => playlist[tvgId]);
        var programmes = new Dictionary<Guid, CatchupProgramme>();
        foreach (var existing in previous.Programmes)
        {
            if (channels.TryGetValue(existing.ChannelId, out var channel))
            {
                var updated = existing with { SourceTemplate = channel.SourceTemplate, CatchupDays = channel.CatchupDays };
                if (IsRetained(updated, now))
                {
                    programmes.Add(updated.Id, updated);
                }
            }
        }

        foreach (var entry in entries)
        {
            foreach (var tvgId in guideMappings[entry.ChannelId])
            {
                var channelId = source.Mappings[tvgId];
                var channel = channels[channelId];
                var id = CatchupSources.GetProgrammeId(source.Id, tvgId, entry.Start);
                var programme = new CatchupProgramme(id, channelId, entry.Name, entry.Overview, entry.Start, entry.End,
                    channel.SourceTemplate, channel.CatchupDays);
                if (IsRetained(programme, now) && programme.Start <= now.AddDays(1))
                {
                    programmes[id] = programme;
                }
            }
        }

        var rejectionNote = rejections.Count == 0
            ? string.Empty
            : " (playlist rejections: " + string.Join(", ", rejections.OrderByDescending(pair => pair.Value).Select(pair => $"{pair.Key}={pair.Value}")) + ")";
        logger.LogInformation(
            "Catch-up refresh {Source}: {Mapped} mapped channels, {Guide} guide programmes, {Retained} snapshot programmes{Rejections}",
            source.Id,
            mappedChannels.Count,
            entries.Count,
            programmes.Count,
            rejectionNote);
        return new SourceSnapshot(source.Fingerprint, programmes.Values.ToArray());
    }

    private static void EnsureFullResponse(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new HttpRequestException("The source did not return a full document.");
        }
    }

    private static bool IsRetained(CatchupProgramme programme, DateTimeOffset now) =>
        now - programme.Start <= TimeSpan.FromDays(programme.CatchupDays);

    private SourceSnapshot GetSnapshot(ConfiguredSource source)
    {
        var snapshot = _snapshots.GetOrAdd(source.Key, _ => LoadSnapshot(source));
        return snapshot.Fingerprint == source.Fingerprint ? snapshot : new SourceSnapshot(source.Fingerprint, []);
    }

    private SourceSnapshot LoadSnapshot(ConfiguredSource source)
    {
        try
        {
            using var stream = File.OpenRead(GetSnapshotPath(source));
            return JsonSerializer.Deserialize<SourceSnapshot>(stream) ?? new SourceSnapshot(source.Fingerprint, []);
        }
        catch (Exception failure) when (failure is FileNotFoundException or DirectoryNotFoundException)
        {
            return new SourceSnapshot(source.Fingerprint, []);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            logger.LogWarning("Cannot read IPTV catch-up history ({ErrorType}).", failure.GetType().Name);
            return new SourceSnapshot(source.Fingerprint, []);
        }
    }

    private async Task RemoveExpiredAsync(ConfiguredSource source, CancellationToken cancellationToken)
    {
        var previous = GetSnapshot(source);
        var now = clock.GetUtcNow();
        var programmes = previous.Programmes.Where(programme => IsRetained(programme, now)).ToArray();
        if (programmes.Length == previous.Programmes.Length)
        {
            return;
        }

        try
        {
            await SaveSnapshotAsync(source, new SourceSnapshot(source.Fingerprint, programmes), cancellationToken);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Cannot remove expired IPTV catch-up history ({ErrorType}).", failure.GetType().Name);
        }
    }

    private async Task SaveSnapshotAsync(ConfiguredSource source, SourceSnapshot snapshot, CancellationToken cancellationToken)
    {
        var destination = GetSnapshotPath(source);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using (var stream = new FileStream(temporary, options))
            {
                await JsonSerializer.SerializeAsync(stream, snapshot, cancellationToken: cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
            _snapshots[source.Key] = snapshot;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private string GetSnapshotPath(ConfiguredSource source) =>
        Path.Combine(paths.DataPath, "iptv-catchup", source.Key + ".json");

    private sealed record SourceSnapshot(string Fingerprint, CatchupProgramme[] Programmes)
    {
        [JsonIgnore]
        public FrozenDictionary<Guid, CatchupProgramme> ById { get; } = Programmes.ToFrozenDictionary(programme => programme.Id);
    }
}
