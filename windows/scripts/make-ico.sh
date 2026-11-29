#!/usr/bin/env bash
# Builds windows/assets/ClipFox.ico (PNG-compressed ICO: 16, 24, 32, 48, 64, 128, 256) from docs/assets/icon-1024.png
# (falls back to docs/assets/icon.png). macOS only (uses sips); python3 packs the ICO container.
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
src="$repo/docs/assets/icon-1024.png"
[[ -f "$src" ]] || src="$repo/docs/assets/icon.png"
[[ -f "$src" ]] || { echo "error: no source icon in docs/assets" >&2; exit 1; }
out="$repo/windows/assets/ClipFox.ico"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$(dirname "$out")"
for s in 16 24 32 48 64 128 256; do
  sips -s format png -z "$s" "$s" "$src" --out "$work/$s.png" >/dev/null
done
python3 -I - "$work" "$out" <<'PY'
import struct, sys, os
work, out = sys.argv[1], sys.argv[2]
sizes = [16, 24, 32, 48, 64, 128, 256]
images = [open(os.path.join(work, f"{s}.png"), "rb").read() for s in sizes]
header = struct.pack("<HHH", 0, 1, len(images))           # reserved, type = icon, count
offset = 6 + 16 * len(images)
entries, blobs = b"", b""
for s, data in zip(sizes, images):
    dim = 0 if s >= 256 else s                             # 0 means 256 in ICONDIRENTRY
    entries += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(data), offset)
    offset += len(data)
    blobs += data
with open(out, "wb") as f:
    f.write(header + entries + blobs)
print(f"wrote {out} ({os.path.getsize(out)} bytes, sizes {sizes})")
PY
