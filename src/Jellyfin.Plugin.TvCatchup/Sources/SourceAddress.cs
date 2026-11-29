using System.Diagnostics.CodeAnalysis;

namespace Jellyfin.Plugin.TvCatchup.Sources;

internal static class SourceAddress
{
    public static bool SameOrigin(Uri left, Uri right) =>
        left.Scheme == right.Scheme && left.IdnHost == right.IdnHost && left.Port == right.Port;

    public static bool TryParse(string value, [NotNullWhen(true)] out Uri? uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out uri)
            && uri.Scheme is "http" or "https"
            && string.IsNullOrEmpty(uri.UserInfo)
            && string.IsNullOrEmpty(uri.Fragment))
        {
            return true;
        }

        uri = null;
        return false;
    }
}
