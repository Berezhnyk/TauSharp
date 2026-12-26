#!/usr/bin/env bash
# Prints the version of tonight's preview, or nothing when only documentation changed since the last version.
# After 0.1.7 it is 0.1.8-preview.<date>, which is newer than 0.1.7 and older than 0.1.8.
# Usage: eng/nightly-version.sh, in a clone with all commits and tags
set -euo pipefail
cd "$(dirname "$0")/.."

last="$(git describe --tags --abbrev=0 --match 'v[0-9]*')"
if git diff --quiet "$last" HEAD -- . ':(exclude,glob)**/*.md'; then exit 0; fi

release="$(git tag --list | grep -E '^v[0-9]+\.[0-9]+\.[0-9]+$' | sort -V | tail -n 1)"
IFS=. read -r major minor patch <<< "${release#v}"
echo "$major.$minor.$((patch + 1))-preview.$(date -u +%Y%m%d)"
