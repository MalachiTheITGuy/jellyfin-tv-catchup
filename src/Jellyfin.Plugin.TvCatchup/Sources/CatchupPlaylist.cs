using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.TvCatchup.Sources;

internal static partial class CatchupPlaylist
{
    public static Dictionary<string, PlaylistChannel> Read(string playlist, Uri playlistAddress, Uri archiveOrigin, Action<string>? skipped = null)
    {
        using var lines = new StringReader(playlist);
        if (lines.ReadLine() is not { } header ||
            !header.TrimStart('\uFEFF').StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The source is not an extended M3U playlist.");
        }

        var channels = new Dictionary<string, PlaylistChannel>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, string>? attributes = null;
        var hasChannel = false;
        while (lines.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                if (attributes is not null)
                {
                    throw new InvalidDataException("An M3U channel has no stream URL.");
                }

                attributes = ReadAttributes(line.AsSpan(8));
                continue;
            }

            if (attributes is null || string.IsNullOrWhiteSpace(line) || line[0] == '#')
            {
                continue;
            }

            AddChannel(attributes, line, playlistAddress, archiveOrigin, channels, seen, skipped);
            hasChannel = true;
            attributes = null;
        }

        if (!hasChannel || attributes is not null)
        {
            throw new InvalidDataException("The M3U playlist has no complete channel list.");
        }

        return channels;
    }

    private static void AddChannel(
        Dictionary<string, string> attributes,
        string streamUrl,
        Uri playlistAddress,
        Uri archiveOrigin,
        Dictionary<string, PlaylistChannel> channels,
        HashSet<string> seen,
        Action<string>? skipped)
    {
        if (!attributes.TryGetValue("tvg-id", out var id) || string.IsNullOrWhiteSpace(id))
        {
            skipped?.Invoke("missing-tvg-id");
            return;
        }

        if (!seen.Add(id))
        {
            channels.Remove(id);
            skipped?.Invoke("duplicate-tvg-id");
            return;
        }

        if (!attributes.ContainsKey("catchup") && attributes.TryGetValue("timeshift", out var shift))
        {
            if (!int.TryParse(shift, NumberStyles.None, CultureInfo.InvariantCulture, out var shiftDays)
                || shiftDays is <= 0 or > 365)
            {
                skipped?.Invoke("invalid-timeshift-days");
                return;
            }

            if (!Uri.TryCreate(playlistAddress, streamUrl, out var stream)
                || !SourceAddress.TryParse(stream.AbsoluteUri, out stream))
            {
                skipped?.Invoke("invalid-timeshift-stream-url");
                return;
            }

            if (!stream.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                skipped?.Invoke("non-hls-timeshift-stream");
                return;
            }

            var separator = stream.Query.Length == 0 ? "?" : "&";
            channels.Add(id, new PlaylistChannel(stream.AbsoluteUri + separator + "utc={utc}&lutc={now}", shiftDays, streamUrl));
            return;
        }

        if (!attributes.TryGetValue("catchup", out var mode))
        {
            skipped?.Invoke(attributes.ContainsKey("timeshift") || attributes.ContainsKey("tvg-rec") || attributes.ContainsKey("catchup-source")
                ? "other-archive-metadata" : "no-catchup-metadata");
            return;
        }

        if (!string.Equals(mode, "default", StringComparison.OrdinalIgnoreCase))
        {
            skipped?.Invoke("unsupported-catchup-mode");
            return;
        }

        if (!attributes.TryGetValue("catchup-days", out var daysValue)
            || !int.TryParse(daysValue, NumberStyles.None, CultureInfo.InvariantCulture, out var days)
            || days is <= 0 or > 365)
        {
            skipped?.Invoke("invalid-catchup-days");
            return;
        }

        if (!attributes.TryGetValue("catchup-source", out var template)
            || !TryGetProgrammeTemplateAddress(template, out var archiveAddress))
        {
            skipped?.Invoke("invalid-or-unsupported-catchup-source");
            return;
        }

        if (!SourceAddress.SameOrigin(archiveAddress, archiveOrigin))
        {
            skipped?.Invoke("archive-uses-different-origin");
            return;
        }

        channels.Add(id, new PlaylistChannel(template, days, streamUrl));
    }

    private static Dictionary<string, string> ReadAttributes(ReadOnlySpan<char> line)
    {
        var quoted = false;
        var length = 0;
        for (; length < line.Length; length++)
        {
            if (line[length] == '"')
            {
                quoted = !quoted;
            }
            else if (line[length] == ',' && !quoted)
            {
                break;
            }
        }

        if (quoted || length == line.Length)
        {
            throw new InvalidDataException("An M3U channel entry has no valid title delimiter.");
        }

        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in AttributePattern().Matches(line[..length].ToString()))
        {
            attributes.TryAdd(match.Groups["name"].Value, match.Groups["value"].Value);
        }

        return attributes;
    }

    private static bool TryGetProgrammeTemplateAddress(string template, [NotNullWhen(true)] out Uri? address)
    {
        address = null;
        if (!template.Contains("{utc}", StringComparison.Ordinal)
            || !template.Contains("{duration}", StringComparison.Ordinal))
        {
            return false;
        }

        var schemeEnd = template.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
        {
            return false;
        }

        var afterScheme = template.AsSpan(schemeEnd + 3);
        var pathStart = afterScheme.IndexOfAny('/', '?');
        if (pathStart < 0 || afterScheme[..pathStart].IndexOfAny('{', '}', '\\') >= 0)
        {
            return false;
        }

        var expanded = template.Replace("{utc}", "0", StringComparison.Ordinal)
            .Replace("{duration}", "60", StringComparison.Ordinal);
        return expanded.AsSpan().IndexOfAny('{', '}') < 0 && SourceAddress.TryParse(expanded, out address);
    }

    [GeneratedRegex("""
        (?:^|\s)(?<name>[\w-]+)\s*=\s*"(?<value>[^"]*)"
        """)]
    private static partial Regex AttributePattern();
}

internal sealed record PlaylistChannel(string SourceTemplate, int CatchupDays, string StreamUrl);
