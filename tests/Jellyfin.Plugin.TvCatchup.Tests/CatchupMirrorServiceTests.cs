using System.Reflection;
using Jellyfin.Plugin.TvCatchup.Recordings;
using Jellyfin.Plugin.TvCatchup.Sources;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.TvCatchup.Tests;

/// <summary>
/// End-to-end sweep tests: a real history snapshot feeds <see cref="CatchupMirrorService"/> with
/// hand-rolled interface fakes (no mocking framework — DispatchProxy only routes the handful of
/// members the sweep actually calls).
/// </summary>
public sealed class CatchupMirrorServiceTests : IDisposable
{
    private const string Host = "first.example";
    private static readonly Guid ChannelId = Guid.Parse("11111111-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset Midnight = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);

    private readonly string _directory = Directory.CreateTempSubdirectory("mirror-tests-").FullName;
    private readonly string _recordings;
    private readonly TestClock _clock = new(Midnight.AddHours(1));
    private readonly TestClientFactory _clients = new();

    public CatchupMirrorServiceTests()
    {
        _recordings = Path.Combine(_directory, "recordings");
        Directory.CreateDirectory(_recordings);
    }

    [Fact]
    public async Task SweepMirrorsCompletedProgrammesAndReportsTheResult()
    {
        SetSource();
        var settings = Configuration();
        using var history = NewHistory(NullLogger<CatchupHistory>.Instance);
        await history.RefreshAsync(settings, CancellationToken.None);

        var (library, libraryState) = LibraryProxy.Create([ChannelId]);
        var (recordings, recordingsState) = RecordingsProxy.Create();
        var logger = new RecordingLogger<CatchupMirrorService>();
        var service = CreateService(history, library, recordings, logger);

        await service.SweepAsync(settings, CancellationToken.None);

        Assert.Single(Directory.GetFiles(_recordings, "Recording.strm", SearchOption.AllDirectories));
        Assert.True(logger.Contains(LogLevel.Information, "1 added"), logger.Dump());
        Assert.Equal(1, libraryState.QueueScanCount);
        Assert.Equal(1, recordingsState.CreateFoldersCount);

        // The sweep settles after creating; repeating the settled state must stay silent.
        await service.SweepAsync(settings, CancellationToken.None);
        var logged = logger.Entries.Count;
        await service.SweepAsync(settings, CancellationToken.None);
        Assert.Equal(logged, logger.Entries.Count);
    }

    [Fact]
    public async Task SweepWarnsWhenEveryProgrammeChannelIsMissingFromTheLibrary()
    {
        SetSource();
        var settings = Configuration();
        using var history = NewHistory(NullLogger<CatchupHistory>.Instance);
        await history.RefreshAsync(settings, CancellationToken.None);

        var (library, libraryState) = LibraryProxy.Create([]);
        var (recordings, _) = RecordingsProxy.Create();
        var logger = new RecordingLogger<CatchupMirrorService>();
        var service = CreateService(history, library, recordings, logger);

        await service.SweepAsync(settings, CancellationToken.None);

        Assert.Empty(Directory.GetFiles(_recordings, "Recording.strm", SearchOption.AllDirectories));
        Assert.True(logger.Contains(LogLevel.Warning, "channels missing from the Live TV library"), logger.Dump());
        Assert.Equal(0, libraryState.QueueScanCount);
    }

    [Fact]
    public async Task SweepWarnsWhenNoSnapshotHasBeenProduced()
    {
        // No refresh: mappings exist but no snapshot has ever been written.
        var settings = Configuration();
        using var history = NewHistory(NullLogger<CatchupHistory>.Instance);
        var (library, _) = LibraryProxy.Create([ChannelId]);
        var (recordings, _) = RecordingsProxy.Create();
        var logger = new RecordingLogger<CatchupMirrorService>();
        var service = CreateService(history, library, recordings, logger);

        await service.SweepAsync(settings, CancellationToken.None);

        Assert.True(logger.Contains(LogLevel.Warning, "no snapshot has been produced yet"), logger.Dump());
    }

    [Fact]
    public async Task SweepReportsWhenAutoMirrorIsDisabled()
    {
        SetSource();
        var settings = Configuration();
        settings.AutoMirror = false;
        using var history = NewHistory(NullLogger<CatchupHistory>.Instance);
        await history.RefreshAsync(settings, CancellationToken.None);
        var (library, _) = LibraryProxy.Create([ChannelId]);
        var (recordings, _) = RecordingsProxy.Create();
        var logger = new RecordingLogger<CatchupMirrorService>();
        var service = CreateService(history, library, recordings, logger);

        await service.SweepAsync(settings, CancellationToken.None);

        Assert.True(logger.Contains(LogLevel.Information, "Auto-mirror setting is off"), logger.Dump());
        Assert.Empty(Directory.GetFiles(_recordings, "Recording.strm", SearchOption.AllDirectories));
    }

    private CatchupHistory NewHistory(ILogger<CatchupHistory> logger) =>
        new(new TestPaths(_directory), _clients, _clock, logger);

    private CatchupMirrorService CreateService(
        CatchupHistory history,
        ILibraryManager library,
        IRecordingsManager recordings,
        ILogger<CatchupMirrorService> logger)
    {
        var (configurationManager, _) = ConfigurationManagerProxy.Create(_recordings);
        return new CatchupMirrorService(
            HostProxy.Create(),
            configurationManager,
            history,
            new CatchupUrlResolver(_clock),
            recordings,
            library,
            MonitorProxy.Create(),
            logger);
    }

    private void SetSource()
    {
        _clients.Responses[(Host, "/playlist.m3u")] = $$"""
            #EXTM3U
            #EXTINF:-1 tvg-id="shared" catchup="default" catchup-days="1" catchup-source="https://{{Host}}/archive.ts?utc={utc}&duration={duration}", Shared
            https://{{Host}}/live.m3u8
            """;
        _clients.Responses[(Host, "/guide.xml")] = """
            <!DOCTYPE tv SYSTEM "http://invalid.example/xmltv.dtd">
            <tv><programme channel="shared" start="20261128235900 +0000" stop="20261129000000 +0000">
            <title>Mirrored programme</title>
            </programme></tv>
            """;
    }

    private static CatchupConfiguration Configuration() => new()
    {
        AutoMirror = true,
        Sources =
        [
            new CatchupSourceConfiguration
            {
                Id = "first",
                PlaylistUrl = $"https://{Host}/playlist.m3u",
                GuideUrl = $"https://{Host}/guide.xml",
                ChannelMappings = [new() { TvgId = "shared", ChannelId = ChannelId }]
            }
        ]
    };

    /// <summary>Shared fallback for interface members the sweep never calls.</summary>
    private static object? DefaultValue(MethodInfo? method)
    {
        if (method is null)
        {
            return null;
        }

        var type = method.IsGenericMethod ? method.GetGenericArguments()[0] : method.ReturnType;
        if (type == typeof(void))
        {
            return null;
        }

        if (type == typeof(Task))
        {
            return Task.CompletedTask;
        }

        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>ILibraryManager: only GetItemById&lt;LiveTvChannel&gt; and QueueLibraryScan.</summary>
    public class LibraryProxy : DispatchProxy
    {
        private HashSet<Guid> _known = [];

        public int QueueScanCount { get; private set; }

        public static (ILibraryManager Manager, LibraryProxy Proxy) Create(IEnumerable<Guid> knownChannels)
        {
            var manager = DispatchProxy.Create<ILibraryManager, LibraryProxy>();
            var proxy = (LibraryProxy)(object)manager;
            proxy._known = knownChannels.ToHashSet();
            return (manager, proxy);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case "GetItemById":
                    // DispatchProxy passes the generic definition, so T is not visible here; the
                    // sweep only ever asks for LiveTvChannel, so answer with that.
                    var id = (Guid)args![0]!;
                    return _known.Contains(id) ? new LiveTvChannel() : null;
                case "QueueLibraryScan":
                    QueueScanCount++;
                    return null;
                default:
                    return DefaultValue(targetMethod);
            }
        }
    }

    /// <summary>IRecordingsManager: CreateRecordingFolders is counted.</summary>
    public class RecordingsProxy : DispatchProxy
    {
        public int CreateFoldersCount { get; private set; }

        public static (IRecordingsManager Manager, RecordingsProxy Proxy) Create()
        {
            var manager = DispatchProxy.Create<IRecordingsManager, RecordingsProxy>();
            return (manager, (RecordingsProxy)(object)manager);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "CreateRecordingFolders")
            {
                CreateFoldersCount++;
                return Task.CompletedTask;
            }

            return DefaultValue(targetMethod);
        }
    }

    /// <summary>IConfigurationManager: serves RecordingPath for GetConfiguration&lt;LiveTvOptions&gt;.</summary>
    public class ConfigurationManagerProxy : DispatchProxy
    {
        private string _recordingPath = string.Empty;

        public static (IConfigurationManager Manager, ConfigurationManagerProxy Proxy) Create(string recordingPath)
        {
            var manager = DispatchProxy.Create<IConfigurationManager, ConfigurationManagerProxy>();
            var proxy = (ConfigurationManagerProxy)(object)manager;
            proxy._recordingPath = recordingPath;
            return (manager, proxy);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            // DispatchProxy passes the generic definition, so T is not visible here; the sweep
            // only ever asks for LiveTvOptions ("livetv"), so answer with that.
            if (targetMethod?.Name == "GetConfiguration")
            {
                return new LiveTvOptions { RecordingPath = _recordingPath };
            }

            return DefaultValue(targetMethod);
        }
    }

    /// <summary>IServerApplicationHost: startup flag only (used by the loop, not the sweep).</summary>
    public class HostProxy : DispatchProxy
    {
        public static IServerApplicationHost Create() =>
            DispatchProxy.Create<IServerApplicationHost, HostProxy>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == "get_CoreStartupHasCompleted" ? true : DefaultValue(targetMethod);
    }

    /// <summary>ILibraryMonitor: file-system notifications are ignored.</summary>
    public class MonitorProxy : DispatchProxy
    {
        public static ILibraryMonitor Create() =>
            DispatchProxy.Create<ILibraryMonitor, MonitorProxy>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            DefaultValue(targetMethod);
    }
}
