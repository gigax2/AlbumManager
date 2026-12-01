#!/usr/bin/env bash
# Build the plugin and copy it into a Lidarr's plugins folder for testing. Restart Lidarr afterwards.
#
#   LIDARR_APPDATA  Lidarr's data folder (holds config.xml and plugins/); required
#   LIDARR_PATH     folder with Lidarr's binaries (Lidarr.Core.dll) to compile against;
#                   default: .lidarr/Lidarr in this repository
#   RESTART_CMD     optional command that restarts Lidarr, e.g. "docker restart lidarr"
set -euo pipefail
LIDARR_APPDATA="${LIDARR_APPDATA:?set LIDARR_APPDATA to the Lidarr data folder}"
DEST="$LIDARR_APPDATA/plugins/local/AlbumManager"
cd "$(dirname "$0")"

source scripts/dotnet-env.sh

dotnet build src/Lidarr.Plugin.AlbumManager -c Release -o build/dev -nodeReuse:false ${LIDARR_PATH:+-p:LidarrPath="$LIDARR_PATH"}
mkdir -p "$DEST"
cp build/dev/Lidarr.Plugin.AlbumManager.dll build/dev/Lidarr.Plugin.AlbumManager.deps.json "$DEST"/
echo "Deployed to $DEST"

if [ -n "${RESTART_CMD:-}" ]; then
  sh -c "$RESTART_CMD"
else
  echo "Restart Lidarr to load it."
fi
