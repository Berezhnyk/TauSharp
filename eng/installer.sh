#!/usr/bin/env bash
# Builds the Windows installers from the Windows archives, in Git Bash on Windows with Inno Setup 6.7 or newer:
#   tausharp-<version>-<rid>-setup.exe
#   SHA256SUMS-installers
# Usage: eng/installer.sh <version> <folder with the archives> <output folder> [rid...]
set -euo pipefail

version="$1" folder="$2"
mkdir -p "$3"
out="$(cd "$3" && pwd)"
shift 3
rids=("$@")
if [[ ${#rids[@]} -eq 0 ]]; then rids=(win-x64 win-arm64); fi

iscc="${ISCC:-/c/Program Files (x86)/Inno Setup 6/ISCC.exe}"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

for rid in "${rids[@]}"; do
  name="tausharp-$version-$rid"
  echo "== $name-setup"
  # Git Bash on Windows has no unzip. PowerShell expands the variables, not bash.
  # shellcheck disable=SC2016
  ZIP="$(cygpath -w "$folder/$name.zip")" DESTINATION="$(cygpath -w "$work")" pwsh -NoProfile -NonInteractive -Command \
    '$ErrorActionPreference = "Stop"; Expand-Archive -LiteralPath $env:ZIP -DestinationPath $env:DESTINATION'
  # Git Bash would take the options for paths.
  MSYS2_ARG_CONV_EXCL='*' "$iscc" /Qp "/DVersion=$version" "/DArch=${rid#win-}" "/DSource=$(cygpath -w "$work/$name")" \
    "/DOutput=$(cygpath -w "$out")" "$(cygpath -w "$(dirname "$0")/windows/tausharp.iss")"
done

cd "$out"
sha256sum -- *-setup.exe > SHA256SUMS-installers
cat SHA256SUMS-installers
