#if NATIVE_DVR
using MediaBrowser.Controller.LiveTv;

namespace Jellyfin.Plugin.TvCatchup.Recordings;

public sealed class CatchupRecordingState(IEnumerable<ILiveTvService> services) : IProgrammeRecordingState
{
    public string? GetState(Guid programmeId) => services.OfType<IArchiveDvr>().FirstOrDefault()
        ?.GetArchiveTimer(new ArchiveRecording(CatchupRecordingProvider.ProviderKey, programmeId))?.Status.ToString();
}
#endif
