using System.Net;
using Jellyfin.Plugin.TvCatchup.Playback;
using Jellyfin.Plugin.TvCatchup.Sources;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.TvCatchup.Tests;

public sealed class ArchivePlaybackTests
{
    [Fact]
    public async Task FailedPreparationsReleasePlaybackSlots()
    {
        var directory = Directory.CreateTempSubdirectory("catchup-playback-tests-");
        var clients = new TestClients();
        // The provider replies before the service can start an encoder.
        using var playback = new ArchivePlayback(new CatchupHistoryTests.TestPaths(directory.FullName),
            null!, clients, TimeProvider.System, NullLogger<ArchivePlayback>.Instance);
        await playback.StartAsync(CancellationToken.None);

        try
        {
            var user = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var programme = new CatchupProgramme(Guid.NewGuid(), Guid.NewGuid(), "Programme",
                null, now.AddMinutes(-2), now.AddMinutes(-1), "unused", 1);
            var missing = new Uri("http://provider.example/missing");
            var failedTokens = Enumerable.Range(0, 4)
                .Select(_ => Assert.IsType<string>(playback.Start(user, programme, missing, 60)))
                .ToArray();
            var failedGrants = failedTokens.Select(token => Assert.IsType<ArchivePlayback.Grant>(playback.Find(token))).ToArray();
            var healthy = new Uri("http://provider.example/archive");
            Assert.Null(playback.Start(user, programme, healthy, 60));

            clients.AllowFailures();
            using var testTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var manifests = await Task.WhenAll(failedGrants.Select(grant =>
                playback.WaitForFileAsync(grant, "index.m3u8", testTimeout.Token)));
            Assert.All(manifests, Assert.Null);
            Assert.All(failedTokens, token => Assert.Null(playback.Find(token)));

            var token = Assert.IsType<string>(playback.Start(user, programme, healthy, 60));
            Assert.NotNull(playback.Find(token));
        }
        finally
        {
            await playback.StopAsync(CancellationToken.None);
            directory.Delete(recursive: true);
        }
    }

    private sealed class TestClients : IHttpClientFactory
    {
        private readonly TaskCompletionSource _failures = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HttpClient CreateClient(string name) => new(new Handler(_failures.Task));

        public void AllowFailures() => _failures.SetResult();

        private sealed class Handler(Task failures) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.RequestUri!.AbsolutePath == "/missing")
                {
                    await failures.WaitAsync(cancellationToken);
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("The test must cancel the archive request.");
            }
        }
    }
}
