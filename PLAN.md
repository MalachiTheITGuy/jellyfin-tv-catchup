# Project plan

See the [implementation plan](DRAFT.md) for scope, design decisions, and acceptance tests.

The target is Jellyfin Server and Web 12.4. The plugin owns the archive data and the media access rules. The Web patch adds the programme action to the Live TV guide.

## Upstream constraints

- The [M3U parser](https://github.com/jellyfin/jellyfin/blob/v12.4/src/Jellyfin.LiveTv/TunerHosts/M3uParser.cs) does not keep catch-up attributes.
- The [guide importer](https://github.com/jellyfin/jellyfin/blob/v12.4/src/Jellyfin.LiveTv/Guide/GuideManager.cs) imports a limited range before the current time.
- The [Web guide](https://github.com/jellyfin/jellyfin-web/blob/v12.4/src/components/guide/guide.js) limits date selection to the current day and later days. The standard programme playback action selects the live channel.
- The [server API setup](https://github.com/jellyfin/jellyfin/blob/v12.4/Jellyfin.Server/Extensions/ApiServiceCollectionExtensions.cs) includes plugin controllers.
