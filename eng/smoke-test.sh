#!/usr/bin/env bash
# Unpacks one release archive and checks that tausharp and tausharp-desktop in it start and report the right version.
# Then lets it update itself.
# Usage: eng/smoke-test.sh <version> <rid> <folder with the archives>
set -euo pipefail

version="$1" rid="$2" folder="$3"
name="tausharp-$version-$rid"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

if [[ "$rid" == win-* ]]; then
  # Git Bash on Windows has no unzip. PowerShell expands the variables, not bash.
  # shellcheck disable=SC2016
  ZIP="$(cygpath -w "$folder/$name.zip")" DESTINATION="$(cygpath -w "$work")" pwsh -NoProfile -NonInteractive -Command \
    '$ErrorActionPreference = "Stop"; Expand-Archive -LiteralPath $env:ZIP -DestinationPath $env:DESTINATION'
  exe=.exe
else
  tar -xzf "$folder/$name.tar.gz" -C "$work"
  exe=
fi

"$work/$name/tausharp$exe" --help > /dev/null
for program in tausharp tau tausharp-desktop; do
  actual="$("$work/$name/$program$exe" --version | tr -d '\r')"
  echo "$rid: $program $actual"
  if [[ "$actual" != *"$version"* ]]; then
    echo "::error::$program --version printed '$actual', expected $version"
    exit 1
  fi
done

# Update this installation from a list of releases that offers the same archive as a much later version.
app="$work/$name" feed="$work/feed" next="tausharp-999.0.0-$rid"
mkdir "$feed"
archive="$(cd "$folder" && ls "$name".zip "$name".tar.gz 2> /dev/null || true)"
extension="${archive#"$name"}"
cp "$folder/$archive" "$feed/$next$extension"
if command -v sha256sum > /dev/null; then hash="$(sha256sum "$feed/$next$extension")"; else hash="$(shasum -a 256 "$feed/$next$extension")"; fi
# Below the ports that systems hand out themselves. From 49152 on, Windows also reserves whole blocks that no program can open.
port=$((20000 + RANDOM % 10000))
cat > "$feed/releases.json" << JSON
[{"tag_name": "v999.0.0", "html_url": "http://127.0.0.1:$port", "body": "", "assets": [{"name": "$next$extension", "size": 0,
  "digest": "sha256:${hash%% *}", "browser_download_url": "http://127.0.0.1:$port/$next$extension"}]}]
JSON
python="$(command -v python3 || command -v python)"
"$python" -m http.server "$port" --bind 127.0.0.1 --directory "$feed" > "$work/server.log" 2>&1 &
server=$!
trap 'kill "$server" 2> /dev/null || true; rm -rf "$work" || true' EXIT
ready=
for _ in $(seq 50); do if curl -sf "http://127.0.0.1:$port/releases.json" > /dev/null; then ready=1; break; fi; sleep 0.2; done
if [[ -z "$ready" ]]; then
  echo "::error::the local list of releases did not start on port $port"
  cat "$work/server.log"
  exit 1
fi

echo changed > "$app/README.md"
rm "$app/LICENSE"
echo mine > "$app/mine.txt"
TAUSHARP_UPDATE_URL="http://127.0.0.1:$port/releases.json" "$app/tau$exe" --update
if [[ "$(cat "$app/README.md")" == changed || ! -f "$app/LICENSE" || "$(cat "$app/mine.txt")" != mine ]]; then
  echo "::error::tau --update did not replace exactly its own files"
  exit 1
fi
for program in tausharp tau; do "$app/$program$exe" --version > /dev/null; done
echo "$rid: updated"

# The same from the desktop app, which has to close first. Only on Windows, which locks the files of running programs and
# where the runner has a desktop.
if [[ "$rid" == win-* ]]; then
  cp -r "$app" "$work/unpacked"
  echo changed > "$app/README.md"
  "$app/tausharp-desktop.exe" &
  sleep 10
  pid="$(pwsh -NoProfile -NonInteractive -Command '(Get-Process tausharp-desktop).Id' | tr -d '\r')"
  "$work/unpacked/tausharp.exe" --apply-update "$(cygpath -w "$app")" "$pid" restart &
  update=$!
  sleep 3
  if [[ "$(cat "$app/README.md")" != changed ]]; then echo "::error::the update did not wait for the app to close"; exit 1; fi
  taskkill //F //PID "$pid" > /dev/null
  if ! wait "$update"; then echo "::error::the desktop app was not updated: $(cat "$app/.update/result.txt")"; exit 1; fi
  sleep 5
  if [[ "$(cat "$app/README.md")" == changed ]] || ! tasklist //FI "IMAGENAME eq tausharp-desktop.exe" | grep -q tausharp-desktop; then
    echo "::error::the desktop app was not updated and started again"
    exit 1
  fi
  taskkill //F //IM tausharp-desktop.exe > /dev/null
  echo "$rid: desktop app updated and started again"
fi
