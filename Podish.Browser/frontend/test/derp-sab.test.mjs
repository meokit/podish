import test from 'node:test'
import assert from 'node:assert/strict'
import {createDerpStorage, attachDerpStorage, createDerpWebSocketTransport, DERP_STREAM_CAPACITY, DERP_OPEN, DERP_CLOSED} from '../public/derp-sab.mjs'
import {createInterruptControllerStorage, attachInterruptController, IRQ_DERP, IRQ_DERP_OUTPUT, IRQ_TUNNEL} from '../public/interrupt-controller.mjs'

test('independent byte streams preserve split writes and wrap without packet padding', () => {
    const storage = createDerpStorage()
    const host = attachDerpStorage(storage), worker = attachDerpStorage(storage)
    const filler = new Uint8Array(DERP_STREAM_CAPACITY - 2)
    assert.equal(host.ingress.tryWriteLossy(filler), filler.length)
    assert.equal(worker.ingress.tryRead().length, filler.length)
    assert.equal(host.ingress.tryWriteLossy(Uint8Array.of(1, 2, 3)), 3)
    assert.equal(host.ingress.tryWriteLossy(Uint8Array.of(4, 5)), 2)
    assert.deepEqual(worker.ingress.tryRead(4), Uint8Array.of(1, 2, 3, 4))
    assert.deepEqual(worker.ingress.tryRead(), Uint8Array.of(5))
    assert.equal(worker.egress.tryWriteLossy(Uint8Array.of(7)), 1)
    assert.deepEqual(host.egress.tryRead(), Uint8Array.of(7))
    assert.equal(host.ingress.readableBytes(), 0)
    host.setStatus(DERP_OPEN)
    assert.equal(worker.status(), DERP_OPEN)
})

test('bounded all-or-nothing write exposes rejection, no partial stream corruption', () => {
    const host = attachDerpStorage(createDerpStorage())
    assert.equal(host.ingress.tryWriteLossy(new Uint8Array(DERP_STREAM_CAPACITY)), DERP_STREAM_CAPACITY)
    assert.equal(host.ingress.tryWriteLossy(Uint8Array.of(1, 2)), 0)
    assert.equal(host.ingress.droppedWrites(), 1)
    assert.equal(host.ingress.readableBytes(), DERP_STREAM_CAPACITY)
    assert.equal(host.egress.droppedWrites(), 0)
})

test('DERP IRQs are independent of tunnel and both directions', () => {
    const irq = attachInterruptController(createInterruptControllerStorage())
    irq.signal(IRQ_DERP | IRQ_DERP_OUTPUT | IRQ_TUNNEL)
    assert.equal(irq.take(IRQ_DERP), IRQ_DERP)
    assert.equal(irq.take(IRQ_DERP_OUTPUT), IRQ_DERP_OUTPUT)
    assert.equal(irq.take(IRQ_TUNNEL), IRQ_TUNNEL)
})

test('shared revocation stops draining queued DERP output', async () => {
    const saved = globalThis.WebSocket
    let socket
    const sent = []
    class FakeWebSocket {
        static OPEN = 1
        static CLOSING = 2
        constructor() {
            socket = this
            this.readyState = 0
            this.protocol = 'derp'
            this.bufferedAmount = 0
        }
        send(bytes) { sent.push(...bytes) }
        close() { this.readyState = 2 }
    }
    globalThis.WebSocket = FakeWebSocket
    const storage = createDerpStorage()
    const page = attachDerpStorage(storage), worker = attachDerpStorage(storage)
    // Deterministic async wake. The underlying status is still actual SAB.
    let wake
    const irq = {
        wait: () => new Promise(resolve => { wake = resolve }),
        signal(mask) {
            if (mask & IRQ_DERP_OUTPUT) { const next = wake; wake = null; next?.() }
        }
    }
    const transport = createDerpWebSocketTransport('wss://fixture.invalid/derp', page, irq)
    try {
        transport.connect()
        socket.readyState = FakeWebSocket.OPEN
        socket.onopen()
        worker.egress.tryWriteLossy(Uint8Array.of(1))
        irq.signal(IRQ_DERP_OUTPUT)
        await Promise.resolve()
        assert.deepEqual(sent, [1])
        worker.egress.tryWriteLossy(Uint8Array.of(2,3))
        worker.setStatus(DERP_CLOSED)
        irq.signal(IRQ_DERP_OUTPUT)
        await Promise.resolve()
        assert.deepEqual(sent, [1])
        assert.equal(page.status(), DERP_CLOSED)
    } finally {
        await transport.stop()
        globalThis.WebSocket = saved
    }
})
