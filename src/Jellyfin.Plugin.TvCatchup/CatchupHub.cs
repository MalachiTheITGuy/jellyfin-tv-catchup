using System.Text.Json.Serialization;
using Jellyfin.Plugin.TvCatchup.Sources;

namespace Jellyfin.Plugin.TvCatchup;

/// <summary>Builds the DVR hub page of completed catch-up programmes.</summary>
public static class CatchupHub
{
    public const int DefaultLimit = 200;
    public const int MaxLimit = 500;

    public static HubPage Select(
        IReadOnlyList<CatchupProgramme> programmes,
        Func<Guid, string> channelName,
        Func<Guid, string?> recordingState,
        DateTimeOffset? start,
        DateTimeOffset? end,
        string? search,
        int offset,
        int limit,
        bool canCatchup,
        bool canRecord)
    {
        IEnumerable<CatchupProgramme> query = programmes;
        if (start is { } from)
        {
            query = query.Where(programme => programme.End > from);
        }

        if (end is { } to)
        {
            query = query.Where(programme => programme.Start < to);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(programme => programme.Name.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        var filtered = query
            .OrderByDescending(programme => programme.Start)
            .ThenBy(programme => programme.ChannelId)
            .ToArray();
        var items = filtered.Skip(offset).Take(limit)
            .Select(programme => new HubProgramme(programme.Id, programme.ChannelId,
                channelName(programme.ChannelId), programme.Name, programme.Overview,
                programme.Start, programme.End, canCatchup, canRecord, recordingState(programme.Id)))
            .ToArray();
        return new HubPage(items, filtered.Length);
    }
}

public sealed record HubProgramme(
    [property: JsonPropertyName("Id")] Guid Id,
    [property: JsonPropertyName("ChannelId")] Guid ChannelId,
    [property: JsonPropertyName("ChannelName")] string ChannelName,
    [property: JsonPropertyName("Name")] string Name,
    [property: JsonPropertyName("Overview")] string? Overview,
    [property: JsonPropertyName("StartDate")] DateTimeOffset StartDate,
    [property: JsonPropertyName("EndDate")] DateTimeOffset EndDate,
    [property: JsonPropertyName("CanCatchup")] bool CanCatchup,
    [property: JsonPropertyName("CanRecordFromArchive")] bool CanRecordFromArchive,
    [property: JsonPropertyName("RecordingState")] string? RecordingState);

public sealed record HubPage(
    [property: JsonPropertyName("Items")] IReadOnlyList<HubProgramme> Items,
    [property: JsonPropertyName("TotalCount")] int TotalCount);
