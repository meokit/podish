import test from 'node:test'
import assert from 'node:assert/strict'
import {createPodishWorkerClient} from '../src/worker-client.js'
import {attachQueue, EVENT_CONTROL} from '../public/sab-ring.mjs'
import {attachInterruptController, IRQ_OUTPUT_READY, IRQ_OUTPUT_DRAINED} from '../public/interrupt-controller.mjs'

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
