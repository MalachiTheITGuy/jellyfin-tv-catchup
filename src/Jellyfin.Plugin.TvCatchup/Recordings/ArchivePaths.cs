using System.Globalization;
using Jellyfin.Plugin.TvCatchup.Sources;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.LiveTv;

namespace Jellyfin.Plugin.TvCatchup.Recordings;

/// <summary>
/// Recording folder naming shared by retained downloads and the automatic catch-up mirror, so a
/// full download and its mirrored .strm entry land in the same deterministic folder.
/// </summary>
public static class ArchivePaths
{
    /// <summary>Resolves the Live TV recordings root, including the built-in default.</summary>
    public static string GetRoot(IConfigurationManager configuration)
    {
        var options = configuration.GetConfiguration<LiveTvOptions>("livetv");
        return string.IsNullOrWhiteSpace(options.RecordingPath)
            ? Path.Combine(configuration.CommonApplicationPaths.DataPath, "livetv", "recordings")
            : options.RecordingPath;
    }

    /// <summary>The folder a programme's recording lives in, identical for mirror and download.</summary>
    public static string GetFolder(string root, CatchupProgramme programme) =>
        Path.Combine(root, FolderName(programme));

    public static string FolderName(CatchupProgramme programme)
    {
        var time = programme.Start.ToString("yyyy-MM-dd HH-mm-ss 'UTC'", CultureInfo.InvariantCulture);
        return $"Archive {time} {programme.Id:N}";
    }

    /// <summary>Recognises an archive folder created by this plugin and yields its programme ID.</summary>
    public static bool TryParse(string directory, out Guid programmeId)
    {
        programmeId = default;
        var name = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!name.StartsWith("Archive ", StringComparison.Ordinal))
        {
            return false;
        }

        var separator = name.LastIndexOf(' ');
        return separator > "Archive ".Length
            && Guid.TryParseExact(name[(separator + 1)..], "N", out programmeId)
            && programmeId != Guid.Empty;
    }
}
