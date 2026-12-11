import gzip
import hashlib
import json
from pathlib import Path
import tempfile
import unittest

import build_image_cache_manifest as manifest


class PackTests(unittest.TestCase):
    def test_build_roundtrip_and_stable_content_name(self):
        with tempfile.TemporaryDirectory() as tmp:
            store = Path(tmp)
            raw = b'a' * manifest.BLOCK_SIZE + b'last block'
            (store / 'blob').write_bytes(raw)
            (store / 'index').write_bytes(b'[]')
            image = store / 'image.json'
            image.write_text(json.dumps({'Layers': [{'BlobPath': 'blob', 'IndexPath': 'index'}]}))
            base = manifest.build(image)
            blob = manifest.build(image, gzip_pack=True)['layers'][0]['blob']
            self.assertEqual(blob['blocks'], base['layers'][0]['blob']['blocks'])
            pack = blob['pack']
            packed = (store / pack['path']).read_bytes()
            self.assertEqual(hashlib.sha256(packed).hexdigest(), pack['sha256'])
            self.assertEqual(b''.join(gzip.decompress(packed[c['offset']:c['offset'] + c['length']])
                                      for c in pack['chunks']), raw)
            self.assertEqual(manifest.build(image, gzip_pack=True)['layers'][0]['blob']['pack'], pack)
            with self.assertRaises(ValueError):
                manifest.make_gzip_pack(store / 'blob', store, ['0' * 64])


if __name__ == '__main__':
    unittest.main()
