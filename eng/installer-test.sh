#!/usr/bin/env bash
# Installs TauSharp with its Windows installer, updates it in both ways and removes it again, in Git Bash on Windows.
# Usage: eng/installer-test.sh <version> <rid> <folder with the archives> <folder with the installers>
set -euo pipefail

version="$1" rid="$2" folder="$3" installers="$4"
name="tausharp-$version-$rid"
work="$(mktemp -d)"
trap 'cat "$work"/*.log 2> /dev/null | tail -n 60 || true; rm -rf "$work" || true' EXIT
app="$(cygpath -u "$LOCALAPPDATA")/Programs/TauSharp"
shortcut="$(cygpath -u "$APPDATA")/Microsoft/Windows/Start Menu/Programs/TauSharp.lnk"

fail() { echo "::error::$rid installer: $1"; exit 1; }
ps() { pwsh -NoProfile -NonInteractive -Command "\$ErrorActionPreference = 'Stop'; $1" | tr -d '\r'; }
key="HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\{C52E9DAC-6635-4B67-AD6C-CF331CA762A8}_is1"
shown_version() { ps "(Get-ItemProperty '$key').DisplayVersion"; }
# The stored text, with variables such as %USERPROFILE% as they are.
user_path() { ps "(Get-Item HKCU:\\Environment).GetValue('Path', '', 'DoNotExpandEnvironmentNames')"; }
# Git Bash would take the options for paths.
run_setup() { MSYS2_ARG_CONV_EXCL='*' "$installers/$name-setup.exe" /VERYSILENT /SUPPRESSMSGBOXES "/LOG=$(cygpath -w "$work/setup.log")"; }
# Another version with one more file, installed by the app's own updater.
update_itself() {
  ps "Set-ItemProperty '$key' DisplayVersion 0"
  "$work/$name/tausharp.exe" --apply-update "$(cygpath -w "$app")" 0 return || fail "the app could not update itself"
  [[ -f "$app/added/new.txt" ]] || fail "the app's own update did not add a file"
  [[ "$(shown_version)" == "$version" ]] || fail "Windows does not show the version after the app's own update"
}

# shellcheck disable=SC2016
ZIP="$(cygpath -w "$folder/$name.zip")" DESTINATION="$(cygpath -w "$work")" ps 'Expand-Archive -LiteralPath $env:ZIP -DestinationPath $env:DESTINATION'
mkdir "$work/$name/added"
echo new > "$work/$name/added/new.txt"
echo added/new.txt >> "$work/$name/tausharp.files"

before="$(user_path)"
run_setup || fail "it failed"
[[ "$("$app/tausharp.exe" --version | tr -d '\r')" == *"$version"* ]] || fail "tausharp does not start"
[[ "$("$app/tau.exe" --version | tr -d '\r')" == *"$version"* ]] || fail "tau does not start"
[[ "$(shown_version)" == "$version" ]] || fail "Windows does not list the app"
[[ -f "$shortcut" ]] || fail "there is no shortcut in the start menu"
[[ "$(user_path)" == *"$(cygpath -w "$app")" ]] || fail "the folder is not on PATH: $(user_path)"
echo "$rid: installed"

"$app/tausharp-desktop.exe" &
sleep 10
if run_setup; then fail "it replaced the files of a running app"; fi
taskkill //F //IM tausharp-desktop.exe > /dev/null
sleep 2
echo "$rid: left a running app alone"

echo mine > "$app/mine.txt"
update_itself
echo "$rid: updated itself"
run_setup || fail "it failed over an installed version"
[[ ! -e "$app/added" ]] || fail "a file of the earlier version stayed"
[[ "$(cat "$app/mine.txt")" == mine ]] || fail "it removed a file that is not its own"
[[ "$(user_path)" == *"$(cygpath -w "$app")" ]] || fail "the folder is no longer on PATH"
echo "$rid: installed over an earlier version"

update_itself
MSYS2_ARG_CONV_EXCL='*' "$app/unins000.exe" /VERYSILENT /SUPPRESSMSGBOXES "/LOG=$(cygpath -w "$work/uninstall.log")"
# It goes on in a copy of itself.
for _ in $(seq 60); do if [[ ! -e "$app/unins000.exe" ]]; then break; fi; sleep 1; done
sleep 2
[[ "$(ls -A "$app")" == mine.txt ]] || fail "removing it left files: $(ls -A "$app")"
[[ ! -e "$shortcut" ]] || fail "removing it left the shortcut"
[[ "$(user_path)" == "${before%;}" || "$(user_path)" == "$before" ]] || fail "PATH was '$before' and is '$(user_path)'"
[[ "$(ps "Test-Path '$key'")" == False ]] || fail "Windows still lists the app"
rm -r "$app"
echo "$rid: removed"
trap 'rm -rf "$work" || true' EXIT
