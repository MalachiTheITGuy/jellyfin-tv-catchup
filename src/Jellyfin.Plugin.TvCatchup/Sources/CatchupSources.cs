using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.TvCatchup.Sources;

internal static class CatchupSources
{
    public static IEnumerable<ConfiguredSource> Read(CatchupConfiguration configuration)
    {
        var sources = configuration.Sources
            .Where(source => !string.IsNullOrWhiteSpace(source.Id))
            .GroupBy(source => source.Id, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .Select(group => group.Single())
            .ToArray();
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
                continue;
            }

            var origin = playlist;
            if (!string.IsNullOrWhiteSpace(source.ArchiveOrigin))
            {
                if (!SourceAddress.TryParse(source.ArchiveOrigin, out var explicitOrigin)
                    || explicitOrigin.AbsolutePath != "/" || explicitOrigin.Query.Length != 0)
                {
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
