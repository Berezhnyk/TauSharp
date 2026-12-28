#!/usr/bin/env bash
# Starts the Android app in an emulator and connects it to TauSharp on this computer, over the same encrypted connection as at
# home. Then the app has to come back after a new start and after Android ended its screen, and opens a file of the computer.
# This is the app built for x64. The emulator can also run the arm64 file for phones, but its translation of arm64 stops with an
# error of its own (Arm64WriteToFpsr) soon after the app has connected.
# Needs what eng/android.sh needs, and a computer that can run the emulator, such as Linux with KVM.
# Usage: eng/android-test.sh <folder for pictures> [API level]
set -euo pipefail

mkdir -p "$1"
shots="$(cd "$1" && pwd)"
level="${2:-37.0}"
cd "$(dirname "$0")/.."
work="$(mktemp -d)"
id=com.berezhnyk.tausharp
tools="$ANDROID_HOME/cmdline-tools/latest/bin"
export ANDROID_AVD_HOME="$work/avd"
mkdir "$ANDROID_AVD_HOME"

say() { echo "== $(date +%T) $*"; }
phone() { timeout 60 "$ANDROID_HOME/platform-tools/adb" -e "$@"; }
picture() { phone exec-out screencap -p > "$shots/$1.png"; }

say "Getting the emulator"
image="system-images;android-$level;google_apis;x86_64"
(yes || true) | "$tools/sdkmanager" --install emulator platform-tools "$image" > "$work/sdk.log" || { tail -n 20 "$work/sdk.log"; "$tools/sdkmanager" --list | grep 'system-images;android-3[67]' || true; exit 1; }
echo no | "$tools/avdmanager" create avd --name phone --package "$image" --device pixel_7 > /dev/null

# Signed as in a release, with a key that nobody keeps.
openssl req -x509 -newkey rsa:2048 -noenc -days 2 -subj /CN=test -keyout "$work/key" -out "$work/certificate" 2> /dev/null
ANDROID_KEY="$(cat "$work/key" "$work/certificate")" bash eng/android.sh 0.0.0-test "$work/app" android-x64
dotnet build tests/TauSharp.Mobile.Tests/TauSharp.Mobile.Tests.csproj --configuration Release

say "Starting the emulator"
"$ANDROID_HOME/emulator/emulator" -avd phone -no-window -no-audio -no-boot-anim -no-snapshot -gpu swiftshader_indirect > "$work/emulator.log" 2>&1 &
emulator=$!
server=
finish() {
  code=$?
  if [[ $code -ne 0 ]]; then
    picture failed || true
    grep -oE '(text|content-desc)="[^"]+"' "$work/screen.xml" || true
    tail -n 30 "$work/emulator.log" || true
    cat "$work/server.log" || true
    phone logcat -d -t 400 '*:W' || true
    # Why Android ended the app, if it did.
    phone shell dumpsys activity exit-info "$id" || true
    phone logcat -d -b crash || true
  fi
  if [[ -n "$server" ]]; then kill "$server" 2> /dev/null || true; fi
  kill "$emulator" 2> /dev/null || true
}
trap finish EXIT
wait_for() { local what="$1"; shift; for _ in $(seq 150); do if "$@" > /dev/null 2>&1; then return; fi; sleep 1; done; echo "::error::Timed out: $what"; return 1; }
booted() { [[ "$(phone shell getprop sys.boot_completed | tr -d '\r')" == 1 ]]; }
wait_for "the emulator starts" booted
phone shell input keyevent KEYCODE_WAKEUP
phone shell wm dismiss-keyguard

say "Installing the app"
phone install "$work"/app/*-android.apk

# The emulator finds this computer under 10.0.2.2, which Android protects like any address in a local network.
TAUSHARP_SERVE="$work" TAUSHARP_SERVE_HOST=10.0.2.2 dotnet run --project tests/TauSharp.Mobile.Tests --configuration Release --no-build -- -class TauSharp.Mobile.Tests.ServeTests > "$work/server.log" 2>&1 &
server=$!

# Waits for a file that the computer's side writes when it has seen something.
seen() { wait_for "the computer sees: $1" test -f "$work/$1"; }
# Prints the middle of what has this text in the last look at the screen.
middle() {
  python3 - "$work/screen.xml" "$1" <<'PYTHON'
import re, sys, xml.etree.ElementTree as xml
for node in xml.parse(sys.argv[1]).iter("node"):
    if any(re.fullmatch(sys.argv[2], node.get(a, "")) for a in ("text", "content-desc")):
        left, top, right, bottom = map(int, re.findall(r"\d+", node.get("bounds")))
        print((left + right) // 2, (top + bottom) // 2)
        sys.exit()
sys.exit(1)
PYTHON
}
# A finger on the screen of the emulator. What "input tap" sends is no finger for Avalonia on older versions of Android.
press() {
  phone emu event mouse "$1" "$2" 0 1
  sleep 0.1
  phone emu event mouse "$1" "$2" 0 0
}
# Looks at the screen and prints the middle of what has this text.
place() {
  local at
  phone shell uiautomator dump /sdcard/screen.xml > /dev/null
  phone exec-out cat /sdcard/screen.xml > "$work/screen.xml"
  # On a slow computer, Android's own status bar can be late, and the question about it covers the app. The same question about
  # TauSharp stays, so that the check fails.
  if middle "System UI isn.t responding" > /dev/null; then
    at="$(middle Wait)"
    # shellcheck disable=SC2086 # Two numbers.
    press $at > /dev/null
    return 1
  fi
  middle "$1"
}
tap() {
  local at
  wait_for "the screen shows: $1" place "$1"
  at="$(place "$1")"
  # shellcheck disable=SC2086 # Two numbers.
  press $at
}
open() { phone shell am start -W -n "$(phone shell cmd package resolve-activity --brief "$id" | tail -n 1 | tr -d '\r')"; }
in_front() { [[ "$(phone shell dumpsys activity activities | grep -i 'ResumedActivity' || true)" == *"$id"* ]]; }
elsewhere() { ! in_front; }
keyboard() { phone shell dumpsys input_method | grep -E "mInputShown=true|mIsInputViewShown=true"; }

say "Waiting for the desktop app"
seen link
say "Opening the link, as the camera does"
phone shell am start -W -a android.intent.action.VIEW -c android.intent.category.BROWSABLE -d "'$(cat "$work/link")'"
wait_for "the screen shows: Connect" place Connect
picture link
tap Connect
if [[ "${level%%.*}" -ge 37 ]]; then
  wait_for "Android asks for the local network" place Allow
  picture permission
  tap Allow
fi
seen connected
sleep 3
picture connected

say "Starting the app again"
phone shell am force-stop "$id"
seen gone
open
seen back

say "Coming back after Android ended the screen"
phone shell settings put global always_finish_activities 1
phone shell input keyevent KEYCODE_HOME
seen away
open
seen again
phone shell settings put global always_finish_activities 0
sleep 3
picture back
in_front || { echo "::error::The app went away"; exit 1; }

say "Writing"
tap 'Write a message'
# Without a keyboard, the key Back would leave the app.
wait_for "the keyboard opens" keyboard
sleep 3
picture keyboard
phone shell input keyevent KEYCODE_BACK

say "Opening a file"
tap '.*Show me the files.*'
tap 'Open report\.pdf'
wait_for "another app shows the file" elsewhere
sleep 5
picture file
touch "$work/done"
wait "$server"
