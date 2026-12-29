#!/usr/bin/env bash
# Usage: release-build.sh <patch|minor|major> <Plasma Managed dir> <BepInEx core dir>
set -euo pipefail
bump=$1 managed=$2 core=$3

old=$(sed -nE 's/.*"Plasma Multiplayer", "([0-9]+\.[0-9]+\.[0-9]+)".*/\1/p' Plugin.cs)
[ -n "$old" ] || { echo "Version not found in Plugin.cs" >&2; exit 1; }
IFS=. read -r major minor patch <<<"$old"
case $bump in
  major) major=$((major+1)) minor=0 patch=0 ;;
  minor) minor=$((minor+1)) patch=0 ;;
  patch) patch=$((patch+1)) ;;
  *) echo "Unknown bump: $bump" >&2; exit 1 ;;
esac
new=$major.$minor.$patch
sed -i -E "s/(\"Plasma Multiplayer\", \")$old\"/\1$new\"/" Plugin.cs

# Build details shown in the DEBUG panel (not committed)
cat > BuildInfo.cs <<CS
namespace Visor;

internal static class BuildInfo
{
    public const string Date = "$(date -u '+%Y-%m-%d %H:%M:%S')";
    public const string SourceDir = "$PWD";
    public const string Machine = "${RUNNER_NAME:-$(hostname)}";
    public const string Sdk = "$(dotnet --version)";
}
CS

dotnet build PlasmaMultiplayer.csproj -c Release -o out -p:Original="$managed" -p:Core="$core"
echo "$new" > out/VERSION
echo "$old -> $new"
