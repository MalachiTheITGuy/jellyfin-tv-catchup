#!/usr/bin/env python3
"""Build the distributable plugin zip and its sha256 sidecar for a release tag.

Usage: python3 tools/package_release.py v1.2.0

Produces:
  dist/jellyfin-iptv-catchup-<version>.zip          (dll + hls.LICENSE + meta.json)
  dist/jellyfin-iptv-catchup-<version>.zip.sha256   (sha256sum-compatible sidecar)

The tag must match <Version> in the plugin csproj, which keeps the assembly,
the meta.json entry and the catalog manifest in lockstep.
"""
import argparse
import hashlib
import json
import re
import sys
import zipfile
from datetime import datetime, timezone
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CSPROJ = ROOT / "src" / "Jellyfin.Plugin.TvCatchup" / "Jellyfin.Plugin.TvCatchup.csproj"
DLL = ROOT / "src" / "Jellyfin.Plugin.TvCatchup" / "bin" / "Release" / "net10.0" / "Jellyfin.Plugin.TvCatchup.dll"
LICENSE = ROOT / "src" / "Jellyfin.Plugin.TvCatchup" / "WebIntegration" / "hls.LICENSE"
DIST = ROOT / "dist"
GUID = "26104f9d-743e-42a8-a043-f2ce65edec27"
NAME = "IPTV Catch-up"
TARGET_ABI = "12.4.0.0"


def fail(message: str) -> None:
    print(f"error: {message}", file=sys.stderr)
    sys.exit(1)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("tag", help="release tag, e.g. v1.2.0")
    args = parser.parse_args()

    if not re.fullmatch(r"v\d+\.\d+\.\d+", args.tag):
        fail(f"tag {args.tag!r} must look like vMAJOR.MINOR.PATCH")
    version = args.tag[1:]

    match = re.search(r"<Version>([^<]+)</Version>", CSPROJ.read_text(encoding="utf-8"))
    if not match:
        fail(f"no <Version> element in {CSPROJ}")
    if match.group(1) != version:
        fail(
            f"tag {args.tag} does not match csproj Version {match.group(1)} — "
            "bump <Version> in the plugin csproj to match before tagging"
        )

    if not DLL.is_file():
        fail(f"{DLL} not found — run 'dotnet build -c Release' first")

    meta = {
        "guid": GUID,
        "name": NAME,
        "version": f"{version}.0",
        "targetAbi": TARGET_ABI,
        "timestamp": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "changelog": f"{NAME} {version}",
    }

    DIST.mkdir(exist_ok=True)
    archive = DIST / f"jellyfin-iptv-catchup-{version}.zip"
    with zipfile.ZipFile(archive, "w", compression=zipfile.ZIP_DEFLATED) as bundle:
        bundle.write(DLL, "Jellyfin.Plugin.TvCatchup.dll")
        bundle.write(LICENSE, "hls.LICENSE")
        bundle.writestr("meta.json", json.dumps(meta, indent=4) + "\n")

    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    sidecar = archive.with_suffix(archive.suffix + ".sha256")
    sidecar.write_text(f"{digest}  {archive.name}\n", encoding="utf-8")

    print(archive)
    print(sidecar)
    print(f"sha256 {digest}")


if __name__ == "__main__":
    main()
