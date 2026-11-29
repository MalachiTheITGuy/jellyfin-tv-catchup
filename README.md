# Jellyfin IPTV catch-up

Play a completed IPTV programme from the Live TV guide in Jellyfin Web 12.4. The plugin imports historical XMLTV entries, then sends the provider's archived MPEG-TS media to the browser as HLS. The Web patch adds the programme action to the guide.

For catch-up DVR, see the [native server patch instructions](server/README.md).

See the [implementation plan](DRAFT.md) for the design and review steps.

## Reuse existing Live TV settings

With no manually configured sources, the plugin reads the HTTP or HTTPS M3U tuners and their assigned XMLTV guides from Jellyfin. It matches archive channels to the existing Live TV channels and uses channel mappings already configured for XMLTV. When a tuner has one applicable XMLTV guide, no duplicate source configuration is required.

The plugin refreshes archive history at startup and every hour. Run **Refresh IPTV catch-up history** in **Scheduled Tasks** to refresh it sooner. Reload Jellyfin Web and open the guide. The Web integration is enabled by default on a new configuration.

Use manual sources for an ambiguous XMLTV assignment or an archive on a different origin. Existing manual sources take precedence.

## Install the plugin

1. Build with .NET SDK 10.

   ```bash
   dotnet build -c Release
   ```

2. Copy `src/Jellyfin.Plugin.TvCatchup/bin/Release/net10.0/Jellyfin.Plugin.TvCatchup.dll` into its own subdirectory in the Jellyfin `plugins` directory. Use Jellyfin Server 12.4. Its FFmpeg installation must include `libx264`.
3. For manual setup only, add the provider M3U tuner and XMLTV source in Jellyfin Live TV. Refresh the standard guide. Find the channel ID in the result from the authenticated `GET /LiveTv/Channels` endpoint.
4. Add `Jellyfin.Plugin.TvCatchup.xml` to Jellyfin's `plugins/configurations` directory. Set the source URLs and channel mapping. Add one `CatchupChannelMapping` element for each channel.

   ```xml
   <?xml version="1.0" encoding="utf-8"?>
   <CatchupConfiguration>
     <Sources>
       <CatchupSourceConfiguration>
         <Id>lab</Id>
         <PlaylistUrl>http://127.0.0.1:8097/playlist.m3u</PlaylistUrl>
         <GuideUrl>http://127.0.0.1:8097/guide.xml</GuideUrl>
         <ChannelMappings>
           <CatchupChannelMapping>
             <TvgId>catchup-lab</TvgId>
             <ChannelId>01234567-89ab-cdef-0123-456789abcdef</ChannelId>
           </CatchupChannelMapping>
         </ChannelMappings>
       </CatchupSourceConfiguration>
     </Sources>
   </CatchupConfiguration>
   ```

5. Restart Jellyfin. In **Scheduled Tasks**, run **Refresh IPTV catch-up history**. Reload Jellyfin Web, then open the guide and select a completed programme.

The M3U channel must have `catchup="default"`, a positive `catchup-days` value, and a full `catchup-source` URL with `{utc}` and `{duration}`. The archive URL must use the playlist origin. If the provider uses a separate archive host, set `<ArchiveOrigin>https://archive.example</ArchiveOrigin>` on that source. Set the file permissions so that only the Jellyfin service account and administrators can read provider credentials.

The player runs in the Web browser. Playback requires Live TV, media playback, and audio and video transcoding permissions. The plugin accepts MPEG-TS archives up to six hours long and keeps up to four playback sessions. The temporary media URL gives access to one programme. Keep this URL private.

## Test with the IPTV fixture

Use Python 3.10 or later and FFmpeg with `libx264`.

```bash
python3 tools/catchup-lab/server.py
```

- M3U tuner URL — `http://127.0.0.1:8097/playlist.m3u`
- XMLTV guide URL — `http://127.0.0.1:8097/guide.xml`
- Live HLS URL — `http://127.0.0.1:8097/live.m3u8`

If the servers run in different environments, use `--bind 0.0.0.0 --base-url http://ADDRESS:8097`. Specify an address that Jellyfin can reach.

Each programme lasts one minute. It has a colour and tone. Live HLS moves with the system clock and has the three most recent completed programmes. The archive gives the same media for an available programme from the past 24 hours. The fixture creates its media in a temporary directory.

To play the most recent completed programme directly, run these commands.

```bash
start=$(python3 -c 'import time; print(int(time.time()) // 60 * 60 - 60)')
ffplay "http://127.0.0.1:8097/archive.ts?utc=${start}&duration=60"
```

Run the plugin tests with `dotnet test -c Release`. See the [end-to-end test instructions](tools/e2e/README.md) for the real server and browser tests.

## Browse archive dates on stock Jellyfin Web

The plugin serves a separate **TV Archive** page at `/Catchup/Archive`. Sign in with a Jellyfin account that has Live TV access, then select a channel and a local date. The earliest date comes from the retained XMLTV history. The standard guide continues to use its own date range.

Users with Live TV recording management can select **Record** on a completed programme. The stock plugin build manages the recording job and saves the completed file to Jellyfin's recording folder. Open **Live TV → Recordings** in Jellyfin after the file has been indexed. Use the [native DVR patch](server/README.md) if archive jobs must appear in the native timer schedule.

To add the archive to the menu, edit `config.json` in the deployed Jellyfin Web directory. Append this entry to the existing `menuLinks` array.

```json
{
  "name": "TV Archive",
  "icon": "history",
  "url": "../Catchup/Archive"
}
```

The relative URL preserves the server base path. Reload Jellyfin Web after editing its configuration. The menu opens the archive in a new tab with its own Jellyfin session.

## Integrate catch-up in the stock Web guide

To override the default, set this option in the plugin's `Jellyfin.Plugin.TvCatchup.xml` configuration, inside the `CatchupConfiguration` element.

```xml
<EnableWebIntegration>true</EnableWebIntegration>
```

Restart Jellyfin and reload Web. The plugin adds its script when the server sends the built-in Web start page. This requires the Web client hosted by that Jellyfin server. The installed Web files stay on disk in their original form.

Open **Live TV → Guide** and select an earlier day from the standard date bar. A programme that still has a native Jellyfin ID opens the existing details dialog. A programme from the archive alone opens a matching dialog. The actions use the current Jellyfin Web session. Use this integration with the stock Web client. The separate **TV Archive** page continues to work.

The integration uses the guide controls in Web 12.4. After a Web upgrade, check the date selection and the programme actions before enabling it again.
