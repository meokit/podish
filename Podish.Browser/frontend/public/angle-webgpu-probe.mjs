import { BrowserGlesContract, GlesOp } from './gles-contract.mjs';
export const ProbeStatus = Object.freeze({ Unavailable: 1, Failed: 2, Complete: 3 });
export const ProbePixelOffset = Int32Array.BYTES_PER_ELEMENT;
export const ProbePixelBytes = 8;
export const GlesWords = BrowserGlesContract.ArgumentWords;
export const GlesPayloadOffset = (2 + GlesWords) * Int32Array.BYTES_PER_ELEMENT;

let worker;
let nextCompletion = 1;
const completions = new Map();

export async function prepareAngleWebGpuProbe(canvas = null) {
    if (worker)
        return true;
    if (!self.crossOriginIsolated || typeof Worker !== 'function')
        return false;

    // Let the parent worker run its event loop while the nested worker imports ANGLE.
    const candidate = new Worker(new URL('./angle-webgpu-worker.mjs', import.meta.url), { type: 'module' });
    let timer;
    try {
        const ready = await new Promise(resolve => {
            candidate.onmessage = event => resolve(event.data.ready);
            candidate.onerror = event => {
                console.warn('ANGLE WebGPU worker failed to load', event.message);
                resolve(false);
            };
            timer = setTimeout(() => {
                console.warn('ANGLE WebGPU worker startup timed out');
                resolve(false);
            }, 10000);
            candidate.postMessage({ prepare: true, canvas }, canvas ? [canvas] : []);
        });
        if (ready && !worker)
            worker = candidate;
        return Boolean(worker);
    } finally {
        clearTimeout(timer);
        candidate.onmessage = null;
        candidate.onerror = null;
        if (worker !== candidate)
            candidate.terminate();
    }
}

function waitForAngleReply(response) {
    const state = new Int32Array(response, 0, 1);
    if (Atomics.wait(state, 0, 0, 10000) === 'timed-out') {
        worker.terminate();
        worker = null;
        console.warn('ANGLE WebGPU ioctl timed out');
        return ProbeStatus.Failed;
    }
    return Atomics.load(state, 0);
}

export function commandAngleWebGpuDisplay(op, id, first, second) {
    if (!worker)
        return -1;
    const response = new SharedArrayBuffer(2 * Int32Array.BYTES_PER_ELEMENT);
    worker.postMessage({ displayOp: op, id, first, second, response });
    return waitForAngleReply(response) === ProbeStatus.Complete ? new Int32Array(response)[1] : -2;
}

// Only these staged payloads are proven input-only: invokeGles passes the
// bytes to a const GL pointer and returns without writing a payload response.
// Unknown commands, queries, mapped buffers, readback (with preserved gaps),
// and mixed input/output reflection all keep the existing copy-back contract.
const inputOnlyGlesPayloads = new Set([
    GlesOp.GlTexImage2D, GlesOp.GlTexSubImage2D,
    GlesOp.GlTexImage3D, GlesOp.GlTexSubImage3D,
    GlesOp.GlCompressedTexImage2D, GlesOp.GlCompressedTexSubImage2D,
    GlesOp.GlCompressedTexImage3D, GlesOp.GlCompressedTexSubImage3D,
    GlesOp.GlBufferData, GlesOp.GlBufferSubData,
]);

export const isInputOnlyGlesPayload = op => inputOnlyGlesPayloads.has(op);

export function commandAngleGles(op, context, draw, read, args, payload) {
    if (!worker)
        return -95; // EOPNOTSUPP
    let response;
    try {
        response = new SharedArrayBuffer(GlesPayloadOffset + payload.length);
    } catch (error) {
        // Allocation can fail on memory-constrained hosts even for a legal
        // CPU texture upload. Return ENOMEM rather than trap the guest.
        if (error instanceof RangeError && payload.length && (op === GlesOp.GlTexImage2D || op === GlesOp.GlTexSubImage2D ||
            op === GlesOp.GlCompressedTexImage2D || op === GlesOp.GlCompressedTexSubImage2D ||
            op === GlesOp.GlCompressedTexImage3D || op === GlesOp.GlCompressedTexSubImage3D))
            return -12;
        throw error;
    }
    new Uint32Array(response, 8, GlesWords).set(args);
    const staged = new Uint8Array(response, GlesPayloadOffset);
    staged.set(payload);
    worker.postMessage({ glesOp: op, context, draw, read, response });
    if (waitForAngleReply(response) !== ProbeStatus.Complete)
        return -5; // EIO
    if (!inputOnlyGlesPayloads.has(op))
        payload.set(staged);
    return new Int32Array(response, 0, 2)[1];
}

// Trusted emulator-worker input segments (Wasm offsets, never guest pointers).
// The descriptor and entire span are validated before posting a request.
// Copy into the same SAB payload layout used by commandAngleGles; the nested
// worker never receives a reference to emulator memory.
export const MaxResidentTextureBytes = 64 * 1024 * 1024;
export const MaxResidentTextureSegments = MaxResidentTextureBytes / 4096 + 1;
export function commandAngleGlesResidentInput(op, context, draw, read, args, heap, segments, length) {
    if (!worker)
        return -95;
    if ((op !== GlesOp.GlTexImage2D && op !== GlesOp.GlTexSubImage2D) ||
        !Number.isInteger(length) || length <= 0 || length > MaxResidentTextureBytes ||
        !(heap instanceof Uint8Array) || !(segments instanceof Uint32Array) ||
        segments.length === 0 || segments.length % 2 || segments.length / 2 > MaxResidentTextureSegments)
        return -22;
    let total = 0;
    for (let i = 0; i < segments.length; i += 2) {
        const offset = segments[i], count = segments[i + 1];
        if (!count || offset > heap.length || count > heap.length - offset || count > length - total)
            return -22;
        total += count;
    }
    if (total !== length)
        return -22;
    let response;
    try {
        response = new SharedArrayBuffer(GlesPayloadOffset + length);
    } catch (error) {
        if (error instanceof RangeError)
            return -12;
        throw error;
    }
    new Uint32Array(response, 8, GlesWords).set(args);
    const staged = new Uint8Array(response, GlesPayloadOffset);
    let destination = 0;
    for (let i = 0; i < segments.length; i += 2) {
        const offset = segments[i], count = segments[i + 1];
        staged.set(heap.subarray(offset, offset + count), destination);
        destination += count;
    }
    worker.postMessage({ glesOp: op, context, draw, read, response });
    if (waitForAngleReply(response) !== ProbeStatus.Complete)
        return -5;
    return new Int32Array(response, 0, 2)[1];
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
