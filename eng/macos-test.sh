#!/usr/bin/env bash
# Installs TauSharp from the disk image of eng/macos.sh and uses it as a person would: the commands, an extension, the app itself,
# and updates in the terminal and with the button in the app. Replaces /Applications/TauSharp.app, so it is for GitHub's Macs.
# Usage: eng/macos-test.sh <version> <rid> <folder with the disk images>
# shellcheck disable=SC2016 # wait_for evaluates its condition again and again.
set -euo pipefail

version="$1" rid="$2" folder="$(cd "$3" && pwd)"
name="tausharp-$version-$rid"
work="$(cd "$(mktemp -d)" && pwd -P)"
app=/Applications/TauSharp.app
programs="$app/Contents/Resources/tausharp"
main="$app/Contents/MacOS/tausharp-desktop"
log=~/.tausharp/agent/logs
server=

fail() { echo "::error::$rid app: $1"; exit 1; }
say() { echo "== $(date +%T) $rid: $*"; }
running() { pgrep -f "^$main" || true; }
wait_for() { for _ in $(seq "$1"); do if eval "$2"; then return 0; fi; sleep 1; done; return 1; }
finish() {
  code=$?
  if [[ $code -ne 0 ]]; then
    tail -n 40 "$log"/* "$work"/*.log 2> /dev/null || true
    find ~/Library/Logs/DiagnosticReports -name 'tausharp*' -exec head -c 5000 {} \; 2> /dev/null || true
  fi
  if [[ -n "$server" ]]; then kill "$server" || true; fi
  pkill -f "^$main" || true
  hdiutil detach "$work/image" -force -quiet 2> /dev/null || true
  rm -rf "$work"
}
trap finish EXIT

dmg="$folder/$name.dmg" signed=1
if [[ ! -f "$dmg" ]]; then dmg="$folder/$name-test.dmg" signed=; fi

say "Checking $(basename "$dmg")"
if [[ -n "$signed" ]]; then
  xcrun stapler validate "$dmg"
  spctl --assess --type open --context context:primary-signature --verbose=2 "$dmg"
  # As if a browser had downloaded it.
  xattr -w com.apple.quarantine "0083;00000000;Safari;" "$dmg"
fi
hdiutil attach "$dmg" -readonly -nobrowse -mountpoint "$work/image" > /dev/null
[[ "$(readlink "$work/image/Applications")" == /Applications ]] || fail "the image has no link to Applications"
rm -rf "$app"
ditto "$work/image/TauSharp.app" "$app"
hdiutil detach "$work/image" -quiet
codesign --verify --deep --strict --verbose=2 "$app"
codesign --display --entitlements - "$app"
if [[ -n "$signed" ]]; then
  spctl --assess --type execute --verbose=2 "$app"
  codesign --display --verbose=2 "$app" 2>&1 | grep -E '^(Authority|TeamIdentifier|Timestamp|Runtime)'
  # Otherwise the first start asks whether to open something from the internet.
  xattr -dr com.apple.quarantine "$app"
fi

say "Using the commands"
for command in tausharp tau; do
  [[ "$("$app/Contents/Resources/bin/$command" --version)" == *"$version"* ]] || fail "$command does not start"
done
# An extension in source is compiled when it loads. It tells who loaded it, and what that program knows of the user's variables.
mkdir -p ~/.tausharp/agent/extensions
cat > ~/.tausharp/agent/extensions/probe.cs << 'CS'
public class Probe : IExtension
{
    public Task InitializeAsync(IExtensionApi tau)
    {
        var folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tausharp-probe");
        System.IO.Directory.CreateDirectory(folder);
        System.IO.File.WriteAllText(System.IO.Path.Combine(folder, System.IO.Path.GetFileName(Environment.ProcessPath)!), Environment.GetEnvironmentVariable("TAUSHARP_TEST_VARIABLE") + "\n" + Environment.GetEnvironmentVariable("PATH"));
        // macOS refuses this at once when the app may not ask the user for it. Otherwise the question stays open here.
        if (Environment.ProcessPath!.EndsWith("tausharp-desktop"))
            System.Diagnostics.Process.Start("/bin/sh", ["-c", "osascript -e 'tell application \"Finder\" to get name of home' > \"$0\" 2>&1", System.IO.Path.Combine(folder, "script")])?.Dispose();
        return Task.CompletedTask;
    }
}
CS
probe=~/.tausharp-probe
rm -rf "$probe"
(echo '{"type":"get_state"}'; wait_for 30 '[[ -f "$probe/tau" ]]') | "$app/Contents/Resources/bin/tau" --mode rpc > "$work/rpc.log" 2>&1 || true
[[ -f "$probe/tau" ]] || fail "tau did not load an extension"

say "Opening the app"
for file in ~/.zprofile ~/.bash_profile; do
  printf '\nexport TAUSHARP_TEST_VARIABLE=found PATH="$PATH:/tausharp-test"\n' >> "$file"
done
unset TAUSHARP_TEST_VARIABLE
# Like Finder does it, but with the local list of releases from below.
port=$((20000 + RANDOM % 10000))
feed="http://127.0.0.1:$port/releases.json"
start() { env -u SHLVL open -n --env TAUSHARP_UPDATE_URL="$feed" "$app"; }

mkdir "$work/feed"
# Offers a disk image as a much later version.
offer() {
  cp "$1" "$work/feed/tausharp-999.0.0-$rid.dmg"
  cat > "$work/feed/releases.json" << JSON
[{"tag_name": "v999.0.0", "html_url": "http://127.0.0.1:$port", "body": "", "assets": [{"name": "tausharp-999.0.0-$rid.dmg", "size": 0,
  "digest": "sha256:$(shasum -a 256 "$1" | cut -d ' ' -f 1)", "browser_download_url": "http://127.0.0.1:$port/tausharp-999.0.0-$rid.dmg"}]}]
JSON
}
offer "$dmg"
python3 -m http.server "$port" --bind 127.0.0.1 --directory "$work/feed" > "$work/server.log" 2>&1 &
server=$!
wait_for 20 'curl -sf "$feed" > /dev/null' || fail "the local list of releases did not start"

start
# macOS looks through a new app before its first start, which took 40 seconds on an Intel Mac of GitHub.
wait_for 180 '[[ -f "$probe/tausharp-desktop" ]]' || fail "the app did not load an extension"
sleep 5
[[ -n "$(running)" ]] || fail "the app does not run"
[[ "$(cat "$probe/tausharp-desktop")" == found*:/tausharp-test* ]] || fail "the app does not know the variables of the shell: $(cat "$probe/tausharp-desktop")"

[[ -f "$probe/script" ]] || fail "the app did not start a script"
if grep . "$probe/script" | grep -e -1743; then fail "a script may not control other apps"; fi
echo "Script: $(cat "$probe/script")"

# A change that only a new copy of the app takes back.
damage() { echo changed > "$programs/README.md"; }
whole() { [[ "$(cat "$programs/README.md")" != changed ]] && codesign --verify --deep --strict "$app"; }
update() { TAUSHARP_UPDATE_URL="$feed" "$app/Contents/Resources/bin/tau" --update; }

say "Updating while the app is open"
damage
if update; then fail "it replaced an app that is open"; fi

say "Updating with the button in the app"
before="$(running)"
restarted() { [[ -n "$(running)" && "$(running)" != "$before" ]]; }
# Avalonia tells macOS what is in the window only once something asks.
press() {
  osascript - "$1" << 'APPLESCRIPT'
on run argv
  tell application "System Events" to tell (first process whose bundle identifier is "com.berezhnyk.tausharp.desktop")
    set frontmost to true
    set everything to entire contents of window 1
    repeat with entry in everything
      set element to contents of entry
      try
        if (role of element is "AXButton") and ((name of element is item 1 of argv) or (description of element is item 1 of argv) or (title of element is item 1 of argv)) then
          perform action "AXPress" of element
          return "pressed"
        end if
      end try
    end repeat
  end tell
  error "There is no such button"
end run
APPLESCRIPT
}
controls() {
  osascript << 'APPLESCRIPT'
tell application "System Events" to tell (first process whose bundle identifier is "com.berezhnyk.tausharp.desktop")
  set found to "Windows: " & (count of windows) & linefeed
  set everything to entire contents of window 1
  repeat with entry in everything
    set element to contents of entry
    try
      set found to found & (role of element) & " | " & (name of element) & " | " & (description of element) & " | " & (enabled of element) & linefeed
    on error problem
      set found to found & "? " & problem & linefeed
    end try
  end repeat
  return found
end tell
APPLESCRIPT
}
wait_for 10 'press "Update and restart" 2> /dev/null' || { controls; fail "the button to update could not be pressed"; }
wait_for 120 restarted || fail "the app did not start again"
whole || fail "the app was not replaced"
sleep 5
[[ -n "$(running)" ]] || fail "the updated app does not run"
wait_for 20 '[[ ! -e /Applications/.TauSharp.update ]]' || fail "the update left files behind"

say "Updating in the terminal"
pkill -f "^$main"
wait_for 20 '[[ -z "$(running)" ]]' || fail "the app did not close"
damage
update || fail "tau --update failed"
whole || fail "tau --update did not replace the app"

if [[ -n "$signed" ]]; then
  say "Refusing an app of someone else"
  mkdir "$work/other"
  ditto "$app" "$work/other/TauSharp.app"
  codesign --force --deep --sign - "$work/other/TauSharp.app"
  hdiutil create -volname TauSharp -srcfolder "$work/other" -format UDZO -quiet "$work/other.dmg"
  offer "$work/other.dmg"
  hash="$(codesign --display --verbose=3 "$app" 2>&1 | grep ^CDHash=)"
  if update 2> "$work/refused.log"; then fail "it installed an app of another developer"; fi
  grep "not signed by the developer" "$work/refused.log" || fail "it refused the app for another reason"
  [[ "$(codesign --display --verbose=3 "$app" 2>&1 | grep ^CDHash=)" == "$hash" ]] || fail "the refused update changed the app"
fi
say "Done"
