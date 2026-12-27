#!/usr/bin/env bash
# Starts the iPhone app in a simulator and connects it to TauSharp on this Mac, over the same encrypted connection as at home.
# Then it starts the app again, which has to come back with what it keeps in the keychain, and opens a file of the computer.
# Usage: eng/iphone-test.sh <folder for pictures>
set -euo pipefail

mkdir -p "$1"
shots="$(cd "$1" && pwd)"
cd "$(dirname "$0")/.."
work="$(mktemp -d)"
id=com.berezhnyk.tausharp

# The simulator's tools can wait forever, and a Mac has no timeout command.
limited() { perl -e 'alarm shift; exec @ARGV' "$@"; }
say() { echo "== $(date +%T) $*"; }

dotnet build src/TauSharp.Mobile.iOS/TauSharp.Mobile.iOS.csproj --configuration Release --runtime iossimulator-arm64 -p:OpenTestLink=true
dotnet build tests/TauSharp.Mobile.Tests/TauSharp.Mobile.Tests.csproj --configuration Release

say "Starting the simulator"
phone="$(xcrun simctl list devices available | grep -E 'iPhone [0-9]+ Pro \(' | tail -1 | grep -oE '[0-9A-F-]{36}')"
limited 300 xcrun simctl boot "$phone"
limited 420 xcrun simctl bootstatus "$phone" -b
say "Installing the app"
limited 300 xcrun simctl install "$phone" src/TauSharp.Mobile.iOS/bin/Release/net11.0-ios/iossimulator-arm64/*.app

TAUSHARP_SERVE="$work" dotnet run --project tests/TauSharp.Mobile.Tests --configuration Release --no-build -- -class TauSharp.Mobile.Tests.ServeTests > "$work/server.log" 2>&1 &
server=$!
finish() {
  code=$?
  if [[ $code -ne 0 ]]; then
    limited 180 xcrun simctl io "$phone" screenshot "$shots/failed.png" || true
    cat "$work/server.log" "$work/app.log" || true
    find ~/Library/Logs/DiagnosticReports -name 'TauSharpMobile*' -exec head -c 6000 {} \; || true
  fi
  kill "$server" 2> /dev/null || true
  limited 180 xcrun simctl shutdown "$phone" || true
}
trap finish EXIT

# Waits for a file that the computer's side writes when it has seen something.
seen() { for _ in $(seq 300); do if [[ -f "$work/$1" ]]; then return; fi; sleep 1; done; echo "::error::The computer did not see: $1"; return 1; }

say "Waiting for the desktop app"
seen link
say "Connecting"
SIMCTL_CHILD_TAUSHARP_LINK="$(cat "$work/link")" limited 300 xcrun simctl launch --stdout="$work/app.log" --stderr="$work/app.log" "$phone" "$id"
seen connected
sleep 5
limited 180 xcrun simctl io "$phone" screenshot "$shots/connected.png"

say "Starting the app again"
limited 180 xcrun simctl terminate "$phone" "$id"
seen gone
limited 300 xcrun simctl launch "$phone" "$id"
seen back
sleep 3
say "Opening a file"
limited 180 xcrun simctl terminate "$phone" "$id"
SIMCTL_CHILD_TAUSHARP_FILE=report.pdf limited 300 xcrun simctl launch "$phone" "$id"
copy="$(xcrun simctl get_app_container "$phone" "$id" data)/tmp/files"
for _ in $(seq 60); do if [[ -n "$(find "$copy" -name report.pdf -size +1k 2> /dev/null)" ]]; then break; fi; sleep 1; done
[[ -n "$(find "$copy" -name report.pdf)" ]]
# The first preview takes a while on a slow Mac.
sleep 20
limited 180 xcrun simctl io "$phone" screenshot "$shots/file.png"
# The Camera app opens a link in the same way.
say "Opening a link"
limited 180 xcrun simctl openurl "$phone" "$(cat "$work/link")"
sleep 5
limited 180 xcrun simctl io "$phone" screenshot "$shots/link.png"
touch "$work/done"
wait "$server"
trap - EXIT
limited 180 xcrun simctl shutdown "$phone"
