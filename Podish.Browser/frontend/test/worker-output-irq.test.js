import {sharedTransportFixture} from './shared-transport-fixture.mjs'
import test from 'node:test'
import assert from 'node:assert/strict'
import {createPodishWorkerClient} from '../src/worker-client.js'
import {EVENT_CONTROL} from '../public/sab-ring.mjs'
import {attachInterruptController, IRQ_OUTPUT_READY, IRQ_OUTPUT_DRAINED} from '../public/interrupt-controller.mjs'

test('the browser observes the first GPU frame without a worker message', {timeout: 2000}, async () => {
    const {data, transport: {frame}} = sharedTransportFixture()
    class FakeWorker extends EventTarget {
        constructor() {
            super()
            queueMicrotask(() => this.dispatchEvent(new MessageEvent('message', {data})))
        }
        postMessage() {}
        terminate() {}
    }

    const previousWorker = globalThis.Worker
    globalThis.Worker = FakeWorker
    const client = createPodishWorkerClient()
    try {
        await client.ready
        const firstFrame = new Promise(resolve => client.onFrame(resolve))
        client.attachDesktop({transferControlToOffscreen: () => ({})}, true)
        Atomics.store(frame, 1, 540)
        Atomics.store(frame, 0, 960)
        assert.deepEqual(await firstFrame, {width: 960, height: 540})
    } finally {
        client.terminate()
        globalThis.Worker = previousWorker
    }
})

test('a control-only output drain signals freed SAB capacity', {timeout: 2000}, async () => {
    const {data, transport: {output}} = sharedTransportFixture()
    class FakeWorker extends EventTarget {
        constructor() {
            super()
            queueMicrotask(() => this.dispatchEvent(new MessageEvent('message', {data})))
        }
        postMessage() {}
        terminate() {}
    }

    const previousWorker = globalThis.Worker
    globalThis.Worker = FakeWorker
    const client = createPodishWorkerClient()
    try {
        await client.ready
        const irq = attachInterruptController(data.sharedHostControl)
        const delivered = new Promise(resolve => client.onControl(resolve))
        assert.ok(output.tryWritePacketLossy(EVENT_CONTROL, Uint8Array.of(1)))
        irq.signal(IRQ_OUTPUT_READY)

        assert.deepEqual(await delivered, Uint8Array.of(1))
        assert.equal(output.readableBytes(), 0)
        assert.equal(irq.take(IRQ_OUTPUT_DRAINED), IRQ_OUTPUT_DRAINED)
    } finally {
        client.terminate()
        globalThis.Worker = previousWorker
    }
})

test('the shared Wasm IRQ survives growth and delivers fatal owner errors', {timeout: 2000}, async () => {
    let fake
    const {memory, data, transport: {output}} = sharedTransportFixture()
    class FakeWorker extends EventTarget {
        constructor() {
            super()
            fake = this
            queueMicrotask(() => this.dispatchEvent(new MessageEvent('message', {data})))
        }
        postMessage() {}
        terminate() { this.terminated = true }
    }
    const previousWorker = globalThis.Worker
    globalThis.Worker = FakeWorker
    const client = createPodishWorkerClient()
    try {
        // A callback registered before the shared region arrives still receives output.
        const delivered = new Promise(resolve => client.onControl(resolve))
        await client.ready
        memory.grow(1)
        const irq = attachInterruptController({...data.sharedHostControl, buffer: memory.buffer})
        output.tryWritePacketLossy(EVENT_CONTROL, Uint8Array.of(3))
        irq.signal(IRQ_OUTPUT_READY)
        assert.deepEqual(await delivered, Uint8Array.of(3))
        assert.equal(irq.take(IRQ_OUTPUT_DRAINED), IRQ_OUTPUT_DRAINED)
        const failure = new Promise(resolve => client.onError(resolve))
        fake.dispatchEvent(new MessageEvent('message', {data:{type:'worker-fatal', error:'stack parked'}}))
        assert.equal((await failure).message, 'stack parked')
        assert.equal(fake.terminated, true)
    } finally {
        client.terminate()
        globalThis.Worker = previousWorker
    }
})
