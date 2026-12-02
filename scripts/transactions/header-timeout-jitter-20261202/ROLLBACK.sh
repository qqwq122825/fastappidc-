#!/usr/bin/env bash
set -euo pipefail
if [ "$#" -ne 1 ]; then echo "usage: $0 TARGET_REPOSITORY_COPY" >&2; exit 2; fi
repo="$(cd "$1" && pwd)"; script_dir="$(cd "$(dirname "$0")" && pwd)"; tmp_patch="$(mktemp)"; trap 'rm -f "$tmp_patch"' EXIT
gzip -dc "$script_dir/DIFF_FILE.patch.gz" > "$tmp_patch"
git -C "$repo" apply --check --reverse --ignore-space-change --ignore-whitespace "$tmp_patch"
git -C "$repo" apply --reverse --ignore-space-change --ignore-whitespace "$tmp_patch"
echo "ROLLBACK_OK $repo"
