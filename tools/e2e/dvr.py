"""Test archive recording on a disposable Jellyfin server with the DVR patch."""
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta, timezone
import os
from urllib.error import HTTPError
from urllib.parse import urlencode
from urllib.request import Request, urlopen

from api import ADMIN, AUTHORIZATION, URL, VIEWER, authenticate, channels, decode_media, request, wait_for


def previous_day_programme(admin):
    end = datetime.now(timezone.utc).replace(hour=0, minute=0, second=0, microsecond=0)
    start = end - timedelta(hours=2)
    channel = next(item for item in channels(admin) if item["Name"] == "Catch-up Lab")
    query = urlencode({"channelIds": channel["Id"], "start": start.isoformat(), "end": end.isoformat()})
    programmes = request(f"Catchup/Guide?{query}", token=admin)["Items"]
    assert programmes, "Expected a programme from the previous UTC day"
    for programme in reversed(programmes):
        route = f'Catchup/Recordings/{programme["Id"]}'
        headers = {"Authorization": f'{AUTHORIZATION}, Token="{admin}"'}
        try:
            with urlopen(Request(f"{URL}/{route}", headers=headers), timeout=10):
                continue
        except HTTPError as error:
            if error.code == 404:
                return programme
            raise

    raise AssertionError("No unused programme in the test range")


def verify(password):
    admin = authenticate(ADMIN, password)
    viewer = authenticate(VIEWER, password)
    admin_info = request("Users/Me", token=admin)
    admin_policy_route = f'Users/{admin_info["Id"]}/Policy'
    original = admin_info["Policy"]
    request(admin_policy_route, 204, body=dict(original, EnableLiveTvManagement=True), token=admin)
    try:
        verify_recording(admin, viewer)
    finally:
        request(admin_policy_route, 204, body=original, token=admin)


def verify_recording(admin, viewer):
    programme = previous_day_programme(admin)
    assert programme["CanRecordFromArchive"] is True
    route = f'Catchup/Recordings/{programme["Id"]}'
    request(route, 401, body={})
    viewer_info = request("Users/Me", token=viewer)
    policy_route = f'Users/{viewer_info["Id"]}/Policy'
    original = viewer_info["Policy"]
    request(policy_route, 204,
            body=dict(original, EnableLiveTvAccess=True, EnableLiveTvManagement=False), token=admin)
    try:
        request(route, 403, body={}, token=viewer)
    finally:
        request(policy_route, 204, body=original, token=admin)

    with ThreadPoolExecutor(max_workers=2) as executor:
        starts = list(executor.map(lambda _: request(route, 202, body={}, token=admin), range(2)))
    timer_id = starts[0]["TimerId"]
    assert starts[1]["TimerId"] == timer_id, "Duplicate archive requests created separate timers"

    def completed():
        status = request(route, token=admin)
        assert status["TimerId"] == timer_id
        assert status["State"] != "Error", "The native archive timer failed"
        if "Progress" in status:
            assert 0 <= status["Progress"] <= 100
            if status["State"] == "Completed":
                assert status["Progress"] == 100
        return status["State"] == "Completed"

    wait_for(completed, "archive timer completion")

    def indexed_recording():
        recordings = request("LiveTv/Recordings", token=admin)["Items"]
        return next((item for item in recordings if item["Name"] == programme["Name"]), None)

    item = wait_for(indexed_recording, "the programme in native Recordings")
    assert 58 <= item["RunTimeTicks"] / 10_000_000 <= 62
    stream = request(f'Videos/{item["Id"]}/stream?static=true', token=admin)
    decode_media(stream, programme["Name"].split()[0].lower())
    print("Prior-day programme, DVR permission, concurrent deduplication, completion, native Recordings, and saved picture and sound passed.")


if __name__ == "__main__":
    verify(os.environ["JELLYFIN_TEST_PASSWORD"])
