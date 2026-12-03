#!/usr/bin/env python3
"""Insert (or refresh) a released version in the plugin catalog manifest.json.

Usage: python3 tools/update_manifest.py v1.2.0

Reads dist/jellyfin-iptv-catchup-<version>.zip, computes its MD5 (the checksum
field Jellyfin verifies) and writes the version entry at the top of the
matching plugin's versions list. Re-running for the same tag replaces the
entry instead of duplicating it, so workflow retries stay idempotent.
"""
import argparse
import hashlib
import json
import re
import subprocess
import sys
from datetime import datetime, timezone
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
MANIFEST = ROOT / "manifest.json"
DIST = ROOT / "dist"
GUID = "26104f9d-743e-42a8-a043-f2ce65edec27"
TARGET_ABI = "12.4.0.0"
REPO = "MalachiTheITGuy/jellyfin-tv-catchup"


def fail(message: str) -> None:
    print(f"error: {message}", file=sys.stderr)
    sys.exit(1)


def tag_changelog(tag: str) -> str:
    try:
        subject = subprocess.run(
            ["git", "tag", "-l", tag, "--format=%(subject)"],
            cwd=ROOT,
            capture_output=True,
            text=True,
            check=True,
            timeout=30,
        ).stdout.strip()
    except (OSError, subprocess.SubprocessError):
        subject = ""
    return subject or f"IPTV Catch-up {tag[1:]}"


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("tag", help="release tag, e.g. v1.2.0")
    args = parser.parse_args()

    if not re.fullmatch(r"v\d+\.\d+\.\d+", args.tag):
        fail(f"tag {args.tag!r} must look like vMAJOR.MINOR.PATCH")
    version = args.tag[1:]
    manifest_version = f"{version}.0"

    archive = DIST / f"jellyfin-iptv-catchup-{version}.zip"
    if not archive.is_file():
        fail(f"{archive} not found — run tools/package_release.py {args.tag} first")
    checksum = hashlib.md5(archive.read_bytes()).hexdigest()

    manifest = json.loads(MANIFEST.read_text(encoding="utf-8"))
    if not isinstance(manifest, list):
        fail("manifest.json must be a JSON array of plugin definitions")

    plugins = [entry for entry in manifest if entry.get("guid") == GUID]
    if len(plugins) != 1:
        fail(f"manifest.json must contain exactly one entry with guid {GUID}, found {len(plugins)}")
    plugin = plugins[0]

    entry = {
        "version": manifest_version,
        "changelog": tag_changelog(args.tag),
        "targetAbi": TARGET_ABI,
        "sourceUrl": (
            f"https://github.com/{REPO}/releases/download/{args.tag}/{archive.name}"
        ),
        "checksum": checksum,
        "timestamp": datetime.now(timezone.utc).isoformat(timespec="seconds"),
    }

    versions = [v for v in plugin.get("versions", []) if v.get("version") != manifest_version]
    plugin["versions"] = [entry] + versions

    MANIFEST.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print(f"manifest.json: {manifest_version} added ({checksum})")


if __name__ == "__main__":
    main()
