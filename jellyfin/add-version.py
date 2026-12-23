#!/usr/bin/env python3
"""Adds a released zip to manifest.json: add-version.py <version> <zip> <download url> [plugin name]"""
import datetime
import hashlib
import json
import pathlib
import sys

version, zip_path, url = sys.argv[1:4]
name = sys.argv[4] if len(sys.argv) > 4 else "Hide Tagged"
path = pathlib.Path(__file__).with_name("manifest.json")
manifest = json.loads(path.read_text())
plugin = next(p for p in manifest if p["name"] == name)
versions = [v for v in plugin["versions"] if v["version"] != version]
versions.insert(0, {
    "version": version,
    "changelog": url.replace("/releases/download/", "/releases/tag/").rsplit("/", 1)[0],
    "targetAbi": "12.4.0.0",
    "sourceUrl": url,
    "checksum": hashlib.md5(pathlib.Path(zip_path).read_bytes()).hexdigest(),
    "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
})
plugin["versions"] = versions
path.write_text(json.dumps(manifest, indent=2) + "\n")
