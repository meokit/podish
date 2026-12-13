import { GlesPayloadOffset, GlesWords, ProbeStatus, ProbePixelOffset, ProbePixelBytes,
    ReadbackControlWords, ReadbackState, residentReadbackCommand } from './angle-webgpu-probe.mjs';
import { createGpuDisplay } from './angle-webgpu-display.mjs';
import { residentUploadSource, residentUploadCommand } from './resident-upload-source.mjs';
import { attachInterruptController, isInterruptControllerStorage, IRQ_SCHEDULER_WAKE } from './interrupt-controller.mjs';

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

// Commands can now arrive while a texture upload awaits native WebGPU.
// Always finish the previous context operation before starting the next.
let commandTail = null;
let scalarCommand;
let activeReadback = null;
const readbackControlBytes = ReadbackControlWords * Int32Array.BYTES_PER_ELEMENT;
function decideReadback(data) {
    const active = activeReadback;
    if (!active || active.token !== data.readbackDecision || active.phase !== data.phase || !active.resolve)
        return;
    const resolve = active.resolve;
    active.resolve = null;
    if (data.phase === ReadbackState.SeedFallback) {
        resolve(data.seeded === true);
        return;
    }
    const target = data.commit && residentUploadSource(data.commit.backing, data.commit.descriptors, active.length);
    resolve(target ? target.segments : null);
}
self.onmessage = event => {
    if (typeof event.data === 'number') {
        const slot = scalarCommand;
        if (!slot || Atomics.load(slot, 0) !== 0) return;
        // Keep scalar commands in the same FIFO as uploads and readbacks.
        event = { data: { glesOp: event.data, response: slot.buffer,
            context: slot[2 + GlesWords], draw: slot[3 + GlesWords], read: slot[4 + GlesWords] } };
    }
    if (event.data.readbackDecision) return decideReadback(event.data);
    if (!event.data.residentUpload && !event.data.readback && !commandTail)
        return handleCommand(event); // fast small command; no outstanding transaction
    const queued = (commandTail ?? Promise.resolve()).then(() => handleCommand(event)).catch(error => {
        runtimeFailed = true;
        console.error('ANGLE command queue failed', error);
    });
    commandTail = queued;
    queued.then(() => { if (commandTail === queued) commandTail = null; });
};

async function handleCommand({ data: { prepare, canvas, frameState, scalar, displayOp, id, first, second, glesOp, context, draw, read,
                                  esMajor, foreground, background, response, fenceOp, completion, residentUpload,
                                  readback, borrowedPayload } }) {
    if (prepare) {
        if (runtimeFailed) {
            self.postMessage({ ready: false });
            return;
        }
        try {
            const angle = await (modulePromise ??= loadAngle());
            if (angle && canvas) {
                const frame = frameState instanceof Int32Array ? frameState :
                    frameState ? new Int32Array(frameState) : null;
                display = await createGpuDisplay(angle, canvas, frame && ((width, height) => {
                    Atomics.store(frame, 1, height);
                    Atomics.store(frame, 0, width);
                }));
            }
            scalarCommand = scalar;
            self.postMessage({ ready: Boolean(angle), scalarReady: Boolean(scalar) });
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
            let resident = null;
            if (residentUpload) {
                if (response.byteLength !== GlesPayloadOffset ||
                    !residentUploadCommand(glesOp, new Uint32Array(response, 8, GlesWords), residentUpload.length))
                    return;
                resident = residentUploadSource(residentUpload.backing, residentUpload.descriptors, residentUpload.length);
                if (!resident) return;
                resident.trace = residentUpload.trace === true;
            }
            let output = null;
            let payload = response === scalarCommand?.buffer
                ? new Uint8Array(response, GlesPayloadOffset, 0) : new Uint8Array(response, GlesPayloadOffset);
            if (borrowedPayload != null) {
                if (residentUpload || readback || response.byteLength !== GlesPayloadOffset ||
                    !(borrowedPayload instanceof Uint8Array) || !(borrowedPayload.buffer instanceof SharedArrayBuffer))
                    return;
                payload = borrowedPayload;
            }
            if (readback) {
                payload = readback.payload;
                if (activeReadback || response.byteLength !== GlesPayloadOffset ||
                    !(readback.control instanceof SharedArrayBuffer) ||
                    readback.control.byteLength !== readbackControlBytes || !Number.isInteger(readback.token) ||
                    !(payload instanceof Uint8Array) || !(payload.buffer instanceof SharedArrayBuffer) ||
                    !isInterruptControllerStorage(readback.irqBuffer) ||
                    !residentReadbackCommand(glesOp, new Uint32Array(response, 8, GlesWords), payload.length)) return;
                const control = new Int32Array(readback.control);
                const active = activeReadback = { token: readback.token, length: payload.length, resolve: null, phase: 0 };
                const requestDecision = phase => new Promise(resolve => {
                    active.resolve = resolve;
                    active.phase = phase;
                    Atomics.store(control, 0, phase);
                    Atomics.notify(control, 0);
                    attachInterruptController(readback.irqBuffer).signal(IRQ_SCHEDULER_WAKE);
                });
                output = {
                    chooseTarget: () => requestDecision(ReadbackState.Ready),
                    seedFallback: () => requestDecision(ReadbackState.SeedFallback),
                    markDirect: () => Atomics.store(control, 1, 1),
                    recordHeapCopy: bytes => Atomics.add(control, 2, bytes),
                    recordMappedCopy: bytes => Atomics.add(control, 3, bytes),
                };
            }
            new Int32Array(response, 0, 2)[1] = await display.gles(
                glesOp, context, draw, read, new Uint32Array(response, 8, GlesWords),
                payload, resident, output);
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
        if (readback?.control instanceof SharedArrayBuffer && readback.control.byteLength === readbackControlBytes) {
            activeReadback = null;
            const control = new Int32Array(readback.control);
            Atomics.store(control, 0, ReadbackState.Complete);
            Atomics.notify(control, 0);
            if (isInterruptControllerStorage(readback.irqBuffer))
                attachInterruptController(readback.irqBuffer).signal(IRQ_SCHEDULER_WAKE);
        }
        if (residentUpload?.irqBuffer)
            attachInterruptController(residentUpload.irqBuffer).signal(IRQ_SCHEDULER_WAKE);
    }
}
