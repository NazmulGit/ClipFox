#!/usr/bin/env bash
# Local cross-build of ClipFox for Windows (works on macOS / Linux / Git Bash): publishes src/ClipFox.App as
# self-contained single-file ClipFox.exe for win-x64 and win-arm64 into windows/dist/win-<arch>/ and zips the
# portable builds. Installers (Inno Setup) are built by CI only (.github/workflows/windows.yml).
#
# Usage: windows/scripts/publish.sh [version]      (default: $CLIPFOX_VERSION, else 2.0.1)
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
win="$(cd "$here/.." && pwd)"
version="${1:-${CLIPFOX_VERSION:-2.0.1}}"
version="${version#v}"
dist="$win/dist"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
[[ -d "$HOME/.dotnet" ]] && export PATH="$HOME/.dotnet:$PATH"
command -v dotnet >/dev/null || { echo "error: dotnet SDK not found" >&2; exit 1; }

mkdir -p "$dist"
for rid in win-x64 win-arm64; do
  out="$dist/$rid"
  rm -rf "$out"
  echo "==> Publishing $rid ($version)"
  dotnet publish "$win/src/ClipFox.App/ClipFox.App.csproj" -c Release -r "$rid" --self-contained true \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true \
    -p:PublishReadyToRun=false -p:DebugType=None -p:DebugSymbols=false \
    -p:Version="$version" -o "$out" --nologo
  [[ -f "$out/ClipFox.exe" ]] || { echo "error: $out/ClipFox.exe was not produced" >&2; exit 1; }
  cp "$win/../LICENSE" "$out/LICENSE.txt"
  zip_name="ClipFox-$version-$rid-portable.zip"
  rm -f "$dist/$zip_name"
  if command -v zip >/dev/null; then
    (cd "$out" && zip -q -9 -r "$dist/$zip_name" .)
  else
    python3 -I -c 'import shutil,sys; shutil.make_archive(sys.argv[1][:-4], "zip", sys.argv[2])' "$dist/$zip_name" "$out"
  fi
  if command -v file >/dev/null; then file "$out/ClipFox.exe"; fi
  echo "    $dist/$zip_name"
done

(cd "$dist" && if command -v shasum >/dev/null; then shasum -a 256 ClipFox-"$version"-*.zip; else sha256sum ClipFox-"$version"-*.zip; fi) > "$dist/SHA256SUMS-windows-local.txt"
echo "==> Done. Checksums: $dist/SHA256SUMS-windows-local.txt"
