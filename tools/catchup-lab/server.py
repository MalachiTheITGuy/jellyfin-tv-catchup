#!/usr/bin/env python3
"""Local M3U/XMLTV catch-up fixture. Requires Python 3 and FFmpeg with libx264."""
import argparse
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory
import time
from urllib.parse import parse_qs, urlsplit
from xml.etree import ElementTree as ET

SLOT = 60
RETENTION = 86400
CHANNEL = "catchup-lab"
COLORS = ("blue", "green", "red")


def current_slot():
    return int(time.time()) // SLOT * SLOT


def color_for(start):
    return COLORS[start // SLOT % len(COLORS)]


def timestamp(epoch):
    return datetime.fromtimestamp(epoch, timezone.utc).strftime("%Y%m%d%H%M%S +0000")


def make_clips(directory):
    clips = {}
    for index, color in enumerate(COLORS):
        output = directory / f"{color}.ts"
        subprocess.run([
            "ffmpeg", "-nostdin", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", f"color=c={color}:s=320x180:r=10",
            "-f", "lavfi", "-i", f"sine=frequency={440 + index * 110}:sample_rate=48000",
            "-t", str(SLOT), "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "20",
            "-c:a", "aac", "-f", "mpegts", str(output),
        ], check=True)
        clips[color] = output
    return clips


def handler(base_url, clips, timeshift=False, archive_timestamps=True):
    class Handler(BaseHTTPRequestHandler):
        def do_GET(self):
            self.serve_fixture(send_body=True)

        def do_HEAD(self):
            self.serve_fixture(send_body=False)

        def serve_fixture(self, send_body):
            request = urlsplit(self.path)
            now = current_slot()
            path = request.path
            if path == "/playlist.m3u":
                archive = ('timeshift="7"' if timeshift else
                           f'catchup="default" catchup-days="1" '
                           f'catchup-source="{base_url}/archive.ts?utc={{utc}}&duration={{duration}}"')
                body = (f'#EXTM3U x-tvg-url="{base_url}/guide.xml"\n'
                        f'#EXTINF:-1 tvg-id="{CHANNEL}" {archive},Catch-up Lab\n{base_url}/live.m3u8\n')
                self.send_bytes(body.encode(), "audio/x-mpegurl", send_body)
            elif path == "/guide.xml":
                guide = ET.Element("tv")
                channel = ET.SubElement(guide, "channel", id=CHANNEL)
                ET.SubElement(channel, "display-name").text = "Catch-up Lab"
                for start in range(now - RETENTION, now + 3600, SLOT):
                    program = ET.SubElement(
                        guide, "programme", channel=CHANNEL,
                        start=timestamp(start), stop=timestamp(start + SLOT),
                    )
                    ET.SubElement(program, "title").text = f"{color_for(start).title()} | {timestamp(start)}"
                self.send_bytes(ET.tostring(guide, encoding="utf-8", xml_declaration=True),
                                "application/xml", send_body)
            elif path == "/live.m3u8":
                query = parse_qs(request.query)
                if timeshift and "utc" in query:
                    utc, lutc = query["utc"], query.get("lutc", [])
                    if len(utc) != 1 or len(lutc) != 1 or not all(
                            re.fullmatch(r"[0-9]{1,12}", stamp) for stamp in [utc[0], lutc[0]]):
                        self.send_error(400, "Expected Unix UTC timestamps")
                        return
                    start = int(utc[0])
                    if start % SLOT or not now - RETENTION <= start < now or int(lutc[0]) <= start:
                        self.send_error(404, "No archive at this time")
                        return
                    when = datetime.fromtimestamp(start, timezone.utc).isoformat()
                    date_tag = f"#EXT-X-PROGRAM-DATE-TIME:{when}\n" if archive_timestamps else ""
                    body = (f"#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:{SLOT}\n"
                            f"{date_tag}#EXTINF:{SLOT},\n"
                            f"/segment/{start}.ts\n#EXT-X-ENDLIST\n")
                    self.send_bytes(body.encode(), "application/vnd.apple.mpegurl", send_body)
                    return

                first = now - 3 * SLOT
                segments = [
                    f"#EXTINF:{SLOT},\n/segment/{start}.ts"
                    for start in range(first, now, SLOT)
                ]
                body = (
                    f"#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:{SLOT}\n"
                    f"#EXT-X-MEDIA-SEQUENCE:{first // SLOT}\n"
                    f"#EXT-X-DISCONTINUITY-SEQUENCE:{first // SLOT}\n"
                    + "\n#EXT-X-DISCONTINUITY\n".join(segments) + "\n"
                )
                self.send_bytes(body.encode(), "application/vnd.apple.mpegurl", send_body)
            elif path == "/archive.ts":
                query = parse_qs(request.query)
                utc = query.get("utc", [])
                if query.get("duration") != [str(SLOT)] or len(utc) != 1 or not re.fullmatch(r"[0-9]{1,12}", utc[0]):
                    self.send_error(400, "Expected a Unix UTC timestamp and a 60-second duration")
                    return
                self.send_clip(int(utc[0]), now, send_body)
            elif match := re.fullmatch(r"/segment/([0-9]{1,12})\.ts", path):
                self.send_clip(int(match[1]), now, send_body)
            else:
                self.send_error(404)

        def send_clip(self, start, now, send_body):
            if start % SLOT or start >= now:
                self.send_error(404, "No completed program at that time")
                return
            if time.time() - start > RETENTION:
                self.send_error(410, "Program expired")
                return
            clip = clips[color_for(start)]
            self.send_headers("video/mp2t", clip.stat().st_size)
            if send_body:
                with clip.open("rb") as source:
                    shutil.copyfileobj(source, self.wfile)

        def send_bytes(self, body, content_type, send_body):
            self.send_headers(content_type, len(body))
            if send_body:
                self.wfile.write(body)

        def send_headers(self, content_type, size):
            self.send_response(200)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(size))
            self.send_header("Cache-Control", "no-store")
            self.end_headers()

    return Handler


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bind", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=8097)
    parser.add_argument("--base-url", help="URL reachable from Jellyfin")
    parser.add_argument("--timeshift", action="store_true", help="Serve HLS catch-up via utc and lutc.")
    parser.add_argument("--omit-archive-timestamps", action="store_true", help="Serve timeshift without PROGRAM-DATE-TIME.")
    args = parser.parse_args()
    if not shutil.which("ffmpeg"):
        parser.error("ffmpeg with libx264 is required")
    base_url = (args.base_url or f"http://127.0.0.1:{args.port}").rstrip("/")
    with TemporaryDirectory(prefix="jellyfin-catchup-") as temporary:
        clips = make_clips(Path(temporary))
        with ThreadingHTTPServer((args.bind, args.port), handler(base_url, clips, args.timeshift, not args.omit_archive_timestamps)) as server:
            print(f"Playlist: {base_url}/playlist.m3u", flush=True)
            try:
                server.serve_forever()
            except KeyboardInterrupt:
                pass


if __name__ == "__main__":
    main()
