#!/bin/sh
# Takes a newer version of Lyn C#'s server into this folder: see CHANGES.md.
#   server/update.sh PATH-TO-A-CHECKOUT-OF-LYN-CS OLD-TAG NEW-TAG
# What changed there is merged with what was changed here, file by file. It exits with 1 when something needs a look.
set -eu
[ $# = 3 ] || { sed -n '2,4p' "$0"; exit 1; }
here=$(cd "$(dirname "$0")" && pwd)
from=$(cd "$1" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
for tag in "$2" "$3"; do
  mkdir -p "$work/$tag"
  git -C "$from" archive "$tag" src/Lyn.Cs | tar -x -C "$work/$tag" --strip-components 2
  find "$work/$tag" -type f \( -name '*.cs' -o -name '*.json' -o -name '*.js' -o -name '*.css' -o -name '*.html' \) | while read -r f; do
    sed -E -f "$here/names.sed" "$f" > "$work/one" && cat "$work/one" > "$f"
  done
done
bad=0
(cd "$work/$3" && find . -type f) | sort > "$work/files"
while read -r f; do
  if [ -f "$here/$f" ]; then
    [ -f "$work/$2/$f" ] || { echo "both have it now:  $f"; bad=1; continue; }
    cmp -s "$work/$2/$f" "$work/$3/$f" && continue
    if git merge-file -L here -L "$2" -L "$3" "$here/$f" "$work/$2/$f" "$work/$3/$f"; then echo "merged:            $f"; else echo "look at it:        $f"; bad=1; fi
  elif [ ! -f "$work/$2/$f" ]; then
    mkdir -p "$(dirname "$here/$f")"; cp "$work/$3/$f" "$here/$f"; echo "new:               $f"
  elif ! cmp -s "$work/$2/$f" "$work/$3/$f"; then
    echo "left out, changed: $f"
  fi
done < "$work/files"
(cd "$work/$2" && find . -type f) | sort | while read -r f; do [ -f "$work/$3/$f" ] || [ ! -f "$here/$f" ] || echo "gone in $3: $f"; done
exit $bad
