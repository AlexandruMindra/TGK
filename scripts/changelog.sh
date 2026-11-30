#!/usr/bin/env bash
# Prints the changelog section of a version (the text under "## [X.Y.Z] - date", without the heading), or of
# "Unreleased". Fails when the section is missing or empty: a release needs its notes (docs/RELEASING.md).
# Usage: scripts/changelog.sh [--file <changelog>] <X.Y.Z | Unreleased>
#   default file: CHANGELOG.md (the client); the sync server's is docs/SERVER-CHANGELOG.md
set -euo pipefail
cd "$(dirname "$0")/.."
file=CHANGELOG.md
if [[ "${1:-}" == "--file" ]]; then
  file=${2:?--file needs a path}
  shift 2
fi
section=$1
notes=$(awk -v want="$section" '
  /^## \[/ { if (found) exit; found = index($0, "## [" want "]") == 1; next }
  /^\[[^]]+\]: / { if (found) exit }
  found { print }
' "$file" | sed -e '/./,$!d' | sed -e :a -e '/^\n*$/{$d;N;ba' -e '}')
if [[ -z "${notes//[[:space:]]/}" ]]; then
  echo "$file has no notes under \"## [$section]\"." >&2
  exit 1
fi
printf '%s\n' "$notes"
