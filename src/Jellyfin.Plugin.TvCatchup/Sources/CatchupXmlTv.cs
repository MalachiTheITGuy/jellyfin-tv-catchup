using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Jellyfin.Plugin.TvCatchup.Sources;

internal static class CatchupXmlTv
{
    private static readonly string[] TimeFormats =
    [
        "yyyyMMddHHmmss zzz", "yyyyMMddHHmm zzz", "yyyyMMddHHmmss", "yyyyMMddHHmm"
    ];

    public static async Task<XmlTvReadResult> ReadAsync(
        Stream stream,
        IReadOnlySet<string> channelIds,
        CancellationToken cancellationToken)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            MaxCharactersInDocument = 64 * 1024 * 1024
        });
        var document = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken);
        if (document.Root is not { Name.LocalName: "tv" } root)
        {
            throw new InvalidDataException("The guide has no XMLTV root element.");
        }

        var programmes = new List<XmlTvProgramme>();
        var offeredIds = new List<string>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var ns = root.Name.Namespace;
        foreach (var element in root.Elements(ns + "channel"))
        {
            if ((string?)element.Attribute("id") is { Length: > 0 } id && seenIds.Add(id))
            {
                offeredIds.Add(id);
            }
        }

        foreach (var element in root.Elements(ns + "programme"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = (string?)element.Attribute("channel");
            if (id is not null && seenIds.Add(id))
            {
                offeredIds.Add(id);
            }

            var name = element.Element(ns + "title")?.Value.Trim();
            if (id is null || !channelIds.Contains(id) || string.IsNullOrEmpty(name)
                || !TryReadTime((string?)element.Attribute("start"), out var start)
                || !TryReadTime((string?)element.Attribute("stop"), out var end)
                || end <= start)
            {
                continue;
            }

            programmes.Add(new XmlTvProgramme(id, name, element.Element(ns + "desc")?.Value.Trim(), start, end));
        }

        return new XmlTvReadResult(programmes, offeredIds);
    }

    private static bool TryReadTime(string? text, out DateTimeOffset time)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            text = text.Trim();
            // XMLTV uses ±HHMM. DateTimeOffset uses ±HH:MM.
            if (text.Length >= 5 && text[^5] is '+' or '-')
            {
                text = text.Insert(text.Length - 2, ":");
            }

            if (DateTimeOffset.TryParseExact(text, TimeFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time))
            {
                return true;
            }
        }

        time = default;
        return false;
    }
}

/// <summary>
/// Parsed programmes plus every channel id the document actually offers, so a refresh can say
/// which ids the guide has when none of them match the mapped tvg-ids.
/// </summary>
internal sealed record XmlTvReadResult(
    IReadOnlyList<XmlTvProgramme> Programmes,
    IReadOnlyList<string> ChannelIds);

internal sealed record XmlTvProgramme(
    string ChannelId,
    string Name,
    string? Overview,
    DateTimeOffset Start,
    DateTimeOffset End);
