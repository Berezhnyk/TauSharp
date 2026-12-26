#!/usr/bin/env bash
# Builds and runs one part of the tests. ci.yml runs each part on a machine of its own.
#   desktop   the desktop app
#   phone     the phone app
#   rest      everything else in TauSharp.slnx, so a new project is tested without a change here. Also builds the examples
# "dotnet test --solution TauSharp.slnx" runs all of them.
# Usage: eng/test.sh <part>
set -euo pipefail
cd "$(dirname "$0")/.."

desktop=TauSharp.Desktop.Tests
phone=TauSharp.Mobile.Tests
# The part "rest" builds the same code with the analyzers.
quick=-p:RunAnalyzers=false

# Runs commands side by side, and fails when one of them does.
together() {
  local ids=() failed=0
  for command in "$@"; do $command & ids+=($!); done
  for id in "${ids[@]}"; do wait "$id" || failed=1; done
  return "$failed"
}
build() { dotnet build "$@" --configuration Release; }
run() { dotnet test "$@" --no-build --configuration Release --report-xunit-trx --results-directory TestResults; }
project() { echo "tests/$1/$1.csproj"; }

case "$1" in
  desktop)
    build "$(project "$desktop")" "$quick"
    # One process has one window thread, so two of them are almost twice as fast.
    together "run --project $(project "$desktop") --filter-class $desktop.DeskTests" \
      "run --project $(project "$desktop") --filter-not-class $desktop.DeskTests"
    ;;
  phone)
    build "$(project "$phone")" "$quick"
    run --project "$(project "$phone")"
    ;;
  rest)
    solution=TauSharp.rest.slnx
    trap 'rm -f "$solution"' EXIT
    cp TauSharp.slnx "$solution"
    for name in "$desktop" "$phone"; do dotnet sln "$solution" remove "$(project "$name")"; done
    build "$solution"
    run --solution "$solution"
    ;;
  *)
    echo "Unknown part: $1" >&2
    exit 2
    ;;
esac
