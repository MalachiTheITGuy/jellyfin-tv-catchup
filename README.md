# Jellyfin IPTV catch-up

Play a completed IPTV programme from the Live TV guide in Jellyfin Web 12.4. The plugin imports historical XMLTV entries and plays the provider's archive in the browser. The Web patch adds the programme action to the guide.

For catch-up DVR, see the [native server patch instructions](server/README.md).

See the [implementation plan](DRAFT.md) for the design and review steps.

## Reuse existing Live TV settings

With no manually configured sources, the plugin reads the HTTP or HTTPS M3U tuners and their assigned XMLTV guides from Jellyfin. It matches archive channels to the existing Live TV channels and uses channel mappings already configured for XMLTV. When a tuner has one applicable XMLTV guide, no duplicate source configuration is required.

The plugin refreshes archive history at startup and every hour. Run **Refresh IPTV catch-up history** in **Scheduled Tasks** to refresh it sooner. Reload Jellyfin Web and open the guide. The Web integration is enabled by default, including when upgrading from an older configuration.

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

The plugin supports two M3U archive profiles.

- `catchup="default"` with `catchup-days` and a full `catchup-source` URL with `{utc}` and `{duration}`. Use `ArchiveOrigin` for a separate archive host.
- `timeshift="N"` on an HLS channel, including channels hosted separately from the M3U playlist. The plugin requests the channel with Unix `utc` and `lutc` query parameters. For playback, Jellyfin proxies the provider playlist and resources on the channel origin. The player starts at the first available segment. Recording with the standard plugin build uses HLS timestamps to select the programme and requires unencrypted MPEG-TS.

Set the file permissions so that only the Jellyfin service account and administrators can read provider credentials.

The player runs in the Web browser. Playback requires Live TV, media playback, and audio and video transcoding permissions. The plugin accepts MPEG-TS archives up to six hours long and keeps up to four playback sessions. Playback media requests require the Jellyfin account that opened the session. The Web HLS player sends the Jellyfin token as a header. Native HLS uses Jellyfin’s `ApiKey` URL parameter.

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

## Integrate catch-up in the stock Web guide

To disable Web integration, set this option in the plugin's `Jellyfin.Plugin.TvCatchup.xml` configuration, inside the `CatchupConfiguration` element.

```xml
<DisableWebIntegration>true</DisableWebIntegration>
```

Restart Jellyfin and reload Web. The plugin adds its script when the server sends the built-in Web start page. This requires the Web client hosted by that Jellyfin server. The installed Web files stay on disk in their original form.

Open **Live TV → Guide** and select an earlier day from the standard date bar. A programme that still has a native Jellyfin ID opens the existing details dialog. A programme from the archive alone opens a matching dialog. The actions use the current Jellyfin Web session. Use this integration with the stock Web client.

The integration uses the guide controls in Web 12.4. After a Web upgrade, check the date selection and the programme actions before enabling it again.

## Catch-up hub in Live TV Recordings

The stock Web integration also adds a **Catch-up** section to **Live TV → Recordings** (the DVR tab). It lists every completed programme from all catch-up-capable IPTV channels the account can see, newest first, with the channel name and the current recording state. Use the search box and the channel menu to narrow the list, **Load more** for older programmes, and select a row to open the same play/record dialog as the guide.

The list comes from `GET /Catchup/Hub`. Optional query parameters are `channelIds`, `start`, `end`, `search`, `offset`, and `limit` (page size 200, maximum 500). The endpoint requires the Live TV access permission and returns only channels visible to the requesting user.

The hub needs no server patch and no Web patch: with the standard plugin build, recordings made from the hub land in the normal recording folder and appear in the standard Recordings library on every Jellyfin client, including Android TV.
