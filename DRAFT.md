# IPTV catch-up implementation plan

The user selects a completed programme in the Jellyfin Web 12.4 guide and plays it from the beginning. The archive is an IPTV provider feature. The plugin uses the XMLTV start time and the programme duration to request the media.

## Design

- IPTVnator uses the channel capability, programme time, and archive retention to select an action. Apply the same rule in the plugin. The Web client shows the action only when the plugin reports playback availability. [IPTVnator EPG rules](https://github.com/4gray/iptvnator/blob/fb59a20c60ab79664a9b151370b874f4470536aa/libs/ui/epg/src/lib/epg-timeline/epg-archive.util.ts)
- The first provider profile uses the full M3U `catchup-source` URL with `{utc}` and `{duration}`. IPTVnator also uses a different M3U profile with the `utc` and `lutc` query parameters. Treat that profile and Xtream as separate changes when provider samples are available. [IPTVnator M3U resolver](https://github.com/4gray/iptvnator/blob/fb59a20c60ab79664a9b151370b874f4470536aa/libs/shared/m3u-utils/src/lib/catchup.utils.ts)
- Keep historical XMLTV entries in the plugin. Jellyfin 12.4 starts its standard guide import one hour before the current time. The Web patch requests archive data for the visible channels and the selected date, then merges it with the standard guide. Use UTC for programme times and local time for date selection. [Jellyfin GuideManager](https://github.com/jellyfin/jellyfin/blob/v12.4/src/Jellyfin.LiveTv/Guide/GuideManager.cs)
- Keep provider credentials on the server. Check the Live TV permission and programme retention before media access. A playback URL grants temporary access to one programme. The player gets HLS segments from Jellyfin.
- Jellyfin Web sends a standard `Program` to its live channel. The native `IChannel` playback investigation found that a user without Live TV permission could read known archive items through the native API. Use an authorized plugin endpoint and an HLS adapter in Web. [Jellyfin Web playback manager](https://github.com/jellyfin/jellyfin-web/blob/v12.4/src/components/playback/playbackmanager.js)

## Commit sequence

| Change | Scope | Acceptance test |
| --- | --- | --- |
| Playback investigation | Compare a native channel item with an authorized archive stream on Jellyfin 12.4. | Record the playback path and access checks. Use the result to select the implementation. |
| Source mapping and history | Read the M3U capability, map channel IDs, import dates in UTC, and save each source history as one update. | Check duplicate `tvg-id` values, the `-0030` offset, midnight, restart, invalid input, and retention. |
| Guide API and playback | Expose archive entries and send authorised HLS media for one programme. | Test missing permission, expired media, independent sessions, correct programme duration, and no provider credentials in the client response. |
| Web guide patch | Add historical dates, merge archive entries for the visible channels, and add a playback action. | Check prior dates, both guide layouts, standard playback, and guide availability without the plugin. |
| End-to-end test and install instructions | Run separate browser and API checks on the test server and review the implementation. | Play two different programmes from the guide, including a programme from the previous day. Check seek, end of programme, and access errors. |

Start-over for a programme in progress requires a separate playback rule and test.
