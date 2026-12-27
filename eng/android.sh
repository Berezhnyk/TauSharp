#!/usr/bin/env bash
# Builds the Android app: <output folder>/tausharp-<version>-android.apk
# Needs the Android SDK in ANDROID_HOME, a JDK and `dotnet workload install android`.
# ANDROID_KEY signs it: the text of a PEM file with a private key and its certificate. Android updates an app only when the
# new version has the same signature, so there is one key for all releases. docs/phone.md says how to make it. Without it,
# the file is called tausharp-<version>-android-test.apk and has the signature of this machine, which is enough to try it.
# Usage: eng/android.sh <version> <output folder> [android-arm64|android-x64]
set -euo pipefail

version="$1"
runtime="${3:-android-arm64}"
mkdir -p "$2"
out="$(cd "$2" && pwd)"
cd "$(dirname "$0")/.."
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# Android installs only a version with the same number or a higher one over another.
build="$(($(date +%s) / 60))"
dotnet build src/TauSharp.Mobile.Android/TauSharp.Mobile.Android.csproj --configuration Release --runtime "$runtime" \
  -p:Version="$version" -p:ApplicationDisplayVersion="$version" -p:ApplicationVersion="$build"
built="src/TauSharp.Mobile.Android/bin/Release/net11.0-android/$runtime/com.berezhnyk.tausharp-Signed.apk"

signer="$(find "$ANDROID_HOME/build-tools" -name apksigner | sort -V | tail -n 1)"
if [[ -n "${ANDROID_KEY:-}" ]]; then
  apk="$out/tausharp-$version-android.apk"
  (umask 077; printf '%s\n' "$ANDROID_KEY" | tr -d '\r' > "$work/key.pem")
  (umask 077; openssl pkcs8 -topk8 -nocrypt -in "$work/key.pem" -outform DER -out "$work/key.pk8")
  openssl x509 -in "$work/key.pem" -out "$work/certificate.pem"
  "$signer" sign --key "$work/key.pk8" --cert "$work/certificate.pem" --out "$apk" "$built"
  rm -f "$apk.idsig"
else
  apk="$out/tausharp-$version-android-test.apk"
  cp "$built" "$apk"
fi
"$signer" verify --print-certs "$apk"
ls -l "$out"
