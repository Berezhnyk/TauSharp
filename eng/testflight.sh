#!/usr/bin/env bash
# Signs the .ipa file from eng/iphone.sh for TestFlight and uploads it, on a Mac with Xcode.
# Apple makes and keeps the certificate. The key needs the role Admin, because Apple allows this to no other.
# Usage: APPLE_TEAM_ID=... APPLE_KEY_ID=... APPLE_ISSUER_ID=... APPLE_KEY=<text of the .p8 file> eng/testflight.sh <folder with the .ipa>
set -euo pipefail

: "${APPLE_TEAM_ID:?}" "${APPLE_KEY_ID:?}" "${APPLE_ISSUER_ID:?}" "${APPLE_KEY:?}"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
(umask 077; printf '%s\n' "$APPLE_KEY" > "$work/key.p8")

# Xcode signs archives, so the app goes into one.
archive="$work/TauSharp.xcarchive"
mkdir -p "$archive/Products"
unzip -q "$1"/*-iphone.ipa -d "$work/ipa"
mv "$work/ipa/Payload" "$archive/Products/Applications"
app="$(basename "$archive"/Products/Applications/*.app)"
value() { /usr/libexec/PlistBuddy -c "Print :$1" "$archive/Products/Applications/$app/Info.plist"; }
# The libraries of .NET come signed with their file names. Xcode keeps those names, and Apple wants the bundle identifiers.
for library in "$archive/Products/Applications/$app"/Frameworks/*.framework; do
  codesign --force --sign - --identifier "$(/usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$library/Info.plist")" "$library"
done
cat > "$archive/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>ApplicationProperties</key>
	<dict>
		<key>ApplicationPath</key>
		<string>Applications/$app</string>
		<key>Architectures</key>
		<array>
			<string>arm64</string>
		</array>
		<key>CFBundleIdentifier</key>
		<string>$(value CFBundleIdentifier)</string>
		<key>CFBundleShortVersionString</key>
		<string>$(value CFBundleShortVersionString)</string>
		<key>CFBundleVersion</key>
		<string>$(value CFBundleVersion)</string>
		<key>Team</key>
		<string>$APPLE_TEAM_ID</string>
	</dict>
	<key>ArchiveVersion</key>
	<integer>2</integer>
	<key>CreationDate</key>
	<date>$(date -u +%Y-%m-%dT%H:%M:%SZ)</date>
	<key>Name</key>
	<string>TauSharp</string>
	<key>SchemeName</key>
	<string>TauSharp</string>
</dict>
</plist>
PLIST
cat > "$work/options.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>method</key>
	<string>app-store-connect</string>
	<key>destination</key>
	<string>upload</string>
	<key>signingStyle</key>
	<string>automatic</string>
	<key>teamID</key>
	<string>$APPLE_TEAM_ID</string>
	<key>manageAppVersionAndBuildNumber</key>
	<false/>
</dict>
</plist>
PLIST

echo "Uploading $(value CFBundleShortVersionString) ($(value CFBundleVersion))"
xcodebuild -exportArchive -archivePath "$archive" -exportOptionsPlist "$work/options.plist" -exportPath "$work/out" -allowProvisioningUpdates \
  -authenticationKeyPath "$work/key.p8" -authenticationKeyID "$APPLE_KEY_ID" -authenticationKeyIssuerID "$APPLE_ISSUER_ID"
