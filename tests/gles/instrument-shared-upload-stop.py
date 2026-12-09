#!/usr/bin/env python3
"""Private diagnostic site only: stop while an actual GPU upload is pending."""
import sys
from pathlib import Path

site = Path(sys.argv[1]).resolve()
repo = Path(__file__).resolve().parents[2]
if site == repo or repo in site.parents:
    raise RuntimeError("private external test site required")
worker = site / "podish-worker.mjs"
gpu = site / "angle-webgpu-worker.mjs"
s = worker.read_text()
s = "import { EVENT_CONTROL as lifecycleControl } from './sab-ring.mjs';\nlet lifecycleSubmitted = false;\n" + s
old = "            pollAngleResidentUpload,"
new = """            pollAngleResidentUpload: token => {
            const result = pollAngleResidentUpload(token);
            if (!lifecycleSubmitted && result === -2147483648) {
                lifecycleSubmitted = true;
                console.info('LIFECYCLE resident upload submitted');
                const written = sidecarQueues.input.tryWritePacketLossy(lifecycleControl, Uint8Array.of(1));
                if (written <= 0) throw new Error('Lifecycle stop enqueue failed');
                signalInterrupt(IRQ_INPUT_READY);
                console.info('LIFECYCLE resident stop queued');
            }
            if (lifecycleSubmitted && result !== -2147483648)
                console.info('LIFECYCLE resident upload settled', result);
            return result;
        },"""
if s.count(old) != 1:
    raise RuntimeError("published owner hook changed")
worker.write_text(s.replace(old, new))
s = gpu.read_text()
old = "                resident.trace = residentUpload.trace === true;"
new = old + """
                // A bounded test-only delay before the real consumer reads.
                await new Promise(resolve => setTimeout(resolve, 200));"""
if s.count(old) != 1:
    raise RuntimeError("published consumer hook changed")
gpu.write_text(s.replace(old, new))
