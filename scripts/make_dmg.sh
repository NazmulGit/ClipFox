#!/usr/bin/env bash
# Packages dist/ClipFox.app into dist/ClipFox-VERSION-universal.dmg with an
# Applications symlink and a READ ME FIRST.txt, then verifies it and writes a
# SHA-256 checksum file next to it.
#
# Usage: scripts/make_dmg.sh VERSION
set -euo pipefail

usage() {
    echo "usage: $(basename "$0") VERSION" >&2
    exit 2
}

[[ $# -eq 1 ]] || usage
VERSION="$1"
[[ "${VERSION}" =~ ^[0-9]+(\.[0-9]+)*$ ]] || { echo "make_dmg.sh: invalid VERSION '${VERSION}'" >&2; exit 2; }

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
DIST="${ROOT}/dist"
APP="${DIST}/ClipFox.app"
DMG_NAME="ClipFox-${VERSION}-universal.dmg"
DMG="${DIST}/${DMG_NAME}"
CHECKSUM="${DMG}.sha256"

[[ -d "${APP}" ]] || { echo "make_dmg.sh: ${APP} not found; run build_app.sh first" >&2; exit 1; }

STAGE="$(mktemp -d "${TMPDIR:-/tmp}/clipfox-dmg.XXXXXX")"
trap 'rm -rf "${STAGE}"' EXIT

echo "==> Staging"
# macOS cp -R copies symlinks as links and keeps extended attributes; -p keeps modes and times. The copy must keep
# the code signature intact, so verify it before packaging.
cp -Rp "${APP}" "${STAGE}/ClipFox.app"
codesign --verify --deep --strict "${STAGE}/ClipFox.app"
ln -s /Applications "${STAGE}/Applications"

cat > "${STAGE}/READ ME FIRST.txt" <<'EOF'
ClipFox - installation notes
=============================

1. Drag ClipFox into the Applications folder.

2. ClipFox is not signed with an Apple Developer ID, so macOS blocks the
   first launch. Use one of these:

   a) Right-click (or Control-click) ClipFox in Applications, choose Open,
      then click Open in the dialog.

   b) Try to open it normally, then go to System Settings > Privacy & Security,
      scroll down to the message about ClipFox, and click Open Anyway.

   c) Or remove the download quarantine flag in Terminal:

        xattr -dr com.apple.quarantine /Applications/ClipFox.app

      Only do this for a copy of ClipFox you downloaded from the official
      project release page.

3. Auto-paste needs Accessibility permission. Without it ClipFox still copies
   the selected clip to the clipboard, and you press Command-V yourself.
   To enable auto-paste, open System Settings > Privacy & Security >
   Accessibility and turn ClipFox on.

   Because this build is not signed with a stable identity, you may need to
   turn it off and on again after each update.

4. Updating from an earlier version? Quit ClipFox, replace the app in
   Applications and open it again. Your history, settings, locked notes and
   themes are kept and upgraded automatically (nothing is deleted). If macOS
   asks whether ClipFox may use its Keychain items, choose Always Allow.
   Friends (LAN sharing) needs the same ClipFox version on every Mac.

ClipFox is free software under the GNU GPL v3 (see the LICENSE file inside
the app bundle).
EOF

echo "==> Creating ${DMG_NAME}"
rm -f "${DMG}" "${CHECKSUM}"
hdiutil create -volname "ClipFox ${VERSION}" -srcfolder "${STAGE}" \
    -ov -format UDZO -fs HFS+ "${DMG}"

echo "==> Verifying disk image"
hdiutil verify "${DMG}"

echo "==> Writing checksum"
# Relative file name in the checksum file so `shasum -c` works from dist/.
(cd "${DIST}" && shasum -a 256 "${DMG_NAME}" > "${DMG_NAME}.sha256")
cat "${CHECKSUM}"

echo "==> DMG ready: ${DMG}"
