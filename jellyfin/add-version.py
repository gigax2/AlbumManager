#!/usr/bin/env python3
"""Adds a released zip to manifest.json: add-version.py <version> <zip> <download url>"""
import datetime
import hashlib
import json
import pathlib
import sys

version, zip_path, url = sys.argv[1:]
path = pathlib.Path(__file__).with_name("manifest.json")
manifest = json.loads(path.read_text())
versions = [v for v in manifest[0]["versions"] if v["version"] != version]
versions.insert(0, {
    "version": version,
    "changelog": f"https://github.com/gigax2/AlbumManager/releases/tag/jellyfin-v{version}",
    "targetAbi": "12.4.0.0",
    "sourceUrl": url,
    "checksum": hashlib.md5(pathlib.Path(zip_path).read_bytes()).hexdigest(),
    "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
})
manifest[0]["versions"] = versions
path.write_text(json.dumps(manifest, indent=2) + "\n")
