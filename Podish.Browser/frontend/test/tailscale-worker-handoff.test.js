import test from 'node:test'
import assert from 'node:assert/strict'
import {createPodishWorkerClient, podishWorker, replaceLegacyWorker, terminateLegacyWorker, writeSessionInput} from '../src/worker-client.js'
import {attachQueue, EVENT_CONTROL} from '../public/sab-ring.mjs'
import {attachInterruptController, IRQ_OUTPUT_READY} from '../public/interrupt-controller.mjs'

test('Linux console adopts the same authenticated worker, preserving terminal callbacks', {timeout: 2000}, async () => {
    const workers = []
    class FakeWorker extends EventTarget {
        constructor() {
            super()
            workers.push(this)
        }
        postMessage(message) {
            if (message.type !== 'init-sab') return
            this.storage = message
            queueMicrotask(() => this.dispatchEvent(new MessageEvent('message', {data: {type: 'ready'}})))
        }
        terminate() { this.terminated = true }
    }
    const previous = globalThis.Worker
    globalThis.Worker = FakeWorker
    let authorized
    try {
        const delivered = new Promise(resolve => podishWorker.onControl(resolve))
        // Registering console callbacks during pre-boot settings must not
        // start a separate offline worker.
        assert.equal(workers.length, 0)
        await podishWorker.ready
        assert.equal(workers.length, 1)
        authorized = createPodishWorkerClient()
        await authorized.ready
        assert.equal(workers.length, 2)
        assert.equal(replaceLegacyWorker(authorized), authorized)
        assert.equal(workers[0].terminated, true)
        assert.equal(workers[1].terminated, undefined)
        const storage = workers[1].storage
        const output = attachQueue(storage.outputBuffer, storage.outputCapacity)
        const irq = attachInterruptController(storage.irqBuffer)
        assert.ok(output.tryWritePacketLossy(EVENT_CONTROL, Uint8Array.of(2)))
        irq.signal(IRQ_OUTPUT_READY)
        assert.deepEqual(await delivered, Uint8Array.of(2))
        terminateLegacyWorker()
        assert.equal(workers[1].terminated, true)
        assert.equal(await writeSessionInput(Uint8Array.of(1)), 0)
        assert.equal(workers.length, 2)
    } finally {
        terminateLegacyWorker()
        authorized?.terminate()
        globalThis.Worker = previous
    }
})
