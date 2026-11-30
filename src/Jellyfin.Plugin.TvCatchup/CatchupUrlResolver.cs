using System.Globalization;

namespace Jellyfin.Plugin.TvCatchup;

public sealed class CatchupUrlResolver(TimeProvider clock)
{
    // Supports complete catchup-source URLs in the M3U "default" mode.
    public Uri? Resolve(
        string sourceTemplate,
        int catchupDays,
        DateTimeOffset start,
        DateTimeOffset end)
    {
        var now = clock.GetUtcNow();
        if (catchupDays is <= 0 or > 365 || end > now || start >= end
            || now - start > TimeSpan.FromDays(catchupDays))
        {
            return null;
        }

        var startSeconds = start.ToUnixTimeSeconds();
        var durationSeconds = end.ToUnixTimeSeconds() - startSeconds;
        if (durationSeconds <= 0)
        {
            return null;
        }

        var address = sourceTemplate
            .Replace("{utc}", startSeconds.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{duration}", durationSeconds.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        return !address.Contains('{') && !address.Contains('}')
            && Uri.TryCreate(address, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https"
            && string.IsNullOrEmpty(uri.UserInfo)
            ? uri
            : null;
    }
}
