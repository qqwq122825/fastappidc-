#!/bin/sh
# ROLLBACK.sh <repo-root>
# 把"公共头必须绑定设备"这三处改动恢复到原始字节（基线随脚本作为 sibling 保存）。
# 用法：sh staging/ROLLBACK.sh /path/to/repo
set -eu
TARGET_ROOT=${1:-}
if [ -z "$TARGET_ROOT" ]; then
  echo "usage: $0 <repo-root>" >&2
  exit 2
fi
TARGET_ROOT=$(cd "$TARGET_ROOT" && pwd)
HERE=$(cd "$(dirname "$0")" && pwd)
BASELINE="$HERE/source-baseline"

FILES="
src/Node.Engine/Apple/AppleGsaVerifier.cs
src/Node.Engine/Apple/AppleAnisette.cs
src/Node.Engine/DataFileWorkspace.Simulation.cs
"

for rel in $FILES; do
  src="$BASELINE/$rel"
  dst="$TARGET_ROOT/$rel"
  if [ ! -f "$src" ]; then
    echo "missing baseline: $src" >&2
    exit 3
  fi
  if [ ! -f "$dst" ]; then
    echo "missing target: $dst" >&2
    exit 4
  fi
  cp "$src" "$dst"
  echo "restored $rel"
done

echo "--- sha256 after rollback ---"
for rel in $FILES; do
  if command -v shasum >/dev/null 2>&1; then
    shasum -a 256 "$TARGET_ROOT/$rel"
  else
    sha256sum "$TARGET_ROOT/$rel"
  fi
done
