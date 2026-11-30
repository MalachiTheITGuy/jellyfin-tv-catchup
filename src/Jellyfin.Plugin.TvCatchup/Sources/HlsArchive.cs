using System.Globalization;

namespace Jellyfin.Plugin.TvCatchup.Sources;

internal static class HlsArchive
{
    public static bool IsPlaylist(Uri source) => source.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

    public static async Task<TimeSpan> DownloadAsync(HttpClient client, Uri source, DateTimeOffset start,
        DateTimeOffset end, string destination, CancellationToken cancellationToken, Action<int>? progress = null)
    {
        using var response = await client.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(8 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
        var manifest = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var segments = SelectSegments(manifest, source, start, end);
        await using var output = File.Create(destination);
        for (var index = 0; index < segments.Count; index++)
        {
            using var segment = await client.GetAsync(segments[index].Address, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            segment.EnsureSuccessStatusCode();
            await segment.Content.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            progress?.Invoke(Math.Min(99, (index + 1) * 100 / segments.Count));
        }

        return start > segments[0].Start ? start - segments[0].Start : TimeSpan.Zero;
    }

    private static List<Segment> SelectSegments(string manifest, Uri source, DateTimeOffset start, DateTimeOffset end)
    {
        using var lines = new StringReader(manifest);
        if (lines.ReadLine()?.TrimStart('\uFEFF') != "#EXTM3U")
        {
            throw new HlsArchiveException("The provider response is not an HLS playlist.");
        }

        var selected = new List<Segment>();
        DateTimeOffset? firstSegmentStart = null;
        DateTimeOffset? lastSegmentEnd = null;
        DateTimeOffset? position = null;
        double duration = 0;
        while (lines.ReadLine() is { } raw)
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal)
                || line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal)
                || line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal)
                || line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                throw new HlsArchiveException("The provider playlist uses an unsupported HLS format (encryption, byte ranges, initialization segments, or variants).");
            }

            const string dateTag = "#EXT-X-PROGRAM-DATE-TIME:";
            if (line.StartsWith(dateTag, StringComparison.Ordinal))
            {
                position = DateTimeOffset.TryParse(line.AsSpan(dateTag.Length), CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date) ? date : null;
            }
            else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var seconds = line.AsSpan(8);
                var delimiter = seconds.IndexOf(',');
                if (delimiter >= 0)
                {
                    seconds = seconds[..delimiter];
                }

                _ = double.TryParse(seconds, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out duration);
            }
            else if (line.Length > 0 && line[0] != '#' && position is { } segmentStart && duration is > 0 and <= 300)
            {
                var segmentEnd = segmentStart.AddSeconds(duration);
                firstSegmentStart ??= segmentStart;
                lastSegmentEnd = segmentEnd;
                position = segmentEnd;
                var segmentDuration = duration;
                duration = 0;
                if (segmentEnd <= start || segmentStart >= end)
                {
                    continue;
                }

                var previousEnd = selected.Count == 0 ? start : selected[^1].End;
                // Timeshift providers can start at the first segment boundary after the requested time.
                var allowedGap = selected.Count == 0 ? Math.Clamp(segmentDuration, 1, 10) : 1;
                if ((segmentStart - previousEnd).TotalSeconds > allowedGap)
                {
                    throw new HlsArchiveException(FormattableString.Invariant(
                        $"HLS has a gap in the requested programme between {previousEnd:O} and {segmentStart:O}."));
                }

                if (!Uri.TryCreate(source, line, out var address)
                    || !SourceAddress.TryParse(address.AbsoluteUri, out address)
                    || !SourceAddress.SameOrigin(source, address)
                    || !address.AbsolutePath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
                {
                    throw new HlsArchiveException("HLS has a segment URL outside the supported origin or MPEG-TS format.");
                }

                selected.Add(new Segment(address, segmentStart, segmentEnd));
            }
        }

        if (firstSegmentStart is null)
        {
            throw new HlsArchiveException("HLS has no segments with usable programme timestamps.");
        }

        if (selected.Count == 0 || (end - selected[^1].End).TotalSeconds > 1)
        {
            throw new HlsArchiveException(FormattableString.Invariant(
                $"HLS covers {firstSegmentStart:O} through {lastSegmentEnd:O}, requested {start:O} through {end:O}."));
        }

        return selected;
    }

    private sealed record Segment(Uri Address, DateTimeOffset Start, DateTimeOffset End);
}

// Messages must contain only fixed text and timestamps, since they are logged.
internal sealed class HlsArchiveException(string message) : IOException(message);
