#!/usr/bin/env bash
# Makes the Mac app from the macOS archives of eng/package.sh, on a Mac with Xcode's command line tools:
#   tausharp-<version>-<rid>.dmg         TauSharp.app, signed with a Developer ID and notarized by Apple
#   tausharp-<version>-<rid>-test.dmg    instead of it when APPLE_CERTIFICATE is empty: signed for nobody, so only for tests
# Signing needs these variables:
#   APPLE_CERTIFICATE            certificate "Developer ID Application" with its key, a .p12 file in base64
#   APPLE_CERTIFICATE_PASSWORD   password of that file
#   APPLE_KEY, APPLE_KEY_ID, APPLE_ISSUER_ID   key for App Store Connect, the text of the .p8 file. Notarizing uses it.
# Usage: eng/macos.sh <version> <folder with the archives> <output folder> <rid>...
set -euo pipefail

version="$1" folder="$(cd "$2" && pwd)"
mkdir -p "$3"
out="$(cd "$3" && pwd)"
shift 3
cd "$(dirname "$0")/macos"
work="$(mktemp -d)"
keychain="$work/signing.keychain-db"
cleanup() { security delete-keychain "$keychain" 2> /dev/null || true; rm -rf "$work"; }
trap cleanup EXIT

if [[ -n "${APPLE_CERTIFICATE:-}" ]]; then
  : "${APPLE_CERTIFICATE_PASSWORD:?}" "${APPLE_KEY:?}" "${APPLE_KEY_ID:?}" "${APPLE_ISSUER_ID:?}"
  suffix=
  # A keychain of its own, which goes away with this script.
  password="$(openssl rand -hex 16)"
  (umask 077; printf '%s\n' "$APPLE_KEY" > "$work/key.p8"; printf '%s' "$APPLE_CERTIFICATE" | base64 --decode > "$work/certificate.p12")
  security create-keychain -p "$password" "$keychain"
  security set-keychain-settings "$keychain"
  security unlock-keychain -p "$password" "$keychain"
  security import "$work/certificate.p12" -k "$keychain" -f pkcs12 -P "$APPLE_CERTIFICATE_PASSWORD" -T /usr/bin/codesign > /dev/null
  rm "$work/certificate.p12"
  security set-key-partition-list -S apple-tool:,apple: -s -k "$password" "$keychain" > /dev/null
  # codesign also looks here for the certificates between this one and Apple's.
  # shellcheck disable=SC2046
  security list-keychains -d user -s "$keychain" $(security list-keychains -d user | tr -d '"')
  identity="$(security find-identity -v -p codesigning "$keychain" | awk '/"Developer ID Application: / { print $2; exit }')"
  if [[ -z "$identity" ]]; then
    echo "::error::APPLE_CERTIFICATE has no valid certificate of the kind Developer ID Application together with its private key"
    exit 1
  fi
  sign=(codesign --force --sign "$identity" --keychain "$keychain" --timestamp)
else
  echo "Without APPLE_CERTIFICATE this makes only test versions."
  suffix=-test
  sign=(codesign --force --sign - --timestamp=none)
fi

for rid in "$@"; do
  name="tausharp-$version-$rid"
  echo "== $name$suffix.dmg"
  image="$work/$rid"
  app="$image/TauSharp.app"
  mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources/bin"

  # Contents/MacOS may hold only code that can be signed, and the assemblies of .NET are not that. So everything is in Resources,
  # and only the program that macOS starts is where it has to be.
  tar -xzf "$folder/$name.tar.gz" -C "$work"
  programs="$app/Contents/Resources/tausharp"
  mv "$work/$name" "$programs"
  # Marks a folder that replaces its files one by one, which would break the signature.
  rm "$programs/tausharp.files"
  find "$programs" -type f -exec chmod 644 {} +
  chmod 755 "$programs"/{tausharp,tau,createdump}
  # This program has the path of its assembly inside, in a field of 1024 bytes that ends with zeros.
  mv "$programs/tausharp-desktop" "$app/Contents/MacOS/tausharp-desktop"
  perl -0777 -pi -e '
    my ($old, $new) = ("tausharp-desktop.dll", "../Resources/tausharp/tausharp-desktop.dll");
    my $more = length($new) - length($old);
    s/\0\K\Q$old\E(?=\0{200})\0{$more}/$new/ == 1 or die "The program does not name its assembly as expected\n"' "$app/Contents/MacOS/tausharp-desktop"
  chmod 755 "$app/Contents/MacOS/tausharp-desktop"
  for command in tausharp tau; do ln -s "../tausharp/$command" "$app/Contents/Resources/bin/$command"; done

  cp tausharp.icns "$app/Contents/Resources/"
  cp Info.plist "$app/Contents/Info.plist"
  # Apple allows only numbers here. A preview has the number of its release.
  for key in CFBundleShortVersionString CFBundleVersion; do /usr/libexec/PlistBuddy -c "Set :$key ${version%%-*}" "$app/Contents/Info.plist"; done

  # From the inside out: first the libraries, then the programs, last the app, whose signature covers all other files.
  find "$programs" -type f -name '*.dylib' -print0 | xargs -0 "${sign[@]}" --options runtime
  for program in createdump tausharp tau; do
    "${sign[@]}" --options runtime --entitlements entitlements.plist --identifier "com.berezhnyk.tausharp.$program" "$programs/$program"
  done
  "${sign[@]}" --options runtime --entitlements entitlements.plist "$app"
  codesign --verify --deep --strict "$app"

  ln -s /Applications "$image/Applications"
  # How Finder shows the window: a white background, large icons and their places.
  cp window.DS_Store "$image/.DS_Store"
  dmg="$out/$name$suffix.dmg"
  rm -f "$dmg"
  # Making an image fails now and then with "Resource busy", when the system still looks at the files.
  for try in 1 2 3; do
    if hdiutil create -volname TauSharp -srcfolder "$image" -fs HFS+ -format UDZO -imagekey zlib-level=9 -ov -quiet "$dmg"; then break; fi
    if [[ $try == 3 ]]; then echo "::error::The disk image could not be made"; exit 1; fi
    sleep 10
  done
  rm -rf "$image"
  "${sign[@]}" --identifier com.berezhnyk.tausharp.image "$dmg"

  if [[ -z "$suffix" ]]; then
    apple=(--key "$work/key.p8" --key-id "$APPLE_KEY_ID" --issuer "$APPLE_ISSUER_ID")
    xcrun notarytool submit "$dmg" "${apple[@]}" --wait --timeout 40m --output-format json > "$work/answer.json" || true
    result() { plutil -extract "$1" raw -o - "$work/answer.json" 2> /dev/null || true; }
    if [[ "$(result status)" != Accepted ]]; then
      echo "::error::Apple did not notarize $name.dmg: $(result status) $(result message)"
      if [[ -n "$(result id)" ]]; then xcrun notarytool log "$(result id)" "${apple[@]}" || true; fi
      exit 1
    fi
    xcrun stapler staple "$dmg"
  fi
done
ls -l "$out"
