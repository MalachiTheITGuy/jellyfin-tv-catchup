# Archive playback investigation

**Environment.** Jellyfin server and Web 12.4 from the `jellyfin/jellyfin:12.4` Docker image. The server reported version 12.4.0 at `/System/Info/Public`. The IPTV fixture served finite H.264/AAC transport streams from this repository.

## Native Jellyfin channels

1. Register a test `IChannel` as a singleton with an `IPluginServiceRegistrator`. Implement `IRequiresMediaInfoCallback` on the channel.
2. Return two `ChannelItemInfo` video items with different archive times and a duration of 60 seconds. Give each item a source that points to the applicable archive stream in the fixture.
3. In `IChannel.IsEnabledFor`, require the user to have `EnableLiveTvAccess`.
4. Use an administrator account to get the test channel from `GET /Channels`. Use `GET /Channels/{channelId}/Items` to get the two item IDs.
5. As the administrator, send `GET /Items/{id}/PlaybackInfo` for each item. This fills the source cache.
6. Sign in with a second account. Confirm that `GET /Users/Me` gives `Policy.EnableLiveTvAccess: false`. Send `GET /Items/{id}` and `GET /Items/{id}/PlaybackInfo` using the IDs from step 4.

Both items returned HTTP 200 on both endpoints for the second account. The playback information included the source URL in `MediaSources[].Path`. This route does not enforce the required Live TV permission on each request. Jellyfin caches the source callback result by external item ID for five minutes. [ChannelManager](https://github.com/jellyfin/jellyfin/blob/v12.4/src/Jellyfin.LiveTv/Channels/ChannelManager.cs#L384-L439)

## Decision

Use a plugin endpoint to start archive playback. Check the Live TV permission, channel access, and archive window on the server. Give the Web player a temporary URL for an HLS VOD manifest. Use the same temporary access for its segments and check that access remains valid on each media request. Keep the source URL inside the server.
