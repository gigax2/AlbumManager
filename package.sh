#!/usr/bin/env bash
# Build a release zip in the layout Lidarr's plugin installer expects:
#   dist/<Repo>-v<version>.net8.0.zip  containing Lidarr.Plugin.AlbumManager.dll (+ deps.json)
# Lidarr picks the release asset whose name contains "net8.0.zip" and extracts it into
# plugins/<owner>/<repo>/.
#
# Usage: ./package.sh <version> <github-owner> <github-repo> [lidarr-bin-dir (default: .lidarr/Lidarr)]
set -euo pipefail
VERSION="${1:?version, e.g. 0.1.0}"
OWNER="${2:?GitHub owner}"
REPO="${3:?GitHub repo name}"
LIDARR_PATH="${4:-}"
cd "$(dirname "$0")"
LIDARR_PATH="${LIDARR_PATH:-$PWD/.lidarr/Lidarr}"
source scripts/dotnet-env.sh

OUT=build/package
rm -rf "$OUT" && mkdir -p "$OUT" dist
dotnet build src/Lidarr.Plugin.AlbumManager -c Release -o "$OUT" -nodeReuse:false \
  -p:LidarrPath="$LIDARR_PATH" -p:Version="$VERSION" -p:PluginOwner="$OWNER" -p:PluginRepo="$REPO"

ZIP="dist/${REPO}-v${VERSION}.net8.0.zip"
rm -f "$ZIP"
python3 - "$ZIP" "$OUT" <<'PY'
import sys, zipfile, os
zip_path, src = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as z:
    for name in ("Lidarr.Plugin.AlbumManager.dll", "Lidarr.Plugin.AlbumManager.deps.json"):
        z.write(os.path.join(src, name), name)
PY
echo "Created $ZIP"
