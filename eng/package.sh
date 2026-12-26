#!/usr/bin/env bash
# Builds everything a release ships, on Linux or macOS:
#   tausharp-<version>-<rid>.zip or .tar.gz   self-contained tausharp and tausharp-desktop, no .NET needed on the machine
#   *.nupkg                              the libraries, for people who write extensions
#   SHA256SUMS
# Usage: eng/package.sh <version> <output folder> [rid or "libraries"...]
# Without a last argument it builds everything. release.yml builds each part on a machine of its own.
set -euo pipefail

version="$1"
mkdir -p "$2"
out="$(cd "$2" && pwd)"
shift 2
parts=("$@")
if [[ ${#parts[@]} -eq 0 ]]; then
  parts=(win-x64 win-arm64 linux-x64 linux-arm64 osx-x64 osx-arm64 libraries)
fi

cd "$(dirname "$0")/.."
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

for rid in "${parts[@]}"; do
  if [[ "$rid" == libraries ]]; then
    for project in src/*/*.csproj; do
      if [[ "$project" == src/TauSharp.Cli/* || "$project" == src/TauSharp.Desktop/* || "$project" == src/TauSharp.Ui/* || "$project" == src/TauSharp.Remote/* || "$project" == src/TauSharp.Mobile*/* ]]; then continue; fi
      dotnet pack "$project" --configuration Release --output "$out" -p:Version="$version" -p:DebugType=embedded
    done
    continue
  fi
  name="tausharp-$version-$rid"
  echo "== $name"
  # A plain folder, not trimmed, not AOT and not a single file: tausharp loads extension DLLs and compiles .cs extensions
  # at run time, which needs its assemblies and the framework's as files on disk.
  # Both programs go into one folder and share .NET and the libraries there. The desktop app comes last, because on Linux
  # it brings the native Skia library that fits.
  for app in Cli Desktop; do
    dotnet publish "src/TauSharp.$app/TauSharp.$app.csproj" \
      --configuration Release --runtime "$rid" --self-contained true --output "$work/$name" \
      -p:Version="$version" -p:PublishReadyToRun=true \
      -p:PublishSingleFile=false -p:PublishTrimmed=false -p:PublishAot=false -p:DebugType=embedded
  done
  # Our own symbols are embedded. What is left belongs to native libraries, 100 MB on Windows.
  find "$work/$name" -name '*.pdb' -delete
  for extra in LICENSE NOTICE LICENSE-pi.txt THIRD-PARTY-NOTICES.md README.md; do
    if [[ -f "$extra" ]]; then cp "$extra" "$work/$name/"; fi
  done
  # The updater replaces exactly these files. The list also marks a folder that may update itself.
  (cd "$work/$name" && find . -type f | sed 's|^\./||' | LC_ALL=C sort > "$work/files" && mv "$work/files" tausharp.files)
  if [[ "$rid" == win-* ]]; then
    (cd "$work" && zip -qr "$out/$name.zip" "$name")
  else
    tar -C "$work" -czf "$out/$name.tar.gz" "$name"
  fi
  rm -rf "${work:?}/$name"
done

cd "$out"
rm -f SHA256SUMS
if command -v sha256sum > /dev/null; then sha256sum -- * > "$work/sums"; else shasum -a 256 -- * > "$work/sums"; fi
mv "$work/sums" SHA256SUMS
cat SHA256SUMS
