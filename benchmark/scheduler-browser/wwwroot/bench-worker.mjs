// Same emulator worker and runtime in both modes. The synchronous arm blocks
// on the real IRQ path; the cooperative arm awaits the actual Promise/IRQ path.
import { dotnet } from "./_framework/dotnet.js";
import { attachStorage, commonClock, parseRequest, parseReply,
    armTimer, cancelTimer, IRQ_INPUT_READY, IRQ_OUTPUT_READY } from "./protocol.mjs";

let runtime, exports, storage, port, origin, spec;
let latestInputTake = null, takes, sent, counters;
let jsYieldMs = [];

const now = () => commonClock(origin);
function takeObserved(mask, wait, timeout = -1) {
    const flags = wait ? storage.irq.waitSync(mask >>> 0, timeout) : storage.irq.take(mask >>> 0);
    return recordTake(flags, wait);
}
function recordTake(flags, wait) {
    if (wait) counters.waitCalls++; else counters.pollCalls++;
    if (flags & IRQ_INPUT_READY) {
        latestInputTake = now(); counters.inputTakes++;
    }
    return flags;
}
function pollInputPacketInto(ptr, maxBytes) {
    const packet = storage.input.tryReadPacket();
    if (!packet) return 0;
    const req = parseRequest(packet);
    if (req.id < 0 || req.id >= spec.amount || takes[req.id] !== null)
        throw new Error("bad/duplicate input ID");
    const stamp = now();
    takes[req.id] = {
        id: req.id, publishMs: req.publishMs, irqTakeMs: latestInputTake,
        packetReadMs: stamp, piggyback: latestInputTake === null || latestInputTake < req.publishMs,
    };
    // Exact worker memory packet layout expected by BrowserSabInterop.
    const total = 8 + packet.payload.length;
    if (total > maxBytes) throw new Error("packet too large");
    const heap = runtime.Module.HEAPU8, view = new DataView(heap.buffer, ptr >>> 0, total);
    view.setUint32(0, total, true); view.setUint32(4, packet.eventType, true);
    heap.set(packet.payload, (ptr >>> 0) + 8);
    return total;
}
function writeOutputPacketFromMemory(eventType, ptr, len) {
    const payload = runtime.Module.HEAPU8.subarray(ptr >>> 0, (ptr >>> 0) + len);
    const id = parseReply({eventType, payload});
    if (id < 0 || id >= spec.amount || sent[id] !== null) throw new Error("bad/duplicate output ID");
    const written = storage.output.tryWritePacketPartsLossy(eventType >>> 0, [payload], len >>> 0);
    if (written > 0) {
        const committedMs = now();
        storage.irq.signal(IRQ_OUTPUT_READY);
        sent[id] = {id, committedMs, signalMs: now()};
    }
    return written;
}
const unsupported = () => { throw new Error("unexpected non-benchmark Browser import"); };

self.onmessage = async ({data}) => {
    try {
        if (data.type === "init") {
            origin = data.origin;
            storage = attachStorage(data.storage);
            port = data.hostPort;
            spec = data.spec;
            takes = Array(["fair","host"].includes(spec.kind) ? 0 : spec.amount).fill(null);
            sent = Array(takes.length).fill(null);
            counters = {pollCalls:0, waitCalls:0, inputTakes:0, armCalls:0, cancelCalls:0};
            const startedMs = now();
            runtime = await dotnet.create(); // raw local Wasm, no rootfs/resources beyond framework
            runtime.setModuleImports("podish-worker.mjs", {
                signalInterrupt: bits => storage.irq.signal(bits),
                requestTimer: delay => { counters.armCalls++; armTimer(storage, delay); },
                cancelTimer: () => { counters.cancelCalls++; cancelTimer(storage); },
                pollInterrupt: mask => takeObserved(mask, false),
                waitForInterruptSync: (mask, timeout) => takeObserved(mask, true, timeout),
                pollInputPacketInto, writeOutputPacketFromMemory,
                pollOutputPacketInto: unsupported, pollLogPacketInto: unsupported,
                writeInputPacketFromMemory: unsupported, writeLogPacketFromMemory: unsupported,
                httpRpcBeginStreamGet: unsupported, httpRpcGetRequestFlags: unsupported,
                httpRpcTryReadStreamChunkIntoMemory: unsupported, httpRpcCloseRequest: unsupported,
            });
            runtime.setModuleImports("scheduler-bench", {
                clockMs: now,
                notifyParked: () => port.postMessage({type:"parked", atMs:now()}),
                // The production cooperative hooks: a real timer turn and
                // the existing interrupt-controller asynchronous wait.
                yieldHost: () => {
                    const begin = now();
                    return new Promise(resolve => setTimeout(() => {
                        jsYieldMs.push(now() - begin);
                        resolve();
                    }, 0));
                },
                // Minimal real asynchronous host completion, not a timer
                // or GPU delay. The Guest verifies every returned value.
                completeHost: () => new Promise(resolve => queueMicrotask(() => resolve(123))),
                waitForInterrupt: async (mask, timeout) =>
                    recordTake(await storage.irq.wait(mask >>> 0, timeout), true),
            });
            // SQLite is linked only for Core compatibility; no OPFS/VFS use.
            globalThis.podishSqliteIo = Object.fromEntries(
                ["open","close","read","write","truncate","flush","size","exists","delete"].map(k => [k, unsupported]));
            const assembly = await runtime.getAssemblyExports("Podish.Benchmarks");
            // Same assembly export lookup style as the production Browser worker.
            // No runMain/application/rootfs initialization.
            exports = assembly.SchedulerBrowser.BrowserBenchExports;
            if (!exports?.Run) throw new Error("BrowserBenchExports.Run export not found");
            self.postMessage({type:"ready", startedMs, atMs:now(), timeOrigin:performance.timeOrigin});
        } else if (data.type === "probe") {
            self.postMessage({type:"probe", atMs:now()});
        } else if (data.type === "run") {
            const mode = spec.mode ?? "sync";
            let warmupRaw = null, warmupJsYieldMs = null;
            jsYieldMs = [];
            if (spec.warmup) {
                // A fresh worker, one real warmup in the same managed runtime,
                // a new Guest scope for the measured case. No IO is sent yet.
                warmupRaw = spec.kind === "host"
                    ? await exports.Run("host", 1, spec.variant, 32, spec.seed, false, spec.jit, mode)
                    : await exports.Run("fair", 1, "equal", 40000, spec.seed, false, spec.jit, mode);
                const w = JSON.parse(warmupRaw);
                if (w.tasks.length !== 1 || !w.tasks[0].exited || w.tasks[0].exit !== 0)
                    throw new Error("Warmup fixed work incomplete");
                warmupJsYieldMs = jsYieldMs;
                jsYieldMs = [];
                const stale = storage.irq.take(0xffffffff);
                if (stale & IRQ_INPUT_READY) throw new Error("Unexpected ingress during warmup");
                counters = {pollCalls:0, waitCalls:0, inputTakes:0, armCalls:0, cancelCalls:0};
            }
            const callStartMs = now();
            const raw = await exports.Run(spec.kind, spec.count, spec.variant, spec.amount, spec.seed, spec.trace, spec.jit, mode);
            const callEndMs = now();
            self.postMessage({type:"result", managed:JSON.parse(raw), managedRaw:raw, warmupRaw, warmupJsYieldMs, jsYieldMs, takes, sent, counters, callStartMs,callEndMs,
                inputDrops:storage.input.droppedWrites(), outputDrops:storage.output.droppedWrites()});
        }
    } catch (e) {
        self.postMessage({type:"failure", error:String(e?.stack ?? e), takes, sent, counters});
    }
};
