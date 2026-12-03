#!/usr/bin/env bash
set -euo pipefail
if [ "$#" -ne 1 ]; then echo "usage: $0 TARGET_REPOSITORY_COPY" >&2; exit 2; fi
repo="$(cd "$1" && pwd)"; script_dir="$(cd "$(dirname "$0")" && pwd)"; tmp_patch="$(mktemp)"; trap 'rm -f "$tmp_patch"' EXIT
baseline=b50c4f30aba66c74006a976ac0980394355bdbe1
product=8d4005854a390cbddbf52832787654d0b539a8f4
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
