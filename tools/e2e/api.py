"""Set up and test the catch-up plugin on a disposable Jellyfin 12.4 server."""

import argparse
from array import array
from datetime import datetime, timedelta, timezone
import json
import os
import subprocess
import time
from urllib.error import HTTPError
from urllib.parse import urlencode, urljoin, urlsplit
from urllib.request import Request, urlopen

PLUGIN_ID = "26104f9d-743e-42a8-a043-f2ce65edec27"
AUTHORIZATION = 'MediaBrowser Client="CatchupTest", Device="Test", DeviceId="catchup-test", Version="1"'
URL = os.environ.get("JELLYFIN_URL", "http://127.0.0.1:18096").rstrip("/")
ADMIN = os.environ.get("JELLYFIN_ADMIN", "catchup-admin")
VIEWER = os.environ.get("JELLYFIN_VIEWER", "catchup-viewer")


def request(path, expected=200, *, body=None, token=None, method=None):
    headers = {"Authorization": AUTHORIZATION}
    if token:
        headers["Authorization"] += f', Token="{token}"'
    if body is not None:
        headers["Content-Type"] = "application/json"
    data = None if body is None else json.dumps(body).encode()
    url = f"{URL}/{path.lstrip('/')}"
    req = Request(url, data, headers, method=method)
    try:
        response = urlopen(req, timeout=40)
    except HTTPError as error:
        if error.code == expected:
            return None
        raise AssertionError(f"{req.get_method()} {urlsplit(url).path}: HTTP {error.code}, expected {expected}") from None
    with response:
        if response.status != expected:
            raise AssertionError(f"{req.get_method()} {urlsplit(url).path}: HTTP {response.status}, expected {expected}")
        content = response.read()
        if content and "json" in response.headers.get("Content-Type", ""):
            return json.loads(content)
        return content


def authenticate(user, password):
    return request("Users/AuthenticateByName", body={"Username": user, "Pw": password})["AccessToken"]


def wait_for(get_data, description, timeout=45):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        result = get_data()
        if result:
            return result
        time.sleep(0.5)
    raise AssertionError(f"Timed out while waiting for {description}")


def refresh_task(key, admin):
    tasks = request("ScheduledTasks", token=admin)
    task = next(item for item in tasks if item["Key"] == key)
    request(f'ScheduledTasks/Running/{task["Id"]}', 204, body={}, token=admin)


def channels(admin):
    return request("LiveTv/Channels", token=admin)["Items"]


def setup(password, fixture):
    public = request("System/Info/Public")
    assert not public["StartupWizardCompleted"], "Use a new disposable server for setup"
    request("Startup/User")
    request("Startup/Configuration", 204, body={
        "UICulture": "en-US",
        "MetadataCountryCode": "US",
        "PreferredMetadataLanguage": "en",
    })
    request("Startup/User", 204, body={"Name": ADMIN, "Password": password})
    request("Startup/Complete", 204, body={})
    admin = authenticate(ADMIN, password)
    viewer = request("Users/New", body={"Name": VIEWER, "Password": password}, token=admin)
    policy = viewer["Policy"]
    policy["EnableLiveTvAccess"] = False
    request(f'Users/{viewer["Id"]}/Policy', 204, body=policy, token=admin)
    request("LiveTv/TunerHosts", body={
        "Type": "m3u", "Url": f"{fixture}/playlist.m3u", "FriendlyName": "Catch-up Lab",
    }, token=admin)
    request("LiveTv/ListingProviders", body={
        "Type": "xmltv", "Path": f"{fixture}/guide.xml",
    }, token=admin)
    refresh_task("RefreshGuide", admin)
    channel = wait_for(lambda: next((channel for channel in channels(admin)
                                    if channel["Name"] == "Catch-up Lab"), None), "the test channel")
    request(f"Plugins/{PLUGIN_ID}/Configuration", 204, body={"Sources": [{
        "Id": "test",
        "PlaylistUrl": f"{fixture}/playlist.m3u",
        "GuideUrl": f"{fixture}/guide.xml",
        "ArchiveOrigin": fixture,
        "ChannelMappings": [{"TvgId": "catchup-lab", "ChannelId": channel["Id"]}],
    }]}, token=admin)
    refresh_task("RefreshIptvCatchupHistory", admin)
    wait_for(lambda: request("Catchup/Window", token=admin).get("StartDate"), "the archive window")
    print("Test server setup complete.")


def completed_manifest(path, token):
    manifest = request(path, token=token).decode()
    return manifest if "#EXT-X-ENDLIST" in manifest else None


def decode_media(segment, expected):
    pixel = subprocess.run(
        ["ffmpeg", "-loglevel", "error", "-i", "pipe:0", "-frames:v", "1",
         "-vf", "scale=1:1,format=rgb24", "-f", "rawvideo", "pipe:1"],
        check=True, input=segment, capture_output=True,
    ).stdout
    assert len(pixel) == 3, "No decoded RGB pixel"
    assert pixel[("red", "green", "blue").index(expected)] == max(pixel), f"Expected {expected} video"
    sound = subprocess.run(
        ["ffmpeg", "-loglevel", "error", "-i", "pipe:0", "-vn", "-ac", "1", "-ar", "48000",
         "-ss", "0.1", "-t", "0.5", "-f", "s16le", "pipe:1"],
        check=True, input=segment, capture_output=True,
    ).stdout
    samples = array("h", sound)
    assert len(samples) == 24000
    frequency = sum(previous <= 0 < current for previous, current in zip(samples, samples[1:])) * 2
    expected_frequency = {"blue": 440, "green": 550, "red": 660}[expected]
    assert abs(frequency - expected_frequency) <= 4, f"Expected {expected_frequency} Hz, got {frequency} Hz"



def verify(password):
    admin = authenticate(ADMIN, password)
    viewer = authenticate(VIEWER, password)
    assert request("System/Info/Public")["Version"] == "12.4.0"
    viewer_info = request("Users/Me", token=viewer)
    assert viewer_info["Policy"]["EnableLiveTvAccess"] is False
    request("Catchup/Window", 401)
    request("Catchup/Window", 403, token=viewer)
    refresh_task("RefreshIptvCatchupHistory", admin)
    start = datetime.now(timezone.utc) - timedelta(hours=23)
    end = datetime.now(timezone.utc)
    channel = next(channel for channel in channels(admin) if channel["Name"] == "Catch-up Lab")
    query = urlencode({"channelIds": channel["Id"], "start": start.isoformat(), "end": end.isoformat()})
    path = f"Catchup/Guide?{query}"
    request(path, 401)
    request(path, 403, token=viewer)
    guide = request(path, token=admin)
    assert all(item["CanCatchup"] and datetime.fromisoformat(item["EndDate"]) <= end for item in guide["Items"])
    assert len(guide["Items"]) >= 3
    first = guide["Items"][-3]
    second = guide["Items"][-2]
    assert first["Name"].split()[0] != second["Name"].split()[0]
    grant_paths = []
    try:
        for item in [first, second]:
            path = f'Catchup/Playback/{item["Id"]}'
            request(path, 401, body={})
            request(path, 403, body={}, token=viewer)
            grant = request(path, body={}, token=admin)
            assert grant["DurationSeconds"] == 60
            grant_paths.append((grant, item))

        for grant, item in grant_paths:
            manifest_path = grant["Url"]
            assert manifest_path == f'Catchup/Media/{grant["Token"]}/index.m3u8'
            manifest = wait_for(lambda: completed_manifest(manifest_path, admin), "the VOD end marker")
            assert "://" not in manifest and "archive.ts" not in manifest
            segment = next(line for line in manifest.splitlines() if line and not line.startswith("#"))
            request(manifest_path, 401)
            request(urljoin(manifest_path, segment), 401)
            decode_media(request(urljoin(manifest_path, segment), token=admin), item["Name"].split()[0].lower())
            invalid_token = ("0" if grant["Token"][0] != "0" else "1") + grant["Token"][1:]
            request(manifest_path.replace(grant["Token"], invalid_token), 404, token=admin)
            request(f'Catchup/Playback/{grant["Token"]}', 204, method="DELETE", token=admin)
            request(manifest_path, 404, token=admin)
            request(urljoin(manifest_path, segment), 404, token=admin)
    finally:
        for grant, _ in grant_paths:
            request(f'Catchup/Playback/{grant["Token"]}', 204, method="DELETE", token=admin)

    verify_permission_withdrawal(admin, viewer, viewer_info, first["Id"])
    verify_timer(admin, channel["Id"])
    print("Guide, simultaneous grants, video and audio, grant deletion, permission withdrawal, and native timers passed.")


def verify_permission_withdrawal(admin, viewer, viewer_info, programme_id):
    policy_path = f'Users/{viewer_info["Id"]}/Policy'
    denied = viewer_info["Policy"]
    allowed = dict(denied, EnableLiveTvAccess=True)
    grant = None
    request(policy_path, 204, body=allowed, token=admin)
    try:
        grant = request(f"Catchup/Playback/{programme_id}", body={}, token=viewer)
        manifest_path = grant["Url"]
        manifest = wait_for(lambda: completed_manifest(manifest_path, viewer), "the viewer VOD end marker")
        segment = next(line for line in manifest.splitlines() if line and not line.startswith("#"))
        request(urljoin(manifest_path, segment), token=viewer)
        request(manifest_path, 404, token=admin)
        request(urljoin(manifest_path, segment), 404, token=admin)
        # A different authorized user cannot delete the viewer's grant.
        request(f'Catchup/Playback/{grant["Token"]}', 204, method="DELETE", token=admin)
        request(manifest_path, token=viewer)
        request(policy_path, 204, body=denied, token=admin)
        request(manifest_path, 403, token=viewer)
        request(urljoin(manifest_path, segment), 403, token=viewer)
    finally:
        if grant is not None:
            request(policy_path, 204, body=allowed, token=admin)
            try:
                request(f'Catchup/Playback/{grant["Token"]}', 204, method="DELETE", token=viewer)
            finally:
                request(policy_path, 204, body=denied, token=admin)
        else:
            request(policy_path, 204, body=denied, token=admin)


def verify_timer(admin, channel_id):
    refresh_task("RefreshGuide", admin)
    query = urlencode({
        "ChannelIds": channel_id,
        "MinStartDate": (datetime.now(timezone.utc) + timedelta(minutes=10)).isoformat(),
        "Limit": 1,
        "SortBy": "StartDate",
    })
    programmes = wait_for(lambda: request(f"LiveTv/Programs?{query}", token=admin)["Items"],
                          "future Live TV programmes")
    programme_id = programmes[0]["Id"]
    existing = {timer["Id"] for timer in request("LiveTv/Timers", token=admin)["Items"]}
    defaults = request(f"LiveTv/Timers/Defaults?programId={programme_id}", token=admin)
    request("LiveTv/Timers", 204, body=defaults, token=admin)
    timers = request("LiveTv/Timers", token=admin)["Items"]
    created = next(timer for timer in timers if timer["Id"] not in existing
                   and timer["ProgramId"].replace("-", "") == programme_id.replace("-", ""))
    request(f'LiveTv/Timers/{created["Id"]}', 204, method="DELETE", token=admin)
    assert all(timer["Id"] != created["Id"] for timer in request("LiveTv/Timers", token=admin)["Items"])



if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("operation", choices=["setup", "verify"])
    parser.add_argument("--fixture", default="http://172.18.0.1:18097")
    args = parser.parse_args()
    password = os.environ["JELLYFIN_TEST_PASSWORD"]
    if args.operation == "setup":
        setup(password, args.fixture.rstrip("/"))
    else:
        verify(password)
