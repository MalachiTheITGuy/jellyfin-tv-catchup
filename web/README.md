# Jellyfin Web 12.4 patch

Apply this patch in a checkout of Jellyfin Web at tag `v12.4`. The patch adds the archive action to the Live TV guide. Use the patched Web files with the Jellyfin 12.4 server and the IPTV Catch-up plugin.

## Build the Web files

Use Node.js 24 and npm 11. Run these commands in the Jellyfin Web checkout.

```sh
git apply --check /path/to/jellyfin-tv-catchup/web/jellyfin-web-v12.4.patch
git apply /path/to/jellyfin-tv-catchup/web/jellyfin-web-v12.4.patch
npm ci
npm test -- src/components/guide/catchupGuide.test.js
npm run build:production
```

For a local test with limited memory, use `npm run build:production -- --no-optimization-minimize`.

The build writes the Web files to `dist`. Configure Jellyfin to use that directory with the `--webdir` server option. Restart Jellyfin. Reload the Jellyfin page after you replace the Web files.

## Play a program

1. Sign in with a user that has Live TV access.
2. Open **Live TV**, then open **Guide**.
3. Select a date in the archive window. You can also scroll left in today's guide.
4. Select a completed program with archive access. Select **Play from archive** in the dialog.
5. Use the video controls to play, pause, or seek. Select **Close** to return to the guide.

If **Item Details** is available, select it to open the standard Jellyfin program and timer controls.

The archive player uses the local Web browser. Jellyfin Web uses the standard guide when the plugin is unavailable.
