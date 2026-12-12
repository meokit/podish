import test from 'node:test'
import assert from 'node:assert/strict'
import {once} from 'node:events'
import {Worker} from 'node:worker_threads'
import {attachInterruptController, isInterruptControllerStorage, waitForSharedStatus, IRQ_JIT_READY,
    IRQ_INPUT_READY, HOST_CONTROL_WORDS} from '../public/interrupt-controller.mjs'

test('shared linear-memory host controller uses only its aligned range', async () => {
    const memory = new WebAssembly.Memory({initial: 1, maximum: 2, shared: true})
    const before = memory.buffer
    const offset = 64
    const words = new Int32Array(before)
    words[0] = 123
    words[offset / 4 - 1] = 456
    words[offset / 4 + HOST_CONTROL_WORDS] = 789
    const storage = {buffer: before, byteOffset: offset}
    assert.ok(isInterruptControllerStorage(storage))
    assert.equal(isInterruptControllerStorage({buffer: before, byteOffset: 1}), false)
    assert.equal(isInterruptControllerStorage({buffer: before, byteOffset: before.byteLength - 4}), false)
    const irq = attachInterruptController(storage)
    const wait = irq.wait(IRQ_JIT_READY, 1000)
    irq.signal(IRQ_INPUT_READY | IRQ_JIT_READY)
    assert.equal(await wait, IRQ_JIT_READY)
    assert.equal(irq.take(IRQ_INPUT_READY), IRQ_INPUT_READY)
    assert.equal(words[0], 123)
    assert.equal(words[offset / 4 - 1], 456)
    assert.equal(words[offset / 4 + HOST_CONTROL_WORDS], 789)
    // A fixed native descriptor remains valid after shared Memory.grow:
    // its old SAB still references the same prefix of linear memory.
    memory.grow(1)
    const grown = attachInterruptController({buffer: memory.buffer, byteOffset: offset})
    irq.signal(IRQ_INPUT_READY)
    assert.equal(grown.take(IRQ_INPUT_READY), IRQ_INPUT_READY)
})

test('a published mailbox result is observed even when the wake is lost', async () => {
    const state = new Int32Array(new SharedArrayBuffer(8))
    const producer = new Worker(`
        const {parentPort, workerData} = require('node:worker_threads')
        parentPort.on('message', () => setTimeout(() => {
            const state = new Int32Array(workerData)
            Atomics.store(state, 1, 42)
            Atomics.store(state, 0, 3)
        }, 20))
        parentPort.postMessage('ready')`, {eval: true, workerData: state.buffer})
    try {
        await once(producer, 'message')
        producer.postMessage('publish')
        assert.equal(waitForSharedStatus(state, 0, 0, 1000), 3)
        assert.equal(Atomics.load(state, 1), 42)
        assert.equal(waitForSharedStatus(state, 0, 3, 5), 3)
    } finally {
        await producer.terminate()
    }
})
