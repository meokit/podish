export const ProbeStatus = Object.freeze({ Unavailable: 1, Failed: 2, Complete: 3 });
export const ProbePixelOffset = Int32Array.BYTES_PER_ELEMENT;
export const ProbePixelBytes = 8;

let worker;

export async function prepareAngleWebGpuProbe() {
    if (worker || !self.crossOriginIsolated || typeof Worker !== 'function')
        return;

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
            candidate.postMessage({ prepare: true });
        });
        if (ready && !worker)
            worker = candidate;
    } finally {
        clearTimeout(timer);
        candidate.onmessage = null;
        candidate.onerror = null;
        if (worker !== candidate)
            candidate.terminate();
    }
}

export function drawAngleWebGpuProbe(esMajor, foreground, background, output) {
    if (!worker)
        return ProbeStatus.Unavailable;

    // This buffer belongs to one ioctl. A late reply cannot affect the next request.
    const response = new SharedArrayBuffer(ProbePixelOffset + ProbePixelBytes);
    const state = new Int32Array(response, 0, 1);
    worker.postMessage({ esMajor, foreground, background, response });
    if (Atomics.wait(state, 0, 0, 10000) === 'timed-out') {
        worker.terminate();
        worker = null;
        console.warn('ANGLE WebGPU ioctl timed out');
        return ProbeStatus.Failed;
    }

    const status = Atomics.load(state, 0);
    if (status !== ProbeStatus.Complete)
        return status;

    output.set(new Uint8Array(response, ProbePixelOffset, ProbePixelBytes));
    return 0;
}
