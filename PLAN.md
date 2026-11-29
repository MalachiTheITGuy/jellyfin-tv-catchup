# Project plan

See the [implementation plan](DRAFT.md) for scope, design decisions, and acceptance tests.

The target is Jellyfin Server and Web 12.4. The plugin owns the archive data and the media access rules. The Web patch adds the programme action to the Live TV guide.

## Upstream constraints

- The [M3U parser](https://github.com/jellyfin/jellyfin/blob/v12.4/src/Jellyfin.LiveTv/TunerHosts/M3uParser.cs) does not keep catch-up attributes.
- The [guide importer](https://github.com/jellyfin/jellyfin/blob/v12.4/src/Jellyfin.LiveTv/Guide/GuideManager.cs) imports a limited range before the current time.
- The [Web guide](https://github.com/jellyfin/jellyfin-web/blob/v12.4/src/components/guide/guide.js) limits date selection to the current day and later days. The standard programme playback action selects the live channel.
- The [server API setup](https://github.com/jellyfin/jellyfin/blob/v12.4/Jellyfin.Server/Extensions/ApiServiceCollectionExtensions.cs) includes plugin controllers.

## Next priority — Catch-up DVR

Add a **Record from archive** action for completed programmes in the Live TV guide. When the provider still has the programme, Jellyfin saves a local recording that remains playable after the provider's archive expires.

- Verify how a plugin can add a completed file to Jellyfin's Recordings view. Use the configured recording location and retain the programme title, channel, and original air time.
- Check recording permissions and archive availability when the user starts the job. Fetch the programme from its original start for its scheduled duration.
- Save to a temporary file during the job. Publish the recording only after a successful transfer. Show job progress and errors, and prevent repeat requests from creating duplicate recordings.
- Test on Jellyfin 12.4 with the IPTV fixture. Record a programme from the previous day, check its picture, sound, and duration, then verify that it still plays after the archive source is unavailable. Test denied access, expired programmes, and interrupted transfers.
