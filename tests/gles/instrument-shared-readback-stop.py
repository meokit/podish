#!/usr/bin/env python3
"""Private diagnostic site: stop while the real GPU readback is pending."""
import sys
from pathlib import Path

site = Path(sys.argv[1]).resolve()
repo = Path(__file__).resolve().parents[2]
if site == repo or repo in site.parents:
    raise RuntimeError("private external test site required")
owner = site / "podish-worker.mjs"
gpu = site / "angle-webgpu-worker.mjs"
s = "import { EVENT_CONTROL as lifecycleControl } from './sab-ring.mjs';\nlet lifecycleSubmitted = false;\n" + owner.read_text()
needle = "            pollAngleReadback,"
replacement = """            pollAngleReadback: token => {
                const result = pollAngleReadback(token);
                if (!lifecycleSubmitted && result === -2147483648) {
                    lifecycleSubmitted = true;
                    console.info('LIFECYCLE readback submitted');
                    const written = sidecarQueues.input.tryWritePacketLossy(lifecycleControl, Uint8Array.of(1));
                    if (written <= 0) throw new Error('Lifecycle stop enqueue failed');
                    signalInterrupt(IRQ_INPUT_READY);
                    console.info('LIFECYCLE readback stop queued');
                }
                return result;
            },"""
if s.count(needle) != 1:
    raise RuntimeError("missing readback poll hook")
s = s.replace(needle, replacement)
needle = "                if (!count) return decideAngleReadback(token);"
replacement = """                if (lifecycleSubmitted) {
                    if (count) throw new Error('Cancelled readback tried to publish a writable run');
                    console.info('LIFECYCLE readback fallback without output lease');
                }
""" + needle
if s.count(needle) != 1:
    raise RuntimeError("missing readback decision hook")
s = s.replace(needle, replacement)
needle = """                return finishAngleReadback(token, heap.subarray(at, at + length),
                    new Int32Array(heap.buffer, flag, 1));"""
replacement = """                const result = finishAngleReadback(token, heap.subarray(at, at + length),
                    new Int32Array(heap.buffer, flag, 1));
                if (lifecycleSubmitted) console.info('LIFECYCLE readback settled', result);
                return result;"""
if s.count(needle) != 1:
    raise RuntimeError("missing readback finish hook")
owner.write_text(s.replace(needle, replacement))
s = gpu.read_text()
needle = "            new Int32Array(response, 0, 2)[1] = await display.gles("
if s.count(needle) != 1:
    raise RuntimeError("missing readback consumer hook")
gpu.write_text(s.replace(needle, """            if (readback) await new Promise(resolve => setTimeout(resolve, 200));
""" + needle))
