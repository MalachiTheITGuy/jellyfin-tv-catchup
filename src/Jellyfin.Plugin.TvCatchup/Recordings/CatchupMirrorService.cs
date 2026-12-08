using Jellyfin.Plugin.TvCatchup.Sources;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvCatchup.Recordings;

/// <summary>
/// Mirrors every completed catch-up programme into the DVR recordings folder as a .strm entry
/// pointing at the provider's archive URL. Jellyfin plays the entry straight from the channel's
/// own timeshift stream, so nothing is downloaded and nothing is stored locally. Entries follow
/// the channel's catch-up window: they are created when a programme completes and removed once
/// the provider no longer serves it. A retained full download (the guide's record action) lands
/// in the same folder as Recording.ts, which the mirror treats as permanent and never removes.
/// Runs in both the stock and native-DVR builds; it never touches job state.
/// </summary>
public sealed class CatchupMirrorService(
    IServerApplicationHost host,
    IConfigurationManager configuration,
    CatchupHistory history,
    CatchupUrlResolver resolver,
    IRecordingsManager recordings,
    ILibraryManager library,
    ILibraryMonitor monitor,
    ILogger<CatchupMirrorService> logger) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MaxProgrammeDuration = TimeSpan.FromHours(6);

    private string? _lastState;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SweepInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                if (!host.CoreStartupHasCompleted)
                {
                    continue;
                }

                try
                {
                    if (Plugin.Instance is not { } plugin)
                    {
                        continue;
                    }

                    await SweepAsync(plugin.Configuration, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception failure)
                {
                    logger.LogWarning("Catch-up mirror sweep failed ({FailureType})", failure.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task SweepAsync(CatchupConfiguration settings, CancellationToken token)
    {
        if (!settings.AutoMirror)
        {
            Report("auto-mirror-off", () => logger.LogInformation("Catch-up mirror is disabled (the Auto-mirror setting is off)"));
            return;
        }

        var channelIds = history.GetEffectiveConfiguration(settings).Sources
            .SelectMany(source => source.ChannelMappings)
            .Select(mapping => mapping.ChannelId)
            .Distinct()
            .ToHashSet();
        if (channelIds.Count == 0)
        {
            Report("no-channel-mappings", () => logger.LogInformation("Catch-up mirror: settings contain no channel mappings yet — nothing to mirror"));
            return;
        }

        var root = ArchivePaths.GetRoot(configuration);
        var existing = Scan(root);
        var candidates = history.GetProgrammes(settings, channelIds, DateTimeOffset.MinValue, DateTimeOffset.MaxValue)
            .Where(programme => programme.End > programme.Start
                && programme.End - programme.Start <= MaxProgrammeDuration)
            .ToArray();
        if (candidates.Length == 0)
        {
            Report($"no-programmes:{channelIds.Count}", () => logger.LogWarning(
                "Catch-up mirror: {Mapped} mapped channels but 0 programmes available — no snapshot has been produced yet; check the \"Refresh IPTV catch-up history\" task warnings",
                channelIds.Count));
            return;
        }

        var live = new List<CatchupProgramme>(candidates.Length);
        var libraryMissing = 0;
        foreach (var programme in candidates)
        {
            if (library.GetItemById<LiveTvChannel>(programme.ChannelId) is null)
            {
                libraryMissing++;
            }
            else
            {
                live.Add(programme);
            }
        }

        var plan = CatchupMirrorPlan.Plan(live, existing);
        if (plan.Create.Count == 0 && plan.Expire.Count == 0 && plan.DropStrm.Count == 0)
        {
            Report($"settled:{candidates.Length}:{live.Count}:{libraryMissing}:{existing.Count}", () =>
            {
                logger.LogInformation(
                    "Catch-up mirror: {Available} programmes available, {Live} on mapped channels, {Missing} channel missing, {Folders} mirrored folders — nothing to do",
                    candidates.Length,
                    live.Count,
                    libraryMissing,
                    existing.Count);
                if (live.Count == 0 && libraryMissing > 0)
                {
                    logger.LogWarning(
                        "Catch-up mirror: all {Available} available programmes reference channels missing from the Live TV library",
                        candidates.Length);
                }
            });
            return;
        }

        Directory.CreateDirectory(root);
        var created = 0;
        var resolveFailed = 0;
        var writeFailed = 0;
        foreach (var programme in plan.Create)
        {
            token.ThrowIfCancellationRequested();
            switch (await CreateAsync(root, programme, token).ConfigureAwait(false))
            {
                case MirrorOutcome.Created:
                    created++;
                    break;
                case MirrorOutcome.ResolveFailed:
                    resolveFailed++;
                    break;
                case MirrorOutcome.WriteFailed:
                    writeFailed++;
                    break;
                case MirrorOutcome.MissingChannel:
                    // The live filter already counted these; a channel removed between the two
                    // checks lands here and is added to the same bucket.
                    libraryMissing++;
                    break;
            }
        }

        var expired = 0;
        foreach (var directory in plan.Expire)
        {
            token.ThrowIfCancellationRequested();
            if (RemoveDirectory(directory))
            {
                expired++;
                monitor.ReportFileSystemChanged(directory);
            }
        }

        var dropped = 0;
        foreach (var directory in plan.DropStrm)
        {
            token.ThrowIfCancellationRequested();
            var strm = Path.Combine(directory, "Recording.strm");
            try
            {
                if (File.Exists(strm))
                {
                    File.Delete(strm);
                    dropped++;
                    monitor.ReportFileSystemChanged(strm);
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("Cannot release mirrored stream in {Directory} ({FailureType})", directory, failure.GetType().Name);
            }
        }

        if (created > 0)
        {
            await recordings.CreateRecordingFolders().ConfigureAwait(false);
        }

        if (created > 0 || expired > 0 || dropped > 0)
        {
            library.QueueLibraryScan();
        }

        Report(
            $"run:{candidates.Length}:{live.Count}:{plan.Create.Count}:{created}:{resolveFailed}:{libraryMissing}:{writeFailed}:{expired}:{dropped}",
            () =>
            {
                logger.LogInformation(
                    "Catch-up mirror: {Available} available, {Create} new, {Created} added, {ResolveFailed} unresolvable, {Missing} channel missing, {Expired} expired, {Dropped} released",
                    candidates.Length,
                    plan.Create.Count,
                    created,
                    resolveFailed,
                    libraryMissing,
                    expired,
                    dropped);
                if (plan.Create.Count > 0 && created == 0 && expired == 0 && dropped == 0
                    && resolveFailed + libraryMissing + writeFailed > 0)
                {
                    logger.LogWarning(
                        "Catch-up mirror: {Create} programmes were ready but none were mirrored ({ResolveFailed} archive URLs unresolvable, {Missing} channels not in the Live TV library, {WriteFailed} write failures)",
                        plan.Create.Count,
                        resolveFailed,
                        libraryMissing,
                        writeFailed);
                }
            });
    }

    /// <summary>
    /// Logs a sweep state exactly once per distinct value. The sweep runs every minute, so a
    /// plain per-sweep summary would drown the log — but a state that never changes (including
    /// every "nothing mirrored" state) must still surface exactly once instead of never.
    /// </summary>
    private void Report(string state, Action log)
    {
        if (string.Equals(_lastState, state, StringComparison.Ordinal))
        {
            return;
        }

        _lastState = state;
        log();
    }

    private async Task<MirrorOutcome> CreateAsync(string root, CatchupProgramme programme, CancellationToken token)
    {
        if (resolver.Resolve(programme.SourceTemplate, programme.CatchupDays, programme.Start, programme.End) is not { } source)
        {
            logger.LogDebug("Catch-up mirror skipped {Id}: the archive URL no longer resolves", programme.Id);
            return MirrorOutcome.ResolveFailed;
        }

        var channel = library.GetItemById<LiveTvChannel>(programme.ChannelId);
        if (channel is null)
        {
            logger.LogDebug("Catch-up mirror skipped {Id}: channel {ChannelId} is not in the Live TV library", programme.Id, programme.ChannelId);
            return MirrorOutcome.MissingChannel;
        }

        var saveNfo = configuration.GetConfiguration<LiveTvOptions>("livetv").SaveRecordingNFO;
        var destination = ArchivePaths.GetFolder(root, programme);
        try
        {
            if (Directory.Exists(destination))
            {
                // An existing folder: skip when it already mirrors this exact archive URL
                // (config edits with a changed URL rewrite it), otherwise write in place.
                var stranded = Path.Combine(destination, "Recording.strm");
                if (File.Exists(stranded)
                    && string.Equals(File.ReadAllText(stranded).Trim(), source.AbsoluteUri, StringComparison.Ordinal))
                {
                    return MirrorOutcome.Unchanged;
                }

                var temporary = stranded + ".tmp";
                File.WriteAllText(temporary, source.AbsoluteUri);
                File.Move(temporary, stranded, overwrite: true);
                if (saveNfo)
                {
                    await RecordingMetadata.WriteNfoAsync(stranded, programme.Name, channel.Name, programme.Start, programme.Overview, token)
                        .ConfigureAwait(false);
                }

                monitor.ReportFileSystemChanged(stranded);
                return MirrorOutcome.Created;
            }

            var staging = Path.Combine(root, ".catchup-staging", programme.Id.ToString("N"));
            var parent = Path.GetDirectoryName(staging)!;
            Directory.CreateDirectory(parent);
            using (File.Open(Path.Combine(parent, ".ignore"), FileMode.OpenOrCreate))
            {
            }

            Directory.CreateDirectory(staging);
            try
            {
                var strm = Path.Combine(staging, "Recording.strm");
                File.WriteAllText(strm, source.AbsoluteUri);
                if (saveNfo)
                {
                    await RecordingMetadata.WriteNfoAsync(strm, programme.Name, channel.Name, programme.Start, programme.Overview, token)
                        .ConfigureAwait(false);
                }

                Directory.Move(staging, destination);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(staging))
                    {
                        Directory.Delete(staging, recursive: true);
                    }
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                }
            }

            monitor.ReportFileSystemChanged(Path.Combine(destination, "Recording.strm"));
            return MirrorOutcome.Created;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Cannot mirror catch-up programme {Id} ({FailureType})", programme.Id, failure.GetType().Name);
            return MirrorOutcome.WriteFailed;
        }
    }

    /// <summary>Why one programme's mirror entry was or was not written.</summary>
    private enum MirrorOutcome
    {
        Created,
        Unchanged,
        ResolveFailed,
        MissingChannel,
        WriteFailed
    }

    private bool RemoveDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
                return true;
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Cannot expire mirrored catch-up folder {Directory} ({FailureType})", directory, failure.GetType().Name);
        }

        return false;
    }

    private static List<MirrorFolder> Scan(string root)
    {
        var folders = new List<MirrorFolder>();
        if (!Directory.Exists(root))
        {
            return folders;
        }

        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if (ArchivePaths.TryParse(directory, out var id))
            {
                folders.Add(new MirrorFolder(
                    id,
                    directory,
                    File.Exists(Path.Combine(directory, "Recording.ts")),
                    File.Exists(Path.Combine(directory, "Recording.strm"))));
            }
        }

        return folders;
    }
}
