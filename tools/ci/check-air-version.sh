#!/usr/bin/env bash
set -euo pipefail
export LC_ALL=C

if [[ $# != 3 ]]; then
  echo 'usage: check-air-version.sh BINARY VERSION COMMIT' >&2
  exit 2
fi

if [[ "$2" != development && ! "$2" =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] ||
   [[ ! "$3" =~ ^[0-9a-f]{40}$ && !( "$2" == development && "$3" == unknown ) ]]; then
  echo 'Invalid expected AIR build identity.' >&2
  exit 2
fi

scratch="$(mktemp -d)"
trap 'rm -rf -- "$scratch"' EXIT
printf 'air %s (commit %s)\n' "$2" "$3" > "$scratch/expected"
if ! "$1" --version > "$scratch/actual" 2> "$scratch/stderr" ||
   [[ -s "$scratch/stderr" ]] || ! cmp -s "$scratch/expected" "$scratch/actual"; then
  printf 'AIR executable did not report exactly %s (commit %s).\n' "$2" "$3" >&2
  exit 1
fi
cat "$scratch/actual"
