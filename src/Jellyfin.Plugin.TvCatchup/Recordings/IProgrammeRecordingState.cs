namespace Jellyfin.Plugin.TvCatchup.Recordings;

/// <summary>Reports the DVR state of a catch-up programme for hub listings.</summary>
public interface IProgrammeRecordingState
{
    /// <summary>Gets the state of the recording job or timer for a programme.</summary>
    /// <param name="programmeId">The stable programme identifier.</param>
    /// <returns>The state name, or null when no recording exists for the programme.</returns>
    string? GetState(Guid programmeId);
}
