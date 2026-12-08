#!/usr/bin/env python3
# Picks an available iPhone simulator whose iOS runtime is >= 17.0 and <= the installed
# iphonesimulator SDK, and writes udid/name/os to $GITHUB_OUTPUT. CI helper only.
# SPDX-License-Identifier: GPL-3.0-or-later
import json
import os
import re
import subprocess
import sys


def version_tuple(text):
    parts = [int(p) for p in re.findall(r"\d+", text)[:2]]
    while len(parts) < 2:
        parts.append(0)
    return tuple(parts)


def main():
    sdk = version_tuple(
        subprocess.check_output(["xcrun", "--sdk", "iphonesimulator", "--show-sdk-version"], text=True).strip()
    )
    listing = json.loads(
        subprocess.check_output(["xcrun", "simctl", "list", "devices", "available", "--json"], text=True)
    )
    candidates = []
    for runtime, devices in listing.get("devices", {}).items():
        match = re.search(r"SimRuntime\.iOS-(\d+)-(\d+)", runtime)
        if not match:
            continue
        os_version = (int(match.group(1)), int(match.group(2)))
        if os_version < (17, 0) or os_version > sdk:
            continue
        for device in devices:
            if device.get("isAvailable", True) and device.get("name", "").startswith("iPhone"):
                # Prefer newest runtime, then non-SE / non-mini models, then name for determinism.
                plain = 0 if ("SE" in device["name"] or "mini" in device["name"]) else 1
                candidates.append(((os_version, plain, device["name"]), device, os_version))
    if not candidates:
        print("No available iPhone simulator with iOS >= 17.0 and <= SDK %d.%d" % sdk, file=sys.stderr)
        return 1
    candidates.sort(key=lambda c: c[0], reverse=True)
    _, device, os_version = candidates[0]
    out = "udid=%s\nname=%s\nos=%d.%d\n" % (device["udid"], device["name"], os_version[0], os_version[1])
    print("SDK %d.%d -> %s" % (sdk[0], sdk[1], out.replace("\n", " ")))
    github_output = os.environ.get("GITHUB_OUTPUT")
    if github_output:
        with open(github_output, "a", encoding="utf-8") as handle:
            handle.write(out)
    return 0


if __name__ == "__main__":
    sys.exit(main())
