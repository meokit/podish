import { ProbeStatus, ProbePixelOffset, ProbePixelBytes } from './angle-webgpu-probe.mjs';

let modulePromise;

async function loadAngle() {
    if (!navigator.gpu || typeof WebAssembly.promising !== 'function') {
        console.info('ANGLE WebGPU probe requires browser WebGPU and Wasm JSPI');
        return null;
    }
    try {
        const { default: createAngle } = await import('./angle-webgpu/angle-webgpu.mjs');
        return await createAngle();
    } catch (error) {
        console.warn('ANGLE WebGPU module unavailable', error);
        return null;
    }
}

self.onmessage = async ({ data: { prepare, esMajor, foreground, background, response } }) => {
    if (prepare) {
        self.postMessage({ ready: Boolean(await (modulePromise ??= loadAngle())) });
        return;
    }

    const state = new Int32Array(response, 0, 1);
    let status = ProbeStatus.Failed;
    try {
        const angle = await (modulePromise ??= loadAngle());
        if (!angle) {
            status = ProbeStatus.Unavailable;
            return;
        }

        const address = angle._malloc(ProbePixelBytes);
        if (!address)
            return;
        try {
            const result = await angle._podish_angle_webgpu_draw(esMajor, foreground, background, address);
            if (result === 0) {
                new Uint8Array(response, ProbePixelOffset, ProbePixelBytes)
                    .set(angle.HEAPU8.subarray(address, address + ProbePixelBytes));
                status = ProbeStatus.Complete;
            } else if (result === 1) {
                status = ProbeStatus.Unavailable;
            }
        } finally {
            angle._free(address);
        }
    } catch (error) {
        console.warn('ANGLE WebGPU draw failed', error);
    } finally {
        Atomics.store(state, 0, status);
        Atomics.notify(state, 0);
    }
};
