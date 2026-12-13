"""Test the package contract without requiring a graphical macOS session."""
import importlib.util
import io
import json
from pathlib import Path
import tarfile
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location('package_andish', ROOT / 'scripts/apple/package-andish.py')
PACKAGE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(PACKAGE)


class AndishMacosTest(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.bin = self.root / 'bin'
        self.notices = self.root / 'notices'
        self.publish = self.root / 'publish'
        for directory in (self.bin, self.notices, self.publish):
            directory.mkdir()

    def test_native_publish_includes_dynamic_dependencies(self):
        with (self.publish / 'Podish.Cli').open('wb') as file:
            file.truncate((1 << 20) + 1)
        with self.assertRaisesRegex(ValueError, 'missing host dylibs'):
            PACKAGE.copy_runtime(self.publish, self.bin)
        for name in PACKAGE.HOST_LIBS | {'libextra.dylib'}:
            (self.publish / name).write_bytes(b'fixture')
        (self.publish / 'debug.pdb').write_bytes(b'fixture')
        libs = PACKAGE.copy_runtime(self.publish, self.bin)
        self.assertEqual(libs, PACKAGE.HOST_LIBS | {'libextra.dylib'})
        self.assertEqual({p.name for p in self.bin.iterdir()}, libs | {'Podish.Cli'})

    def test_managed_apphost_is_rejected(self):
        with (self.publish / 'Podish.Cli').open('wb') as file:
            file.truncate((1 << 20) + 1)
        (self.publish / 'Podish.Cli.runtimeconfig.json').write_text('{}')
        with self.assertRaisesRegex(ValueError, 'self-contained NativeAOT'):
            PACKAGE.copy_runtime(self.publish, self.bin)

    def angle_archive(self, extra=None):
        archive = self.root / 'angle.tar.gz'
        with tarfile.open(archive, 'w:gz') as tar:
            data = {name: b'library fixture' for name in PACKAGE.ANGLE_LIBS}
            data.update({'LICENSE': b'license fixture'})
            data.update(extra or {})
            for name, payload in data.items():
                info = tarfile.TarInfo('./' + name)
                info.size = len(payload)
                tar.addfile(info, io.BytesIO(payload))
        return archive

    def test_angle_archive_hash_must_match(self):
        archive = self.angle_archive()
        with self.assertRaisesRegex(ValueError, 'SHA-256 mismatch'):
            PACKAGE.obtain_angle(archive, self.bin, self.notices)
        self.assertFalse(any(self.bin.iterdir()))

    def test_verified_angle_only_materializes_expected_files(self):
        archive = self.angle_archive({'../outside': b'not extracted', 'include/a.h': b'not needed'})
        with patch.object(PACKAGE, 'ANGLE_SHA256', PACKAGE.digest(archive)):
            PACKAGE.obtain_angle(archive, self.bin, self.notices)
        self.assertEqual({p.name for p in self.bin.iterdir()}, PACKAGE.ANGLE_LIBS)
        self.assertEqual((self.notices / 'LICENSE.ANGLE').read_bytes(), b'license fixture')
        self.assertFalse((self.root / 'outside').exists())

    def test_downloaded_angle_does_not_leave_archive_inside_app(self):
        archive = self.angle_archive()
        bundle = self.root / 'Andish.app' / 'Contents'
        bin_dir = bundle / 'MacOS'
        bin_dir.mkdir(parents=True)
        with patch.object(PACKAGE, 'ANGLE_SHA256', PACKAGE.digest(archive)), \
                patch.object(PACKAGE.urllib.request, 'urlopen', return_value=io.BytesIO(archive.read_bytes())):
            PACKAGE.obtain_angle(None, bin_dir, self.notices)
        self.assertEqual({p.name for p in bin_dir.iterdir()}, PACKAGE.ANGLE_LIBS)
        self.assertEqual({p.name for p in bundle.iterdir()}, {'MacOS'})

    def test_external_native_dependency_is_rejected(self):
        path = self.root / 'Podish.Cli'
        with patch.object(PACKAGE, 'run'), patch.object(PACKAGE, 'output', return_value=(
                'Podish.Cli:\n\t/opt/homebrew/lib/libfoo.dylib (compatibility version 1.0.0)\n')):
            with self.assertRaisesRegex(ValueError, 'External native dependency'):
                PACKAGE.verify_macho(path, set())
        with patch.object(PACKAGE, 'run') as run, patch.object(PACKAGE, 'output', return_value=(
                'Podish.Cli:\n\t/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation (compatibility version 1.0.0)\n'
                '\t@loader_path/libfoo.dylib (compatibility version 1.0.0)\n')):
            PACKAGE.verify_macho(path, {'libfoo.dylib'})
            run.assert_called_once_with(['lipo', path, '-verify_arch', 'arm64'])

    def test_preflight_must_point_to_bundled_image_and_persistent_volume(self):
        app = self.root / 'Andish.app'
        version = '1.0.0+' + '1' * 40
        args = ['run', '--vcpus', '4', '--android-binder', '--wayland-server', '--network', 'private',
                '--fs-backend', 'layerfs', '--data-volume-format', 'silkfs',
                '--data-volume', '/Users/user/Library/Application Support/Andish/data:/data',
                str(app / 'Contents/Resources/native')]
        with patch.object(PACKAGE, 'output', side_effect=[version, json.dumps(args)]):
            self.assertEqual(PACKAGE.validate_app(app, version), args)
        args[-1] = '/tmp/unbundled-image'
        with patch.object(PACKAGE, 'output', side_effect=[version, json.dumps(args)]):
            with self.assertRaisesRegex(ValueError, 'bundled image'):
                PACKAGE.validate_app(app, version)


if __name__ == '__main__':
    unittest.main()
