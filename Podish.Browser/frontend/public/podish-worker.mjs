import { createStaticAngleDispatch } from './static-angle-dispatch.mjs';
import { GlesOp } from './gles-contract.mjs';
import {attachQueue,} from './sab-ring.mjs';
import {isInputOnlyGlesPayload, commandAngleGles, commandAngleGlesResidentInput, commandAngleWebGpuDisplay, drawAngleWebGpuProbe, GlesWords, MaxResidentTextureSegments, prepareAngleWebGpuProbe, ProbePixelBytes, ProbeStatus, submitAngleGpuFence, pollAngleGpuFence} from './angle-webgpu-probe.mjs';
import {
    attachInterruptController,
    IRQ_INPUT_READY,
    IRQ_HTTP_RPC,
    IRQ_LOG_READY,
    IRQ_OUTPUT_READY,
    IRQ_TIMER_CONTROL,
} from './interrupt-controller.mjs';
import {
    attachHttpRpcController,
    HTTP_RPC_RESULT_PENDING,
} from './http-rpc-shared.mjs';
import {dotnet} from './_framework/dotnet.js';
import {openDataVolume, closeDataVolume, dataVolumeImports, createVolumeExport, discardVolumeExport, openVolumeUpload, sqliteIo} from './podish-data-volume.mjs';

let browserExportsPromise = null;
let runtimeInstance = null;
let sidecarQueues = null;
let interruptController = null;
let timerControl = null;
let httpRpc = null;
let desktopFrameInFlight = null;
let desktopGpuCanvas = null;

const BROWSER_ASSEMBLY_NAME = 'Podish.Browser';
const SAB_PACKET_BUFFER_SIZE = 64 * 1024;

function drawAngleWebGpuProbeIntoMemory(esMajor, foreground, background, outputAddress) {
    try {
        const address = outputAddress >>> 0;
        const pixels = new Uint8Array(ProbePixelBytes);
        const result = drawAngleWebGpuProbe(esMajor, foreground, background, pixels);
        if (result === 0)
            runtimeInstance.Module.HEAPU8.set(pixels, address);
        return result;
    } catch (error) {
        console.warn('ANGLE WebGPU probe failed', error);
        return ProbeStatus.Failed;
    }
}

function shouldUseRawWasm() {
    try {
        const rawWasm = new URL(self.location.href).searchParams.get('rawwasm');
        return rawWasm === '1' || rawWasm === 'true';
    } catch {
        return false;
    }
}

function resolveBootResource(type, name, defaultUri) {
    if (typeof defaultUri !== 'string' || defaultUri.length === 0)
        return defaultUri;
    if (type !== 'dotnetwasm' && !(typeof name === 'string' && name.endsWith('.wasm')))
        return defaultUri;
    // The runtime may pass its previously resolved URL on a repeated load.
    // This matters when the device library creates successive fresh workers.
    if (shouldUseRawWasm() || /\.(?:br|gz)(?:[?#]|$)/.test(defaultUri))
        return defaultUri;
    return `${defaultUri}.br`;
}

function attachTimerControl(buffer) {
    const i32 = new Int32Array(buffer, 0, 3);
    return {
        arm(delayMs) {
            Atomics.store(i32, 1, delayMs | 0);
            Atomics.store(i32, 0, 1);
        },
        cancel() {
            Atomics.store(i32, 0, 2);
        },
        buffer,
    };
}

function writePacketIntoMemory(packet, ptr, maxBytes = 0) {
    if (!runtimeInstance || !packet)
        return 0;

    if (!packet)
        return 0;

    const payload = packet.payload ?? new Uint8Array(0);
    const payloadLength = maxBytes > 0 ? Math.min(payload.length, maxBytes) : payload.length;
    const totalLength = 8 + payloadLength;
    const base = ptr >>> 0;
    const view = new DataView(runtimeInstance.Module.HEAPU8.buffer, base, totalLength);
    view.setUint32(0, totalLength, true);
    view.setUint32(4, packet.eventType >>> 0, true);
    if (payloadLength > 0)
        runtimeInstance.Module.HEAPU8.set(payload.subarray(0, payloadLength), base + 8);
    return totalLength;
}

export function signalInterrupt(bits) {
    if (interruptController)
        interruptController.signal(bits);
}

export function requestTimer(delayMs) {
    if (!timerControl || !interruptController)
        return;
    timerControl.arm(delayMs);
    interruptController.signal(IRQ_TIMER_CONTROL);
}

export function cancelTimer() {
    if (!timerControl || !interruptController)
        return;
    timerControl.cancel();
    interruptController.signal(IRQ_TIMER_CONTROL);
}

export function pollInterrupt(mask = 0xFFFFFFFF) {
    if (!interruptController)
        return 0;
    return interruptController.take(mask >>> 0);
}

function clearDesktop() {
    if (desktopFrameInFlight)
        self.postMessage({type: 'desktop-clear'});
}

function drawDesktop(address, width, height, stride) {
    if (!desktopFrameInFlight || !runtimeInstance || Atomics.compareExchange(desktopFrameInFlight, 0, 0, 1) !== 0)
        return;
    const heap = runtimeInstance.Module.HEAPU8;
    const pixels = new Uint8ClampedArray(width * height * 4);
    const base = address >>> 0;
    for (let y = 0; y < height; y++) {
        let source = base + y * stride;
        let destination = y * width * 4;
        for (let x = 0; x < width; x++, source += 4, destination += 4) {
            pixels[destination] = heap[source + 2];
            pixels[destination + 1] = heap[source + 1];
            pixels[destination + 2] = heap[source];
            pixels[destination + 3] = 255;
        }
    }
    self.postMessage({type: 'desktop-frame', width, height, pixels}, [pixels.buffer]);
}

export async function waitForInterrupt(mask = 0xFFFFFFFF, timeoutMs = -1) {
    if (!interruptController)
        return 0;
    return await interruptController.wait(mask >>> 0, timeoutMs);
}

export function waitForInterruptSync(mask = 0xFFFFFFFF, timeoutMs = -1) {
    if (!interruptController)
        return 0;
    return interruptController.waitSync(mask >>> 0, timeoutMs);
}

export function pollInputPacketInto(ptr, maxBytes = SAB_PACKET_BUFFER_SIZE) {
    if (!runtimeInstance || !sidecarQueues)
        return 0;
    return writePacketIntoMemory(sidecarQueues.input.tryReadPacket(), ptr, maxBytes | 0);
}

export function pollOutputPacketInto(ptr, maxBytes = SAB_PACKET_BUFFER_SIZE) {
    if (!runtimeInstance || !sidecarQueues)
        return 0;
    return writePacketIntoMemory(sidecarQueues.output.tryReadPacket(), ptr, maxBytes | 0);
}

export function pollLogPacketInto(ptr, maxBytes = SAB_PACKET_BUFFER_SIZE) {
    if (!runtimeInstance || !sidecarQueues)
        return 0;
    return writePacketIntoMemory(sidecarQueues.log.tryReadPacket(), ptr, maxBytes | 0);
}

export function writeInputPacketFromMemory(eventType, ptr, len) {
    if (!runtimeInstance || !sidecarQueues)
        return 0;
    const payload = len > 0
        ? runtimeInstance.Module.HEAPU8.subarray(ptr >>> 0, (ptr >>> 0) + (len >>> 0))
        : new Uint8Array(0);
    const written = sidecarQueues.input.tryWritePacketPartsLossy(eventType >>> 0, [payload], len >>> 0);
    if (written > 0)
        signalInterrupt(IRQ_INPUT_READY);
    return written;
}

export function writeOutputPacketFromMemory(eventType, ptr, len) {
    if (!runtimeInstance || !sidecarQueues)
        return 0;
    const payload = len > 0
        ? runtimeInstance.Module.HEAPU8.subarray(ptr >>> 0, (ptr >>> 0) + (len >>> 0))
        : new Uint8Array(0);
    const written = sidecarQueues.output.tryWritePacketPartsLossy(eventType >>> 0, [payload], len >>> 0);
    if (written > 0)
        signalInterrupt(IRQ_OUTPUT_READY);
    return written;
}

export function writeLogPacketFromMemory(eventType, ptr, len, flags = 0) {
    if (!runtimeInstance || !sidecarQueues)
        return 0;
    const payload = len > 0
        ? runtimeInstance.Module.HEAPU8.subarray(ptr >>> 0, (ptr >>> 0) + (len >>> 0))
        : new Uint8Array(0);
    const written = sidecarQueues.log.tryWritePacketLeadingByteLossy(eventType >>> 0, flags, payload, len >>> 0);
    if (written > 0)
        signalInterrupt(IRQ_LOG_READY);
    return written;
}

export function httpRpcBeginStreamGet(urlPtr, urlUtf8Length, rangeMode = 0, rangeStartLow = 0, rangeStartHigh = 0, rangeLength = -1, timeoutMs = -1, asynchronous = false) {
    if (!runtimeInstance || !httpRpc)
        return 0;

    const urlBytes = urlUtf8Length > 0
        ? runtimeInstance.Module.HEAPU8.slice(urlPtr >>> 0, (urlPtr >>> 0) + (urlUtf8Length >>> 0))
        : new Uint8Array(0);
    const requestId = httpRpc.tryBeginStreamRequest(
        urlBytes,
        rangeMode | 0,
        rangeStartLow | 0,
        rangeStartHigh | 0,
        rangeLength | 0,
        timeoutMs | 0,
        asynchronous,
    );
    if (requestId > 0)
        self.postMessage({type: 'http-rpc-kick'});
    return requestId;
}

export function httpRpcGetRequestFlags(requestId) {
    if (!runtimeInstance || !httpRpc)
        return 0;
    return httpRpc.getRequestFlags(requestId | 0);
}

export function httpRpcTryReadStreamChunkIntoMemory(requestId, destination, destinationLength) {
    if (!runtimeInstance || !httpRpc)
        return HTTP_RPC_RESULT_PENDING;

    const destinationView = destinationLength > 0
        ? runtimeInstance.Module.HEAPU8.subarray(destination >>> 0, (destination >>> 0) + (destinationLength >>> 0))
        : null;
    const result = httpRpc.tryReadStreamChunkInto(requestId | 0, destinationView, 0, destinationLength | 0);
    if (result === HTTP_RPC_RESULT_PENDING)
        self.postMessage({type: 'http-rpc-kick'});
    return result;
}

export function httpRpcCloseRequest(requestId) {
    if (!runtimeInstance || !httpRpc)
        return 0;
    const closed = httpRpc.closeRequest(requestId | 0) ? 1 : 0;
    if (closed)
        self.postMessage({type: 'http-rpc-kick'});
    return closed;
}

// Host-only opt-in: never mix IDs from the standalone and linked ANGLE
// instances. Explicit request fails closed if full static exports are absent.
let staticAngleHost = null;
let staticAngleUnavailable = false;
let staticFenceSequence = 1;
const staticFences = new Map();
const staticRequested = new URL(self.location.href).searchParams.get('angleStatic') === '1';

async function prepareHardwareAngle(canvas) {
    if (!staticRequested) return prepareAngleWebGpuProbe(canvas);
    if (staticAngleHost || staticAngleUnavailable) return false;
    const angle = runtimeInstance?.Module;
    if (!angle || typeof angle._GL_GetError !== 'function' || !angle.WebGPU)
        throw new Error('Static ANGLE requires a full-export Podish build');
    const { default: commands } = await import('./angle-webgpu/gles-commands.mjs');
    if (Object.values(commands).some(([name]) => typeof angle['_GL_' + name.slice(2)] !== 'function'))
        throw new Error('Incomplete static ANGLE export manifest');
    staticAngleHost = await createStaticAngleDispatch(angle, canvas);
    console.info('Static ANGLE host selected (same Wasm memory)');
    return true;
}

function staticRange(heap, pointer, length) {
    const offset = pointer >>> 0;
    if (!Number.isInteger(length) || length < 0 || (length && !offset) ||
        offset > heap.length || length > heap.length - offset)
        throw new RangeError('Invalid static ANGLE host staging span');
    return offset;
}

async function commandStaticGles(op, context, draw, read, args, payload, length) {
    if (!staticAngleHost) return -1;
    const heap = runtimeInstance.Module.HEAPU8;
    const limit = [GlesOp.GlTexImage2D, GlesOp.GlTexSubImage2D, GlesOp.GlCompressedTexImage2D,
        GlesOp.GlCompressedTexSubImage2D, GlesOp.GlCompressedTexImage3D, GlesOp.GlCompressedTexSubImage3D].includes(op)
        ? 64*1024*1024 : 16*1024*1024;
    if (!Number.isInteger(length) || length < 0 || length > limit) return -22;
    const words = staticRange(heap, args, GlesWords*4);
    if (words % 4) return -22;
    const offset = staticRange(heap, payload, length);
    // JS-owned copies survive Wasm memory growth; the C# owner pins the
    // staging arrays until confirmed completion. No Guest address enters JS.
    const ownedArgs = new Uint32Array(new Uint32Array(heap.buffer, words, GlesWords));
    const ownedPayload = heap.slice(offset, offset + length);
    const result = await staticAngleHost.gles(op, context, draw, read, ownedArgs, ownedPayload);
    if (length && !isInputOnlyGlesPayload(op)) {
        const fresh = runtimeInstance.Module.HEAPU8;
        staticRange(fresh, payload, length);
        fresh.set(ownedPayload, offset);
    }
    return result;
}

function commandStaticGetError(context, draw, read) {
    if (!staticAngleHost) return -2147483648;
    const result = staticAngleHost.tryGetError(context, draw, read);
    return result.completed ? result.result : -2147483648;
}

async function commandStaticDisplay(op, id, first, second) {
    if (!staticAngleHost) return -1;
    if (op === 1) return await staticAngleHost.create(first, second);
    if (op === 2) return await staticAngleHost.renderTest(id, first, second) ? 0 : -2;
    if (op === 3) return await staticAngleHost.present(id) ? 0 : -2;
    if (op === 4) return await staticAngleHost.destroy(id) ? 0 : -2;
    return -22;
}

async function submitStaticFence(op, context, draw, read, id) {
    if (!staticAngleHost || staticFences.size >= 256 || staticFenceSequence >= 0x7fffffff) return -1;
    const token = staticFenceSequence++;
    let complete;
    const retirement = new Promise(resolve => { complete = resolve; });
    if (await staticAngleHost.submitFence(op, context, draw, read, id, complete) !== 0) return -1;
    staticFences.set(token, retirement);
    return token;
}

async function waitStaticFence(token) {
    const retirement = staticFences.get(token);
    if (!retirement) return -1;
    try {
        // Do not confuse a timeout or stop with confirmed GPU retirement.
        return await retirement;
    } finally {
        staticFences.delete(token);
    }
}

async function closeStaticAngleHost(failed) {
    if (!staticAngleHost) return;
    staticAngleUnavailable ||= failed;
    try { await staticAngleHost.close(); }
    catch (error) { staticAngleUnavailable = true; throw error; }
    finally {
        // A poisoned linked module is not reusable. Only the Worker owner
        // can discard it after the actual native stack has settled.
        staticAngleHost = null;
        staticFences.clear();
    }
}

async function getBrowserExports() {
    if (browserExportsPromise)
        return browserExportsPromise;

    browserExportsPromise = (async () => {
        const builder = dotnet.withResourceLoader(resolveBootResource);
        if (new URL(self.location.href).searchParams.get('fuseProfile') === '1')
            builder.withEnvironmentVariable('PODISH_FUSE_PROFILE', '1');
        const runtime = await builder.create();
        runtimeInstance = runtime;

        runtime.setModuleImports('podish-worker.mjs', {
            clearDesktop,
            drawDesktop,
            isStaticAngleTransport: () => staticAngleHost !== null,
            commandStaticGles,
            commandStaticGetError,
            commandStaticDisplay,
            submitStaticFence,
            waitStaticFence,
            closeStaticAngleHost,
            yieldHost: () => new Promise(resolve => setTimeout(resolve, 0)),
            drawAngleWebGpuProbe: drawAngleWebGpuProbeIntoMemory,
            commandAngleWebGpuDisplay,
            submitAngleGpuFence,
            pollAngleGpuFence,
            commandAngleGles: (op, context, draw, read, args, payload, length) => {
                const heap = runtimeInstance.Module.HEAPU8;
                return commandAngleGles(op, context, draw, read,
                    new Uint32Array(heap.buffer, args >>> 0, GlesWords),
                    heap.subarray(payload >>> 0, (payload >>> 0) + length));
            },
            commandAngleGlesResidentInput: (op, context, draw, read, args, segments, count, length) => {
                const heap = runtimeInstance.Module.HEAPU8;
                const offset = segments >>> 0, argsOffset = args >>> 0;
                if (!Number.isInteger(count) || count <= 0 || count > MaxResidentTextureSegments ||
                    offset % 4 || offset > heap.length || count * 8 > heap.length - offset ||
                    argsOffset % 4 || argsOffset > heap.length || GlesWords * 4 > heap.length - argsOffset)
                    return -22;
                return commandAngleGlesResidentInput(op, context, draw, read,
                    new Uint32Array(heap.buffer, argsOffset, GlesWords),
                    heap, new Uint32Array(heap.buffer, offset, count * 2), length);
            },
            signalInterrupt,
            requestTimer,
            cancelTimer,
            pollInterrupt,
            waitForInterrupt,
            waitForInterruptSync,
            pollInputPacketInto,
            pollOutputPacketInto,
            pollLogPacketInto,
            writeInputPacketFromMemory,
            writeOutputPacketFromMemory,
            writeLogPacketFromMemory,
            httpRpcBeginStreamGet,
            httpRpcGetRequestFlags,
            httpRpcTryReadStreamChunkIntoMemory,
            httpRpcCloseRequest,
        });

        globalThis.podishSqliteIo = sqliteIo;
        runtime.setModuleImports('podish-data-volume', dataVolumeImports(() => runtimeInstance.Module.HEAPU8));

        // Start the .NET Main (which now stays alive via Task.Delay(-1))
        void runtime.runMain();

        const exports = await runtime.getAssemblyExports(BROWSER_ASSEMBLY_NAME);
        return exports.Podish.Browser.BrowserExports;
    })();

    return browserExportsPromise;
}

async function invoke(method, args) {
    const browserExports = await getBrowserExports();
    if (method === 'ImportPersistentDataVolumeFile') {
        const [volumeId, quota, name, stagingName] = args;
        if (!Number.isSafeInteger(quota) || quota < 0)
            throw new Error('Invalid data volume quota');
        const destination = await openDataVolume(volumeId, false);
        let source;
        try {
            source = await openVolumeUpload(stagingName);
            return await browserExports.ImportPersistentDataVolumeFile(destination, source, quota, name);
        } finally {
            if (source) closeDataVolume(source);
            closeDataVolume(destination);
        }
    }
    if (method === 'ExportPersistentDataVolume') {
        const [volumeId, gzip = false] = args;
        if (typeof gzip !== 'boolean') throw new Error('Invalid archive compression flag');
        const source = await openDataVolume(volumeId, false);
        let archive;
        try {
            archive = await createVolumeExport(gzip);
            const result = JSON.parse(await browserExports.ExportPersistentDataVolume(source, archive.token, gzip));
            if (!result.ok) throw new Error(result.error || 'Data export failed');
            closeDataVolume(archive.token);
            return JSON.stringify({ok: true, archiveName: archive.name});
        } catch (error) {
            if (archive) {
                closeDataVolume(archive.token);
                await discardVolumeExport(archive.name).catch(() => {});
            }
            throw error;
        } finally {
            closeDataVolume(source);
        }
    }
    if (method === 'StartPersistentStoredImageShell') {
        const [imageUrl, volumeId, quotaBytes, rows, cols] = args;
        if (new URL(imageUrl).origin !== self.location.origin)
            throw new Error('Persistent shell image must be served from the same origin');
        if (!Number.isSafeInteger(quotaBytes) || quotaBytes < 0)
            throw new Error('Invalid data volume quota');
        const token = await openDataVolume(volumeId);
        try {
            const result = await browserExports.StartPersistentStoredImageShell(imageUrl, token, quotaBytes, rows, cols);
            if (!JSON.parse(result).ok) closeDataVolume(token);
            return result;
        } catch (error) {
            closeDataVolume(token);
            throw error;
        }
    }
    if (method === 'StartPersistentAndroidDevice' || method === 'StartPersistentAndroidDeviceWithWebGpu')
        throw new Error('Use the device method to lease persistent storage');
    if (method === 'StartAndroidDevice' || method === 'StartAndroidDeviceWithWebGpu') {
        const [imageUrl, configJson, rows, cols] = args;
        if (new URL(imageUrl).origin !== self.location.origin)
            throw new Error('Device image must be served from the same origin');
        const config = JSON.parse(configJson);
        const hardware = method === 'StartAndroidDeviceWithWebGpu';
        if (hardware && config.dataVolumeId == null)
            throw new Error('Persistent WebGPU device requires a data volume ID');
        if (config.dataVolumeId != null) {
            const token = await openDataVolume(config.dataVolumeId);
            try {
                if (hardware) {
                    if (!desktopGpuCanvas || !await prepareHardwareAngle(desktopGpuCanvas))
                        throw new Error('Android WebGPU display initialization failed');
                    desktopGpuCanvas = null;
                }
                const start = hardware ? browserExports.StartPersistentAndroidDeviceWithWebGpu
                    : browserExports.StartPersistentAndroidDevice;
                const result = await start(imageUrl, configJson, token, rows, cols);
                if (!JSON.parse(result).ok) closeDataVolume(token);
                return result;
            } catch (error) {
                closeDataVolume(token);
                throw error;
            }
        }
    }
    const fn = browserExports[method];
    if (typeof fn !== 'function')
        throw new Error(`Unknown BrowserExports method: ${method}`);
    if (method === 'StartAndroidDesktopWithWebGpu') {
        if (!desktopGpuCanvas || !await prepareHardwareAngle(desktopGpuCanvas))
            throw new Error('Android WebGPU display initialization failed');
        desktopGpuCanvas = null;
    } else if (method === 'StartAndroidDesktopWithAngleWebGpuProbe') {
        try {
            await prepareAngleWebGpuProbe();
        } catch (error) {
            console.warn('ANGLE WebGPU worker unavailable', error);
        }
    }
    return await fn(...args);
}

function collectTransferables(result) {
    if (result instanceof Uint8Array)
        return [result.buffer];
    if (result instanceof ArrayBuffer)
        return [result];
    return [];
}

self.onmessage = async event => {
    const message = event.data;
    if (message?.type === 'attach-gpu-desktop') {
        desktopGpuCanvas = message.canvas;
        return;
    }
    if (message?.type === 'attach-desktop') {
        desktopFrameInFlight = new Int32Array(message.frameState);
        return;
    }
    if (message?.type === 'init-sab') {
        sidecarQueues = {
            input: attachQueue(message.inputBuffer, message.inputCapacity),
            output: attachQueue(message.outputBuffer, message.outputCapacity),
            log: attachQueue(message.logBuffer, message.logCapacity),
        }
        timerControl = attachTimerControl(message.timerControlBuffer)
        interruptController = attachInterruptController(message.irqBuffer)
        httpRpc = attachHttpRpcController(message.httpRpcBuffer)
        return
    }

    if (message?.type === 'run-session') {
        const browserExports = await getBrowserExports();
        await browserExports.RunCurrentSession();
        return;
    }

    if (message?.type !== 'invoke')
        return;

    try {
        const result = await invoke(message.method, message.args ?? []);
        self.postMessage(
            {type: 'response', id: message.id, ok: true, result},
            collectTransferables(result)
        );
    } catch (error) {
        self.postMessage({
            type: 'response',
            id: message.id,
            ok: false,
            error: error instanceof Error ? `${error.message}\n${error.stack ?? ''}` : String(error)
        });
    }
};

getBrowserExports()
    .then(() => {
        self.postMessage({type: 'ready'});
    })
    .catch(error => {
        self.postMessage({
            type: 'ready-error',
            error: error instanceof Error ? `${error.message}\n${error.stack ?? ''}` : String(error)
        });
    });
