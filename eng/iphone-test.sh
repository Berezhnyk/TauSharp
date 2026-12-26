#!/usr/bin/env bash
# Starts the iPhone app in a simulator and connects it to TauSharp on this Mac, over the same encrypted connection as at home.
# Then it starts the app again, which has to come back with what it keeps in the keychain.
# Usage: eng/iphone-test.sh <folder for pictures>
set -euo pipefail

mkdir -p "$1"
shots="$(cd "$1" && pwd)"
cd "$(dirname "$0")/.."
work="$(mktemp -d)"
id=io.github.berezhnyk.tausharp

dotnet build src/TauSharp.Mobile.iOS/TauSharp.Mobile.iOS.csproj --configuration Release --runtime iossimulator-arm64 -p:OpenTestLink=true
dotnet build tests/TauSharp.Mobile.Tests/TauSharp.Mobile.Tests.csproj --configuration Release

phone="$(xcrun simctl list devices available | grep -E 'iPhone [0-9]+ Pro \(' | tail -1 | grep -oE '[0-9A-F-]{36}')"
xcrun simctl boot "$phone"
xcrun simctl bootstatus "$phone" -b > /dev/null
xcrun simctl install "$phone" src/TauSharp.Mobile.iOS/bin/Release/net11.0-ios/iossimulator-arm64/*.app

TAUSHARP_SERVE="$work" dotnet run --project tests/TauSharp.Mobile.Tests --configuration Release --no-build -- -class TauSharp.Mobile.Tests.ServeTests > "$work/server.log" 2>&1 &
server=$!
finish() {
  code=$?
  if [[ $code -ne 0 ]]; then
    xcrun simctl io "$phone" screenshot "$shots/failed.png" || true
    cat "$work/server.log" "$work/app.log" || true
    find ~/Library/Logs/DiagnosticReports -name 'TauSharpMobile*' -exec head -c 6000 {} \; || true
  fi
  kill "$server" 2> /dev/null || true
  xcrun simctl shutdown "$phone" || true
}
trap finish EXIT

# Waits for a file that the computer's side writes when it has seen something.
seen() { for _ in $(seq 120); do if [[ -f "$work/$1" ]]; then return; fi; sleep 1; done; echo "::error::The computer did not see: $1"; return 1; }

seen link
SIMCTL_CHILD_TAUSHARP_LINK="$(cat "$work/link")" xcrun simctl launch --stdout="$work/app.log" --stderr="$work/app.log" "$phone" "$id"
seen connected
sleep 5
xcrun simctl io "$phone" screenshot "$shots/connected.png"

xcrun simctl terminate "$phone" "$id"
seen gone
xcrun simctl launch "$phone" "$id"
seen back
sleep 3
# The Camera app opens a link in the same way.
xcrun simctl openurl "$phone" "$(cat "$work/link")"
sleep 5
xcrun simctl io "$phone" screenshot "$shots/link.png"
touch "$work/done"
wait "$server"
trap - EXIT
xcrun simctl shutdown "$phone"
