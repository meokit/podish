export const ProbeStatus = Object.freeze({ Unavailable: 1, Failed: 2, Complete: 3 });
export const ProbePixelOffset = Int32Array.BYTES_PER_ELEMENT;
export const ProbePixelBytes = 8;
export const GlesWords = 11;
export const GlesPayloadOffset = (2 + GlesWords) * Int32Array.BYTES_PER_ELEMENT;

let worker;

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

export function commandAngleGles(op, context, draw, read, args, payload) {
    if (!worker)
        return -95; // EOPNOTSUPP
    const response = new SharedArrayBuffer(GlesPayloadOffset + payload.length);
    new Uint32Array(response, 8, GlesWords).set(args);
    const staged = new Uint8Array(response, GlesPayloadOffset);
    staged.set(payload);
    worker.postMessage({ glesOp: op, context, draw, read, response });
    if (waitForAngleReply(response) !== ProbeStatus.Complete)
        return -5; // EIO
    payload.set(staged);
    return new Int32Array(response, 0, 2)[1];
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
