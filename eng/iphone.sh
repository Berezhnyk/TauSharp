#!/usr/bin/env bash
# Builds the iPhone app on a Mac: <output folder>/tausharp-<version>-iphone.ipa
# It is not signed. Whoever installs it signs it with their own Apple account, for example with Sideloadly.
# Usage: eng/iphone.sh <version> <output folder>
set -euo pipefail

version="$1"
mkdir -p "$2"
out="$(cd "$2" && pwd)"
cd "$(dirname "$0")/.."
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# Apple allows only numbers here. A pre-release has the number of its release.
number="${version%%-*}"
# TestFlight takes each build number once, and only higher ones.
build="$(($(date +%s) / 60))"
dotnet build src/TauSharp.Mobile.iOS/TauSharp.Mobile.iOS.csproj --configuration Release --runtime ios-arm64 \
  -p:Version="$version" -p:ApplicationDisplayVersion="$number" -p:ApplicationVersion="$build" -p:EnableCodeSigning=false

mkdir "$work/Payload"
cp -R src/TauSharp.Mobile.iOS/bin/Release/net11.0-ios/ios-arm64/*.app "$work/Payload/"
for extra in LICENSE NOTICE LICENSE-pi.txt THIRD-PARTY-NOTICES.md; do cp "$extra" "$work"/Payload/*.app/; done
rm -f "$out/tausharp-$version-iphone.ipa"
(cd "$work" && zip -qry "$out/tausharp-$version-iphone.ipa" Payload)
ls -l "$out"
