import assert from 'node:assert/strict'
import test from 'node:test'
import {createControlStorage, attachControlStorage, createControlWebSocketTransport,
    CONTROL_STREAM_CAPACITY, CONTROL_OPEN, CONTROL_OVERFLOW, CONTROL_CLOSED} from '../../Podish.Browser/frontend/public/control-sab.mjs'
import {createInterruptControllerStorage, attachInterruptController,
    IRQ_CONTROL, IRQ_CONTROL_OUTPUT, IRQ_DERP, IRQ_DERP_OUTPUT, IRQ_TUNNEL, IRQ_TUNNEL_OUTPUT} from '../../Podish.Browser/frontend/public/interrupt-controller.mjs'

class FakeSocket {
    static OPEN = 1
    static CLOSING = 2
    static last
    readyState = 0
    bufferedAmount = 0
    sent = []
    constructor(url, protocol) { this.protocol = protocol; FakeSocket.last = this }
    open() { this.readyState = 1; this.onopen() }
    send(data) { this.sent.push([...data]) }
    close(code = 1000) { this.readyState = 3; this.onclose({code}) }
    receive(data) { this.onmessage({data}) }
}

test('control IRQ and raw SPSC streams are independent from tunnel and DERP', async () => {
    globalThis.WebSocket = FakeSocket
    const storage = createControlStorage()
    const page = attachControlStorage(storage)
    const worker = attachControlStorage(storage)
    assert.equal(storage.ingressBuffer.byteLength, 4 * 4 + CONTROL_STREAM_CAPACITY)
    const irq = attachInterruptController(createInterruptControllerStorage())
    assert.equal((IRQ_CONTROL | IRQ_CONTROL_OUTPUT) & (IRQ_DERP | IRQ_DERP_OUTPUT | IRQ_TUNNEL | IRQ_TUNNEL_OUTPUT), 0)
    const transport = createControlWebSocketTransport('wss://localhost/ts2021', page, irq)
    transport.connect()
    const ws = FakeSocket.last
    ws.open()
    assert.equal(worker.status(), CONTROL_OPEN)
    assert.equal(irq.take(IRQ_CONTROL), IRQ_CONTROL)
    ws.receive(Uint8Array.of(1, 2, 3, 4).buffer)
    assert.deepEqual([...worker.ingress.tryRead(2)], [1, 2])
    assert.deepEqual([...worker.ingress.tryRead()], [3, 4])
    assert.equal(worker.egress.tryWriteLossy(Uint8Array.of(5, 6)), 2)
    irq.signal(IRQ_CONTROL_OUTPUT)
    await new Promise(resolve => setTimeout(resolve, 10))
    assert.deepEqual(ws.sent, [[5, 6]])
    transport.disconnect()
    assert.equal(worker.status(), CONTROL_CLOSED)
    assert.equal(transport.stats().closeCode, 1000)
    await transport.stop()
})

test('ingress overflow is terminal and counted, not silent loss', async () => {
    globalThis.WebSocket = FakeSocket
    const sidecar = attachControlStorage(createControlStorage())
    const irq = attachInterruptController(createInterruptControllerStorage())
    const transport = createControlWebSocketTransport('wss://localhost/ts2021', sidecar, irq)
    transport.connect()
    const ws = FakeSocket.last
    ws.open()
    ws.receive(new ArrayBuffer(CONTROL_STREAM_CAPACITY))
    ws.receive(Uint8Array.of(1).buffer)
    const stats = transport.stats()
    assert.equal(stats.status, CONTROL_OVERFLOW)
    assert.equal(stats.ingressRejected, 1)
    assert.equal(stats.rxBytes, CONTROL_STREAM_CAPACITY)
    assert.match(stats.error, /stream aborted/)
    await transport.stop()
})
