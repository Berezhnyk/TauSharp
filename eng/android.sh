#!/usr/bin/env bash
# Builds the Android app: <output folder>/tausharp-<version>-android.apk, and the same as an .aab file, which Google Play wants.
# Needs the Android SDK in ANDROID_HOME, a JDK and `dotnet workload install android`.
# ANDROID_KEY signs it: the text of a PEM file with a private key and its certificate. Android updates an app only when the
# new version has the same signature, so there is one key for all releases. docs/phone.md says how to make it. Without it,
# the file is called tausharp-<version>-android-test.apk and has the signature of this machine, which is enough to try it,
# and there is no .aab file.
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
  -p:Version="$version" -p:ApplicationDisplayVersion="$version" -p:ApplicationVersion="$build" '-p:AndroidPackageFormats="aab;apk"'
built="src/TauSharp.Mobile.Android/bin/Release/net11.0-android/$runtime/com.berezhnyk.tausharp"

signer="$(find "$ANDROID_HOME/build-tools" -name apksigner | sort -V | tail -n 1)"
if [[ -n "${ANDROID_KEY:-}" ]]; then
  apk="$out/tausharp-$version-android.apk"
  (umask 077; printf '%s\n' "$ANDROID_KEY" | tr -d '\r' > "$work/key.pem")
  (umask 077; openssl pkcs8 -topk8 -nocrypt -in "$work/key.pem" -outform DER -out "$work/key.pk8")
  openssl x509 -in "$work/key.pem" -out "$work/certificate.pem"
  "$signer" sign --key "$work/key.pk8" --cert "$work/certificate.pem" --out "$apk" "$built-Signed.apk"
  rm -f "$apk.idsig"

  # apksigner takes no .aab files. Google Play knows from this signature who uploads.
  bundle="$out/tausharp-$version-android.aab"
  STORE_PASSWORD="$(openssl rand -hex 16)"
  export STORE_PASSWORD
  (umask 077; openssl pkcs12 -export -in "$work/key.pem" -name upload -out "$work/key.p12" -passout env:STORE_PASSWORD)
  "$JAVA_HOME/bin/jarsigner" -keystore "$work/key.p12" -storetype PKCS12 -storepass:env STORE_PASSWORD \
    -signedjar "$bundle" "$built.aab" upload > /dev/null
  # It ends well for a file without a signature too, so its words count.
  "$JAVA_HOME/bin/jarsigner" -verify "$bundle" | grep 'jar verified'
else
  apk="$out/tausharp-$version-android-test.apk"
  cp "$built-Signed.apk" "$apk"
fi
"$signer" verify --print-certs "$apk"
ls -l "$out"
