#!/usr/bin/env python3
# ClipFox for iPhone - CI helper: write MANIFEST.txt and sha256 files for the unsigned iOS artifact.
# SPDX-License-Identifier: GPL-3.0-or-later
#
# MANIFEST.txt lists every top-level file in the artifact folder (except MANIFEST.txt itself and the
# *.sha256 / SHA256SUMS files written after it) with size and sha256, then every entry of every zip
# with its uncompressed size and sha256. It also checks that the app zip holds exactly the ClipFox.app
# found in the archive zip (Products/Applications/ClipFox.app), byte for byte, so the app has ONE source.
# Usage: package_manifest.py <dist-dir> <app-zip-name> <archive-zip-name>

import hashlib
import os
import sys
import zipfile

CHUNK = 1 << 20
ARCHIVE_APP_PREFIX = "ClipFox.xcarchive/Products/Applications/"


def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(CHUNK), b""):
            h.update(block)
    return h.hexdigest()


def zip_entries(path):
    """Yield (name, kind, size, sha256) for every entry; directories have kind 'dir' and sha '-'."""
    with zipfile.ZipFile(path) as z:
        bad = z.testzip()
        if bad is not None:
            raise SystemExit(f"corrupt entry in {path}: {bad}")
        for info in z.infolist():
            if info.is_dir():
                yield info.filename, "dir", 0, "-"
                continue
            h = hashlib.sha256()
            with z.open(info) as f:
                for block in iter(lambda: f.read(CHUNK), b""):
                    h.update(block)
            yield info.filename, "file", info.file_size, h.hexdigest()


def main():
    if len(sys.argv) != 4:
        raise SystemExit("usage: package_manifest.py <dist-dir> <app-zip> <archive-zip>")
    dist, app_zip, archive_zip = sys.argv[1:]
    skip = {"MANIFEST.txt", "SHA256SUMS"}
    top = sorted(
        n for n in os.listdir(dist)
        if os.path.isfile(os.path.join(dist, n)) and n not in skip and not n.endswith(".sha256")
    )
    for required in (app_zip, archive_zip, "LICENSE", "NOTICE.md", "LABEL.txt"):
        if required not in top:
            raise SystemExit(f"missing artifact file: {required}")

    lines = [
        "# ClipFox-iOS-unsigned MANIFEST",
        "# Columns: sha256  size_bytes  path   (zip entries: <zip>!/<entry>, uncompressed size; directories: '-')",
        "# Not listed here: MANIFEST.txt itself, *.sha256 and SHA256SUMS (they are written after this file",
        "# and cover it).",
        "",
        "## Files",
    ]
    for name in top:
        p = os.path.join(dist, name)
        lines.append(f"{sha256_file(p)}  {os.path.getsize(p)}  {name}")

    zip_files = {}
    for name in top:
        if not name.endswith(".zip"):
            continue
        entries = list(zip_entries(os.path.join(dist, name)))
        zip_files[name] = {e[0]: e for e in entries if e[1] == "file"}
        n_files = sum(1 for e in entries if e[1] == "file")
        n_dirs = len(entries) - n_files
        lines += ["", f"## Entries of {name} ({n_files} files, {n_dirs} directories)"]
        for entry, kind, size, digest in entries:
            lines.append(f"{digest}  {size if kind == 'file' else '-'}  {name}!/{entry}")

    # ditto --sequesterRsrc stores extended attributes under __MACOSX/; they are listed above but are
    # not part of the bundle comparison.
    app = {k: v for k, v in zip_files[app_zip].items() if not k.startswith("__MACOSX/")}
    archived = {
        k[len(ARCHIVE_APP_PREFIX):]: v
        for k, v in zip_files[archive_zip].items()
        if k.startswith(ARCHIVE_APP_PREFIX + "ClipFox.app/")
    }
    if not app or not all(k.startswith("ClipFox.app/") for k in app):
        raise SystemExit(f"{app_zip} must contain only ClipFox.app/")
    if set(app) != set(archived):
        raise SystemExit(
            f"{app_zip} and the archive's ClipFox.app differ in file list: "
            f"only in app zip {sorted(set(app) - set(archived))[:5]}, "
            f"only in archive {sorted(set(archived) - set(app))[:5]}"
        )
    for k, v in app.items():
        if (v[2], v[3]) != (archived[k][2], archived[k][3]):
            raise SystemExit(f"content differs from the archive: {k}")
    lines += [
        "",
        f"## Check: {app_zip} == {archive_zip}!/{ARCHIVE_APP_PREFIX}ClipFox.app "
        f"({len(app)} files, identical size and sha256)",
    ]

    with open(os.path.join(dist, "MANIFEST.txt"), "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(lines) + "\n")

    sums = []
    for name in top + ["MANIFEST.txt"]:
        digest = sha256_file(os.path.join(dist, name))
        line = f"{digest}  {name}\n"
        with open(os.path.join(dist, name + ".sha256"), "w", encoding="utf-8", newline="\n") as f:
            f.write(line)
        sums.append(line)
    with open(os.path.join(dist, "SHA256SUMS"), "w", encoding="utf-8", newline="\n") as f:
        f.writelines(sums)
    print(f"MANIFEST.txt: {len(top)} files, zips: {', '.join(f'{k}={len(v)} files' for k, v in zip_files.items())}")


if __name__ == "__main__":
    main()
