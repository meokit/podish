"""The optional static export metadata must not widen or change the GLES ABI."""
import json
import re
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]
GENERATOR = ROOT / "android/angle-webgpu/gles-exports.py"
HEADER = ROOT / "graphics/guest/include/GLES3/gl3.h"


class StaticAngleExportTests(unittest.TestCase):
    def test_static_mode_keeps_existing_manifest_and_namespaced_gl_exports(self):
        with tempfile.TemporaryDirectory() as tmp:
            tmp = Path(tmp)
            old, new, props = (tmp / name for name in ("old.mjs", "new.mjs", "exports.props"))
            def generate(*args):
                return json.loads(subprocess.check_output(
                    [sys.executable, str(GENERATOR), str(HEADER), *map(str, args)], text=True))
            old_exports = generate(old)
            new_exports = generate(new, "--static-props", props)
            self.assertEqual(old_exports, new_exports)
            self.assertEqual(old.read_bytes(), new.read_bytes())
            self.assertTrue(all(name.startswith("GL_") for name in old_exports))
            tree = ET.parse(props).getroot()
            exports = [item.attrib["Include"] for item in tree.findall("./ItemGroup/EmccExportedFunction")]
            self.assertEqual(len(exports), len(set(exports)))
            self.assertEqual([name for name in exports if name.startswith("_GL_")],
                             ["_" + name for name in old_exports])
            self.assertFalse(any(name.startswith("_gl") for name in exports))
            standalone = (ROOT / "android/build-angle-webgpu-wasm.sh").read_text()
            host_exports = set(json.loads(re.search(r"egl_exports='(\[.*?\])'", standalone).group(1)))
            # CoreCLR already owns main, malloc and free; the probe's
            # alternative main is deliberately namespaced.
            # The bounded Buffer source is an independent Worker-only entry;
            # the static transport does not own that source registry.
            expected_host = host_exports - {
                "_main", "_malloc", "_free", "_podish_angle_webgpu_upload_buffer"
            } | {"_podish_angle_probe_main"}
            self.assertEqual({name for name in exports if not name.startswith("_GL_")}, expected_host)
            async_exports = set(tree.findtext("./PropertyGroup/AngleStaticAsyncExports").split(","))
            self.assertEqual({name for name in async_exports if name.startswith("GL_")},
                             set(old_exports) - {"GL_GetError"})
            self.assertTrue({name[1:] for name in exports}.issuperset(async_exports))


if __name__ == "__main__":
    unittest.main()
