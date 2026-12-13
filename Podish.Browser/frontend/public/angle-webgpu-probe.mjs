import { BrowserGlesContract, GlesOp, GlToken } from './gles-contract.mjs';
import { residentUploadSource, residentUploadCommand } from './resident-upload-source.mjs';
import { isInterruptControllerStorage, waitForSharedStatus } from './interrupt-controller.mjs';
export const ProbeStatus = Object.freeze({ Unavailable: 1, Failed: 2, Complete: 3 });
export const ProbePixelOffset = Int32Array.BYTES_PER_ELEMENT;
export const ProbePixelBytes = 8;
export const GlesWords = BrowserGlesContract.ArgumentWords;
export const GlesPayloadOffset = (2 + GlesWords) * Int32Array.BYTES_PER_ELEMENT;

let worker;
let scalarCommand;
let nextCompletion = 1;
const completions = new Map();

export async function prepareAngleWebGpuProbe(canvas = null, frameState = null) {
    if (worker && !canvas)
        return true;
    if (!self.crossOriginIsolated || typeof Worker !== 'function')
        return false;

    // Let the parent worker run its event loop while the nested worker imports ANGLE.
    const candidate = new Worker(new URL('./angle-webgpu-worker.mjs', import.meta.url), { type: 'module' });
    let timer;
    try {
        // Only one synchronous call can be outstanding on this worker. Share
        // the reply, arguments and three EGL handles once per worker pair.
        const scalar = new Int32Array(new SharedArrayBuffer(GlesPayloadOffset + 3 * 4));
        let scalarReady = false;
        const ready = await new Promise(resolve => {
            candidate.onmessage = event => {
                scalarReady = event.data.scalarReady;
                resolve(event.data.ready);
            };
            candidate.onerror = event => {
                console.warn('ANGLE WebGPU worker failed to load', event.message);
                resolve(false);
            };
            timer = setTimeout(() => {
                console.warn('ANGLE WebGPU worker startup timed out');
                resolve(false);
            }, 10000);
            candidate.postMessage({ prepare: true, canvas, frameState, scalar }, canvas ? [canvas] : []);
        });
        if (ready) {
            worker?.terminate();
            worker = candidate;
            scalarCommand = scalarReady ? scalar : null;
        }
        return Boolean(ready);
    } finally {
        clearTimeout(timer);
        candidate.onmessage = null;
        candidate.onerror = null;
        if (worker !== candidate) {
            candidate.terminate();
        }
    }
}

function waitForAngleReply(response, borrowed = false) {
    const state = new Int32Array(response, 0, 1);
    const status = waitForSharedStatus(state, 0, 0, 10000);
    if (status === 0) {
        if (borrowed) {
            // The caller's synchronous managed frame keeps this view pinned.
            // A timeout cannot prove that ANGLE has stopped using the view.
            try {
                self.postMessage({ type: 'worker-fatal', error: 'ANGLE GLES command timed out with a live Wasm view.' });
            } finally {
                for (;;) Atomics.wait(state, 0, Atomics.load(state, 0));
            }
        }
        worker.terminate();
        worker = null;
        console.warn('ANGLE WebGPU ioctl timed out');
        return ProbeStatus.Failed;
    }
    return status;
}

export function commandAngleWebGpuDisplay(op, id, first, second) {
    if (!worker)
        return -1;
    const response = new SharedArrayBuffer(2 * Int32Array.BYTES_PER_ELEMENT);
    worker.postMessage({ displayOp: op, id, first, second, response });
    return waitForAngleReply(response) === ProbeStatus.Complete ? new Int32Array(response)[1] : -2;
}

export function commandAngleGles(op, context, draw, read, args, payload) {
    if (!worker)
        return -95; // EOPNOTSUPP
    if (!(payload instanceof Uint8Array) ||
        (payload.length && !(payload.buffer instanceof SharedArrayBuffer))) return -22;
    const scalar = !payload.length && scalarCommand;
    let response;
    try {
        response = scalar ? scalar.buffer : new SharedArrayBuffer(GlesPayloadOffset);
    } catch (error) {
        if (error instanceof RangeError) return -12;
        throw error;
    }
    try {
        if (scalar) {
            if (args.length !== GlesWords) return -22;
            scalar.set(args, 2);
            scalar[2 + GlesWords] = context;
            scalar[3 + GlesWords] = draw;
            scalar[4 + GlesWords] = read;
            Atomics.store(scalar, 0, 0);
            worker.postMessage(op);
        } else {
            new Uint32Array(response, 8, GlesWords).set(args);
            worker.postMessage({ glesOp: op, context, draw, read, response,
                borrowedPayload: payload.length ? payload : null });
        }
    } catch {
        return -5;
    }
    if (waitForAngleReply(response, payload.length !== 0) !== ProbeStatus.Complete)
        return -5; // EIO
    return new Int32Array(response, 0, 2)[1];
}

// Trusted host descriptor bound, shared by resident uploads and output commits.
export const MaxResidentTextureSegments = 64 * 1024 * 1024 / 4096 + 1;

// The shared runtime has one outstanding external read.
// A timeout is NOT proof that the reader has stopped; never recycle its
// lease or start another external read without a positive terminal reply.
let residentPending = null, nextResidentToken = 1;
const PendingResidentResult = -2147483648;

export function submitAngleResidentUpload(op, context, draw, read, args, heap, descriptors, length, irqBuffer, waitUs, trace = false) {
    if (!worker || residentPending || readbackPending || nextResidentToken >= 0x7fffffff) return -95;
    if (!(args instanceof Uint32Array) || args.length !== GlesWords ||
        !residentUploadCommand(op, args, length) ||
        !(heap instanceof Uint8Array) || !(heap.buffer instanceof SharedArrayBuffer) ||
        !isInterruptControllerStorage(irqBuffer) ||
        !residentUploadSource(heap.buffer, descriptors, length))
        return -22;
    let response, copiedDescriptors;
    try {
        response = new SharedArrayBuffer(GlesPayloadOffset);
        copiedDescriptors = new Uint32Array(descriptors); // bounded metadata only
        new Uint32Array(response, 8, GlesWords).set(args);
    } catch (error) {
        if (error instanceof RangeError) return -12;
        throw error;
    }
    const token = nextResidentToken++;
    const state = new Int32Array(response, 0, 2);
    const started = performance.now();
    residentPending = { token, state, started, length, waitUs, trace, deferred: false };
    try {
        worker.postMessage({ glesOp: op, context, draw, read, response,
            residentUpload: { backing: heap.buffer, descriptors: copiedDescriptors, length, irqBuffer, trace } });
    } catch (error) {
        residentPending = null; // postMessage failed before accepting the request
        return -5;
    }
    const budget = Number.isFinite(waitUs) ? Math.min(2000, Math.max(0, waitUs)) / 1000 : 0;
    if (budget > 0) Atomics.wait(state, 0, 0, budget);
    return token;
}

export function pollAngleResidentUpload(token) {
    if (!residentPending || residentPending.token !== token)
        return PendingResidentResult; // no valid settlement proof
    const status = Atomics.load(residentPending.state, 0);
    if (status === 0) {
        residentPending.deferred = true;
        return PendingResidentResult;
    }
    const result = status === ProbeStatus.Complete ? residentPending.state[1] : -5;
    if (residentPending.trace)
        console.info('RESIDENT_UPLOAD_SETTLED', JSON.stringify({
            bytes: residentPending.length, waitUs: residentPending.waitUs,
            deferred: residentPending.deferred, ms: performance.now() - residentPending.started, result
        }));
    residentPending = null;
    return result;
}

// GPU wait and CPU commit are separate. No writable backing descriptor
// leaves the scheduler until the worker has positively announced readiness.
let readbackPending = null;
export const ReadbackControlWords = 4;
export const ReadbackState = Object.freeze({ Pending: 0, Ready: 1, Complete: 2, SeedFallback: 3 });
export function residentReadbackCommand(op, args, length) {
    return args instanceof Uint32Array && args.length === GlesWords &&
        Number.isInteger(length) && length >= 256 * 1024 && length <= 16 * 1024 * 1024 &&
        ((op === GlesOp.GlReadPixels && args[2] > 0 && args[3] > 0 &&
            args[4] === GlToken.GL_RGBA && args[5] === GlToken.GL_UNSIGNED_BYTE &&
            args[2] * args[3] * 4 === length) ||
         (op === GlesOp.GlMapBufferRange && args[2] === length &&
            args[3] === GlToken.GL_MAP_READ_BIT && args[1] % 8 === 0 && length % 4 === 0));
}

export function submitAngleReadback(op, context, draw, read, args, payload, irqBuffer, trace = false) {
    if (!worker || readbackPending || residentPending || nextResidentToken >= 0x7fffffff) return -95;
    if (!(payload instanceof Uint8Array) || !(payload.buffer instanceof SharedArrayBuffer) ||
        !residentReadbackCommand(op, args, payload.length) ||
        !isInterruptControllerStorage(irqBuffer)) return -22;
    let response, control;
    try {
        response = new SharedArrayBuffer(GlesPayloadOffset);
        control = new SharedArrayBuffer(ReadbackControlWords * Int32Array.BYTES_PER_ELEMENT);
        new Uint32Array(response, 8, GlesWords).set(args);
    } catch (error) {
        if (error instanceof RangeError) return -12;
        throw error;
    }
    const token = nextResidentToken++;
    readbackPending = { token, response, control: new Int32Array(control), length: payload.length,
        op, trace, started: performance.now(), ready: false, decided: ReadbackState.Pending, seeded: false };
    try {
        // Structured cloning a view of shared Wasm memory keeps the same backing.
        worker.postMessage({ glesOp: op, context, draw, read, response,
            readback: { token, control, irqBuffer, payload } });
    } catch {
        readbackPending = null;
        return -5;
    }
    return token;
}

export function pollAngleReadback(token) {
    const p = readbackPending;
    if (!p || p.token !== token) return PendingResidentResult;
    const state = Atomics.load(p.control, 0);
    if (state === ReadbackState.Ready && p.decided !== state) {
        p.ready = true;
        return state;
    }
    if (state === ReadbackState.SeedFallback && p.decided !== state)
        return state;
    return state === ReadbackState.Complete ? state : PendingResidentResult;
}

// Only the scheduler owner may call this with a freshly checked output
// lease. It must not run another Guest task until terminal acknowledgment.
// A fallback decision carries no backing and can wait cooperatively.
export function decideAngleReadback(token, heap = null, descriptors = null, seeded = true) {
    const p = readbackPending;
    if (!p || p.token !== token) return -22;
    const phase = Atomics.load(p.control, 0);
    if (p.decided === phase || (phase !== ReadbackState.Ready && phase !== ReadbackState.SeedFallback))
        return -22;
    let commit = null;
    if (heap && descriptors) {
        if (phase !== ReadbackState.Ready || !(heap instanceof Uint8Array) ||
            !(heap.buffer instanceof SharedArrayBuffer) ||
            !residentUploadSource(heap.buffer, descriptors, p.length)) return -22;
        commit = { backing: heap.buffer, descriptors: new Uint32Array(descriptors) };
    }
    try { worker.postMessage({ readbackDecision: token, phase, commit, seeded }); }
    catch { return -5; }
    p.decided = phase;
    if (phase === ReadbackState.SeedFallback) p.seeded = seeded;
    if (!commit) return 0;
    // No timeout is a proof that the writable consumer has stopped.
    // Only the actual terminal reply permits releasing the lease.
    for (;;) {
        const state = Atomics.load(p.control, 0);
        if (state === ReadbackState.Complete) break;
        waitForSharedStatus(p.control, 0, state);
    }
    return 0;
}

export function finishAngleReadback(token, direct) {
    const p = readbackPending;
    if (!p || p.token !== token || Atomics.load(p.control, 0) !== ReadbackState.Complete ||
        !(direct instanceof Int32Array) || direct.length !== 1)
        return PendingResidentResult;
    const status = new Int32Array(p.response, 0, 2);
    const result = Atomics.load(status, 0) === ProbeStatus.Complete ? status[1] : -5;
    direct[0] = Atomics.load(p.control, 1);
    if (p.trace) console.info('READBACK_SETTLED', JSON.stringify({
        op: p.op, bytes: p.length, ready: p.ready, direct: Boolean(direct[0]),
        guestSnapshotBytes: p.seeded ? p.length : 0,
        angleHeapCopyBytes: Atomics.load(p.control, 2),
        mappedGpuCopyBytes: Atomics.load(p.control, 3),
        sabStagingCopyBytes: 0,
        result, elapsedMs: performance.now() - p.started
    }));
    readbackPending = null;
    return result;
}

// Wait only for ANGLE to submit the commands. Actual GPU completion is
// a separate shared status word updated by the nested worker's Promise.
// The managed scheduler observes it without an Atomics.wait for GPU work.
export function submitAngleGpuFence(op, context, draw, read, id) {
    const now = performance.now();
    for (const [id, entry] of completions)
        if (entry.deadline + 10000 < now)
            completions.delete(id); // disposed sessions cannot leave unbounded tokens
    if (!worker || completions.size >= 256 || nextCompletion >= 0x7fffffff)
        return -1;
    const token = nextCompletion++;
    const response = new SharedArrayBuffer(8);
    const completion = new SharedArrayBuffer(4);
    worker.postMessage({ fenceOp: op, context, draw, read, id, response, completion });
    if (waitForAngleReply(response) !== ProbeStatus.Complete || new Int32Array(response)[1] !== 0)
        return -1;
    completions.set(token, { status: new Int32Array(completion), deadline: performance.now() + 10000 });
    return token;
}

export function pollAngleGpuFence(token) {
    const entry = completions.get(token);
    if (!entry)
        return -1;
    const status = Atomics.load(entry.status, 0);
    if (status !== 0 || !worker || performance.now() >= entry.deadline) {
        completions.delete(token);
        return status === 1 ? 1 : -1;
    }
    return 0;
}

export function drawAngleWebGpuProbe(esMajor, foreground, background, output) {
    if (!worker)
        return ProbeStatus.Unavailable;

    // This buffer belongs to one ioctl. A late reply cannot affect the next request.
    const response = new SharedArrayBuffer(ProbePixelOffset + ProbePixelBytes);
    worker.postMessage({ esMajor, foreground, background, response });
    const status = waitForAngleReply(response);
    if (status !== ProbeStatus.Complete)
        return status;

    output.set(new Uint8Array(response, ProbePixelOffset, ProbePixelBytes));
    return 0;
}
