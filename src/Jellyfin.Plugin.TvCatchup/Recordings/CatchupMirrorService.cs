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
                    await SweepAsync(stoppingToken).ConfigureAwait(false);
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

    private async Task SweepAsync(CancellationToken token)
    {
        if (Plugin.Instance is not { } plugin)
        {
            return;
        }

        var settings = plugin.Configuration;
        if (!settings.AutoMirror)
        {
            return;
        }

        var channelIds = history.GetEffectiveConfiguration(settings).Sources
            .SelectMany(source => source.ChannelMappings)
            .Select(mapping => mapping.ChannelId)
            .Distinct()
            .ToHashSet();
        if (channelIds.Count == 0)
        {
            return;
        }

        var root = ArchivePaths.GetRoot(configuration);
        var existing = Scan(root);
        var live = history.GetProgrammes(settings, channelIds, DateTimeOffset.MinValue, DateTimeOffset.MaxValue)
            .Where(programme => programme.End > programme.Start
                && programme.End - programme.Start <= MaxProgrammeDuration)
            .Where(programme => library.GetItemById<LiveTvChannel>(programme.ChannelId) is not null)
            .ToArray();

        var plan = CatchupMirrorPlan.Plan(live, existing);
        if (plan.Create.Count == 0 && plan.Expire.Count == 0 && plan.DropStrm.Count == 0)
        {
            return;
        }

        Directory.CreateDirectory(root);
        var created = 0;
        foreach (var programme in plan.Create)
        {
            token.ThrowIfCancellationRequested();
            if (await CreateAsync(root, programme, token).ConfigureAwait(false))
            {
                created++;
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

        if (created == 0 && expired == 0 && dropped == 0)
        {
            return;
        }

        if (created > 0)
        {
            await recordings.CreateRecordingFolders().ConfigureAwait(false);
        }

        library.QueueLibraryScan();
        logger.LogInformation(
            "Catch-up mirror: {Created} added, {Expired} expired, {Dropped} released",
            created,
            expired,
            dropped);
    }

    private async Task<bool> CreateAsync(string root, CatchupProgramme programme, CancellationToken token)
    {
        if (resolver.Resolve(programme.SourceTemplate, programme.CatchupDays, programme.Start, programme.End) is not { } source)
        {
            logger.LogDebug("Catch-up mirror skipped {Id}: the archive URL no longer resolves", programme.Id);
            return false;
        }

        var channel = library.GetItemById<LiveTvChannel>(programme.ChannelId);
        if (channel is null)
        {
            return false;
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
                    return false;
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
                return true;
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
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Cannot mirror catch-up programme {Id} ({FailureType})", programme.Id, failure.GetType().Name);
            return false;
        }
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
