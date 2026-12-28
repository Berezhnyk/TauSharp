#!/usr/bin/env bash
# Fails when a project under src/ or tests/ is missing from TauSharp.slnx, because CI would then neither build nor test it.
# The phone apps are the exception: they need Xcode or the Android SDK, and iphone.yml and android.yml build them.
set -euo pipefail
cd "$(dirname "$0")/.."

listed="$(dotnet sln TauSharp.slnx list | sed 's|\\|/|g; s|\r$||')"
missing=0
while IFS= read -r project; do
  if ! grep -Fxq "$project" <<< "$listed"; then
    echo "::error::$project is not in TauSharp.slnx"
    missing=1
  fi
done < <(find src tests -name '*.csproj' -not -path '*/obj/*' -not -path '*/bin/*' -not -name TauSharp.Mobile.iOS.csproj -not -name TauSharp.Mobile.Android.csproj | sort)
exit "$missing"
