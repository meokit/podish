#!/usr/bin/env python3
"""Make an external experiment-only copy of the actual Guest emitter source."""
import argparse
import io
from pathlib import Path
import subprocess
import tarfile

p = argparse.ArgumentParser()
p.add_argument("--out", type=Path, required=True)
a = p.parse_args()
repo = Path(__file__).resolve().parents[3]
out = a.out.resolve()
if out == repo or repo in out.parents:
    p.error("external source copy only")
out.mkdir(parents=True, exist_ok=False)
archive = subprocess.check_output(["git", "archive", "HEAD", "libfibercpu", "cmake"], cwd=repo)
with tarfile.open(fileobj=io.BytesIO(archive)) as tar:
    tar.extractall(out, filter="data")
header = out / "libfibercpu/src/jit/wasm_builder.h"
text = header.read_text()
old_enum = "enum class LimitsFlags : uint8_t { MinOnly = 0 };"
old = '''            WriteImport(sec, "memory", ExternalKind::Memory);
            sec.Byte(static_cast<uint8_t>(LimitsFlags::MinOnly));
            sec.U32(1);'''
new = '''            WriteImport(sec, "memory", ExternalKind::Memory);
#if defined(__EMSCRIPTEN_PTHREADS__)
            // A shared wasm32 memory import must declare a maximum. The
            // actual owner may have a lower maximum (the wasm32 ceiling).
            sec.Byte(static_cast<uint8_t>(LimitsFlags::SharedMinMax));
            sec.U32(1);
            sec.U32(65536);
#else
            sec.Byte(static_cast<uint8_t>(LimitsFlags::MinOnly));
            sec.U32(1);
#endif'''
if new in text and "SharedMinMax = 3" in text:
    # The canonical emitter now supports shared Browser memory.
    raise SystemExit(0)
if text.count(old_enum) != 1 or text.count(old) != 1:
    raise RuntimeError("unexpected emitter source version")
header.write_text(text.replace(old_enum, "enum class LimitsFlags : uint8_t { MinOnly = 0, SharedMinMax = 3 };")
                  .replace(old, new))
