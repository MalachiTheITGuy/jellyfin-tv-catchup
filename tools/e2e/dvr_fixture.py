"""Serve the normal IPTV fixture and permit controlled archive transfer faults."""
import argparse
from http.server import ThreadingHTTPServer
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
from time import sleep
from urllib.parse import parse_qs, urlsplit

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "catchup-lab"))
from server import color_for, handler, make_clips


def make_fault_handler(base_url, clips, mode_file):
    class FaultHandler(handler(base_url, clips)):
        def do_GET(self):
            request = urlsplit(self.path)
            if request.path != "/archive.ts":
                return super().do_GET()

            mode = mode_file.read_text(encoding="utf-8").strip() if mode_file.exists() else "normal"
            if mode == "offline":
                self.send_error(503)
                return
            if mode == "expired":
                self.send_error(410)
                return

            query = parse_qs(request.query)
            try:
                start = int(query["utc"][0])
            except (KeyError, ValueError, IndexError):
                return super().do_GET()

            if mode == "normal":
                return super().do_GET()

            content = clips[color_for(start)].read_bytes()
            if mode == "short":
                self.send_bytes(content[:len(content) // 4], "video/mp2t", True)
            elif mode == "slow":
                self.send_headers("video/mp2t", len(content))
                try:
                    for offset in range(0, len(content), 32768):
                        self.wfile.write(content[offset:offset + 32768])
                        self.wfile.flush()
                        sleep(1)
                except (BrokenPipeError, ConnectionResetError):
                    pass
            else:
                self.send_error(500, "Unknown fault mode")

    return FaultHandler


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--port", required=True, type=int)
    parser.add_argument("--base-url", required=True)
    parser.add_argument("--mode-file", required=True, type=Path)
    args = parser.parse_args()
    with TemporaryDirectory(prefix="jellyfin-catchup-faults-") as temporary:
        clips = make_clips(Path(temporary))
        with ThreadingHTTPServer(("0.0.0.0", args.port),
                                 make_fault_handler(args.base_url.rstrip("/"), clips, args.mode_file)) as server:
            server.serve_forever()
