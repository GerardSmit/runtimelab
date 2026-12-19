#!/usr/bin/env bash
# Check the DS / 3DS BlockCopy output before linking.
set -euo pipefail
out=${1:?pass the directory containing app.results.txt}
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
while IFS= read -r name; do
    [[ $name == *.data.* ]] && continue
    file="$out/${name##*/}"
    llvm-readobj --relocations "$file" >> "$work/relocs"
    llvm-nm --defined-only --print-size --radix=d "$file" >> "$work/symbols"
done < "$out/app.results.txt"

grep -qw R_ARM_TLS_LE32 "$work/relocs"
if grep -qw R_ARM_TLS_IE32 "$work/relocs"; then
    echo "Unexpected initial-exec TLS in the managed objects" >&2
    exit 1
fi

# Leave headroom for stack checks and call sequences. A scalarized 8 KiB
# copy takes thousands of instructions even without byte-wise expansion.
awk '$NF == "BlockCopy_BlockCopy__Copy" { print; found = 1; bytes = $2 + 0 }
     END { exit !(found && bytes > 0 && bytes < 1024) }' "$work/symbols"
