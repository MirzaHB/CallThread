#!/usr/bin/env bash
# Packs CallThread into a local NuGet feed so `dnx CallThread` (used by the Claude Code plugin)
# runs your local build instead of a published package. Safe to re-run after every change.
set -euo pipefail

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
feed="$repo/artifacts/local-feed"
source_name="callthread-local"

mkdir -p "$feed"
rm -f "$feed"/CallThread.*.nupkg
dotnet pack "$repo/src/CallThread.Server" -c Release -o "$feed" -nologo -v q

# dnx caches a package per version; drop the cached copy so the new build is picked up.
rm -rf "${NUGET_PACKAGES:-$HOME/.nuget/packages}/callthread"

if ! dotnet nuget list source | grep -q "$source_name"; then
  dotnet nuget add source "$feed" --name "$source_name" >/dev/null
  echo "Added NuGet source '$source_name' -> $feed"
fi

echo "Packed $(ls "$feed"/CallThread.*.nupkg | xargs -n1 basename) into $feed"
echo "Restart Claude Code (or run /mcp and reconnect callthread) to use the new build."
