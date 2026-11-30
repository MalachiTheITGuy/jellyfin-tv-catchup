"""Test archive restart recovery and regular DVR on a disposable Docker server."""
import argparse
from datetime import datetime, timedelta, timezone
import os
from pathlib import Path
import subprocess
from urllib.parse import urlencode
from uuid import uuid4

from api import ADMIN, PLUGIN_ID, authenticate, channels, decode_media, refresh_task, request, wait_for
from dvr import previous_day_programme


def docker(*arguments, **options):
    return subprocess.check_output(["docker", *arguments], text=True, **options).strip()


def wait_for_server():
    def is_ready():
        try:
            return request("System/Info/Public").get("StartupWizardCompleted")
        except (AssertionError, OSError):
            return False

    wait_for(is_ready, "Jellyfin startup")


def restart(container, interrupted=False):
    if interrupted:
        docker("kill", "--signal", "KILL", container)
        docker("start", container)
    else:
        docker("restart", "--time", "10", container)
    wait_for_server()


def list_files(container, directory, pattern):
    return docker("exec", container, "find", directory, "-type", "f", "-name", pattern).splitlines()


def set_policy(admin, policy_path, original):
    request(policy_path, 204, body=dict(original, EnableLiveTvManagement=True), token=admin)


def set_sources(admin, config_path, config):
    request(config_path, 204, body=config, token=admin)
    refresh_task("RefreshIptvCatchupHistory", admin)
    wait_for(lambda: request("Catchup/Window", token=admin).get("StartDate"), "the archive guide")


def record_live(admin, container, destination, marker):
    channel = next(item for item in channels(admin) if item["Name"] == "Catch-up Lab")
    def active_programme():
        minimum_end = datetime.now(timezone.utc) + timedelta(seconds=15)
        query = urlencode({"ChannelIds": channel["Id"], "IsAiring": True,
                           "MinEndDate": minimum_end.isoformat()})
        items = request(f"LiveTv/Programs?{query}", token=admin)["Items"]
        return items[0] if items else None

    programme = wait_for(active_programme, "a programme currently on air")
    defaults = request(f'LiveTv/Timers/Defaults?programId={programme["Id"]}', token=admin)
    preceding = (docker("exec", container, "cat", marker).splitlines()
                 if list_files(container, destination, "postprocess.log") else [])
    request("LiveTv/Timers", 204, token=admin, body=defaults)

    def completed():
        if not list_files(container, destination, "postprocess.log"):
            return None

        entries = docker("exec", container, "cat", marker).splitlines()
        return entries[-1] if len(entries) == len(preceding) + 1 else None

    filename = wait_for(completed, "the live recording post-processor", timeout=85)
    assert filename.startswith(destination + "/"), "Live DVR ignored the configured directory"
    assert filename in list_files(container, destination, "*.ts")
    assert str(Path(filename).with_suffix(".nfo")) in list_files(container, destination, "*.nfo")
    print("Regular live DVR used the same configured destination, NFO writer, and post-processor.")


def verify(container, origin, mode_file, password):
    admin = authenticate(ADMIN, password)
    admin_info = request("Users/Me", token=admin)
    policy_path = f'Users/{admin_info["Id"]}/Policy'
    config_path = f"Plugins/{PLUGIN_ID}/Configuration"
    options_path = "System/Configuration/livetv"
    policy = admin_info["Policy"]
    config = request(config_path, token=admin)
    options = request(options_path, token=admin)
    suffix = uuid4().hex[:10]
    destination = f"/config/dvr-test-{suffix}"
    marker = destination + "/postprocess.log"
    processor = destination + "/postprocess.sh"
    docker("exec", container, "mkdir", "-p", destination)
    docker("exec", "-i", container, "tee", processor,
           input=f'#!/bin/sh\nprintf "%s\\n" "$1" >> {marker}\n')
    docker("exec", container, "chmod", "+x", processor)
    set_policy(admin, policy_path, policy)
    try:
        request(options_path, 204, token=admin, body=dict(
            options, RecordingPath=destination, SaveRecordingNFO=True,
            RecordingPostProcessor=processor, RecordingPostProcessorArguments='"{path}"',
        ))
        source = dict(config["Sources"][0], Id=f"dvr-restart-{suffix}", PlaylistUrl=f"{origin}/playlist.m3u",
                      GuideUrl=f"{origin}/guide.xml", ArchiveOrigin=origin)
        set_sources(admin, config_path, dict(config, Sources=[source]))
        programme = previous_day_programme(admin)
        route = f'Catchup/Recordings/{programme["Id"]}'

        def status():
            return request(route, token=admin)

        mode_file.write_text("slow", encoding="utf-8")
        timer_id = request(route, 202, body={}, token=admin)["TimerId"]

        def partially_written():
            state = status()
            assert state["State"] != "Error"
            partials = list_files(container, destination, "*.part")
            return (state["State"] == "InProgress" and state.get("Progress", 0) > 0 and partials)

        wait_for(partially_written, "a partial archive file and nonzero progress")
        mode_file.write_text("normal", encoding="utf-8")
        restart(container, interrupted=True)
        admin = authenticate(ADMIN, password)

        def completed():
            result = status()
            assert result["TimerId"] == timer_id, "Restart created a different timer"
            assert result["State"] != "Error", "Archive timer failed after restart"
            return result if result["State"] == "Completed" else None

        result = wait_for(completed, "archive completion after interruption")
        assert result["Progress"] == 100
        paths = list_files(container, destination, "*.ts")
        assert len(paths) == 1
        assert list_files(container, destination, "*.part") == []
        assert str(Path(paths[0]).with_suffix(".nfo")) in list_files(container, destination, "*.nfo")

        def recorded_item():
            return next((item for item in request("LiveTv/Recordings", token=admin)["Items"]
                         if item["Name"] == programme["Name"]), None)

        item = wait_for(recorded_item, "the recovered archive in Recordings")
        content = request(f'Videos/{item["Id"]}/stream?static=true', token=admin)
        decode_media(content, programme["Name"].split()[0].lower())
        assert wait_for(lambda: list_files(container, destination, "postprocess.log"),
                        "archive post-processing")
        assert docker("exec", container, "cat", marker).splitlines() == paths

        restart(container)
        admin = authenticate(ADMIN, password)
        assert completed()["Progress"] == 100
        assert request(route, 202, body={}, token=admin)["TimerId"] == timer_id
        assert list_files(container, destination, "*.ts") == paths
        assert docker("exec", container, "cat", marker).splitlines() == paths
        print("Interrupted archive resumed under the same timer. A second restart kept one file and one post-processor call.")
        record_live(admin, container, destination, marker)
    finally:
        mode_file.write_text("normal", encoding="utf-8")
        wait_for_server()
        admin = authenticate(ADMIN, password)
        try:
            request(options_path, 204, body=options, token=admin)
            set_sources(admin, config_path, config)
        finally:
            request(policy_path, 204, body=policy, token=admin)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--container", required=True, help="Disposable Jellyfin container. This test restarts it.")
    parser.add_argument("--fixture", required=True, help="Fault fixture URL reachable by Jellyfin.")
    parser.add_argument("--mode-file", required=True, type=Path, help="Control file used by the fault fixture.")
    args = parser.parse_args()
    verify(args.container, args.fixture.rstrip("/"), args.mode_file, os.environ["JELLYFIN_TEST_PASSWORD"])
