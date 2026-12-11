import test from 'node:test'
import assert from 'node:assert/strict'
import {
    createTunnelRingStorage, attachTunnelRing, TUNNEL_SLOT_COUNT,
    TUNNEL_PACKET_CAPACITY, TUNNEL_WOULD_BLOCK, TUNNEL_MSG_SIZE,
    createTunnelControlStorage, attachTunnelControl,
} from '../public/tunnel-sab.mjs'

test('fixed tunnel slots, FIFO wrap, full/oversize counts and non-truncating read', () => {
    for (const direction of ['ingress', 'egress']) {
        const buffer = createTunnelRingStorage()
        const producer = attachTunnelRing(buffer), consumer = attachTunnelRing(buffer)
        for (let cycle = 0; cycle < 3; cycle++) {
            for (let i = 0; i < TUNNEL_SLOT_COUNT; i++) {
                const packet = new Uint8Array(TUNNEL_PACKET_CAPACITY).fill(i + cycle)
                assert.equal(producer.tryWrite(packet), packet.length, direction)
            }
            assert.equal(producer.writable(), 0)
            assert.equal(producer.tryWrite(Uint8Array.of(1)), TUNNEL_WOULD_BLOCK)
            assert.equal(consumer.tryReadInto(new Uint8Array(1)), TUNNEL_MSG_SIZE)
            assert.deepEqual(consumer.stats(), {queued: TUNNEL_SLOT_COUNT, dropped: cycle + 1})
            for (let i = 0; i < TUNNEL_SLOT_COUNT; i++)
                assert.deepEqual(consumer.tryRead(), new Uint8Array(TUNNEL_PACKET_CAPACITY).fill(i + cycle))
            assert.equal(consumer.tryRead(), null)
        }
        assert.equal(producer.tryWrite(new Uint8Array(TUNNEL_PACKET_CAPACITY + 1)), TUNNEL_MSG_SIZE)
        assert.equal(consumer.stats().dropped, 4)
        producer.reset()
        assert.deepEqual(consumer.stats(), {queued: 0, dropped: 0})
    }
})

test('stop and wait telemetry independent of full packet queues', () => {
    const buffer = createTunnelControlStorage()
    const host = attachTunnelControl(buffer), worker = attachTunnelControl(buffer)
    worker.beginWait()
    assert.equal(host.stats().waiting, true)
    host.requestStop()
    assert.equal(worker.stopped(), true)
    worker.endWait(true, 12.5)
    assert.deepEqual(host.stats(), {stopped: true, waiting: false, waits: 1, notified: 1, lastWaitUs: 12500})
})
