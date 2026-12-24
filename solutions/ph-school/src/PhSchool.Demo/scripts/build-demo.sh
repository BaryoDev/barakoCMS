#!/usr/bin/env bash
# Builds the trial page into a folder of static files, ready to publish.
# Usage: bash build-demo.sh [output folder]
set -euo pipefail

project="$(cd "$(dirname "$0")/.." && pwd)"
out="${1:-$project/bin/site}"
publish="$project/bin/publish"

rm -rf "$publish"
dotnet publish "$project/PhSchool.Demo.csproj" -c Release -o "$publish" --nologo
node "$project/scripts/pack.mjs" "$publish" "$project/status.json" "$out"

files=$(find "$out" -type f | wc -l)
bytes=$(find "$out" -type f -printf '%s\n' | awk '{s+=$1} END {print s}')
largest=$(find "$out" -type f -printf '%s\n' | sort -n | tail -1)
echo "$out: $files files, $bytes bytes, largest $largest"
if [ "$files" -ge 200 ] || [ "$bytes" -ge 64000000 ] || [ "$largest" -ge 32000000 ]; then
  echo "Too big for the page host." >&2
  exit 1
fi
