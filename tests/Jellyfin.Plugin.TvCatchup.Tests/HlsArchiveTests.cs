using System.Net;
using Jellyfin.Plugin.TvCatchup.Sources;
using Xunit;

namespace Jellyfin.Plugin.TvCatchup.Tests;

public sealed class HlsArchiveTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 28, 7, 45, 0, TimeSpan.Zero);
    private static readonly Uri Source = new("https://iptv.example/archive.m3u8");

    [Theory]
    [InlineData("02.876", "09.600", true)]
    [InlineData("02.876", "12.000", false)]
    [InlineData("12.000", "18.720", false)]
    public async Task AllowsSegmentAlignmentOnlyAtProgrammeStart(string firstSecond, string secondSecond, bool accepted)
    {
        var playlist = $"""
            #EXTM3U
            #EXT-X-PROGRAM-DATE-TIME:2026-11-28T07:45:{firstSecond}Z
            #EXTINF:6.720,
            first.ts
            #EXT-X-PROGRAM-DATE-TIME:2026-11-28T07:45:{secondSecond}Z
            #EXTINF:6.720,
            second.ts
            """;
        using var client = new HttpClient(new ArchiveHandler(playlist));
        var file = Path.GetTempFileName();
        try
        {
            Task<TimeSpan> Download() =>
                HlsArchive.DownloadAsync(client, Source, Start, Start.AddSeconds(15), file, CancellationToken.None);
            if (accepted)
            {
                Assert.Equal(TimeSpan.Zero, await Download());
                Assert.Equal(new byte[] { 1, 1 }, File.ReadAllBytes(file));
            }
            else
            {
                var error = await Assert.ThrowsAsync<HlsArchiveException>(Download);
                Assert.Contains("gap", error.Message);
            }
        }
        finally
        {
            File.Delete(file);
        }
    }

    private sealed class ArchiveHandler(string playlist) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri == Source ? new StringContent(playlist) : new ByteArrayContent([1])
            });
    }
}
