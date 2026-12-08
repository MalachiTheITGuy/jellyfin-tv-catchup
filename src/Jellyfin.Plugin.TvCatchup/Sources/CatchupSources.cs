using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.TvCatchup.Sources;

internal static class CatchupSources
{
    /// <param name="configuration">The saved settings to read.</param>
    /// <param name="dropped">Optional sink that receives one human-readable reason for every
    /// source that was skipped. A source silently dropped here never refreshes and never
    /// mirrors, so every skip must be reportable.</param>
    public static IEnumerable<ConfiguredSource> Read(CatchupConfiguration configuration, Action<string>? dropped = null)
    {
        var groups = configuration.Sources
            .Where(source => !string.IsNullOrWhiteSpace(source.Id))
            .GroupBy(source => source.Id, StringComparer.Ordinal)
            .ToArray();
        foreach (var duplicate in groups.Where(group => group.Count() > 1))
        {
            dropped?.Invoke(
                $"source \"{duplicate.Key}\": the id appears {duplicate.Count()} times in settings — every copy was skipped");
        }

        var sources = groups.Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
        var uniqueChannelIds = sources.SelectMany(source => source.ChannelMappings)
            .Where(mapping => mapping.ChannelId != Guid.Empty && !string.IsNullOrWhiteSpace(mapping.TvgId))
            .GroupBy(mapping => mapping.ChannelId)
            .Where(group => group.Count() == 1)
            .Select(group => group.Key)
            .ToHashSet();

        foreach (var source in sources)
        {
            if (!SourceAddress.TryParse(source.PlaylistUrl, out var playlist)
                || !SourceAddress.TryParse(source.GuideUrl, out var guide))
            {
                dropped?.Invoke(
                    $"source \"{source.Id}\": the playlist or guide URL is not a plain HTTP(S) URL without credentials");
                continue;
            }

            var origin = playlist;
            if (!string.IsNullOrWhiteSpace(source.ArchiveOrigin))
            {
                if (!SourceAddress.TryParse(source.ArchiveOrigin, out var explicitOrigin)
                    || explicitOrigin.AbsolutePath != "/" || explicitOrigin.Query.Length != 0)
                {
                    dropped?.Invoke(
                        $"source \"{source.Id}\": the archive origin \"{source.ArchiveOrigin}\" must be a bare origin such as https://host:port (no path or query)");
                    continue;
                }

                origin = explicitOrigin;
            }

            var channelMappings = source.ChannelMappings.Where(mapping => !string.IsNullOrWhiteSpace(mapping.TvgId))
                .GroupBy(mapping => mapping.TvgId, StringComparer.Ordinal)
                .Where(group => group.Count() == 1)
                .Select(group => group.Single())
                .Where(mapping => uniqueChannelIds.Contains(mapping.ChannelId))
                .OrderBy(mapping => mapping.TvgId, StringComparer.Ordinal)
                .ToArray();
            if (channelMappings.Length == 0)
            {
                dropped?.Invoke(
                    $"source \"{source.Id}\": no usable channel mappings remain (empty rows, duplicate tvg-ids, or one Jellyfin channel mapped from several rows)");
                continue;
            }

            var mappings = channelMappings.ToDictionary(mapping => mapping.TvgId, mapping => mapping.ChannelId, StringComparer.Ordinal);
            var guideIds = channelMappings.Where(mapping => !string.IsNullOrWhiteSpace(mapping.GuideChannelId))
                .ToDictionary(mapping => mapping.TvgId, mapping => mapping.GuideChannelId!, StringComparer.Ordinal);
            var key = Hash(source.Id);
            var fingerprint = Hash(JsonSerializer.Serialize(new
            {
                Playlist = playlist.AbsoluteUri,
                Guide = guide.AbsoluteUri,
                ArchiveOrigin = origin.GetLeftPart(UriPartial.Authority),
                Mappings = mappings
            }));
            if (guideIds.Count > 0)
            {
                fingerprint = Hash(fingerprint + JsonSerializer.Serialize(guideIds));
            }

            yield return new ConfiguredSource(source.Id, key, fingerprint, playlist, source.PlaylistUserAgent, guide, origin, mappings, guideIds);
        }
    }

    public static Guid GetProgrammeId(string sourceId, string tvgId, DateTimeOffset start)
    {
        var input = JsonSerializer.Serialize(new { Source = sourceId, Channel = tvgId, Start = start.ToUnixTimeSeconds() });
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static string Hash(string input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
}

internal sealed record ConfiguredSource(
    string Id,
    string Key,
    string Fingerprint,
    Uri Playlist,
    string? PlaylistUserAgent,
    Uri Guide,
    Uri ArchiveOrigin,
    IReadOnlyDictionary<string, Guid> Mappings,
    IReadOnlyDictionary<string, string> GuideIds);
