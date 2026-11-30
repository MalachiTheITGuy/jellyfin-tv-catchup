namespace Jellyfin.Plugin.TvCatchup.Sources;

public sealed record CatchupProgramme(
    Guid Id,
    Guid ChannelId,
    string Name,
    string? Overview,
    DateTimeOffset Start,
    DateTimeOffset End,
    string SourceTemplate,
    int CatchupDays);
