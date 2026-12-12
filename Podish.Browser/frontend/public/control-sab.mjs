// Independent SPSC byte streams. Reuse the existing four-word raw SAB
// queue layout, not the terminal packet records or the tunnel packet slots.
import {attachQueue, createQueueStorage} from './sab-ring.mjs'
import {IRQ_CONTROL, IRQ_CONTROL_OUTPUT} from './interrupt-controller.mjs'
import {sharedRegion} from './shared-region.mjs'

export const CONTROL_STREAM_CAPACITY = 2 * 1024 * 1024
export const CONTROL_PENDING = 0, CONTROL_OPEN = 1, CONTROL_CLOSED = 2,
    CONTROL_ERROR = 3, CONTROL_PROTOCOL = 4, CONTROL_OVERFLOW = 5
const STATUS = 0, CLOSE_CODE = 1

export function createControlStorage() {
    return {
        ingressBuffer: createQueueStorage(CONTROL_STREAM_CAPACITY),
        egressBuffer: createQueueStorage(CONTROL_STREAM_CAPACITY),
        controlBuffer: new SharedArrayBuffer(2 * Int32Array.BYTES_PER_ELEMENT),
    }
}

export function attachControlStorage({ingressBuffer, egressBuffer, controlBuffer}) {
    const control = sharedRegion(controlBuffer, 8)
    const words = new Int32Array(control.buffer, control.byteOffset, 2)
    return {
        ingress: attachQueue(ingressBuffer, CONTROL_STREAM_CAPACITY),
        egress: attachQueue(egressBuffer, CONTROL_STREAM_CAPACITY),
        status: () => Atomics.load(words, STATUS),
        closeCode: () => Atomics.load(words, CLOSE_CODE),
        setStatus(status) { Atomics.store(words, STATUS, status) },
        setCloseCode(code) { Atomics.store(words, CLOSE_CODE, code) },
    }
}

// A full receive ring cannot silently drop bytes: abort this stream instead.
// Browser WebSocket has no receive backpressure API. Buffered outbound data
// is also bounded; a future long-lived connection can implement retry flow.
export function createControlWebSocketTransport(url, sidecar, irq) {
    let socket = null, stopped = false, error = null, drainTask = null
    let txBytes = 0, rxBytes = 0, wsBufferedPeak = 0, protocol = null
    function fail(status, message) {
        if (sidecar.status() >= CONTROL_CLOSED) return
        error = message
        sidecar.setStatus(status)
        irq.signal(IRQ_CONTROL | IRQ_CONTROL_OUTPUT)
        if (socket && socket.readyState < WebSocket.CLOSING) socket.close()
    }

    async function drainOutput() {
        while (!stopped && sidecar.status() === CONTROL_OPEN) {
            const bytes = sidecar.egress.tryRead()
            if (bytes) {
                if (socket.readyState !== WebSocket.OPEN ||
                    socket.bufferedAmount + bytes.length > CONTROL_STREAM_CAPACITY) {
                    fail(CONTROL_OVERFLOW, 'CONTROL WebSocket outbound buffer unavailable/full')
                    break
                }
                try {
                    socket.send(bytes)
                    txBytes += bytes.length
                    wsBufferedPeak = Math.max(wsBufferedPeak, socket.bufferedAmount)
                    irq.signal(IRQ_CONTROL) // freed egress capacity
                } catch (e) {
                    fail(CONTROL_ERROR, 'Control WebSocket transport error')
                }
            } else {
                // No UI-thread Atomics.wait and no polling/spinning.
                await irq.wait(IRQ_CONTROL_OUTPUT)
            }
        }
    }

    function connect() {
        if (socket || stopped) return
        try {
            socket = new WebSocket(url, 'tailscale-control-protocol')
            socket.binaryType = 'arraybuffer'
            socket.onopen = () => {
                protocol = socket.protocol
                if (stopped || sidecar.status() >= CONTROL_CLOSED) return
                if (protocol !== 'tailscale-control-protocol') {
                    fail(CONTROL_PROTOCOL, 'CONTROL WebSocket subprotocol not accepted')
                    return
                }
                sidecar.setStatus(CONTROL_OPEN)
                irq.signal(IRQ_CONTROL)
                drainTask = drainOutput().catch(e => fail(CONTROL_ERROR, 'Control WebSocket transport error'))
            }
            socket.onmessage = event => {
                if (stopped || sidecar.status() !== CONTROL_OPEN) return
                if (!(event.data instanceof ArrayBuffer)) {
                    fail(CONTROL_PROTOCOL, 'CONTROL WebSocket requires binary messages')
                    return
                }
                const bytes = new Uint8Array(event.data)
                if (bytes.length === 0) return
                if (sidecar.ingress.tryWriteLossy(bytes) !== bytes.length) {
                    fail(CONTROL_OVERFLOW, 'CONTROL ingress ring full; stream aborted')
                    return
                }
                rxBytes += bytes.length
                irq.signal(IRQ_CONTROL)
            }
            socket.onerror = () => {
                if (!stopped) fail(CONTROL_ERROR, 'Control WebSocket connection/TLS error (browser hides handshake details)')
            }
            socket.onclose = event => {
                if (stopped) return
                sidecar.setCloseCode(event.code)
                if (!stopped && sidecar.status() < CONTROL_CLOSED)
                    fail(CONTROL_CLOSED, `Control WebSocket closed code=${event.code}`)
                irq.signal(IRQ_CONTROL | IRQ_CONTROL_OUTPUT)
            }
        } catch (e) {
            fail(CONTROL_ERROR, 'Control WebSocket transport error')
        }
    }

    return {
        connect,
        disconnect() {
            if (socket && socket.readyState < WebSocket.CLOSING) socket.close(1000, "client disconnect")
        },
        stop() {
            stopped = true
            if (socket && socket.readyState < WebSocket.CLOSING) socket.close()
            if (sidecar.status() < CONTROL_CLOSED) sidecar.setStatus(CONTROL_CLOSED)
            irq.signal(IRQ_CONTROL | IRQ_CONTROL_OUTPUT)
            return drainTask
        },
        stats: () => ({
            status: sidecar.status(), closeCode: sidecar.closeCode(), protocol, error, txBytes, rxBytes,
            ingressRejected: sidecar.ingress.droppedWrites(), egressRejected: sidecar.egress.droppedWrites(),
            wsBufferedPeak,
        }),
    }
}
