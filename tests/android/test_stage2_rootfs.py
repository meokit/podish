"""Offline physical trim verification; does not build or boot Android."""
import importlib.util
import io
from pathlib import Path
import tarfile
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location('verify_stage2_rootfs', ROOT / 'android/verify-stage2-rootfs.py')
VERIFY = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(VERIFY)
INDEX = VERIFY.load_script("prepare-stage2-browser-image")
NATIVE = VERIFY.load_script("prepare-stage2-native-fixture")


class Stage2RootfsTest(unittest.TestCase):
    def setup_tar(self, root, extra=None):
        init = bytearray(64)
        init[:6] = b'\x7fELF\x02\x01'
        init[18:20] = (183).to_bytes(2, 'little')
        file_data = {name: b'fixture\n' for name in VERIFY.CRITICAL}
        file_data.update({
            'system/bin/init': bytes(init) + b'lmkd is disabled in the Podish guest\0',
            'system/etc/init/hw/init.zygote64.rc': VERIFY.zygote.STOCK_COMMAND + b'\n',
            'system/etc/init/perfetto.rc': b'on property:persist.traced.enable=1\n    start traced\n',
            'vendor/etc/init/redroid.common.rc': b'on early-init\n    mkdir /dev/input\n',
            'system/fonts/font.ttf': b'font',
            'system/apex/com.android.runtime/file': b'apex',
            'system/product/app/webview/webview.apk': b'W' * 65536,
            'vendor/build.prop': b'ro.config.low_ram=false\nother=retained\n',
        })
        file_data.update(extra or {})
        archive = root / 'native.tar'
        with tarfile.open(archive, 'w', format=tarfile.PAX_FORMAT) as tar:
            for name, data in file_data.items():
                info = tarfile.TarInfo(name)
                info.uid, info.gid, info.mode, info.size = 1000, 1001, 0o640, len(data)
                if name == 'system/bin/init':
                    info.pax_headers['SCHILY.xattr.security.capability'] = '\x00\x01\x02\udcff'
                tar.addfile(info, io.BytesIO(data))
            info = tarfile.TarInfo('init')
            info.type, info.linkname = tarfile.SYMTYPE, '/system/bin/init'
            tar.addfile(info)
        return archive

    def test_physical_trim_preserves_critical_artifacts_and_metadata(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            native = self.setup_tar(root)
            browser = root / 'browser.tar'
            VERIFY.trim.trim_rootfs(native, browser)
            report = VERIFY.verify(native, browser)
            self.assertEqual(report['physical_removed_payload_bytes'], 65536)
            self.assertEqual(report['whiteouts'], 0)
            self.assertEqual(report['native_capability_entries'], 1)
            self.assertEqual(report['browser_capability_entries'], 1)
            self.assertEqual(set(report['critical_sha256']), set(VERIFY.CRITICAL))

    def test_indexed_browser_uses_single_physical_blob(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            native = self.setup_tar(root)
            browser = root / 'browser.tar'
            VERIFY.trim.trim_rootfs(native, browser)
            report = INDEX.prepare(browser, root / 'indexed')
            self.assertEqual(report['blob_sha256'], INDEX.sha256(browser))
            self.assertEqual(report['whiteouts'], 0)

    def test_native_fixture_does_not_mount_stock_platform_binaries(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            native = self.setup_tar(root, {
                'system/etc/init/hw/init.rc': b'on boot\n    write /test source\n',
                'vendor/etc/init/boringssl_self_test.rc': b'source boringssl rc',
                'vendor/lib64/hw/gralloc.podish.so': b'source gralloc',
                'vendor/lib64/egl/libEGL_angle.so': b'source EGL',
            })
            graphics = root / 'graphics'
            for path in NATIVE.GRAPHICS:
                file = graphics / path
                file.parent.mkdir(parents=True, exist_ok=True)
                file.write_bytes(b'graphics fixture')
            with patch.object(NATIVE.subprocess, 'run') as cli:
                NATIVE.prepare(native, root / 'fixture', graphics, Path('/dotnet'), Path('/cli'))
                self.assertEqual(cli.call_args.args[0][-1], 'localhost/podish-redroid13:stock')
            trial = root / 'fixture/android-trial'
            self.assertEqual((trial / 'init.rc').read_bytes(), b'on boot\n    write /test source\n' + NATIVE.HARNESS_RC)
            self.assertIn(b'lmkd is disabled', (trial / 'init').read_bytes())
            mounts = (trial / 'services/volumes.txt').read_text()
            self.assertNotIn('services.odex', mounts)
            self.assertNotIn('gralloc.podish.so', mounts)
            self.assertEqual(len(mounts.splitlines()), 2)
            self.assertEqual((trial / "services/egl-host/libEGL_angle.so").read_bytes(), b"source EGL")

    def test_rejects_whiteout_lazy_preload_and_traced_probe_start(self):
        for extra, message in (
            ({'system/product/app/.wh.webview': b''}, 'whiteout'),
            ({'system/etc/init/hw/init.zygote64.rc': VERIFY.zygote.STOCK_COMMAND + VERIFY.zygote.LAZY_OPTION}, 'not eager'),
            ({'system/etc/init/perfetto.rc': b'    start traced\n    start traced_probes\n'}, 'auto-start remains'),
        ):
            with self.subTest(message=message), tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp)
                native = self.setup_tar(root, extra)
                browser = root / 'browser.tar'
                VERIFY.trim.trim_rootfs(native, browser)
                with self.assertRaisesRegex(ValueError, message):
                    VERIFY.verify(native, browser)


if __name__ == '__main__':
    unittest.main()
