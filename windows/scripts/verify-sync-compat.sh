#!/usr/bin/env bash
# Cross-platform .dmsync compatibility check (macOS only: needs swiftc).
#
# Compiles the macOS SyncEngine (and the ClipFoxCore files it depends on) together with
# windows/scripts/sync-compat/main.swift, then:
#   1. decodes the C#-produced fixture tests/ClipFox.Core.Tests/Fixtures/win-snapshot.dmsync with the Swift codec and
#      compares it with win-snapshot.json (exit 1 on any difference);
#   2. with --regenerate, rewrites the Swift-produced fixture mac-snapshot.dmsync / mac-snapshot.json.
# The C# side of the check is the xUnit test SyncCompatTests (dotnet test).
#
# Usage: windows/scripts/verify-sync-compat.sh [--regenerate]
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
fixtures="$repo/windows/tests/ClipFox.Core.Tests/Fixtures"

core=""
for d in "$repo/Sources/ClipFoxCore" "$repo/Sources/DittoCore"; do
  if [[ -f "$d/SyncEngine.swift" ]]; then core="$d"; break; fi
done
[[ -n "$core" ]] || { echo "error: macOS core sources (Sources/ClipFoxCore or Sources/DittoCore) not found" >&2; exit 1; }
command -v swiftc >/dev/null || { echo "error: swiftc not found (run this on macOS with Xcode or the Command Line Tools)" >&2; exit 1; }

build="${TMPDIR:-/tmp}/cf-sync-compat-$$"
mkdir -p "$build"
trap 'rm -rf "$build"' EXIT

# The sync engine and everything it (transitively) needs: models, CRC, search, SQLite wrapper, vault, store.
sources=()
for f in Models CRC32 SearchQuery SQLite Vault ClipStore SyncEngine; do sources+=("$core/$f.swift"); done
echo "Compiling harness against $core …"
swiftc -O -module-name ClipFoxCompat -o "$build/harness" "${sources[@]}" "$here/sync-compat/main.swift" -lsqlite3

if [[ "${1:-}" == "--regenerate" ]]; then
  "$build/harness" generate "$fixtures"
fi

[[ -f "$fixtures/win-snapshot.dmsync" && -f "$fixtures/win-snapshot.json" ]] || {
  echo "error: $fixtures/win-snapshot.dmsync missing — run: CLIPFOX_WRITE_FIXTURES=1 dotnet test windows/ClipFox.slnx --filter SyncCompat" >&2
  exit 1
}
"$build/harness" verify "$fixtures/win-snapshot.dmsync" "$fixtures/win-snapshot.json"
# The Swift fixture must of course also still decode with the Swift codec.
"$build/harness" verify "$fixtures/mac-snapshot.dmsync" "$fixtures/mac-snapshot.json"
echo "Sync format compatible: the macOS codec reads the Windows fixture."
