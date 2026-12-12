import test from 'node:test'
import assert from 'node:assert/strict'
import {createPodishWorkerClient} from '../src/worker-client.js'
import {attachQueue, EVENT_CONTROL} from '../public/sab-ring.mjs'
import {attachInterruptController, IRQ_OUTPUT_READY, IRQ_OUTPUT_DRAINED} from '../public/interrupt-controller.mjs'

test('the browser observes the first GPU frame without a worker message', {timeout: 2000}, async () => {
    let frame
    class FakeWorker extends EventTarget {
        postMessage(message) {
            if (message.type === 'init-sab')
                queueMicrotask(() => this.dispatchEvent(new MessageEvent('message', {data: {type: 'ready'}})))
            if (message.type === 'attach-gpu-desktop')
                frame = new Int32Array(message.frameState)
        }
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
    let storage
    class FakeWorker extends EventTarget {
        postMessage(message) {
            if (message.type !== 'init-sab') return
            storage = message
            queueMicrotask(() => this.dispatchEvent(new MessageEvent('message', {data: {type: 'ready'}})))
        }
        terminate() {}
    }

    const previousWorker = globalThis.Worker
    globalThis.Worker = FakeWorker
    const client = createPodishWorkerClient()
    try {
        await client.ready
        const output = attachQueue(storage.outputBuffer, storage.outputCapacity)
        const irq = attachInterruptController(storage.irqBuffer)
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

test('ready switches IRQ pump to a region in shared Wasm memory, and fatal owner errors propagate', {timeout: 2000}, async () => {
    let storage, fake
    const memory = new WebAssembly.Memory({initial:1, maximum:2, shared:true})
    const descriptor = {buffer: memory.buffer, byteOffset:64}
    class FakeWorker extends EventTarget {
        constructor() { super(); fake = this }
        postMessage(message) {
            if (message.type !== 'init-sab') return
            storage = message
            queueMicrotask(() => this.dispatchEvent(new MessageEvent('message', {
                data: {type:'ready', sharedHostControl:descriptor}
            })))
        }
        terminate() {}
    }
    const previousWorker = globalThis.Worker
    globalThis.Worker = FakeWorker
    const client = createPodishWorkerClient()
    try {
        // Register before ready: a pump must not sleep on the old SAB.
        const delivered = new Promise(resolve => client.onControl(resolve))
        await client.ready
        const output = attachQueue(storage.outputBuffer, storage.outputCapacity)
        const irq = attachInterruptController(descriptor)
        output.tryWritePacketLossy(EVENT_CONTROL, Uint8Array.of(3))
        irq.signal(IRQ_OUTPUT_READY)
        assert.deepEqual(await delivered, Uint8Array.of(3))
        assert.equal(irq.take(IRQ_OUTPUT_DRAINED), IRQ_OUTPUT_DRAINED)
        const failure = new Promise(resolve => client.onError(resolve))
        fake.dispatchEvent(new MessageEvent('message', {data:{type:'worker-fatal', error:'stack parked'}}))
        assert.equal((await failure).message, 'stack parked')
    } finally {
        client.terminate()
        globalThis.Worker = previousWorker
    }
})
