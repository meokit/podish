// Independent SPSC byte streams. Reuse the existing four-word raw SAB
// queue layout, not the terminal packet records or the tunnel packet slots.
import {attachQueue, createQueueStorage} from './sab-ring.mjs'
import {IRQ_DERP, IRQ_DERP_OUTPUT} from './interrupt-controller.mjs'
import {sharedRegion} from './shared-region.mjs'

export const DERP_STREAM_CAPACITY = 2 * 1024 * 1024
export const DERP_PENDING = 0, DERP_OPEN = 1, DERP_CLOSED = 2,
    DERP_ERROR = 3, DERP_PROTOCOL = 4, DERP_OVERFLOW = 5
const STATUS = 0, CLOSE_CODE = 1

export function createDerpStorage() {
    return {
        ingressBuffer: createQueueStorage(DERP_STREAM_CAPACITY),
        egressBuffer: createQueueStorage(DERP_STREAM_CAPACITY),
        controlBuffer: new SharedArrayBuffer(2 * Int32Array.BYTES_PER_ELEMENT),
    }
}

export function attachDerpStorage({ingressBuffer, egressBuffer, controlBuffer}) {
    const control = sharedRegion(controlBuffer, 8)
    const words = new Int32Array(control.buffer, control.byteOffset, 2)
    return {
        ingress: attachQueue(ingressBuffer, DERP_STREAM_CAPACITY),
        egress: attachQueue(egressBuffer, DERP_STREAM_CAPACITY),
        status: () => Atomics.load(words, STATUS),
        closeCode: () => Atomics.load(words, CLOSE_CODE),
        setStatus(status) { Atomics.store(words, STATUS, status) },
        setCloseCode(code) { Atomics.store(words, CLOSE_CODE, code) },
    }
}

// A full receive ring cannot silently drop bytes: abort this stream instead.
// Browser WebSocket has no receive backpressure API. Buffered outbound data
// is also bounded; a future long-lived connection can implement retry flow.
export function createDerpWebSocketTransport(url, sidecar, irq) {
    let socket = null, stopped = false, error = null, drainTask = null
    let txBytes = 0, rxBytes = 0, wsBufferedPeak = 0, protocol = null
    function fail(status, message) {
        if (sidecar.status() >= DERP_CLOSED) return
        error = message
        sidecar.setStatus(status)
        irq.signal(IRQ_DERP | IRQ_DERP_OUTPUT)
        if (socket && socket.readyState < WebSocket.CLOSING) socket.close()
    }

    async function drainOutput() {
        while (!stopped && sidecar.status() === DERP_OPEN) {
            const bytes = sidecar.egress.tryRead()
            if (bytes) {
                // The owner worker can revoke its policy while this page is
                // draining previously queued packets. Never submit another
                // send after observing the shared closed state.
                if (sidecar.status() !== DERP_OPEN) break
                if (socket.readyState !== WebSocket.OPEN ||
                    socket.bufferedAmount + bytes.length > DERP_STREAM_CAPACITY) {
                    fail(DERP_OVERFLOW, 'DERP WebSocket outbound buffer unavailable/full')
                    break
                }
                try {
                    socket.send(bytes)
                    txBytes += bytes.length
                    wsBufferedPeak = Math.max(wsBufferedPeak, socket.bufferedAmount)
                    irq.signal(IRQ_DERP) // freed egress capacity
                } catch (e) {
                    fail(DERP_ERROR, String(e))
                }
            } else {
                // No UI-thread Atomics.wait and no polling/spinning.
                await irq.wait(IRQ_DERP_OUTPUT)
            }
        }
    }

    function connect() {
        if (socket || stopped) return
        try {
            socket = new WebSocket(url, 'derp')
            socket.binaryType = 'arraybuffer'
            socket.onopen = () => {
                protocol = socket.protocol
                if (stopped || sidecar.status() >= DERP_CLOSED) return
                if (protocol !== 'derp') {
                    fail(DERP_PROTOCOL, 'DERP WebSocket subprotocol not accepted')
                    return
                }
                sidecar.setStatus(DERP_OPEN)
                irq.signal(IRQ_DERP)
                drainTask = drainOutput().catch(e => fail(DERP_ERROR, String(e)))
            }
            socket.onmessage = event => {
                if (stopped || sidecar.status() !== DERP_OPEN) return
                if (!(event.data instanceof ArrayBuffer)) {
                    fail(DERP_PROTOCOL, 'DERP WebSocket requires binary messages')
                    return
                }
                const bytes = new Uint8Array(event.data)
                if (bytes.length === 0) return
                if (sidecar.ingress.tryWriteLossy(bytes) !== bytes.length) {
                    fail(DERP_OVERFLOW, 'DERP ingress ring full; stream aborted')
                    return
                }
                rxBytes += bytes.length
                irq.signal(IRQ_DERP)
            }
            socket.onerror = () => {
                if (!stopped) fail(DERP_ERROR, 'DERP WebSocket error (browser hides handshake details)')
            }
            socket.onclose = event => {
                if (stopped) return
                sidecar.setCloseCode(event.code)
                if (!stopped && sidecar.status() < DERP_CLOSED)
                    fail(DERP_CLOSED, `DERP WebSocket closed code=${event.code} reason=${event.reason}`)
                irq.signal(IRQ_DERP | IRQ_DERP_OUTPUT)
            }
        } catch (e) {
            fail(DERP_ERROR, String(e))
        }
    }

    return {
        connect,
        stop() {
            stopped = true
            if (socket && socket.readyState < WebSocket.CLOSING) socket.close()
            if (sidecar.status() < DERP_CLOSED) sidecar.setStatus(DERP_CLOSED)
            irq.signal(IRQ_DERP | IRQ_DERP_OUTPUT)
            return drainTask
        },
        stats: () => ({
            status: sidecar.status(), closeCode: sidecar.closeCode(), protocol, error, txBytes, rxBytes,
            ingressRejected: sidecar.ingress.droppedWrites(), egressRejected: sidecar.egress.droppedWrites(),
            wsBufferedPeak,
        }),
    }
}
