#!/usr/bin/env bash
# Cross-platform .dmsync compatibility check (macOS only: needs swiftc).
#
# Compiles the macOS core module (Sources/ClipFoxCore, which contains SyncEngine) together with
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

core="$repo/Sources/ClipFoxCore"
[[ -f "$core/SyncEngine.swift" ]] || { echo "error: macOS core sources ($core) not found" >&2; exit 1; }
command -v swiftc >/dev/null || { echo "error: swiftc not found (run this on macOS with Xcode or the Command Line Tools)" >&2; exit 1; }

build="${TMPDIR:-/tmp}/cf-sync-compat-$$"
mkdir -p "$build"
trap 'rm -rf "$build"' EXIT

# The whole macOS core module (no UI frameworks): the sync engine plus everything it transitively needs. Compiling the
# entire folder keeps the check working when the Swift side moves code between files.
sources=()
while IFS= read -r f; do sources+=("$f"); done < <(find "$core" -maxdepth 1 -name '*.swift' | LC_ALL=C sort)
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

# Account sync (CF-SM1): the Swift folder relay reads and verifies the folder-relay tree written by the Windows (C#) client
# (Tests/Fixtures/csharp-folder-relay, see its README). Reuses the debug build of the Swift tests step. The suite must
# actually run and pass: a filter that matches nothing is treated as a failure.
if [[ -d "$repo/Tests/Fixtures/csharp-folder-relay/chosen" ]]; then
  echo "Account sync: Swift reads the C#-produced folder-relay fixture ..."
  if ! out="$(cd "$repo" && swift test --filter AccountSyncCSharpFolderFixtureTests 2>&1)"; then
    echo "$out"
    echo "error: account-sync folder fixture check failed" >&2
    exit 1
  fi
  grep -E "AccountSyncCSharpFolderFixtureTests|Test run with" <<<"$out" || true
  grep -q "Suite AccountSyncCSharpFolderFixtureTests passed" <<<"$out" || {
    echo "error: the account-sync folder fixture suite did not run" >&2
    exit 1
  }
  echo "Account sync folder format compatible: the Swift relay reads and verifies the Windows fixture."
fi
