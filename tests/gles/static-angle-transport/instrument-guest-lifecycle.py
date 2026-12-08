#!/usr/bin/env python3
"""Delay confirmed retirement or reject a completed read in a private test site.

No production hook. An ordinary stop control packet is delivered through the
existing browser queue while the actual host ioctl remains outstanding.
"""
import sys
from pathlib import Path

site, mode = Path(sys.argv[1]), sys.argv[2]
worker = site / "podish-worker.mjs"
s = worker.read_text()

def replace_once(old, new):
    global s
    if s.count(old) != 1:
        raise RuntimeError("Fixture no longer matches the published worker")
    s = s.replace(old, new, 1)

if mode in ("stop", "pump-error"):
    replace_once("async function waitStaticFence(token) {", """
let lifecycleStopOnce = false;
async function waitStaticFence(token) {""")
    replace_once("return await retirement;", """
        if (!lifecycleStopOnce) {
            lifecycleStopOnce = true;
            console.info("LIFECYCLE actual fence submitted");
            // No other queue producer is active in this standalone fixture.
            const { EVENT_CONTROL } = await import('./sab-ring.mjs');
            const written = sidecarQueues.input.tryWritePacketLossy(EVENT_CONTROL, Uint8Array.of(1));
            if (written <= 0) throw new Error("Lifecycle stop enqueue failed");
            signalInterrupt(IRQ_INPUT_READY);
            console.info("LIFECYCLE stop control queued");
            const result = await retirement;
            // Preserve a pending host result across the stop boundary even
            // when the small real GPU submission has retired very quickly.
            await new Promise(resolve => setTimeout(resolve, 200));
            console.info("LIFECYCLE actual retirement delivered", result);
            return result;
        }
        return await retirement;""")
    replace_once("try { await staticAngleHost.close(); }",
                 'try { await staticAngleHost.close(); console.info("LIFECYCLE host drained"); }')
    if mode == "pump-error":
        replace_once("let lifecycleStopOnce = false;", """let lifecycleStopOnce = false;
let failPumpOnce = false;
function failLifecyclePump() {
    if (failPumpOnce) {
        failPumpOnce = false;
        console.info("LIFECYCLE host pump rejected");
        throw new Error("Test-only host pump rejection");
    }
}""")
        replace_once("""            const { EVENT_CONTROL } = await import('./sab-ring.mjs');
            const written = sidecarQueues.input.tryWritePacketLossy(EVENT_CONTROL, Uint8Array.of(1));
            if (written <= 0) throw new Error("Lifecycle stop enqueue failed");
            signalInterrupt(IRQ_INPUT_READY);
            console.info("LIFECYCLE stop control queued");""", """            failPumpOnce = true;""")
        replace_once("export async function waitForInterrupt(mask = 0xFFFFFFFF, timeoutMs = -1) {",
                     "export async function waitForInterrupt(mask = 0xFFFFFFFF, timeoutMs = -1) { failLifecyclePump();")
        replace_once("yieldHost: () => new Promise(resolve => setTimeout(resolve, 0)),",
                     "yieldHost: async () => { failLifecyclePump(); await new Promise(resolve => setTimeout(resolve, 0)); },")
elif mode == "error":
    replace_once("const result = await staticAngleHost.gles(op, context, draw, read, ownedArgs, ownedPayload);",
                 """const result = await staticAngleHost.gles(op, context, draw, read, ownedArgs, ownedPayload);
    if (op === GlesOp.GlReadPixels) {
        console.info("LIFECYCLE actual read settled; reject result");
        throw new Error("Test-only host result rejection");
    }""")
    replace_once("staticAngleUnavailable ||= failed;",
                 'staticAngleUnavailable ||= failed; console.info("LIFECYCLE failed transport closing", failed);')
else:
    raise ValueError(mode)
worker.write_text(s)
