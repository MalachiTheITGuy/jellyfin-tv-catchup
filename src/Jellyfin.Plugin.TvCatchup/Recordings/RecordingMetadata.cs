using System.Globalization;
using System.Xml.Linq;

namespace Jellyfin.Plugin.TvCatchup.Recordings;

/// <summary>Writes the sidecar NFO used for both mirrored entries and retained downloads.</summary>
internal static class RecordingMetadata
{
    public static async Task WriteNfoAsync(
        string mediaFile,
        string title,
        string studio,
        DateTimeOffset premiere,
        string? plot,
        CancellationToken token)
    {
        var metadata = new XDocument(new XElement("movie",
            new XElement("title", title),
            new XElement("studio", studio),
            new XElement("premiered", premiere.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            new XElement("plot", plot),
            new XElement("lockdata", "true")));
        await using var nfo = File.Create(Path.ChangeExtension(mediaFile, ".nfo"));
        await metadata.SaveAsync(nfo, SaveOptions.None, token).ConfigureAwait(false);
    }
}
