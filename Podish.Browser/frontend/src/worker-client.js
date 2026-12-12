import {createControlStorage, attachControlStorage, createControlWebSocketTransport} from '../public/control-sab.mjs'
import {createDerpStorage, attachDerpStorage, createDerpWebSocketTransport} from '../public/derp-sab.mjs'
import {createTouchQueue} from './desktop-touch.js'
import {encodeExitPacket} from './exit-notice.js'
import {imageCacheOptions, PreparedImageCache} from './image-cache.js'
import {attachTunnelRing, attachTunnelControl, createTunnelRingStorage, createTunnelControlStorage} from '../public/tunnel-sab.mjs'
import {
    attachQueue,
    createQueueStorage,
    EVENT_CONTROL,
    EVENT_INPUT_BYTES,
    EVENT_OUTPUT_BYTES,
    EVENT_RESIZE,
    EVENT_TOUCH,
    EVENT_NAVIGATION,
    EVENT_TAILNET_REQUEST,
} from '../public/sab-ring.mjs'
import {
    attachInterruptController,
    createInterruptControllerStorage,
    IRQ_HTTP_RPC,
    IRQ_INPUT_READY,
    IRQ_LOG_READY,
    IRQ_OUTPUT_DRAINED,
    IRQ_OUTPUT_READY,
    IRQ_SCHEDULER_WAKE,
    IRQ_TIMER,
    IRQ_TIMER_CONTROL,
    IRQ_TUNNEL,
    IRQ_TUNNEL_OUTPUT,
    IRQ_DERP,
    IRQ_DERP_OUTPUT,
    IRQ_CONTROL,
    IRQ_CONTROL_OUTPUT,
} from '../public/interrupt-controller.mjs'
import {
    attachHttpRpcController,
    createHttpRpcStorage,
    HTTP_RPC_CHUNK_CAPACITY,
    HTTP_RPC_OPCODE_STREAM_GET,
    HTTP_RPC_RANGE_MODE_BOUNDED,
    HTTP_RPC_RANGE_MODE_NONE,
    HTTP_RPC_RANGE_MODE_OPEN_ENDED,
    HTTP_RPC_RESULT_INVALID_REQUEST,
    HTTP_RPC_RESULT_NETWORK_ERROR,
    HTTP_RPC_RESULT_TIMEOUT,
} from '../public/http-rpc-shared.mjs'

const encoder = new TextEncoder()
const decoder = new TextDecoder()
const INPUT_QUEUE_CAPACITY = 64 * 1024
const OUTPUT_QUEUE_CAPACITY = 1024 * 1024
const LOG_QUEUE_CAPACITY = 512 * 1024
const CONTROL_STOP_SESSION = 1
const CONTROL_SESSION_EXITED = 2
const liveTailnetRequests = new Set([
    'StartControlSession', 'PollControlSession', 'CopyControlNetmap', 'CopyControlError', 'CopyControlAuthUrl',
    'ContinueControlAuthorization', 'StopControlSession', 'PrepareLiveTailnetDataPlane',
    'PollTailnetRelay', 'StopTailnetDataPlane',
])
const EVENT_LOG_MESSAGE = 5
const LOG_FLAG_BEGIN = 1 << 0
const LOG_FLAG_END = 1 << 1
const TIMER_COMMAND_NONE = 0
const TIMER_COMMAND_ARM = 1
const TIMER_COMMAND_CANCEL = 2

function createTimerControlStorage() {
    return new SharedArrayBuffer(3 * 4)
}

function attachTimerControl(buffer) {
    const i32 = new Int32Array(buffer, 0, 3)
    return {
        buffer,
        readCommand() {
            return Atomics.exchange(i32, 0, TIMER_COMMAND_NONE)
        },
        readDelayMs() {
            return Atomics.load(i32, 1) | 0
        },
    }
}

export function createPodishWorkerClient() {
    const workerUrl = new URL('/podish-worker.mjs', globalThis.location?.href ?? 'http://localhost/')
    const pageSearch = globalThis.location?.search
    if (pageSearch) {
        const search = new URLSearchParams(pageSearch)
        const rawWasm = search.get('rawwasm')
        if (search.get('fuseProfile') === '1')
            workerUrl.searchParams.set('fuseProfile', '1')
        // Explicit diagnostics opt-in, only bounded local TCP metadata.
        if (search.get('networkProfile') === '1')
            workerUrl.searchParams.set('networkProfile', '1')
        // Page-level identity-delegation opt-in for this visitor's Android guest;
        // the worker turns it back into PODISH_ANDROID_STRICT_IDENTITY_CAPS. It
        // grants no host capability, and a query string is all it takes to set it.
        if (search.get('strictIdentityCaps') === '1')
            workerUrl.searchParams.set('strictIdentityCaps', '1')
        if (rawWasm === '1' || rawWasm === 'true')
            workerUrl.searchParams.set('rawwasm', rawWasm)
        if (search.has('uploadWaitUs')) workerUrl.searchParams.set('uploadWaitUs', search.get('uploadWaitUs'))
        if (search.get('uploadTrace') === '1') workerUrl.searchParams.set('uploadTrace', '1')
    }
    const worker = new Worker(workerUrl, {type: 'module'})
    let nextRequestId = 1
    const pending = new Map()
    const sabState = {
        input: attachQueue(createQueueStorage(INPUT_QUEUE_CAPACITY), INPUT_QUEUE_CAPACITY),
        output: attachQueue(createQueueStorage(OUTPUT_QUEUE_CAPACITY), OUTPUT_QUEUE_CAPACITY),
        log: attachQueue(createQueueStorage(LOG_QUEUE_CAPACITY), LOG_QUEUE_CAPACITY),
        timer: attachTimerControl(createTimerControlStorage()),
        irq: attachInterruptController(createInterruptControllerStorage()),
        httpRpc: attachHttpRpcController(createHttpRpcStorage()),
        tunnelIngress: attachTunnelRing(createTunnelRingStorage()),
        tunnelEgress: attachTunnelRing(createTunnelRingStorage()),
        tunnelControl: attachTunnelControl(createTunnelControlStorage()),
    }
    let onOutputCallback = null
    let onControlCallback = null
    let runtimePumpStarted = false
    let activeTimerId = null
    let pendingLogChunks = []
    let pendingLogBytes = 0
    const activeHttpStreams = new Map()
    const openingHttpRequests = new Map()
    const readingHttpRequests = new Set()
    let networkActivityCount = 0
    let imageCache = null
    const cacheOptions = imageCacheOptions()
    const cacheAbort = new AbortController()
    let onNetworkActivityChange = null
    let desktop = null
    let desktopFrameInFlight = null
    let desktopGpuFrameTimer = null
    let desktopHasFrame = false
    let terminated = false
    let derpProbe = null
    let controlSession = null
    let tailnetRelay = null
    let tunnelPump = null
    let guestTunnelActive = false
    let guestUsesLiveTailnet = false
    let onTailnetDisconnect = null
    const controlStorage = createControlStorage()
    const liveDerpStorage = createDerpStorage()
    let onFrameCallback = null
    let onErrorCallback = null
    let onLogCallback = null

    function updateNetworkActivity(delta) {
        networkActivityCount = Math.max(0, networkActivityCount + delta)
        onNetworkActivityChange?.(networkActivityCount > 0)
    }

    let rejectReady
    const ready = new Promise((resolve, reject) => {
        rejectReady = reject
        const onMessage = event => {
            const message = event.data
            if (message?.type === 'ready') {
                worker.removeEventListener('message', onMessage)
                try {
                    if (message.sharedHostControl) {
                        const bootstrapFlags = sabState.irq.consume()
                        sabState.irq = attachInterruptController(message.sharedHostControl)
                        if (bootstrapFlags) sabState.irq.signal(bootstrapFlags)
                    }
                    resolve()
                } catch (error) { reject(error) }
            } else if (message?.type === 'ready-error') {
                worker.removeEventListener('message', onMessage)
                reject(new Error(message.error ?? 'Worker failed to initialize.'))
            }
        }
        worker.addEventListener('message', onMessage)
        worker.addEventListener('error', event => reject(event.error ?? new Error(event.message)))
    })

    worker.addEventListener('error', event => {
        if (terminated) return
        const error = event.error ?? new Error(event.message || 'Worker failed.')
        for (const entry of pending.values()) entry.reject(error)
        pending.clear()
        onErrorCallback?.(error)
    })

    worker.postMessage({
        type: 'init-sab',
        inputBuffer: sabState.input.buffer,
        outputBuffer: sabState.output.buffer,
        logBuffer: sabState.log.buffer,
        timerControlBuffer: sabState.timer.buffer,
        irqBuffer: sabState.irq.buffer,
        httpRpcBuffer: sabState.httpRpc.buffer,
        tunnelIngressBuffer: sabState.tunnelIngress.buffer,
        tunnelEgressBuffer: sabState.tunnelEgress.buffer,
        tunnelControlBuffer: sabState.tunnelControl.buffer,
        inputCapacity: INPUT_QUEUE_CAPACITY,
        outputCapacity: OUTPUT_QUEUE_CAPACITY,
        logCapacity: LOG_QUEUE_CAPACITY,
        controlStorage,
        liveDerpStorage,
    })

    async function readStreamChunk(streamState, requestedLength) {
        const chunkLength = Math.max(1, Math.min(requestedLength || 1, HTTP_RPC_CHUNK_CAPACITY))

        if (streamState.remainingBytes === 0)
            return null

        while (true) {
            if (streamState.pendingChunk) {
                if (streamState.skipBytesRemaining > 0n) {
                    const pendingRemaining = streamState.pendingChunk.length - streamState.pendingOffset
                    const bytesToSkip = Number(streamState.skipBytesRemaining > BigInt(pendingRemaining)
                        ? BigInt(pendingRemaining)
                        : streamState.skipBytesRemaining)
                    streamState.pendingOffset += bytesToSkip
                    streamState.skipBytesRemaining -= BigInt(bytesToSkip)
                    if (streamState.pendingOffset >= streamState.pendingChunk.length) {
                        streamState.pendingChunk = null
                        streamState.pendingOffset = 0
                        continue
                    }
                }

            const remaining = streamState.pendingChunk.length - streamState.pendingOffset
            const toCopy = Math.min(
                chunkLength,
                remaining,
                streamState.remainingBytes >= 0 ? streamState.remainingBytes : remaining,
            )
            const payload = streamState.pendingChunk.subarray(
                streamState.pendingOffset,
                streamState.pendingOffset + toCopy,
            ).slice()
            streamState.pendingOffset += toCopy
            if (streamState.remainingBytes >= 0)
                streamState.remainingBytes -= toCopy
            if (streamState.pendingOffset >= streamState.pendingChunk.length) {
                streamState.pendingChunk = null
                streamState.pendingOffset = 0
            }
            return payload
            }

            let timeoutId = null
            try {
                const readPromise = streamState.reader.read()
                const result = streamState.timeoutMs >= 0
                    ? await Promise.race([
                        readPromise,
                        new Promise((_, reject) => {
                            timeoutId = globalThis.setTimeout(() => reject(new Error('timeout')), streamState.timeoutMs)
                        }),
                    ])
                    : await readPromise

                if (result.done)
                    return null

                let value = result.value instanceof Uint8Array ? result.value : new Uint8Array(result.value)
                if (streamState.skipBytesRemaining > 0n) {
                    const bytesToSkip = Number(streamState.skipBytesRemaining > BigInt(value.length)
                        ? BigInt(value.length)
                        : streamState.skipBytesRemaining)
                    streamState.skipBytesRemaining -= BigInt(bytesToSkip)
                    if (bytesToSkip >= value.length) {
                        continue
                    }
                    value = value.subarray(bytesToSkip)
                }

                const allowedLength = streamState.remainingBytes >= 0
                    ? Math.min(value.length, streamState.remainingBytes)
                    : value.length
                const limitedValue = allowedLength === value.length ? value : value.subarray(0, allowedLength)
                if (limitedValue.length <= chunkLength) {
                    if (streamState.remainingBytes >= 0)
                        streamState.remainingBytes -= limitedValue.length
                    return limitedValue
                }

                streamState.pendingChunk = limitedValue
                streamState.pendingOffset = chunkLength
                if (streamState.remainingBytes >= 0)
                    streamState.remainingBytes -= chunkLength
                return limitedValue.subarray(0, chunkLength).slice()
            } finally {
                if (timeoutId !== null)
                    globalThis.clearTimeout(timeoutId)
            }
        }
    }

    async function disposeHttpStream(requestId) {
        const streamState = activeHttpStreams.get(requestId)
        if (!streamState)
            return
        activeHttpStreams.delete(requestId)
        try {
            await streamState.reader.cancel()
        } catch {
            // The producer may already have closed the stream.
        }
    }

    async function openHttpStream(slotId, request) {
        const controller = new AbortController()
        openingHttpRequests.set(request.requestId, controller)
        updateNetworkActivity(1)
        let timeoutId = null
        try {
            const url = decoder.decode(request.urlBytes)
            const rangeStart = (BigInt(request.rangeStartHigh) << 32n) | BigInt(request.rangeStartLow)
            let headers
            if (request.rangeMode === HTTP_RPC_RANGE_MODE_OPEN_ENDED) {
                headers = {Range: 'bytes=' + rangeStart + '-'}
            } else if (request.rangeMode === HTTP_RPC_RANGE_MODE_BOUNDED) {
                const rangeEnd = rangeStart + BigInt(Math.max(0, request.rangeLength) - 1)
                headers = {Range: 'bytes=' + rangeStart + '-' + rangeEnd}
            }

            if (request.timeoutMs >= 0)
                timeoutId = globalThis.setTimeout(() => controller.abort(), request.timeoutMs)
            const cachedResponse = imageCache
                ? await imageCache.response(new URL(url, globalThis.location.href).href,
                    request.rangeMode !== HTTP_RPC_RANGE_MODE_NONE
                        ? {start: Number(rangeStart), length: request.rangeLength, signal: controller.signal}
                        : {signal: controller.signal})
                : null
            const response = cachedResponse ?? await fetch(url, {headers, signal: controller.signal})
            if (!response.ok || !response.body) {
                void response.body?.cancel().catch(() => {})
                sabState.httpRpc.completeFailure(slotId, request.requestId, -response.status)
                sabState.irq.signal(IRQ_HTTP_RPC)
                return
            }
            if (terminated || sabState.httpRpc.findSlotByRequestId(request.requestId) < 0) {
                void response.body.cancel().catch(() => {})
                return
            }

            const skipBytesRemaining = request.rangeMode !== HTTP_RPC_RANGE_MODE_NONE && response.status === 200
                ? rangeStart
                : 0n
            activeHttpStreams.set(request.requestId, {
                reader: response.body.getReader(),
                pendingChunk: null,
                pendingOffset: 0,
                skipBytesRemaining,
                remainingBytes: request.rangeMode === HTTP_RPC_RANGE_MODE_BOUNDED ? request.rangeLength : -1,
                timeoutMs: request.timeoutMs,
            })
            if (skipBytesRemaining > 0n)
                console.warn('[http-rpc/worker] range-fallback requestId=%s url=%s skipBytes=%s',
                    request.requestId, url, skipBytesRemaining.toString())
            sabState.httpRpc.markStarted(slotId, request.requestId, response.status | 0)
            sabState.irq.signal(IRQ_HTTP_RPC)
        } catch (error) {
            const result = error?.name === 'AbortError' || error?.message === 'timeout'
                ? HTTP_RPC_RESULT_TIMEOUT
                : HTTP_RPC_RESULT_NETWORK_ERROR
            sabState.httpRpc.completeFailure(slotId, request.requestId, result)
            sabState.irq.signal(IRQ_HTTP_RPC)
        } finally {
            if (timeoutId !== null)
                globalThis.clearTimeout(timeoutId)
            openingHttpRequests.delete(request.requestId)
            updateNetworkActivity(-1)
        }
    }

    async function serviceHttpRead(slotId, request, stream) {
        readingHttpRequests.add(request.requestId)
        try {
            const payload = await readStreamChunk(stream, request.requestedLength)
            if (payload === null) {
                void disposeHttpStream(request.requestId)
                sabState.httpRpc.markEof(slotId, request.requestId)
            } else {
                sabState.httpRpc.writeChunk(slotId, request.requestId, payload)
            }
        } catch (error) {
            void disposeHttpStream(request.requestId)
            const result = error?.name === 'AbortError' || error?.message === 'timeout'
                ? HTTP_RPC_RESULT_TIMEOUT
                : HTTP_RPC_RESULT_NETWORK_ERROR
            sabState.httpRpc.completeFailure(slotId, request.requestId, result)
        } finally {
            readingHttpRequests.delete(request.requestId)
            sabState.irq.signal(IRQ_HTTP_RPC)
        }
    }

    function processHttpRpcKick() {
        if (sabState.httpRpc.reclaimClosedRequests())
            sabState.irq.signal(IRQ_HTTP_RPC)
        for (const [requestId, controller] of openingHttpRequests) {
            if (sabState.httpRpc.findSlotByRequestId(requestId) < 0)
                controller.abort()
        }
        for (const requestId of activeHttpStreams.keys()) {
            if (sabState.httpRpc.findSlotByRequestId(requestId) < 0)
                void disposeHttpStream(requestId)
        }

        for (let slotId = 0; slotId < sabState.httpRpc.slotCount; slotId += 1) {
            const opening = sabState.httpRpc.readBeginRequest(slotId)
            if (opening && opening.opcode === HTTP_RPC_OPCODE_STREAM_GET
                && !openingHttpRequests.has(opening.requestId) && !activeHttpStreams.has(opening.requestId)) {
                void openHttpStream(slotId, opening)
                continue
            }

            const request = sabState.httpRpc.readPendingChunkRequest(slotId)
            if (!request || openingHttpRequests.has(request.requestId) || readingHttpRequests.has(request.requestId))
                continue
            const stream = activeHttpStreams.get(request.requestId)
            if (stream) {
                void serviceHttpRead(slotId, request, stream)
            } else {
                sabState.httpRpc.completeFailure(slotId, request.requestId, HTTP_RPC_RESULT_INVALID_REQUEST)
                sabState.irq.signal(IRQ_HTTP_RPC)
            }
        }
    }

    function emitBrowserLog(payload) {
        if (!payload?.length)
            return

        const flags = payload[0] | 0
        const chunk = payload.length > 1 ? payload.subarray(1) : new Uint8Array(0)

        if (flags & LOG_FLAG_BEGIN) {
            pendingLogChunks = []
            pendingLogBytes = 0
        }

        if (chunk.length > 0) {
            pendingLogChunks.push(chunk.slice())
            pendingLogBytes += chunk.length
        }

        if ((flags & LOG_FLAG_END) === 0)
            return

        if (pendingLogBytes === 0) {
            pendingLogChunks = []
            return
        }

        const merged = new Uint8Array(pendingLogBytes)
        let offset = 0
        for (const part of pendingLogChunks) {
            merged.set(part, offset)
            offset += part.length
        }
        pendingLogChunks = []
        pendingLogBytes = 0

        const level = merged[0] | 0
        const text = merged.length > 1 ? decoder.decode(merged.subarray(1)) : ''
        onLogCallback?.(level, text)
        switch (level) {
            case 0:
            case 1:
                console.debug(text)
                break
            case 2:
                console.info(text)
                break
            case 3:
                console.warn(text)
                break
            case 4:
            case 5:
                console.error(text)
                break
            default:
                console.log(text)
                break
        }
    }

    function drainOutputQueue() {
        let drainedAny = false
        while (true) {
            const packet = sabState.output.tryReadPacket()
            if (!packet)
                break
            // Control packets free ring capacity just like output bytes.
            drainedAny = true
            if (packet.eventType !== EVENT_OUTPUT_BYTES) {
                if (packet.eventType === EVENT_CONTROL) {
                    if (packet.payload[0] === CONTROL_SESSION_EXITED) finishGuestRun()
                    onControlCallback?.(packet.payload)
                }
                continue
            }
            onOutputCallback?.(0, packet.payload)
        }
        if (drainedAny)
            sabState.irq.signal(IRQ_OUTPUT_DRAINED)
    }

    function drainLogQueue() {
        while (true) {
            const packet = sabState.log.tryReadPacket()
            if (!packet)
                break
            if (packet.eventType === EVENT_LOG_MESSAGE)
                emitBrowserLog(packet.payload)
        }
    }

    function handleTimerControl() {
        const command = sabState.timer.readCommand()
        if (command === TIMER_COMMAND_NONE)
            return
        if (command === TIMER_COMMAND_CANCEL) {
            if (activeTimerId !== null) {
                globalThis.clearTimeout(activeTimerId)
                activeTimerId = null
            }
            return
        }
        if (command === TIMER_COMMAND_ARM) {
            if (activeTimerId !== null)
                globalThis.clearTimeout(activeTimerId)
            const delayMs = Math.max(0, sabState.timer.readDelayMs())
            activeTimerId = globalThis.setTimeout(() => {
                activeTimerId = null
                sabState.irq.signal(IRQ_TIMER)
            }, delayMs)
        }
    }

    function ensureRuntimePump() {
        if (runtimePumpStarted)
            return

        runtimePumpStarted = true
        void (async () => {
            // Never park on the bootstrap SAB: the real worker relocates
            // the IRQ words into its shared native linear memory at ready.
            try { await ready } catch { return }
            const runtimeMask = IRQ_OUTPUT_READY | IRQ_LOG_READY | IRQ_TIMER_CONTROL
            while (!terminated) {
                const flags = await sabState.irq.wait(runtimeMask)
                if (terminated) break
                if (!flags)
                    continue
                if (flags & IRQ_OUTPUT_READY)
                    drainOutputQueue()
                if (flags & IRQ_LOG_READY)
                    drainLogQueue()
                if (flags & IRQ_TIMER_CONTROL)
                    handleTimerControl()
            }
        })()
    }

    function writeInput(bytes) {
        const written = sabState.input.tryWritePacketLossy(EVENT_INPUT_BYTES, bytes)
        if (written > 0)
            sabState.irq.signal(IRQ_INPUT_READY)
        return Promise.resolve(written)
    }

    const touchQueue = createTouchQueue(({x, y, pressed}) => {
        const payload = new Uint8Array(5)
        const view = new DataView(payload.buffer)
        view.setUint16(0, x, true)
        view.setUint16(2, y, true)
        payload[4] = pressed ? 1 : 0
        const written = sabState.input.tryWritePacketLossy(EVENT_TOUCH, payload)
        if (written > 0) sabState.irq.signal(IRQ_INPUT_READY)
        return written > 0
    })

    function writeTouch(x, y, pressed) {
        touchQueue.push(x, y, pressed)
    }

    function writeNavigation(key) {
        if (![158, 172, 580].includes(key) || terminated) return false
        const payload = new Uint8Array(2)
        new DataView(payload.buffer).setUint16(0, key, true)
        const written = sabState.input.tryWritePacketLossy(EVENT_NAVIGATION, payload)
        if (written > 0) sabState.irq.signal(IRQ_INPUT_READY)
        return written > 0
    }

    function writeResize(rows, cols) {
        const payload = new Uint8Array(4)
        const view = new DataView(payload.buffer)
        view.setUint16(0, rows, true)
        view.setUint16(2, cols, true)
        const written = sabState.input.tryWritePacketLossy(EVENT_RESIZE, payload)
        if (written > 0)
            sabState.irq.signal(IRQ_INPUT_READY)
        return Promise.resolve(written)
    }

    function writeControl(payload) {
        const written = sabState.input.tryWritePacketLossy(EVENT_CONTROL, payload)
        if (written > 0)
            sabState.irq.signal(IRQ_INPUT_READY)
        return Promise.resolve(written)
    }

    function stopSession() {
        return writeControl(Uint8Array.of(CONTROL_STOP_SESSION))
    }

    function signalSchedulerWake() {
        sabState.irq.signal(IRQ_SCHEDULER_WAKE)
    }

    function finishGuestRun() {
        guestTunnelActive = false
        if (tailnetRelay?.timer) clearInterval(tailnetRelay.timer)
        for (const [id, request] of pending) {
            if (!request.inGuest) continue
            pending.delete(id)
            request.reject(new Error('Guest exited during Tailnet request.'))
        }
    }

    function wakeTailnetPeriodically(relay) {
        relay.timer ??= setInterval(() =>
            sabState.irq.signal(IRQ_DERP | (relay.live ? IRQ_CONTROL : 0)), 1000)
    }

    function startRunLoop() {
        const liveControl = tailnetRelay?.live && tailnetRelay.control === controlSession?.api &&
            !controlSession.stopping && !controlSession.inFlight
        if (((controlSession || tailnetRelay?.live) && !liveControl) || derpProbe || tunnelPump || guestTunnelActive)
            throw new Error('Worker already has an active run loop or its live control session ended.')
        resetTunnel()
        if (tailnetRelay && !tailnetRelay.ready) throw new Error("Tailnet relay not ready.")
        if (tailnetRelay) wakeTailnetPeriodically(tailnetRelay)
        guestTunnelActive = true
        worker.postMessage({type: 'run-session'})
    }

    worker.addEventListener('message', event => {
        if (terminated) return
        const message = event.data
        if (message?.type === 'derp-connect') {
            derpProbe?.connect()
            return
        }
        if (message?.type === 'derp-revoked') {
            const relay = tailnetRelay
            if (relay?.live && guestTunnelActive && relay.ready && !relay.stopPromise) {
                void stopTailnetRelay().catch(() => {}).then(() => {
                    if (guestTunnelActive && !terminated) onTailnetDisconnect?.()
                })
            }
            return
        }
        if (message?.type === 'http-rpc-kick') {
            processHttpRpcKick()
            return
        }
        if (message?.type === 'desktop-frame') {
            try {
                const {width, height, pixels} = message
                if (desktop.canvas.width !== width || desktop.canvas.height !== height) {
                    desktop.canvas.width = width
                    desktop.canvas.height = height
                }
                desktop.putImageData(new ImageData(pixels, width, height), 0, 0)
                if (!desktopHasFrame) {
                    console.info(`[podish/android] first Wayland shm frame ${width}x${height}`)
                    desktopHasFrame = true
                    onFrameCallback?.({width, height})
                }
            } finally {
                Atomics.store(desktopFrameInFlight, 0, 0)
            }
            return
        }
        if (message?.type === 'desktop-clear') {
            desktop.clearRect(0, 0, desktop.canvas.width, desktop.canvas.height)
            return
        }
        if (message?.type === 'terminal') {
            // The worker could not put the terminal packet through the ring; the
            // explicit take path hands it over exactly once.
            const {code, storageStatus, storageMessage} = message.terminal
            finishGuestRun()
            onControlCallback?.(encodeExitPacket({code, storageStatus, storageMessage}))
            return
        }
        if (message?.type === 'worker-fatal') {
            const error = new Error(message.error ?? 'Exclusive Wasm owner failed.')
            for (const entry of pending.values()) entry.reject(error)
            pending.clear()
            onErrorCallback?.(error)
            return
        }
        if (message?.type === 'terminal-error') {
            console.error('[podish] terminal handoff failed:', message.error)
            return
        }
        if (message?.type !== 'response') return
        const entry = pending.get(message.id)
        if (!entry) return
        pending.delete(message.id)
        if (message.ok) entry.resolve(message.result)
        else entry.reject(new Error(message.error ?? 'Worker invocation failed.'))
    })

    async function prepareImageCache(imageUrl) {
        if (cacheOptions.mode === 'off') return
        updateNetworkActivity(1)
        try {
            imageCache?.dispose()
            imageCache = await PreparedImageCache.prepare(imageUrl, {
                ...cacheOptions, signal: cacheAbort.signal,
            })
            if (!imageCache) {
                if (cacheOptions.mode === 'preload')
                    throw new Error('Image predownload requires a prepared image-cache.json sidecar.')
                return
            }
            if (cacheOptions.mode === 'preload') {
                let previousMiB = -1
                const result = await imageCache.preload({onProgress: ({completedBytes, totalBytes}) => {
                    const mib = Math.floor(completedBytes / (1024 * 1024))
                    if (mib !== previousMiB || completedBytes === totalBytes) {
                        previousMiB = mib
                        console.info(`[podish/image-cache] predownload ${completedBytes}/${totalBytes} bytes`)
                    }
                }})
                console.info('[podish/image-cache] predownload verified', result)
            }
        } finally {
            updateNetworkActivity(-1)
        }
    }

    async function invoke(method, args = [], transfer = []) {
        await ready
        if (['StartStoredImageShell', 'StartPersistentStoredImageShell', 'StartAndroidDesktop', 'StartAndroidDesktopWithAngleWebGpuProbe',
            'StartAndroidDesktopWithWebGpu', 'StartAndroidDevice', 'StartAndroidDeviceWithWebGpu'].includes(method))
            await prepareImageCache(args[0])
        if (terminated) throw new Error('Session stopped.')
        if (guestTunnelActive && liveTailnetRequests.has(method))
            return invokeGuestTailnet(method, args)
        return new Promise((resolve, reject) => {
            const id = nextRequestId++
            pending.set(id, {resolve, reject})
            worker.postMessage({type: 'invoke', id, method, args}, transfer)
        })
    }

    async function invokeGuestTailnet(method, args) {
        const id = nextRequestId++
        const json = encoder.encode(JSON.stringify([method, args]))
        const payload = new Uint8Array(4 + json.length)
        new DataView(payload.buffer).setInt32(0, id, true)
        payload.set(json, 4)
        if (payload.length > 16 * 1024) throw new Error('Tailnet request is too large.')

        // A paste can temporarily fill the input ring. Wait for the owner to
        // drain it before sending the request, especially during disconnect.
        while (!terminated && guestTunnelActive) {
            if (sabState.input.tryWritePacketLossy(EVENT_TAILNET_REQUEST, payload) > 0) {
                const response = new Promise((resolve, reject) => {
                    pending.set(id, {resolve, reject, inGuest: true})
                })
                sabState.irq.signal(IRQ_INPUT_READY)
                return response
            }
            await new Promise(resolve => setTimeout(resolve, 10))
        }
        throw new Error('Guest exited during Tailnet request.')
    }

    // Standalone tunnel pump, not concurrent with a running guest session.
    function resetTunnel() {
        sabState.tunnelIngress.reset()
        sabState.tunnelEgress.reset()
        sabState.tunnelControl.reset()
        sabState.irq.take(IRQ_TUNNEL | IRQ_TUNNEL_OUTPUT)
    }
    function startTunnelPump(seedEcho = false) {
        if (terminated || tailnetRelay || controlSession || derpProbe || tunnelPump || guestTunnelActive) throw new Error('Tunnel pump is already running or session stopped.')
        resetTunnel()
        tunnelPump = invoke('RunTunnelPump', [seedEcho]).finally(() => { tunnelPump = null })
        return tunnelPump
    }

    function stopTunnelPump() {
        if (!tunnelPump) return
        sabState.tunnelControl.requestStop()
        sabState.irq.signal(IRQ_TUNNEL)
    }

    function writeTunnelPacket(packet) {
        if (tailnetRelay || guestUsesLiveTailnet || (!tunnelPump && !guestTunnelActive) || sabState.tunnelControl.stopped()) return -3
        const written = sabState.tunnelIngress.tryWrite(packet)
        if (written > 0) sabState.irq.signal(IRQ_TUNNEL)
        return written
    }

    function readTunnelPacket() {
        if (tailnetRelay || guestUsesLiveTailnet) return null
        const packet = sabState.tunnelEgress.tryRead()
        if (packet) sabState.irq.signal(IRQ_TUNNEL) // freed egress capacity
        return packet
    }

    async function waitForTunnelOutput(timeoutMs = 5000) {
        // Only the page consumes this direction of the IRQ.
        if (sabState.tunnelEgress.stats().queued) return true
        return !!(await sabState.irq.wait(IRQ_TUNNEL_OUTPUT, timeoutMs))
    }

    function tunnelStats() {
        return {
            ingress: sabState.tunnelIngress.stats(),
            egress: sabState.tunnelEgress.stats(),
            ...sabState.tunnelControl.stats(),
        }
    }

    // Explicit standalone probe. The unauthenticated public path stops at
    // ServerKey; the synthetic Ping/Pong mode is limited to loopback.
    function runDerpProbe(rawUrl, simulation = false, timeoutMs = 10000) {
        return runDerpTransport(rawUrl, simulation, timeoutMs, false)
    }

    function runDerpSessionProbe(rawUrl, timeoutMs = 90000) {
        return runDerpTransport(rawUrl, false, timeoutMs, true)
    }

    async function runDerpTransport(rawUrl, simulation, timeoutMs, session) {
        if (terminated || tailnetRelay || controlSession || derpProbe || tunnelPump || guestTunnelActive)
            throw new Error('Worker already has an active run loop.')
        const url = new URL(rawUrl)
        const loopback = ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname)
        if (url.username || url.password || url.hash || url.pathname !== '/derp' ||
            (url.protocol !== 'wss:' && !(loopback && url.protocol === 'ws:')) ||
            (simulation && !loopback))
            throw new Error('DERP probe requires wss://host/derp or a loopback simulator.')
        if (!Number.isInteger(timeoutMs) || timeoutMs < 100 || timeoutMs > (session ? 180000 : 60000))
            throw new Error('Invalid DERP probe timeout.')
        const storage = createDerpStorage()
        const transport = createDerpWebSocketTransport(url.href, attachDerpStorage(storage), sabState.irq)
        derpProbe = transport
        try {
            await ready
            if (terminated) throw new Error('Session stopped.')
            sabState.irq.take(IRQ_DERP | IRQ_DERP_OUTPUT)
            worker.postMessage({type: 'attach-derp', storage})
            const result = session
                ? await invoke('RunDerpSessionProbe', [timeoutMs])
                : await invoke('RunDerpTransportProbe', [simulation, timeoutMs])
            return {result, ...transport.stats()}
        } finally {
            await transport.stop()
            if (!terminated) worker.postMessage({type: 'detach-derp'})
            derpProbe = null
        }
    }

    // Explicit owner-worker session. Identity export is separate and opt-in;
    // normal status, stats and netmap never contain credentials.
    async function startControlSession({url: rawUrl, controlPublic, hostname = 'podish-browser', authKey = '', privateIdentity = ''}) {
        if (terminated || tailnetRelay || controlSession || derpProbe || tunnelPump)
            throw new Error('Worker already has an active network operation.')
        const url = new URL(rawUrl)
        if (url.protocol !== 'wss:' || url.pathname !== '/ts2021' || url.username || url.password || url.hash || url.search)
            throw new Error('Control requires wss://host/ts2021 without credentials or query.')
        if (!/^mkey:[a-f0-9]{64}$/i.test(controlPublic) || !/^(?:[a-f0-9]{128})?$/i.test(privateIdentity) ||
            typeof authKey !== 'string' || authKey.length > 4096 || typeof hostname !== 'string' || !hostname || hostname.length > 253)
            throw new Error('Invalid control configuration.')
        const sidecar = attachControlStorage(controlStorage)
        const session = {transport: null, stopping: false, inFlight: null, stopPromise: null,
            state: 'Connecting', relayOwned: false}
        controlSession = session
        try {
            await ready
            if (terminated) throw new Error('Session stopped.')
            sabState.irq.take(IRQ_CONTROL | IRQ_CONTROL_OUTPUT)
            const started = await invoke('StartControlSession', [url.host, hostname, controlPublic.slice(5), authKey, privateIdentity])
            // No credential in the query, only the authenticated Noise initiation.
            authKey = privateIdentity = ''
            if (!/^[a-f0-9]{202}:[a-f0-9]{128}$/i.test(started))
                throw new Error('Control initialization failed.')
            const [init, publics] = started.split(':')
            const binary = Uint8Array.from(init.match(/../g), hex => parseInt(hex, 16))
            url.searchParams.set('X-Tailscale-Handshake', btoa(String.fromCharCode(...binary)))
            const transport = createControlWebSocketTransport(url.href, sidecar, sabState.irq)
            session.transport = transport
            transport.connect()
            const states = ['Idle', 'Connecting', 'AuthNeeded', 'Registered', 'Netmap', 'Unauthorized', 'ProtocolError', 'Disconnected', 'MapChanged']
            function ensureRunning() {
                if (terminated || session.stopping || controlSession !== session)
                    throw new Error('Control session stopped.')
            }
            function call(operation) {
                ensureRunning()
                if (session.relayOwned) throw new Error('The live relay owns the control stream.')
                if (session.inFlight) throw new Error('Concurrent control operation.')
                const task = Promise.resolve().then(operation)
                session.inFlight = task
                return task.finally(() => { if (session.inFlight === task) session.inFlight = null })
            }
            function poll(waitMs = 250) {
                if (!Number.isInteger(waitMs) || waitMs < 0 || waitMs > 250)
                    throw new Error('Invalid control poll.')
                return call(async () => {
                    const code = await invoke('PollControlSession', [waitMs])
                    if (guestTunnelActive && code === 0 && waitMs)
                        await new Promise(resolve => setTimeout(resolve, Math.min(waitMs, 50)))
                    const state = states[code] ?? 'ProtocolError'
                    if (state !== 'Idle') session.state = state
                    if (code < 0) transport.disconnect()
                    const reason = code < 0 ? 'Control worker I/O error' :
                        code === 2 || code >= 5 ? await invoke('CopyControlError') : ''
                    return {state, reason, ...transport.stats()}
                })
            }
            const api = {
                machinePublic: 'mkey:' + publics.slice(0, 64).toLowerCase(),
                nodePublic: 'nodekey:' + publics.slice(64).toLowerCase(),
                poll,
                netmap() {
                    return call(async () => {
                        const text = await invoke('CopyControlNetmap')
                        return text ? JSON.parse(text) : null
                    })
                },
                exportPrivateIdentity() {
                    return call(() => invoke('ExportControlPrivateIdentity'))
                },
                authUrl() {
                    return call(() => invoke('CopyControlAuthUrl'))
                },
                continueAuthorization() {
                    return call(async () => {
                        if (session.state !== 'AuthNeeded')
                            throw new Error('Control session is not awaiting authorization.')
                        if (!await invoke('ContinueControlAuthorization'))
                            throw new Error('Control authorization could not be resumed.')
                        session.state = 'Authorizing'
                    })
                },
                disconnect() { transport.disconnect() },
                stats: transport.stats,
                stop() {
                    if (session.stopPromise) return session.stopPromise
                    session.stopping = true
                    session.stopPromise = (async () => {
                        try {
                            await transport.stop()
                            await session.inFlight?.catch(() => {})
                            if (!terminated) await invoke('StopControlSession')
                        } finally {
                            if (controlSession === session) controlSession = null
                        }
                    })()
                    return session.stopPromise
                },
            }
            session.api = api
            return api
        } catch {
            await session.transport?.stop()
            if (!terminated) {
                try { await invoke('StopControlSession') } catch { /* failed initialization already closed the control session */ }
            }
            if (controlSession === session) controlSession = null
            throw new Error('Control initialization failed.')
        }
    }

    // Explicit handoff: snapshot/keys remain inside Rust; select the DERP
    // endpoint from the authenticated netmap. No guest route mutation.
    function startTailnetRelay(control, region, exitNodeKey = null) {
        return startTailnetRelayCore(control, region, exitNodeKey, false)
    }

    function startLiveTailnetRelay(control, region, exitNodeKey = null) {
        return startTailnetRelayCore(control, region, exitNodeKey, true)
    }

    async function startTailnetRelayCore(control, region, exitNodeKey, live) {
        if (terminated || !controlSession || controlSession.api !== control || controlSession.inFlight ||
            controlSession.stopping || controlSession.relayOwned || tailnetRelay || derpProbe || tunnelPump || (!live && guestTunnelActive))
            throw new Error('Tailnet relay requires an idle registered control session.')
        const owner = controlSession
        const map = await control.netmap()
        const relayNode = map?.DERPMap?.find(r => r.RegionID === region)?.Nodes?.[0]
        const port = live && (relayNode?.DERPPort === 0 || relayNode?.DERPPort == null) ? 443 : relayNode?.DERPPort
        if (!relayNode || map.Stale || !Number.isInteger(port) || port < 1 ||
            port > 65535 || typeof relayNode.HostName !== 'string')
            throw new Error('No fresh authenticated DERP region.')
        const url = new URL('wss://' + relayNode.HostName + ':' + port + '/derp')
        if (url.username || url.password || url.hash || url.search || url.pathname !== '/derp')
            throw new Error('Invalid DERP endpoint.')
        if (exitNodeKey !== null) {
            if (typeof exitNodeKey !== 'string' || !/^nodekey:[a-f0-9]{64}$/.test(exitNodeKey))
                throw new Error('Exit node selection requires a node public key.')
            const peer = map.Peers?.find(p => p.Key === exitNodeKey)
            if (!peer?.ExitNodeOption || peer.Online !== true || !peer.AllowedIPs?.includes('0.0.0.0/0'))
                throw new Error('Selected exit node is not an approved online IPv4 candidate.')
        }
        if (!live && !await invoke('QualificationToolsEnabled', []))
            throw new Error('This Browser runtime does not include the selected Tailnet relay.')
        if (terminated || controlSession !== owner || owner.inFlight || owner.stopping || tailnetRelay)
            throw new Error('Tailnet control session changed.')
        if (live) owner.relayOwned = true
        const relay = {transport: null, ready: false, timer: null, live,
            control: live ? control : null, stopPromise: null}
        tailnetRelay = relay
        try {
            const prepared = live
                ? await invoke('PrepareLiveTailnetDataPlane', [region, exitNodeKey ?? ''])
                : exitNodeKey === null
                    ? await invoke('PrepareTailnetDataPlane', [region])
                    : await invoke('PrepareTailnetExitDataPlane', [region, exitNodeKey])
            if (!prepared) throw new Error(live ?
                'Live Tailnet policy, peer or exit selection is unsupported or stale.' :
                'Tailnet snapshot or exit selection rejected.')
            if (!live) await control.stop()
            const storage = live ? liveDerpStorage : createDerpStorage()
            sabState.irq.take(IRQ_DERP | IRQ_DERP_OUTPUT)
            if (live) guestUsesLiveTailnet = true
            else worker.postMessage({type: 'attach-derp', storage})
            relay.transport = createDerpWebSocketTransport(url.href, attachDerpStorage(storage), sabState.irq)
            relay.transport.connect()
            const started = performance.now()
            let stats
            do {
                stats = JSON.parse(await invoke('PollTailnetRelay', [250]))
                if (stats.error) throw new Error('Authenticated DERP session failed: ' + stats.error)
                if (stats.ready) break
                if (guestTunnelActive) await new Promise(resolve => setTimeout(resolve, 50))
            } while (performance.now() - started < 15000)
            if (!stats.ready) throw new Error('Authenticated DERP session timeout.')
            if (tailnetRelay !== relay || relay.stopPromise)
                throw new Error('Tailnet relay stopped.')
            relay.ready = true
            if (guestTunnelActive) wakeTailnetPeriodically(relay)
            return {...stats, elapsedMs: performance.now()-started, transport: relay.transport.stats()}
        } catch (e) {
            await stopTailnetRelay()
            throw e
        }
    }

    async function stopTailnetRelay() {
        if (!tailnetRelay) return
        if (guestTunnelActive && !tailnetRelay.live) throw new Error('Stop the guest before releasing its snapshot relay.')
        const relay = tailnetRelay
        relay.stopPromise ??= (async () => {
            if (relay.timer) clearInterval(relay.timer)
            relay.ready = false
            try {
                await relay.transport?.stop()
                if (!terminated) await invoke('StopTailnetDataPlane')
            } finally {
                if (!terminated && !relay.live) worker.postMessage({type: 'detach-derp'})
                try { await relay.control?.stop() }
                finally { if (tailnetRelay === relay) tailnetRelay = null }
            }
        })()
        return relay.stopPromise
    }

    async function importDataVolumeFile(volumeId, quotaBytes, file) {
        if (!(file instanceof File)) throw new Error('Select a file to upload')
        const root = await navigator.storage.getDirectory()
        const directory = await root.getDirectoryHandle('podish-data-uploads-v1', {create: true})
        const stagingName = crypto.randomUUID()
        try {
            const handle = await directory.getFileHandle(stagingName, {create: true})
            await file.stream().pipeTo(await handle.createWritable())
            const result = JSON.parse(await invoke('ImportPersistentDataVolumeFile',
                [volumeId, quotaBytes, file.name, stagingName]))
            if (!result.ok) throw new Error(result.error || 'File import failed')
        } finally {
            await directory.removeEntry(stagingName).catch(() => {})
        }
    }

    async function exportDataVolume(volumeId, gzip = false) {
        const result = JSON.parse(await invoke('ExportPersistentDataVolume', [volumeId, gzip]))
        if (!result.ok || !/^[0-9a-f-]{36}\.tar(?:\.gz)?$/.test(result.archiveName))
            throw new Error(result.error || 'Invalid volume archive response')
        const root = await navigator.storage.getDirectory()
        const directory = await root.getDirectoryHandle('podish-data-exports-v1')
        try {
            const handle = await directory.getFileHandle(result.archiveName)
            const file = await handle.getFile()
            return {
                file,
                // Wait until a save/download consumer has finished reading.
                dispose: () => directory.removeEntry(result.archiveName),
            }
        } catch (error) {
            await directory.removeEntry(result.archiveName).catch(() => {})
            throw error
        }
    }

    return {
        ready,
        invoke,
        exportDataVolume,
        importDataVolumeFile,
        attachDesktop(canvas, hardwareDisplay = false) {
            desktopHasFrame = false
            clearTimeout(desktopGpuFrameTimer)
            desktopGpuFrameTimer = null
            if (hardwareDisplay) {
                const target = canvas.transferControlToOffscreen()
                const frame = new Int32Array(new SharedArrayBuffer(2 * Int32Array.BYTES_PER_ELEMENT))
                worker.postMessage({type: 'attach-gpu-desktop', canvas: target, frameState: frame.buffer}, [target])
                // Width is published last by the GPU worker. The page can observe
                // the frame even if the emulator is parked or a wake is missed.
                const checkFirstFrame = () => {
                    const width = Atomics.load(frame, 0)
                    if (!width) {
                        desktopGpuFrameTimer = setTimeout(checkFirstFrame, 100)
                        return
                    }
                    desktopGpuFrameTimer = null
                    desktopHasFrame = true
                    const height = Atomics.load(frame, 1)
                    console.info(`[podish/android] first WebGPU frame ${width}x${height}`)
                    onFrameCallback?.({width, height})
                }
                desktopGpuFrameTimer = setTimeout(checkFirstFrame, 100)
                return
            }
            desktop = canvas.getContext('2d', {alpha: false})
            if (!desktop)
                throw new Error('Android display requires a Canvas 2D context.')
            // The emulator can block its worker while waiting for a guest event.
            // Present on the page and allow at most one frame in transit.
            desktopFrameInFlight = new Int32Array(new SharedArrayBuffer(Int32Array.BYTES_PER_ELEMENT))
            worker.postMessage({type: 'attach-desktop', frameState: desktopFrameInFlight.buffer})
        },
        writeInput,
        writeResize,
        writeTouch,
        writeNavigation,
        stopSession,
        signalSchedulerWake,
        startRunLoop,
        runDerpProbe,
        runDerpSessionProbe,
        startControlSession,
        startTailnetRelay,
        startLiveTailnetRelay,
        stopTailnetRelay,
        onTailnetDisconnect(cb) { onTailnetDisconnect = cb },
        startTunnelPump,
        stopTunnelPump,
        writeTunnelPacket,
        readTunnelPacket,
        waitForTunnelOutput,
        tunnelStats,
        getImageCacheStats: () => imageCache ? {...imageCache.stats} : null,
        terminate() {
            if (terminated) return
            terminated = true
            derpProbe?.stop()
            controlSession?.transport?.stop()
            if (tailnetRelay?.timer) clearInterval(tailnetRelay.timer)
            tailnetRelay?.transport?.stop()
            if (imageCache) console.info('[podish/image-cache] session stats', imageCache.stats)
            cacheAbort.abort()
            imageCache?.dispose()
            touchQueue.dispose()
            clearTimeout(desktopGpuFrameTimer)
            desktopGpuFrameTimer = null
            worker.terminate()
            rejectReady(new Error('Session stopped.'))
            if (activeTimerId !== null) globalThis.clearTimeout(activeTimerId)
            for (const controller of openingHttpRequests.values()) controller.abort()
            for (const requestId of activeHttpStreams.keys()) void disposeHttpStream(requestId)
            for (const entry of pending.values()) entry.reject(new Error('Session stopped.'))
            pending.clear()
            // Wake the page-side async pump so it can release SAB references.
            sabState.irq.signal(IRQ_OUTPUT_READY | IRQ_TUNNEL_OUTPUT)
            onOutputCallback = onControlCallback = onNetworkActivityChange = onFrameCallback = onErrorCallback = onLogCallback = onTailnetDisconnect = null
        },
        onFrame(cb) {
            onFrameCallback = cb
        },
        onError(cb) {
            onErrorCallback = cb
        },
        onLog(cb) {
            onLogCallback = cb
            ensureRuntimePump()
        },
        onOutput(cb) {
            onOutputCallback = cb
            ensureRuntimePump()
        },
        onControl(cb) {
            onControlCallback = cb
            ensureRuntimePump()
        },
        onNetworkActivityChange(cb) {
            onNetworkActivityChange = cb
            cb?.(networkActivityCount > 0)
        }
    }
}

// The legacy console owns a single lazily constructed client. The device
// library creates a fresh worker per session (including its temporary overlay).
let legacyWorker
let legacyOutput = null, legacyControl = null, legacyNetwork = null, legacyError = null
// The Linux console keeps its xterm and callbacks when a completed login
// hands its already-authorized worker over to the next guest.
export function replaceLegacyWorker(client) {
    if (legacyWorker !== client) {
        legacyWorker?.terminate()
        legacyWorker = null
    }
    legacyWorker = client ?? createPodishWorkerClient()
    client = legacyWorker
    client.onOutput(legacyOutput)
    client.onControl(legacyControl)
    client.onNetworkActivityChange(legacyNetwork)
    client.onError(legacyError)
    return client
}
export function terminateLegacyWorker() {
    legacyWorker?.terminate()
    legacyWorker = null
}
const getLegacyWorker = () => legacyWorker ?? replaceLegacyWorker()
const podishWorker = {
    get current() { return legacyWorker },
    get ready() { return getLegacyWorker().ready },
    onOutput: cb => { legacyOutput = cb; legacyWorker?.onOutput(cb) },
    onControl: cb => { legacyControl = cb; legacyWorker?.onControl(cb) },
    onError: cb => { legacyError = cb; legacyWorker?.onError(cb) },
    exportDataVolume: (...args) => getLegacyWorker().exportDataVolume(...args),
    importDataVolumeFile: (...args) => getLegacyWorker().importDataVolumeFile(...args),
}

export function attachDesktop(canvas, hardwareDisplay) {
    getLegacyWorker().attachDesktop(canvas, hardwareDisplay)
}

export async function callWorker(method, args = [], transfer = []) {
    return getLegacyWorker().invoke(method, args, transfer)
}

export function writeSessionInput(bytes) {
    return legacyWorker?.writeInput(bytes) ?? Promise.resolve(0)
}

export function writeSessionTouch(x, y, pressed) {
    legacyWorker?.writeTouch(x, y, pressed)
}

export function writeSessionResize(rows, cols) {
    return legacyWorker?.writeResize(rows, cols) ?? Promise.resolve(0)
}

export function onWorkerNetworkActivityChange(cb) {
    legacyNetwork = cb
    legacyWorker?.onNetworkActivityChange(cb)
}

export function startSessionRunLoop() {
    getLegacyWorker().startRunLoop()
}

export function wakeSessionRuntime() {
    legacyWorker?.signalSchedulerWake()
}

export function stopSessionViaSab() {
    return getLegacyWorker().stopSession()
}

export {podishWorker, encoder, decoder}
