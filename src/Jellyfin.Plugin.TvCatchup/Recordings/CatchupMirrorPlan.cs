using Jellyfin.Plugin.TvCatchup.Sources;

namespace Jellyfin.Plugin.TvCatchup.Recordings;

/// <summary>Filesystem state of one archive folder under the recordings root.</summary>
public sealed record MirrorFolder(Guid ProgrammeId, string Directory, bool HasVideo, bool HasStrm);

/// <summary>
/// Decisions for one mirror sweep: programmes that need a .strm entry, mirrored folders whose
/// programme left the catch-up window, and stray .strm files sitting next to a retained download.
/// </summary>
public sealed record MirrorPlan(
    IReadOnlyList<CatchupProgramme> Create,
    IReadOnlyList<string> Expire,
    IReadOnlyList<string> DropStrm);

/// <summary>
/// Pure planner for the catch-up mirror. A folder is kept while its programme is still playable
/// (live set) or while it holds a full download (HasVideo); only pure .strm entries outside the
/// window are removed, because the provider no longer serves their stream.
/// </summary>
public static class CatchupMirrorPlan
{
    public static MirrorPlan Plan(
        IReadOnlyCollection<CatchupProgramme> live,
        IReadOnlyCollection<MirrorFolder> existing)
    {
        var liveIds = live.Select(programme => programme.Id).ToHashSet();
        var folders = existing
            .GroupBy(folder => folder.ProgrammeId)
            .ToDictionary(group => group.Key, group => group.First());

        var create = live
            .Where(programme => !folders.TryGetValue(programme.Id, out var folder)
                || !folder.HasVideo)
            .ToArray();

        var expire = folders.Values
            .Where(folder => folder.HasStrm && !folder.HasVideo && !liveIds.Contains(folder.ProgrammeId))
            .Select(folder => folder.Directory)
            .ToArray();

        var dropStrm = folders.Values
            .Where(folder => folder.HasVideo && folder.HasStrm)
            .Select(folder => folder.Directory)
            .ToArray();

        return new MirrorPlan(create, expire, dropStrm);
    }
}
