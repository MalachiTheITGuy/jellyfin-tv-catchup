"""Verify unavailable, expired, short, and cancelled archive recording transfers."""
import argparse
from datetime import datetime, timedelta, timezone
import os
from pathlib import Path
from urllib.parse import urlencode
from uuid import uuid4

from api import ADMIN, PLUGIN_ID, authenticate, channels, decode_media, request, wait_for
from dvr_restart import list_files, set_policy, set_sources


def verify(container, origin, mode_file, password):
    admin = authenticate(ADMIN, password)
    admin_info = request("Users/Me", token=admin)
    policy_path = f'Users/{admin_info["Id"]}/Policy'
    config_path = f"Plugins/{PLUGIN_ID}/Configuration"
    config = request(config_path, token=admin)
    policy = admin_info["Policy"]
    set_policy(admin, policy_path, policy)
    try:
        mode_file.write_text("normal", encoding="utf-8")
        source = dict(config["Sources"][0], Id=f"dvr-faults-{uuid4().hex[:10]}",
                      PlaylistUrl=f"{origin}/playlist.m3u", GuideUrl=f"{origin}/guide.xml",
                      ArchiveOrigin=origin)
        set_sources(admin, config_path, dict(config, Sources=[source]))
        end = datetime.now(timezone.utc).replace(hour=0, minute=0, second=0, microsecond=0)
        channel = next(item for item in channels(admin) if item["Name"] == "Catch-up Lab")
        query = urlencode({"channelIds": channel["Id"], "start": (end - timedelta(hours=1)).isoformat(),
                           "end": end.isoformat()})
        programmes = request(f"Catchup/Guide?{query}", token=admin)["Items"]
        recorded_names = {item["Name"] for item in request("LiveTv/Recordings", token=admin)["Items"]}
        selections = [item for item in programmes if item["Name"] not in recorded_names][-5:]
        assert len(selections) == 5, "Expected five unused programmes from the previous day"
        routes = [f'Catchup/Recordings/{item["Id"]}' for item in selections]

        successful = selections[0]
        request(routes[0], 202, body={}, token=admin)
        wait_for(lambda: request(routes[0], token=admin)["State"] == "Completed", "the saved recording")

        mode_file.write_text("offline", encoding="utf-8")

        def saved():
            return next((item for item in request("LiveTv/Recordings", token=admin)["Items"]
                         if item["Name"] == successful["Name"]), None)

        item = wait_for(saved, "the saved recording in native Recordings")
        decode_media(request(f'Videos/{item["Id"]}/stream?static=true', token=admin),
                     successful["Name"].split()[0].lower())

        for mode, route in zip(("offline", "expired", "short"), routes[1:4]):
            mode_file.write_text(mode, encoding="utf-8")
            request(route, 202, body={}, token=admin)
            wait_for(lambda: request(route, token=admin)["State"] == "Error", f"the {mode} failure")

        mode_file.write_text("slow", encoding="utf-8")
        timer_id = request(routes[4], 202, body={}, token=admin)["TimerId"]
        wait_for(lambda: request(routes[4], token=admin)["State"] == "InProgress", "the running archive timer")
        assert request(f"LiveTv/Timers/{timer_id}", token=admin)["Id"] == timer_id
        request(f"LiveTv/Timers/{timer_id}", 204, method="DELETE", token=admin)
        request(routes[4], 404, token=admin)

        failed_names = {item["Name"] for item in selections[1:]}
        assert not (failed_names & {item["Name"] for item in request("LiveTv/Recordings", token=admin)["Items"]})
        options = request("System/Configuration/livetv", token=admin)
        destination = options.get("RecordingPath") or "/config/data/livetv/recordings"
        wait_for(lambda: not list_files(container, destination, "*.part"), "partial file cleanup")
        print("Outage playback, unavailable and expired sources, truncated input, and native cancellation passed.")
    finally:
        mode_file.write_text("normal", encoding="utf-8")
        try:
            set_sources(admin, config_path, config)
        finally:
            request(policy_path, 204, body=policy, token=admin)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--container", required=True, help="Disposable Jellyfin container.")
    parser.add_argument("--fixture", required=True, help="Fault fixture URL reachable by Jellyfin.")
    parser.add_argument("--mode-file", required=True, type=Path, help="Control file used by the fault fixture.")
    args = parser.parse_args()
    verify(args.container, args.fixture.rstrip("/"), args.mode_file, os.environ["JELLYFIN_TEST_PASSWORD"])
