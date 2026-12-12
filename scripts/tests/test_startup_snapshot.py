import hashlib
import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'Podish.Browser/scripts'))
import startup_snapshot as snapshot


class StartupSnapshotTest(unittest.TestCase):
    def test_provenance_corruption_and_qualification_fail_closed(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            publish = root / 'publish'
            publish.mkdir()
            (publish / 'runtime.wasm').write_bytes(b'runtime')
            artifact = root / 'artifact'
            artifact.mkdir()
            state = b'guest state'
            meta = {k: 'test' for k in snapshot.FIELDS}
            meta.update(formatVersion=1, snapshotAbi=1, dataMode='temporary',
                        state={'byteLength': len(state), 'sha256': hashlib.sha256(state).hexdigest()})
            raw = json.dumps(meta).encode()
            package = artifact / 'startup.podish-snapshot'
            package.write_bytes(snapshot.MAGIC + len(raw).to_bytes(4, 'big') + raw + state)
            record = {'bindings': snapshot.bindings(publish, b'image', b'cache', '42'),
                      'checks': {k: True for k in snapshot.CHECKS}, 'startupPoint': 'launcher',
                      'compatibility': {k: meta[k] for k in snapshot.FIELDS},
                      'packageSha256': snapshot.digest(package), 'packageByteLength': package.stat().st_size}
            qualification = artifact / 'qualification.json'
            qualification.write_text(json.dumps(record))
            entry, _ = snapshot.verify(artifact, publish, b'image', b'cache', '42')
            self.assertEqual(entry['url'], '/android/snapshots/' + entry['sha256'] + '.podish-snapshot')
            with self.assertRaises(ValueError):
                snapshot.verify(artifact, publish, b'image', b'cache', '43')
            with self.assertRaises(ValueError):
                snapshot.verify(artifact, publish, b'different', b'cache', '42')
            record['checks']['independentInstances'] = False
            qualification.write_text(json.dumps(record))
            with self.assertRaises(ValueError):
                snapshot.verify(artifact, publish, b'image', b'cache', '42')
            record['checks']['independentInstances'] = True
            qualification.write_text(json.dumps(record))
            package.write_bytes(package.read_bytes() + b'bad')
            with self.assertRaises(ValueError):
                snapshot.verify(artifact, publish, b'image', b'cache', '42')

    def test_package_bounds(self):
        with tempfile.TemporaryDirectory() as tmp:
            package = Path(tmp) / 'startup.podish-snapshot'
            package.write_bytes(snapshot.MAGIC + (64 * 1024 + 1).to_bytes(4, 'big'))
            with self.assertRaisesRegex(ValueError, 'manifest length'):
                snapshot.package_info(package)
            metadata = {'formatVersion': 1, 'snapshotAbi': 1, 'dataMode': 'temporary',
                        'state': {'byteLength': 0, 'sha256': hashlib.sha256(b'').hexdigest()}}
            raw = json.dumps(metadata).encode()
            package.write_bytes(snapshot.MAGIC + len(raw).to_bytes(4, 'big') + raw)
            with self.assertRaisesRegex(ValueError, 'bounds'):
                snapshot.package_info(package)


if __name__ == '__main__':
    unittest.main()
