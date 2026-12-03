#!/usr/bin/env bash
set -euo pipefail
if [ "$#" -ne 1 ]; then echo "usage: $0 TARGET_REPOSITORY_COPY" >&2; exit 2; fi
repo="$(cd "$1" && pwd)"; script_dir="$(cd "$(dirname "$0")" && pwd)"; tmp_patch="$(mktemp)"; trap 'rm -f "$tmp_patch"' EXIT
baseline=8906a86d6e1d5106081bd77d3f1f1eea6a34321a
product=2703fe7e1aae2026fee1ee230144d2c7de0b53fb
gzip -dc "$script_dir/DIFF_FILE.patch.gz" > "$tmp_patch"
git -C "$repo" apply --check --reverse --ignore-space-change --ignore-whitespace "$tmp_patch"
git -C "$repo" cat-file -e "$baseline^{commit}"
git -C "$repo" cat-file -e "$product^{commit}"
mapfile -t paths < <(git -C "$repo" diff --name-only "$baseline" "$product")
[ "${#paths[@]}" -gt 0 ]
# git restore applies the target copy's checkout/eol rules and therefore restores
# the pristine baseline bytes exactly, unlike a text patch on a CRLF checkout.
git -C "$repo" restore --source="$baseline" --worktree -- "${paths[@]}"
git -C "$repo" diff --quiet "$baseline" -- "${paths[@]}"
echo "ROLLBACK_OK $repo"
