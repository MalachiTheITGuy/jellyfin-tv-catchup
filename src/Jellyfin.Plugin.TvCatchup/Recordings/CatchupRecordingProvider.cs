#if NATIVE_DVR
using Jellyfin.Plugin.TvCatchup.Sources;
using MediaBrowser.Controller.LiveTv;

namespace Jellyfin.Plugin.TvCatchup.Recordings;

public sealed class CatchupRecordingProvider(
    CatchupHistory history,
    CatchupUrlResolver resolver,
    IHttpClientFactory clients) : IArchiveRecordingProvider
{
    internal const string ProviderKey = "iptv-catchup";

    public string Key => ProviderKey;

    public async Task<HttpResponseMessage?> OpenAsync(TimerInfo timer, CancellationToken cancellationToken)
    {
        if (Plugin.Instance is not { } plugin
            || history.GetProgramme(plugin.Configuration, timer.Archive.ProgrammeId) is not { } programme
            || programme.Start.UtcDateTime != timer.StartDate || programme.End.UtcDateTime != timer.EndDate
            || resolver.Resolve(programme.SourceTemplate, programme.CatchupDays, programme.Start, programme.End) is not { } source)
        {
            return null;
        }

        using var client = clients.CreateClient(CatchupHistory.HttpClientName);
        return await client.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }
}
#endif
