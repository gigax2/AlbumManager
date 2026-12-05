#!/usr/bin/env bash
# Builds the plugin into dist/. Works with the .NET 8 SDK or newer; see the note in the project file.
set -euo pipefail
cd "$(dirname "$0")"
dotnet build src -c Release -o dist -nodeReuse:false
echo "Built dist/Jellyfin.Plugin.HideTagged.dll"
