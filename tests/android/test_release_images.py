"""Static release-image gates using small source tar-shaped fixtures."""
import io
import json
from pathlib import Path
import tarfile
import tempfile
import unittest

import test_stage2_rootfs as stage2_test

RELEASE = stage2_test.VERIFY.load_script('prepare-release-images')
ROOTFS = RELEASE.rootfs


def make_hwc(machine=183):
    elf = bytearray(64)
    elf[:6] = b'\x7fELF\x02\x01'
    elf[16:18] = (3).to_bytes(2, 'little')
    elf[18:20] = machine.to_bytes(2, 'little')
    return bytes(elf)


def write_tar(path, extra=None):
    # Each synthetic tar tests policy and metadata checks only; it is not a
    # bootable image and must not be used as a runtime test.
    init = bytearray(64)
    init[:6] = b'\x7fELF\x02\x01'
    init[18:20] = (183).to_bytes(2, 'little')
    data = {name: b'fixture\n' for name in ROOTFS.CRITICAL}
    data.update({name: b'fixture\n' for name in ROOTFS.ROUND2_NFC_RETAINED})
    data.update({name: b'fixture\n' for name in ROOTFS.webview_provider.MEMBERS})
    data.update({
        'system/bin/init': bytes(init) + b'lmkd is disabled in the Podish guest\0',
        'system/etc/init/hw/init.zygote64.rc': ROOTFS.zygote.STOCK_COMMAND + b'\n',
        'system/etc/init/perfetto.rc': b'    start traced\n',
        'vendor/etc/init/redroid.common.rc': b'on early-init\n    mkdir /dev/input\n',
        'system/fonts/font.ttf': b'font',
        'system/apex/com.android.runtime/file': b'apex',
        'vendor/build.prop': b'ro.config.low_ram=false\n',
        'system/product/app/webview/webview.apk':
            stage2_test.Stage2RootfsTest.webview_apk({'res/raw/fixture': b'W' * 32768}),
        'system/etc/permissions/android.software.webview.xml':
            b'<permissions><feature name="android.software.webview"/></permissions>',
        'system/product/app/Calendar/Calendar.apk': b'C' * 65536,
        'vendor/bin/gpu_config.sh':
            b'getprop ro.boot.podish_wayland\ntest -f /vendor/lib64/hw/hwcomposer.podish.so\n'
            b'setprop ro.hardware.hwcomposer podish\n',
        'vendor/lib64/hw/gralloc.podish.so': b'gralloc',
        'vendor/lib64/hw/vulkan.pastel.so': b'pastel',
        'vendor/lib64/egl/libEGL_angle.so': b'angle',
    })
    data.update(extra or {})
    with tarfile.open(path, 'w', format=tarfile.PAX_FORMAT) as archive:
        for name in ('vendor', 'vendor/lib64', 'vendor/lib64/hw'):
            member = tarfile.TarInfo(name)
            member.type, member.mode = tarfile.DIRTYPE, 0o755
            archive.addfile(member)
        for name, payload in data.items():
            if payload is None:
                continue
            member = tarfile.TarInfo(name)
            member.mode, member.size = 0o644, len(payload)
            archive.addfile(member, io.BytesIO(payload))


def write_checksums(root):
    path = root / 'sha256.txt'
    path.unlink(missing_ok=True)
    path.write_text(''.join(f'{RELEASE.digest(root / name)}  {name}\n'
                            for name in RELEASE.tree_files(root)))


class ReleaseImageTest(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.native = self.root / 'native-rootfs.tar'
        write_tar(self.native)
        self.hwc = self.root / 'hwcomposer.podish.so'
        self.hwc.write_bytes(make_hwc())
        self.out = self.root / 'out'

    def fixture(self):
        return RELEASE.prepare_bundle(self.native, self.hwc, self.out, 'fixture', {
            'nativeTarSha256': RELEASE.digest(self.native),
            'hwcSha256': RELEASE.digest(self.hwc),
        })

    def test_webview_and_lite_are_separate_profiles(self):
        browser = self.root / 'with-webview.tar'
        lite = self.root / 'lite.tar'
        ROOTFS.trim.trim_rootfs(self.native, browser, profile='webview')
        ROOTFS.trim.trim_rootfs(self.native, lite)
        report = ROOTFS.verify(self.native, browser, browser_profile='webview', round2_nfc=True)
        self.assertEqual(set(report['webview_sha256']), set(ROOTFS.webview_provider.MEMBERS))
        self.assertLess(lite.stat().st_size, browser.stat().st_size)
        with self.assertRaisesRegex(ValueError, 'Unexpected Browser paths'):
            ROOTFS.verify(self.native, browser, round2_nfc=True)
        with tarfile.open(browser) as archive:
            self.assertNotIn(b'android.software.webview',
                             archive.extractfile('vendor/etc/permissions/podish-browser-lite.xml').read())
            self.assertNotIn('system/product/app/Calendar/Calendar.apk', archive.getnames())

    def test_webview_gate_rejects_missing_provider_or_disabled_feature(self):
        for extra, expected in [
            ({'system/product/app/Browser2/oat/arm64/Browser2.vdex': None}, 'Missing regular file'),
            ({'vendor/etc/permissions/bad.xml':
              b'<permissions><unavailable-feature name="android.software.webview"/></permissions>'},
             'WebView feature disabled'),
        ]:
            with self.subTest(extra=extra):
                write_tar(self.native, extra)
                browser = self.root / 'bad-browser.tar'
                browser.unlink(missing_ok=True)
                ROOTFS.trim.trim_rootfs(self.native, browser, profile='webview')
                with self.assertRaisesRegex(ValueError, expected):
                    ROOTFS.verify(self.native, browser, round2_nfc=True, browser_profile='webview')

    def test_fixture_bundle_is_self_contained_but_not_for_release(self):
        original = RELEASE.digest(self.native)
        manifest = self.fixture()
        self.assertEqual(original, RELEASE.digest(self.native))
        self.assertEqual(manifest['qualification'], 'fixture')
        for profile in ('native', 'browser'):
            layer = manifest['images'][profile]
            self.assertEqual(layer['imagePath'], f'{profile}/image.json')
            self.assertTrue(layer['blobPath'].endswith(layer['blobSha256'] + '.tar'))
            self.assertTrue(layer['indexPath'].endswith(layer['indexSha256'] + '.index.json'))
            with tarfile.open(self.out / layer['blobPath']) as archive:
                self.assertEqual(archive.extractfile(RELEASE.HWC).read(), self.hwc.read_bytes())
                for name in ROOTFS.webview_provider.MEMBERS:
                    self.assertIn(name, archive.getnames())
        self.assertEqual(RELEASE.verify_release(self.out, allow_fixture=True), manifest)
        with self.assertRaisesRegex(ValueError, 'not eligible for release'):
            RELEASE.verify_release(self.out)
        with self.assertRaisesRegex(ValueError, 'Output already exists'):
            self.fixture()

    def test_invalid_hwc_keeps_output_absent(self):
        self.hwc.write_bytes(make_hwc(62))
        with self.assertRaisesRegex(ValueError, 'not an AArch64 ELF'):
            self.fixture()
        self.assertFalse(self.out.exists())
        self.hwc.write_bytes(make_hwc())
        self.fixture()
        self.assertTrue(self.out.is_dir())

    def test_hwc_in_source_cannot_be_silently_replaced(self):
        write_tar(self.native, {RELEASE.HWC: b'unexpected HAL'})
        with self.assertRaisesRegex(ValueError, 'unexpected HWC'):
            self.fixture()
        self.assertFalse(self.out.exists())

    def test_tamper_and_unlisted_files_rejected(self):
        manifest = self.fixture()
        self.assertEqual(RELEASE.verify_release(self.out, allow_fixture=True), manifest)
        extra = self.out / 'browser' / 'untracked.txt'
        extra.write_text('unexpected')
        with self.assertRaisesRegex(ValueError, 'Unlisted or missing'):
            RELEASE.verify_release(self.out, allow_fixture=True)
        write_checksums(self.out)
        with self.assertRaisesRegex(ValueError, 'Unexpected artifact file'):
            RELEASE.verify_release(self.out, allow_fixture=True)
        extra.unlink()
        write_checksums(self.out)
        with (self.out / manifest['images']['browser']['imagePath']).open('a') as f:
            f.write('\n')
        with self.assertRaisesRegex(ValueError, 'SHA-256 mismatch'):
            RELEASE.verify_release(self.out, allow_fixture=True)

    def test_release_requires_matched_export_and_source_provenance(self):
        stage2 = self.root / 'stage2'
        stage2.mkdir()
        native = self.native.rename(stage2 / 'native-rootfs.tar')
        browser = stage2 / 'browser-rootfs.tar'
        ROOTFS.trim.trim_rootfs(native, browser)
        for name in ('system.img', 'vendor.img'):
            (stage2 / name).write_bytes(b'fixture partition')
        RELEASE.write_json(stage2 / 'rootfs-verification.json', ROOTFS.verify(native, browser, round2_nfc=True))
        write_checksums(stage2)
        provenance = self.root / 'source-provenance.txt'
        provenance.write_text('podish_commit=' + '1' * 40 + '\n'
                              f'aosp_manifest={RELEASE.patches.AOSP_MANIFEST_COMMIT}\n'
                              f'redroid_patches={RELEASE.patches.REDROID_PATCHES_COMMIT}\n'
                              f'product={RELEASE.PRODUCT}\n'
                              'modules=systemimage vendorimage\n'
                              'WITH_DEXPREOPT=true\n')
        release = RELEASE.prepare_release(stage2, self.hwc, provenance, self.out)
        self.assertEqual(release['qualification'], 'release')
        self.assertEqual(RELEASE.verify_release(self.out, expected_podish_commit='1' * 40), release)
        with self.assertRaisesRegex(ValueError, 'Unexpected Podish image build commit'):
            RELEASE.verify_release(self.out, expected_podish_commit='2' * 40)
        with self.assertRaisesRegex(ValueError, 'Unexpected Podish image build commit'):
            RELEASE.prepare_release(stage2, self.hwc, provenance, self.root / 'wrong',
                                    expected_podish_commit='2' * 40)
        # A matching checksum alone cannot authorize a stale policy receipt.
        report = stage2 / 'rootfs-verification.json'
        data = json.loads(report.read_text())
        data['native_tar_bytes'] = -1
        RELEASE.write_json(report, data)
        write_checksums(stage2)
        with self.assertRaisesRegex(ValueError, 'does not match its verification receipt'):
            RELEASE.prepare_release(stage2, self.hwc, provenance, self.root / 'bad')
        self.assertFalse((self.root / 'bad').exists())

    def test_checksum_traversal_and_symlink_are_rejected(self):
        checksum = self.root / 'unsafe.txt'
        checksum.write_text('0' * 64 + '  ../outside\n')
        with self.assertRaisesRegex(ValueError, 'Unsafe checksum path'):
            RELEASE.parse_checksums(checksum)
        self.fixture()
        outside = self.root / 'outside'
        outside.write_text('not an image')
        link = self.out / 'browser' / 'linked'
        link.symlink_to(outside)
        with self.assertRaisesRegex(ValueError, 'Symlink in artifact tree'):
            RELEASE.verify_release(self.out, allow_fixture=True)


if __name__ == '__main__':
    unittest.main()
