# Jellyfin 12.4 end-to-end test

Use a disposable Jellyfin server. The setup command creates users and changes the Live TV configuration. The API test changes the viewer's permission and restores it after the check. Run the API and browser tests in separate sessions against the configured test server.

## Prepare the test server

Install Docker, .NET SDK 10, Python 3.10 or later, and FFmpeg with `libx264`. Build the patched Jellyfin Web 12.4 files with the [Web build instructions](../../web/README.md). Set `WEB_DIST` to the absolute path of that build directory before you run these commands.

```bash
dotnet build -c Release
docker run -d --name catchup-e2e -p 127.0.0.1:18096:8096 jellyfin/jellyfin:12.4
docker exec catchup-e2e mkdir -p /config/plugins/TvCatchup
docker cp src/Jellyfin.Plugin.TvCatchup/bin/Release/net10.0/Jellyfin.Plugin.TvCatchup.dll \
    catchup-e2e:/config/plugins/TvCatchup/
docker exec catchup-e2e sh -c 'mv /jellyfin/jellyfin-web /jellyfin/web-release && mkdir /jellyfin/jellyfin-web'
docker cp "$WEB_DIST/." catchup-e2e:/jellyfin/jellyfin-web/
docker restart catchup-e2e
```

Start the fixture in a separate terminal. The example uses the Docker bridge gateway address on a Linux host. If the server uses a different network, set the URL to an address that it can reach.

```bash
fixture_host=$(docker inspect catchup-e2e --format '{{.NetworkSettings.Networks.bridge.Gateway}}')
python3 tools/catchup-lab/server.py --bind 0.0.0.0 --port 18097 --base-url "http://$fixture_host:18097"
```

Wait until Docker shows that the test container is healthy. Set `JELLYFIN_TEST_PASSWORD` to a new password for this test server. Use the same password in the test sessions. Use the fixture base URL printed by the preceding command as `FIXTURE_URL`.

```bash
python3 tools/e2e/api.py setup --fixture "$FIXTURE_URL"
```

## API test

```bash
python3 tools/e2e/api.py verify
```

The test checks that anonymous and restricted users cannot use the guide or start playback. It opens two simultaneous grants and checks each HLS manifest, the decoded colour and tone, token validation and deletion. It then changes the viewer's Live TV permission and checks that the viewer's existing media URLs stop working. It creates and cancels a native Live TV timer for a future program.

## Browser test

Use Node.js and install Playwright in a temporary directory.

```bash
e2e_dependencies=$(mktemp -d)
npm install --prefix "$e2e_dependencies" --cache "$e2e_dependencies/cache" playwright-core
export PLAYWRIGHT_MODULE="$e2e_dependencies/node_modules/playwright-core"
node "$PLAYWRIGHT_MODULE/cli.js" install chromium firefox
node tools/e2e/browser.cjs
BROWSER_ENGINE=firefox node tools/e2e/browser.cjs
node tools/e2e/tv.cjs
```

Set `BROWSER_EXECUTABLE` if you use an existing browser executable. The browser must support H.264 and AAC. The test selects yesterday in the UTC guide, plays two different programmes, checks the first displayed frames, seeks, and plays the last second to the end. It checks that closing the player revokes access and that the normal guide works when the catch-up endpoints are unavailable.

The TV test verifies that Enter still plays the active channel. It also verifies that the remote Play command opens an archived program, and that Escape closes the player, releases access and restores focus.

Remove the test server and its test data with `docker rm -f -v catchup-e2e`. Stop the fixture in its terminal.
