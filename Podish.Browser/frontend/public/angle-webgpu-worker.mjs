import { GlesPayloadOffset, GlesWords, ProbeStatus, ProbePixelOffset, ProbePixelBytes } from './angle-webgpu-probe.mjs';
import { createGpuDisplay } from './angle-webgpu-display.mjs';

let modulePromise;
let display;
let runtimeFailed = false;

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

self.onmessage = async ({ data: { prepare, canvas, displayOp, id, first, second, glesOp, context, draw, read,
                                  esMajor, foreground, background, response, fenceOp, completion } }) => {
    if (prepare) {
        if (runtimeFailed) {
            self.postMessage({ ready: false });
            return;
        }
        try {
            const angle = await (modulePromise ??= loadAngle());
            if (angle && canvas)
                display = await createGpuDisplay(angle, canvas);
            self.postMessage({ ready: Boolean(angle) });
        } catch (error) {
            console.warn('ANGLE GPU display initialization failed', error);
            self.postMessage({ ready: false });
        }
        return;
    }

    const state = new Int32Array(response, 0, 1);
    let status = ProbeStatus.Failed;
    try {
        // Reject fresh calls after a fatal Wasm trap. Previously submitted
        // queue promises retain their real completion/timeout ownership.
        if (runtimeFailed)
            return;
        if (fenceOp) {
            if (!display || !completion)
                return;
            new Int32Array(response, 0, 2)[1] = await display.submitFence(
                fenceOp, context, draw, read, id, completion);
            status = ProbeStatus.Complete;
            return;
        }
        if (glesOp) {
            if (!display)
                return;
            new Int32Array(response, 0, 2)[1] = await display.gles(
                glesOp, context, draw, read, new Uint32Array(response, 8, GlesWords),
                new Uint8Array(response, GlesPayloadOffset));
            status = ProbeStatus.Complete;
            return;
        }
        if (displayOp) {
            if (!display)
                return;
            const reply = new Int32Array(response);
            switch (displayOp) {
                case 1:
                    reply[1] = display.create(first, second);
                    break;
                case 2:
                    reply[1] = await display.renderTest(id, first, second) ? 0 : -2;
                    break;
                case 3:
                    reply[1] = await display.present(id) ? 0 : -2;
                    break;
                case 4:
                    reply[1] = await display.destroy(id) ? 0 : -2;
                    break;
                default:
                    return;
            }
            status = ProbeStatus.Complete;
            return;
        }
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
        if (error instanceof WebAssembly.RuntimeError) {
            runtimeFailed = true;
            console.error('ANGLE WebGPU runtime failed', { glesOp, displayOp, context, draw, read }, error);
        } else {
            console.warn('ANGLE WebGPU draw failed', error);
        }
    } finally {
        Atomics.store(state, 0, status);
        Atomics.notify(state, 0);
    }
};
