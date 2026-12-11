#!/usr/bin/env python3
"""Check the physical Browser profile against the matching full Native tar."""
import argparse
import hashlib
import importlib.util
import json
from pathlib import Path, PurePosixPath
import re
import tarfile
import zipfile
from xml.etree import ElementTree


def load_script(name):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(name + '.py'))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


trim = load_script('trim-browser-rootfs')
zygote = load_script('prepare-browser-zygote-image')
webview_provider = load_script('webview_provider')
CRITICAL = (
    'system/bin/init',
    'system/framework/services.jar',
    *(f'system/framework/oat/arm64/services.{suffix}' for suffix in ('art', 'odex', 'vdex')),
    'system/system_ext/priv-app/SystemUI/SystemUI.apk',
    'system/system_ext/priv-app/Launcher3QuickStep/Launcher3QuickStep.apk',
    'system/etc/selinux/plat_file_contexts',
    'vendor/etc/selinux/vendor_file_contexts',
    'system/etc/init/hw/init.zygote64.rc',
    'system/etc/init/perfetto.rc',
    'vendor/etc/init/redroid.common.rc',
    'system/bin/vold',
)


def require(condition, message):
    if not condition:
        raise ValueError(message)


def members(archive):
    result = {}
    for member in archive:
        name = trim.archive_path(member.name)
        require(name not in result, f'Duplicate tar entry: {name}')
        require(not any(part.startswith('.wh.') for part in PurePosixPath(name).parts),
                f'Unexpected whiteout: {name}')
        result[name] = member
    return result


def read(archive, entries, name):
    member = entries.get(name)
    require(member is not None and member.isfile() and member.size > 0, f'Missing regular file: {name}')
    return archive.extractfile(member).read()


def member_digest(archive, entries, name):
    member = entries.get(name)
    require(member is not None and member.isfile() and member.size > 0, f'Missing regular file: {name}')
    with archive.extractfile(member) as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def metadata(member):
    # Compare extended attributes as well as permissions, links and identity.
    attrs = {k: v for k, v in member.pax_headers.items()
             if k.startswith(('SCHILY.xattr.', 'LIBARCHIVE.xattr.', 'SCHILY.acl.', 'RHT.'))}
    return (member.type, member.mode, member.uid, member.gid, member.size,
            member.linkname, member.devmajor, member.devminor, attrs)


ROUND2_REMOVED_VULKAN = {
    'vulkan.nouveau.so', 'vulkan.radeon.so', 'vulkan.freedreno.so',
    'vulkan.panfrost.so', 'vulkan.broadcom.so',
}
WEBVIEW_APK = 'system/product/app/webview/webview.apk'


def verify_round2(native, entries):
    require(not any(PurePosixPath(name).name in ROUND2_REMOVED_VULKAN for name in entries),
            'Physical Vulkan driver remains installed')
    require('vendor/lib64/hw/vulkan.pastel.so' in entries,
            'Software Vulkan driver missing')
    member = entries.get(WEBVIEW_APK)
    require(member is not None and member.isfile(), 'Missing Native WebView')
    with native.extractfile(member) as stream, zipfile.ZipFile(stream) as apk:
        names = apk.namelist()
        require(len(set(names)) == len(names), 'Duplicate ZIP entry in WebView')
        require('AndroidManifest.xml' in names, 'Missing WebView manifest')
        require(not any(name.startswith('lib/armeabi-v7a/') for name in names),
                '32-bit WebView JNI remains')
        libs = [name for name in names if name.startswith('lib/') and name.endswith('.so')]
        require('lib/arm64-v8a/libwebviewchromium.so' in libs, 'Missing arm64 WebView engine')
        require(all(name.startswith('lib/arm64-v8a/') for name in libs),
                'Unexpected WebView native ABI')
        for name in libs:
            with apk.open(name) as library:
                elf = library.read(20)
            require(elf.startswith(b'\x7fELF\x02\x01') and
                    int.from_bytes(elf[18:20], 'little') == 183,
                    f'WebView JNI is not AArch64: {name}')
            require(apk.getinfo(name).compress_type == zipfile.ZIP_STORED,
                    f'Compressed WebView JNI: {name}')
    return {'webview_apk_bytes': member.size, 'webview_arm64_libraries': sorted(libs),
            'physical_vulkan_drivers_removed': sorted(ROUND2_REMOVED_VULKAN)}


ROUND2_NFC_REMOVED = {
    'system/etc/libnfc-nci.conf',
    *(f'system/lib64/{name}' for name in (
        'libnfc-nci.so', 'libnfc_nci_jni.so', 'android.hardware.nfc-V1-ndk.so',
        'android.hardware.nfc@1.0.so', 'android.hardware.nfc@1.1.so',
        'android.hardware.nfc@1.2.so',
    )),
}
ROUND2_NFC_RETAINED = (
    'system/app/SecureElement/SecureElement.apk',
    'system/app/KeyChain/KeyChain.apk',
    'system/priv-app/TeleService/TeleService.apk',
    'system/priv-app/Telecom/Telecom.apk',
    'system/apex/com.android.btservices/javalib/framework-bluetooth.jar',
    'system/apex/com.android.btservices/javalib/service-bluetooth.jar',
    'system/apex/com.android.vndk.current/lib64/android.hardware.nfc-V1-ndk.so',
)


def verify_round2_nfc(entries):
    require(not any('NfcNci' in PurePosixPath(name).parts or
                    name in ROUND2_NFC_REMOVED for name in entries),
            'NfcNci or exclusive NFC library remains installed')
    for name in ROUND2_NFC_RETAINED:
        member = entries.get(name)
        require(member is not None and member.isfile() and member.size > 0,
                f'Missing retained optional component: {name}')
    return {'nfc_app_and_exclusive_libraries_removed': True,
            'retained_optional_components': list(ROUND2_NFC_RETAINED)}


def verify_webview(archive, entries):
    """A static content gate, not a WebView process/boot test."""
    hashes = {name: member_digest(archive, entries, name) for name in webview_provider.MEMBERS}
    feature = ElementTree.fromstring(read(archive, entries, 'system/etc/permissions/android.software.webview.xml'))
    require(any(el.tag == 'feature' and el.attrib.get('name') == 'android.software.webview'
                for el in feature), 'Missing WebView feature declaration')
    for name, member in entries.items():
        if not member.isfile() or not name.endswith('.xml') or '/etc/permissions/' not in name:
            continue
        payload = archive.extractfile(member).read()
        if b'android.software.webview' in payload:
            document = ElementTree.fromstring(payload)
            require(not any(el.tag == 'unavailable-feature' and el.attrib.get('name') == 'android.software.webview'
                            for el in document.iter()),
                    f'WebView feature disabled by {name}')
    return hashes


def verify(native_path, browser_path, round2=False, round2_nfc=False, browser_profile="lite"):
    files = trim.profile_files(browser_profile)
    with tarfile.open(native_path, 'r:') as native, tarfile.open(browser_path, 'r:') as browser:
        n, b = members(native), members(browser)
        removed = {name for name in n if trim.is_removed(name, browser_profile)}
        expected = (set(n) - removed) | set(files)
        require(set(b) == expected, 'Unexpected Browser paths or missing retained entries')
        require(any(name.startswith('system/product/app/webview/') and name.endswith('.apk') for name in n),
                'Native WebView APK is missing')
        require(native_path.stat().st_size > browser_path.stat().st_size, 'Browser tar did not shrink')
        for name in set(n) & set(b) - {trim.VENDOR_PROPERTIES, *files}:
            require(metadata(n[name]) == metadata(b[name]), f'Changed retained metadata: {name}')
        require(read(browser, b, trim.VENDOR_PROPERTIES) == trim.update_properties(read(native, n, trim.VENDOR_PROPERTIES)),
                'Incorrect Browser properties')
        for name, contents in files.items():
            require(read(browser, b, name) == contents, f'Incorrect Browser profile: {name}')
        hashes = {}
        for name in CRITICAL:
            src = read(native, n, name)
            require(src == read(browser, b, name), f'Critical file differs: {name}')
            hashes[name] = hashlib.sha256(src).hexdigest()
        init = read(native, n, 'system/bin/init')
        require(init.startswith(b'\x7fELF\x02\x01') and int.from_bytes(init[18:20], 'little') == 183,
                'init is not AArch64 ELF')
        require(b'lmkd is disabled in the Podish guest\0' in init, 'init lacks source-built LMKD guard')
        rc = read(native, n, 'system/etc/init/hw/init.zygote64.rc')
        require(zygote.STOCK_COMMAND in rc.splitlines() and zygote.LAZY_OPTION not in rc,
                'Primary Zygote is not eager')
        perfetto = read(native, n, 'system/etc/init/perfetto.rc')
        require(not re.search(rb'^\s*start traced_probes\s*$', perfetto, re.M), 'traced_probes auto-start remains')
        require(re.search(rb'^\s*start traced\s*$', perfetto, re.M), 'traced userspace service disabled')
        redroid = read(native, n, 'vendor/etc/init/redroid.common.rc')
        require(not re.search(rb'\brm\s+-rf\s+/dev/input\b', redroid), 'Input devices removed on boot')
        forbidden = {'rild', 'rild.rc', 'android.hardware.bluetooth@1.1-service.sim', 'android.hardware.bluetooth@1.1-service.sim.rc'}
        require(not any(PurePosixPath(name).name in forbidden for name in n), 'Removed radio or Bluetooth simulator still installed')
        for prefix in ('system/apex/', 'system/fonts/'):
            require(any(name.startswith(prefix) and m.isfile() for name, m in n.items()), f'Missing {prefix}')
        round2_report = verify_round2(native, n) if round2 or round2_nfc else {}
        if round2_nfc:
            round2_report.update(verify_round2_nfc(n))
            verify_round2_nfc(b)
        if browser_profile == "webview":
            provider = verify_webview(native, n)
            require(provider == verify_webview(browser, b), 'WebView provider/client contents differ between images')
            round2_report.update(browser_profile=browser_profile, webview_sha256=provider)
        return {
            **round2_report,
            'native_tar_bytes': native_path.stat().st_size,
            'browser_tar_bytes': browser_path.stat().st_size,
            'native_entries': len(n), 'browser_entries': len(b),
            'physical_removed_entries': len(removed),
            'physical_removed_payload_bytes': sum(n[name].size for name in removed),
            'whiteouts': 0,
            'critical_sha256': hashes,
            'native_capability_entries': sum(any('security.capability' in key for key in m.pax_headers) for m in n.values()),
            'browser_capability_entries': sum(any('security.capability' in key for key in m.pax_headers) for m in b.values()),
        }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('native', type=Path)
    parser.add_argument('browser', type=Path)
    profile = parser.add_mutually_exclusive_group()
    profile.add_argument('--round2', action='store_true', help='Require Round 2 ABI and Vulkan trim')
    profile.add_argument('--round2-nfc', action='store_true',
                         help='Also require NFC-only trim and retained optional services')
    parser.add_argument('--browser-profile', choices=trim.BROWSER_PROFILES, default='lite')
    args = parser.parse_args()
    print(json.dumps(verify(args.native, args.browser, round2=args.round2, round2_nfc=args.round2_nfc,
                            browser_profile=args.browser_profile), indent=2, sort_keys=True))


if __name__ == '__main__':
    main()
