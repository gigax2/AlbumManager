# Sourced by deploy.sh / package.sh.
# DOTNET_ISOLATED_HOME=1: use a private .NET CLI home (.dotnet-home/ in this repository) with the
# first-run steps marked as done. For sandboxed containers where .NET can't create the named mutex
# its first-run/NuGet migration needs.
if [ -n "${DOTNET_ISOLATED_HOME:-}" ] && [ -z "${CI:-}" ]; then
  DOTHOME="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/.dotnet-home"
  mkdir -p "$DOTHOME/.dotnet" "$DOTHOME/.nuget/Migrations" "$DOTHOME/.local/share/NuGet/Migrations"
  SDK=$(dotnet --version 2>/dev/null || echo 8.0.0)
  touch "$DOTHOME/.dotnet/$SDK.dotnetFirstUseSentinel" "$DOTHOME/.dotnet/$SDK.aspNetCertificateSentinel" \
        "$DOTHOME/.dotnet/$SDK.toolpath.sentinel" "$DOTHOME/.nuget/Migrations/1" "$DOTHOME/.local/share/NuGet/Migrations/1"
  export HOME="$DOTHOME" DOTNET_CLI_HOME="$DOTHOME"
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
