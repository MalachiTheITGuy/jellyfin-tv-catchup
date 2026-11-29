# Native catch-up DVR on Jellyfin 12.4

The server patch adds a finite archive source to Jellyfin's DVR. It keeps the native timer and cancellation API and uses the native recording path, metadata, library, and post-processor. The provider URL stays in the plugin.

## Build

Use .NET SDK 10. Check out the Jellyfin Server tag `v12.4`. Apply the server patch in that checkout.

```sh
git apply --check /path/to/jellyfin-tv-catchup/server/jellyfin-native-dvr-v12.4.patch
git apply /path/to/jellyfin-tv-catchup/server/jellyfin-native-dvr-v12.4.patch
dotnet publish -c Release Jellyfin.Server/Jellyfin.Server.csproj -o /path/to/patched-server
```

From the plugin checkout, build the plugin against the same patched source.

```sh
dotnet build -c Release src/Jellyfin.Plugin.TvCatchup \
    -p:NativeDvrServerSource=/absolute/path/to/patched-jellyfin-source
```

Install the plugin DLL in that server's plugin directory. Use the [patched Web client](../web/README.md). Configure the recording path and post-processor in Jellyfin's Live TV settings.

A standard plugin build uses the published Jellyfin SDK. Its [guide integration](../README.md#integrate-catch-up-in-the-stock-web-guide) records to the Jellyfin recording folder on a stock server. Build against the server patch to show archive jobs in the native DVR schedule.

## Record a programme

1. Sign in with Live TV access and permission to manage Live TV recordings.
2. Select a completed programme in the guide and select **Record from archive**.
3. Check progress in the dialog. Use **Cancel recording** or the native schedule to stop an active recording.
4. Open **Recordings** after the job completes. The file remains available when the provider removes the programme.

The server stages the media in the recording directory. It checks the duration before publishing the file. Terminal errors appear in the timer status.
