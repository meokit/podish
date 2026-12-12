import {attachQueue,} from './sab-ring.mjs';
import {createJitCompiler} from './jit-compiler-client.mjs';
import {attachTunnelRing, attachTunnelControl} from './tunnel-sab.mjs';
import {attachDerpStorage, DERP_CLOSED} from './derp-sab.mjs';
import {attachControlStorage} from './control-sab.mjs';
import {commandAngleGles, commandAngleWebGpuDisplay, drawAngleWebGpuProbe, GlesWords, MaxResidentTextureSegments, prepareAngleWebGpuProbe, ProbePixelBytes, ProbeStatus, submitAngleGpuFence, pollAngleGpuFence} from './angle-webgpu-probe.mjs';
import {submitAngleResidentUpload, pollAngleResidentUpload, submitAngleReadback, pollAngleReadback, decideAngleReadback, finishAngleReadback} from './angle-webgpu-probe.mjs';
import {residentUploadWaitUs} from './resident-upload-source.mjs';
import {
    attachInterruptController,
    HOST_CONTROL_WORDS,
    IRQ_INPUT_READY,
    IRQ_HTTP_RPC,
    IRQ_LOG_READY,
    IRQ_OUTPUT_READY,
    IRQ_TIMER_CONTROL,
    IRQ_TUNNEL,
    IRQ_TUNNEL_OUTPUT,
    IRQ_DERP_OUTPUT,
    IRQ_CONTROL_OUTPUT,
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
let sharedHostControl = null;
let jitCompilerPromise = null;
let sessionRun = null;
let timerControl = null;
let httpRpc = null;
let tunnel = null;
let derp = null;
let controlStream = null;
let liveDerp = null;
let desktopFrameInFlight = null;
let desktopGpuTarget = null;
let desktopGpuReady = false;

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

const schedulerSliceMs = 8;
const sliceCompleted = 0;
const sliceYield = 1;
const sliceJitReceipt = 2;

export async function runSchedulerSlices() {
    // Awaiting the exports lets the managed session setup unwind before
    // the first synchronous export is called.
    const browser = await getBrowserExports();
    const hostScheduler = globalThis.scheduler;
    const channel = typeof hostScheduler?.yield === 'function' ? null : new MessageChannel();
    const yieldWorker = channel
        ? () => new Promise(resolve => {
            channel.port1.onmessage = () => resolve();
            channel.port2.postMessage(null);
        })
        : () => hostScheduler.yield();

    try {
        for (;;) {
            const result = browser.RunSchedulerSlice(schedulerSliceMs);
            switch (result) {
                case sliceCompleted:
                    return;
                case sliceYield:
                    await yieldWorker();
                    break;
                case sliceJitReceipt:
                    await (globalThis.__podishJitCompiler?.waitForReceipt() ?? yieldWorker());
                    break;
                default:
                    throw new Error(`Invalid Browser scheduler slice result: ${result}`);
            }
        }
    } finally {
        channel?.port1.close();
        channel?.port2.close();
    }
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

export function waitForInterruptSync(mask = 0xFFFFFFFF, timeoutMs = -1) {
    if (!interruptController)
        return 0;
    if ((mask & IRQ_TUNNEL) && tunnel)
        return waitWithTunnelTelemetry(mask >>> 0, timeoutMs);
    return interruptController.waitSync(mask >>> 0, timeoutMs);
}

// These imports run on the same owner worker as the managed tunnel pump.
function tunnelRxIntoMemory(ptr, cap) {
    if (!runtimeInstance || !tunnel) return -3;
    const start = ptr >>> 0;
    return tunnel.ingress.tryReadInto(runtimeInstance.Module.HEAPU8.subarray(start, start + cap));
}

function tunnelTxFromMemory(ptr, len) {
    if (!runtimeInstance || !tunnel) return -3;
    const start = ptr >>> 0;
    const result = tunnel.egress.tryWrite(runtimeInstance.Module.HEAPU8.subarray(start, start + len));
    if (result > 0) signalInterrupt(IRQ_TUNNEL_OUTPUT);
    return result;
}

function tunnelTxWritable() { return tunnel?.egress.writable() ?? 0; }
function tunnelStopRequested() { return !tunnel || tunnel.control.stopped(); }
function waitForTunnelInterruptSync() {
    if (!tunnel || !interruptController) return 0;
    return waitWithTunnelTelemetry(IRQ_TUNNEL, -1);
}

// Only installed for a standalone DERP diagnostic, not the guest scheduler.
function derpRequestConnect() {
    if (!derp) return false;
    self.postMessage({type: 'derp-connect'});
    return true;
}
function derpStatus() { return derp?.status() ?? -1; }
function derpRevoke() {
    if (!derp) return;
    derp.setStatus(DERP_CLOSED);
    signalInterrupt(IRQ_DERP_OUTPUT);
    self.postMessage({type: 'derp-revoked'});
}
function derpCloseCode() { return derp?.closeCode() ?? 0; }
function derpRxIntoMemory(ptr, cap) {
    if (!derp || !runtimeInstance) return -1;
    const bytes = derp.ingress.tryRead(cap);
    if (!bytes) return 0;
    runtimeInstance.Module.HEAPU8.set(bytes, ptr >>> 0);
    return bytes.length;
}
function derpTxWritable() { return derp?.egress.writableBytes() ?? -1; }
function derpTxFromMemory(ptr, len) {
    if (!derp || !runtimeInstance) return -1;
    const start = ptr >>> 0;
    const n = derp.egress.tryWriteLossy(runtimeInstance.Module.HEAPU8.subarray(start, start + len));
    if (n > 0) signalInterrupt(IRQ_DERP_OUTPUT);
    return n;
}

function resetTailnetTransport(relay) {
    const stream = relay ? liveDerp : controlStream;
    stream.ingress.reset();
    stream.egress.reset();
    stream.setCloseCode(0);
    stream.setStatus(0);
    if (relay) derp = liveDerp;
}

function publishTailnetResponse(id, ok, value, json) {
    if (ok) self.postMessage({type: 'response', id, ok, result: json ? JSON.parse(value) : value});
    else self.postMessage({type: 'response', id, ok, error: value});
}

function controlStatus() { return controlStream?.status() ?? -1; }
function controlTxWritable() { return controlStream?.egress.writableBytes() ?? -1; }
function publishTerminal(json) {
    self.postMessage({type: 'terminal', terminal: JSON.parse(json)});
}

function controlRxIntoMemory(ptr, cap) {
    if (!controlStream || !runtimeInstance) return -1;
    const bytes = controlStream.ingress.tryRead(cap);
    if (!bytes) return 0;
    runtimeInstance.Module.HEAPU8.set(bytes, ptr >>> 0);
    return bytes.length;
}
function controlTxFromMemory(ptr, len) {
    if (!controlStream || !runtimeInstance) return -1;
    const start = ptr >>> 0;
    const n = controlStream.egress.tryWriteLossy(runtimeInstance.Module.HEAPU8.subarray(start, start + len));
    if (n > 0) signalInterrupt(IRQ_CONTROL_OUTPUT);
    return n;
}

function waitWithTunnelTelemetry(mask, timeoutMs) {
    let notified = false;
    const start = performance.now();
    tunnel.control.beginWait();
    try {
        return interruptController.waitSync(mask, timeoutMs, (outcome, matched) => {
            if ((matched & IRQ_TUNNEL) && outcome === 'ok') notified = true;
        });
    } finally {
        tunnel.control.endWait(notified, performance.now() - start);
    }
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

async function getBrowserExports() {
    if (browserExportsPromise)
        return browserExportsPromise;

    browserExportsPromise = (async () => {
        const builder = dotnet.withResourceLoader(resolveBootResource);
        const pageQuery = new URL(self.location.href).searchParams;
        if (pageQuery.get('fuseProfile') === '1')
            builder.withEnvironmentVariable('PODISH_FUSE_PROFILE', '1');
        if (pageQuery.get('networkProfile') === '1')
            builder.withEnvironmentVariable('PODISH_NETWORK_PROFILE', '1');
        // The Native CLI takes the Android identity-delegation opt-in from the
        // trusted host environment; a browser worker has no environment, so the
        // explicit host choice arrives as a page parameter that only sets the
        // same opt-in. Without it the guest cannot hand an isolated uid/gid to a
        // sandboxed child, which is the Native default.
        if (pageQuery.get('strictIdentityCaps') === '1')
            builder.withEnvironmentVariable('PODISH_ANDROID_STRICT_IDENTITY_CAPS', '1');
        const runtime = await builder.create();
        // The Browser runtime is built with a shared-memory ABI. A stock
        // private-memory package is an incompatible build, not another mode.
        if (!(runtime.Module.HEAPU8.buffer instanceof SharedArrayBuffer))
            throw new Error('Podish Browser requires the shared CoreCLR runtime pack');
        runtimeInstance = runtime;

        runtime.setModuleImports('podish-worker.mjs', {
            clearDesktop,
            drawDesktop,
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
            traceSharedAnglePins: () => new URL(self.location.href).searchParams.get('uploadTrace') === '1',
            reportResidentPin: (bytes, segments, pinMs, releaseMs) =>
                console.info('RESIDENT_PIN_COST', JSON.stringify({bytes, segments, pinMs, releaseMs})),
            submitAngleResidentUpload: (op, context, draw, read, args, segments, count, length) => {
                const heap = runtimeInstance.Module.HEAPU8;
                const offset = segments >>> 0, argsOffset = args >>> 0;
                if (!Number.isInteger(count) || count <= 0 || count > MaxResidentTextureSegments ||
                    offset % 4 || offset > heap.length || count * 8 > heap.length - offset ||
                    argsOffset % 4 || argsOffset > heap.length || GlesWords * 4 > heap.length - argsOffset)
                    return -22;
                const options = new URL(self.location.href).searchParams;
                const waitUs = residentUploadWaitUs(length, options.get('uploadWaitUs'));
                return submitAngleResidentUpload(op, context, draw, read,
                    new Uint32Array(heap.buffer, argsOffset, GlesWords), heap,
                    new Uint32Array(heap.buffer, offset, count * 2), length, interruptController?.storage, waitUs,
                    options.get('uploadTrace') === '1');
            },
            submitAngleReadback: (op, context, draw, read, args, payload, length) => {
                const heap = runtimeInstance.Module.HEAPU8;
                const argsAt = args >>> 0, at = payload >>> 0;
                if (!Number.isInteger(length) || length <= 0 || argsAt % 4 ||
                    argsAt > heap.length || GlesWords * 4 > heap.length - argsAt ||
                    at > heap.length || length > heap.length - at) return -22;
                return submitAngleReadback(op, context, draw, read,
                    new Uint32Array(heap.buffer, argsAt, GlesWords), heap.subarray(at, at + length),
                    interruptController?.storage, new URL(self.location.href).searchParams.get('uploadTrace') === '1');
            },
            pollAngleReadback,
            decideAngleReadback: (token, segments, count) => {
                if (!count) return decideAngleReadback(token);
                const heap = runtimeInstance.Module.HEAPU8, at = segments >>> 0;
                if (!Number.isInteger(count) || count <= 0 || count > MaxResidentTextureSegments ||
                    at % 4 || at > heap.length || count * 8 > heap.length - at) return -22;
                return decideAngleReadback(token, heap, new Uint32Array(heap.buffer, at, count * 2));
            },
            finishAngleReadback: (token, payload, length, direct) => {
                const heap = runtimeInstance.Module.HEAPU8, at = payload >>> 0, flag = direct >>> 0;
                if (!Number.isInteger(length) || length <= 0 || at > heap.length ||
                    length > heap.length - at || flag % 4 || flag > heap.length || 4 > heap.length - flag)
                    return -2147483648;
                return finishAngleReadback(token, heap.subarray(at, at + length),
                    new Int32Array(heap.buffer, flag, 1));
            },
            pollAngleResidentUpload,
            signalInterrupt,
            runSchedulerSlices,
            requestTimer,
            cancelTimer,
            pollInterrupt,
            waitForInterruptSync,
            controlStatus,
            controlTxWritable,
            publishTerminal,
            controlRxIntoMemory,
            controlTxFromMemory,
            derpRequestConnect,
            derpStatus,
            derpRevoke,
            resetTailnetTransport,
            publishTailnetResponse,
            derpCloseCode,
            derpRxIntoMemory,
            derpTxFromMemory,
            derpTxWritable,
            tunnelRxIntoMemory,
            tunnelTxFromMemory,
            tunnelTxWritable,
            tunnelStopRequested,
            waitForTunnelInterruptSync,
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
        const browser = exports.Podish.Browser.BrowserExports;
        const byteOffset = browser.ActivateSharedHostControl() >>> 0;
        const buffer = runtime.Module.HEAPU8.buffer;
        if (byteOffset % 4 || byteOffset + HOST_CONTROL_WORDS * 4 > buffer.byteLength)
            throw new Error('Native shared host controller lies outside CoreCLR linear memory');
        sharedHostControl = {buffer, byteOffset};
        const bootstrapFlags = interruptController?.consume() ?? 0;
        interruptController = attachInterruptController(sharedHostControl);
        if (bootstrapFlags) interruptController.signal(bootstrapFlags);
        return browser;
    })();

    return browserExportsPromise;
}

async function prepareAndroidGpuDisplay() {
    if (desktopGpuReady)
        return true;
    const target = desktopGpuTarget;
    desktopGpuTarget = null;
    desktopGpuReady = target != null && await prepareAngleWebGpuProbe(target.canvas, target.frameState);
    return desktopGpuReady;
}

async function invoke(method, args) {
    const browserExports = await getBrowserExports();
    if (method === 'PrepareAndroidWebGpu') {
        if (!args[0] && !browserExports.HasBundledAndroidWebGpuHal?.()) {
            desktopGpuTarget = null;
            return false;
        }
        try {
            return await prepareAndroidGpuDisplay();
        } catch (error) {
            console.warn('Android WebGPU display initialization failed', error);
            return false;
        }
    }
    if (method.startsWith('Start') && method.includes('Android')) {
        jitCompilerPromise ??= createJitCompiler(sharedHostControl).catch(error => {
            console.warn('Independent JIT compiler unavailable', error);
            return null;
        });
        globalThis.__podishJitCompiler = await jitCompilerPromise;
    }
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
        if (hardware && !await prepareAndroidGpuDisplay())
            throw new Error('Android WebGPU display initialization failed');
        if (config.dataVolumeId != null) {
            const token = await openDataVolume(config.dataVolumeId);
            try {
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
        if (!await prepareAndroidGpuDisplay())
            throw new Error('Android WebGPU display initialization failed');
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
        desktopGpuTarget = {canvas: message.canvas, frameState: message.frameState};
        desktopGpuReady = false;
        return;
    }
    if (message?.type === 'attach-desktop') {
        desktopFrameInFlight = new Int32Array(message.frameState);
        return;
    }
    if (message?.type === 'attach-derp') {
        derp = attachDerpStorage(message.storage);
        return;
    }
    if (message?.type === 'detach-derp') {
        derp = null;
        return;
    }
    if (message?.type === 'init-sab') {
        sidecarQueues = {
            input: attachQueue(message.inputBuffer, message.inputCapacity),
            output: attachQueue(message.outputBuffer, message.outputCapacity),
            log: attachQueue(message.logBuffer, message.logCapacity),
        }
        timerControl = attachTimerControl(message.timerControlBuffer)
        if (!sharedHostControl)
            interruptController = attachInterruptController(message.irqBuffer)
        else {
            const bootstrapFlags = attachInterruptController(message.irqBuffer).consume();
            if (bootstrapFlags) interruptController.signal(bootstrapFlags);
        }
        httpRpc = attachHttpRpcController(message.httpRpcBuffer)
        controlStream = attachControlStorage(message.controlStorage);
        liveDerp = attachDerpStorage(message.liveDerpStorage);
        if (message.tunnelIngressBuffer && message.tunnelEgressBuffer && message.tunnelControlBuffer) {
            tunnel = {
                ingress: attachTunnelRing(message.tunnelIngressBuffer),
                egress: attachTunnelRing(message.tunnelEgressBuffer),
                control: attachTunnelControl(message.tunnelControlBuffer),
            };
        }
        return
    }

    if (message?.type === 'run-session') {
        if (sessionRun) return;
        // Keep session lifecycle operations serialized across Worker yields.
        // RunCurrentSession delivers the terminal packet before returning.
        sessionRun = getBrowserExports().then(browser => browser.RunCurrentSession());
        try {
            await sessionRun;
        } catch (error) {
            self.postMessage({type: 'worker-fatal', error: String(error)});
        } finally {
            sessionRun = null;
        }
        return;
    }

    if (message?.type !== 'invoke')
        return;

    try {
        // SAB traffic, including Stop, remains available during a guest run.
        if (sessionRun) await sessionRun;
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
        self.postMessage({type: 'ready', sharedHostControl});
    })
    .catch(error => {
        self.postMessage({
            type: 'ready-error',
            error: error instanceof Error ? `${error.message}\n${error.stack ?? ''}` : String(error)
        });
    });
