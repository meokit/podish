#!/usr/bin/env python3
"""Copy a published diagnostic site and observe (not replace) JIT instantiation."""
import argparse
from pathlib import Path
import shutil

p = argparse.ArgumentParser()
p.add_argument("--site", type=Path, required=True)
p.add_argument("--out", type=Path, required=True)
a = p.parse_args()
repo = Path(__file__).resolve().parents[3]
out = a.out.resolve()
if out == repo or repo in out.parents:
    p.error("external site only")
shutil.copytree(a.site, out)
worker = out / "bench-worker.mjs"
s = worker.read_text()
old = "            runtime = await dotnet.create(); // raw local Wasm, no rootfs/resources beyond framework"
new = old + '''
            // Observation only: count normal generated module instantiation.
            // Native constructor runs first and throws on validation failure.
            const ActualInstance = WebAssembly.Instance;
            let sharedJitInstances = 0;
            WebAssembly.Instance = new Proxy(ActualInstance, {
                construct(target, args, newTarget) {
                    const instance = Reflect.construct(target, args, newTarget);
                    if (args[1]?.env?.memory?.buffer instanceof SharedArrayBuffer &&
                        typeof instance.exports.f === "function") {
                        ++sharedJitInstances;
                        if (sharedJitInstances <= 4)
                            console.info("[shared-jit-observation]", spec.jit, sharedJitInstances);
                    }
                    return instance;
                }
            });'''
if s.count(old) != 1:
    raise RuntimeError("unexpected diagnostic worker source")
worker.write_text(s.replace(old, new))
