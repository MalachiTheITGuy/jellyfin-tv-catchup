namespace Jellyfin.Plugin.TvCatchup.Sources;

/// <summary>
/// Response of the settings-page auto-detect: the sources discovery would configure plus the
/// human-readable steps behind the result, so a failed detection names the exact gate that
/// found nothing (no tuner, no guide, fetch error, parse error, no channel matches).
/// </summary>
public sealed record CatchupDetectionResult(CatchupSourceConfiguration[] Sources, string[] Diagnostics);
