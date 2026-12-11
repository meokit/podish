#!/usr/bin/env python3
"""Export an offline ReDroid 13 rootfs for the Podish Wasm desktop."""

import argparse
import copy
import io
import os
from pathlib import Path, PurePosixPath
import tarfile
import tempfile


REMOVED_PATHS = (
    "system/product/app/webview",
    "system/product/app/Browser2",
    "system/product/app/Camera2",
    "system/product/app/Calendar",
    "system/product/app/DeskClock",
    "system/product/app/Gallery2",
    "system/product/app/Music",
    "system/product/app/PhotoTable",
    "system/app/Traceur",
    "system/app/EasterEgg",
    "system/app/PrintRecommendationService",
    "system/app/PrintSpooler",
    "system/priv-app/BuiltInPrintService",
    "system/etc/init/cameraserver.rc",
    "vendor/etc/init/android.hardware.bluetooth@1.1-service.sim.rc",
)
DISABLED_FEATURES = (
    "android.software.webview",
    "android.hardware.bluetooth",
    "android.hardware.bluetooth_le",
    "android.hardware.camera",
    "android.hardware.camera.any",
    "android.hardware.camera.autofocus",
    "android.hardware.camera.front",
    "android.software.print",
)
WEBVIEW_PATHS = ("system/product/app/webview", "system/product/app/Browser2")
BROWSER_PROFILES = ("lite", "webview")
LOW_RAM_PROPERTIES = {
    "ro.config.low_ram": "true",
    "dalvik.vm.heapstartsize": "8m",
    "dalvik.vm.heapgrowthlimit": "128m",
    "dalvik.vm.heapsize": "256m",
    "dalvik.vm.heapmaxfree": "8m",
}
VENDOR_PROPERTIES = "vendor/build.prop"
PROFILE_FILES = {
    "vendor/etc/init/podish-browser-lite.rc": b"on early-init\n    setprop config.disable_cameraservice true\n",
    "vendor/etc/permissions/podish-browser-lite.xml": (
        "<permissions>\n"
        + "".join(f'    <unavailable-feature name="{name}" />\n' for name in DISABLED_FEATURES)
        + "</permissions>\n"
    ).encode(),
}


def archive_path(name):
    path = PurePosixPath(name)
    if path.is_absolute() or ".." in path.parts:
        raise ValueError(f"Expected a root-relative archive path, found {name!r}")
    return path.as_posix()


def profile_files(profile):
    if profile not in BROWSER_PROFILES:
        raise ValueError(f"Unknown Browser profile: {profile!r}")
    if profile == "lite":
        return PROFILE_FILES
    # Keep the matched source provider, client and preopt files, and do not
    # disable the feature exposed by the source build. The other trim choices
    # and low-RAM settings remain the same as the established lite profile.
    files = PROFILE_FILES.copy()
    files["vendor/etc/permissions/podish-browser-lite.xml"] = (
        "<permissions>\n"
        + "".join(f'    <unavailable-feature name="{name}" />\n'
                  for name in DISABLED_FEATURES if name != "android.software.webview")
        + "</permissions>\n"
    ).encode()
    return files


def is_removed(path, profile="lite"):
    if profile not in BROWSER_PROFILES:
        raise ValueError(f"Unknown Browser profile: {profile!r}")
    return any(path == root or path.startswith(root + "/") for root in REMOVED_PATHS
               if profile != "webview" or root not in WEBVIEW_PATHS)


def update_properties(data):
    result = []
    for line in data.decode().splitlines():
        key, separator, _ = line.partition("=")
        if not separator or key.strip() not in LOW_RAM_PROPERTIES:
            result.append(line)
    result.extend(f"{key}={value}" for key, value in LOW_RAM_PROPERTIES.items())
    return ("\n".join(result) + "\n").encode()


def add_bytes(archive, member, data):
    member = copy.copy(member)
    member.pax_headers = member.pax_headers.copy()
    member.pax_headers.pop("size", None)
    member.size = len(data)
    archive.addfile(member, io.BytesIO(data))


def trim_rootfs(source, destination, profile="lite"):
    files = profile_files(profile)
    with tarfile.open(source, "r:") as rootfs:
        entries = [(archive_path(member.name), member) for member in rootfs]
        vendor_props = [member for path, member in entries if path == VENDOR_PROPERTIES]
        if len(vendor_props) != 1 or not vendor_props[0].isfile():
            raise ValueError("Expected one regular vendor/build.prop in the exported ReDroid rootfs")
        for path, member in entries:
            if not is_removed(path, profile) and member.islnk() and is_removed(archive_path(member.linkname), profile):
                raise ValueError(f"Retained hard link {member.name!r} points into a removed directory")

        removed_bytes = 0
        with tempfile.NamedTemporaryFile(dir=destination.parent) as temporary:
            with tarfile.open(fileobj=temporary, mode="w", format=tarfile.PAX_FORMAT) as output:
                for path, member in entries:
                    if is_removed(path, profile):
                        removed_bytes += member.size
                        continue
                    if path in files:
                        continue
                    contents = rootfs.extractfile(member) if member.isfile() else None
                    if path == VENDOR_PROPERTIES:
                        add_bytes(output, member, update_properties(contents.read()))
                    else:
                        output.addfile(member, contents)
                for path, data in files.items():
                    member = tarfile.TarInfo(path)
                    member.mode = 0o644
                    add_bytes(output, member, data)
            temporary.flush()
            os.link(temporary.name, destination)

    print(f"Removed {removed_bytes:,} bytes of file payload from {source}")
    print(f"Wrote {destination.stat().st_size:,} bytes to {destination}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path, help="Uncompressed ReDroid rootfs tar")
    parser.add_argument("destination", type=Path, help="New uncompressed rootfs tar")
    parser.add_argument("--profile", choices=BROWSER_PROFILES, default="lite",
                        help="lite (historical offline profile) or webview (keep matched provider/client)")
    args = parser.parse_args()
    try:
        trim_rootfs(args.source, args.destination, args.profile)
    except (OSError, ValueError, tarfile.TarError) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
