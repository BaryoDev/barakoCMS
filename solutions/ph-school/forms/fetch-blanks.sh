#!/usr/bin/env bash
# Puts the official blanks this system knows into a folder, under the names the maps use.
#
#   bash fetch-blanks.sh <folder> [<folder with files you downloaded yourself>]
#
# A blank is taken from your own downloads when one has the right SHA-256, whatever it is called, and is
# downloaded otherwise. Nothing with another SHA-256 is kept. Exits 1 when any blank is missing.
set -euo pipefail

page=https://support.lis.deped.gov.ph/support/downloads/
list=${BLANKS_LIST:-$(dirname "${BASH_SOURCE[0]}")/blanks.tsv}
target=${1:?usage: fetch-blanks.sh <folder> [<folder with your own downloads>]}
own=${2:-}
mkdir -p "$target"
missing=0

sha() { sha256sum "$1" | cut -d ' ' -f 1; }

while IFS=$'\t' read -r name want url title; do
  [[ -z $name || $name == \#* ]] && continue
  if [[ -f $target/$name && $(sha "$target/$name") == "$want" ]]; then
    echo "have     $name"
    continue
  fi

  found=
  if [[ -n $own ]]; then
    while IFS= read -r -d '' file; do
      if [[ $(sha "$file") == "$want" ]]; then found=$file; break; fi
    done < <(find "$own" -maxdepth 1 -type f -print0)
  fi

  partial=$(mktemp "$target/.partial.XXXXXX")
  if [[ -n $found ]]; then
    cp -- "$found" "$partial"
  elif [[ $url == https://* ]]; then
    curl --fail --silent --show-error --location --proto '=https' --max-filesize 20000000 --output "$partial" "$url" || true
  fi

  if [[ $(sha "$partial") == "$want" ]]; then
    chmod 644 "$partial"
    mv -- "$partial" "$target/$name"
    echo "saved    $name"
  elif [[ -s $partial ]]; then
    rm -f -- "$partial"
    echo "MISMATCH $name: the file at its address is not the one the map was made from" >&2
    missing=1
  else
    rm -f -- "$partial"
    echo "MISSING  $name: download \"$title\" from $page and pass its folder as the second argument" >&2
    missing=1
  fi
done < "$list"
exit "$missing"
