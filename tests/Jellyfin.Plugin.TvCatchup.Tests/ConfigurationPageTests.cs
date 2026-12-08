using Xunit;

namespace Jellyfin.Plugin.TvCatchup.Tests;

public sealed class ConfigurationPageTests
{
    [Fact]
    public void SettingsPageResourceIsEmbedded()
    {
        var names = typeof(Plugin).Assembly.GetManifestResourceNames();
        Assert.Contains(Plugin.ConfigurationPageResource, names);
    }

    [Fact]
    public void SettingsPageIsTheHtmlFormForThisPlugin()
    {
        var html = ReadPage();

        Assert.StartsWith("<!DOCTYPE html>", html);
        Assert.Contains("tvCatchupConfigurationPage", html);
        Assert.Contains("26104f9d-743e-42a8-a043-f2ce65edec27", html); // must match Plugin.Id
        Assert.Contains("Catchup/DetectSources", html);
        Assert.Contains("getPluginConfiguration", html);
        Assert.Contains("updatePluginConfiguration", html);
    }

    [Fact]
    public void SettingsPageScriptLivesInsideThePageDiv()
    {
        // jellyfin-web's viewContainer.parseHtml() keeps only div[data-role="page"]
        // (wrapper.querySelector) and executes scripts exclusively through jQuery's
        // appendTo on that element. A <script> outside the page div is discarded:
        // nothing binds, Save falls back to a native form submit that reloads the
        // page and loses every change, and Auto-detect does nothing at all.
        var html = ReadPage();

        var pageIdx = html.IndexOf("data-role=\"page\"", StringComparison.Ordinal);
        Assert.True(pageIdx >= 0, "the data-role=page element is missing");

        var scriptIdx = html.IndexOf("<script", StringComparison.Ordinal);
        Assert.True(scriptIdx > pageIdx, "the settings script must come after the page div opens");

        // Net <div>/</div> depth from the page div's attribute to the script tag:
        // 0 or more means the script is still inside the page div, -1 means the
        // page div was closed first (the original bug).
        var depth = 0;
        for (var i = pageIdx; i < scriptIdx; i++)
        {
            if (html.AsSpan(i).StartsWith("<div", StringComparison.Ordinal))
            {
                depth++;
            }
            else if (html.AsSpan(i).StartsWith("</div>", StringComparison.Ordinal))
            {
                depth--;
            }
        }

        Assert.True(depth >= 0, "the settings script must sit inside the data-role=page div");
        Assert.Contains("</script>", html[scriptIdx..], StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsPageChannelPickerIsAConstrainedSelect()
    {
        // v1.2.1 shipped a free-text <input list> for the Jellyfin channel. A datalist only
        // suggests — it never constrains — so a typed channel name or a browser-autocomplete
        // entry reached collectSources() and failed the GUID check at save time, reporting
        // "…is not a channel ID" for a channel the user had just picked from the dropdown.
        // The mapping row now uses a <select> built from LiveTv/Channels, so the value is
        // always a real channel ID, plus a membership check against the loaded list.
        var html = ReadPage();

        Assert.Contains("<select class=\"mapChannel\"", html);
        Assert.DoesNotContain("tvCatchupChannelList", html); // datalist removed with the input
        Assert.Contains("normalizeChannelId", html);
        Assert.Contains("is not in the current Live TV channel list", html);
    }

    [Fact]
    public void SettingsPageCanonicalizesDashlessChannelIds()
    {
        // Jellyfin's JsonGuidConverter writes Guids in "N" format (32 hex, no dashes), so a
        // detected mapping arrives dashless while the channel list may be dashed. Issue #8:
        // the page must canonicalize N -> D before the GUID pattern check, otherwise a
        // correctly detected channel fails validation at save time.
        var html = ReadPage();

        Assert.Contains("/^[0-9a-f]{32}$/i", html);
        Assert.Contains("id.slice(0, 8) + '-' + id.slice(8, 12)", html);
    }

    private static string ReadPage()
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(Plugin.ConfigurationPageResource);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!, System.Text.Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
