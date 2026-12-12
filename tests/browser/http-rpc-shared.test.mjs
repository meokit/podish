import assert from 'node:assert/strict'
import {once} from 'node:events'
import test from 'node:test'
import {Worker} from 'node:worker_threads'
import {
    attachHttpRpcController, createHttpRpcStorage, HTTP_RPC_FLAG_CANCELLED, HTTP_RPC_FLAG_ERROR,
    HTTP_RPC_RANGE_MODE_BOUNDED, HTTP_RPC_RESULT_CANCELLED, HTTP_RPC_RESULT_INVALID_REQUEST,
    HTTP_RPC_RESULT_NO_FREE_SLOT, HTTP_RPC_RESULT_PENDING, HTTP_RPC_RESULT_TIMEOUT, HTTP_RPC_STORAGE_BYTES,
} from '../../Podish.Browser/frontend/public/http-rpc-shared.mjs'

const url = new TextEncoder().encode('https://example.invalid/layer')
const offset = 65568
const heap = () => new WebAssembly.Memory({initial: 3, maximum: 4, shared: true}).buffer
const begin = (controller, asynchronous = true) =>
    controller.tryBeginStreamRequest(url, HTTP_RPC_RANGE_MODE_BOUNDED, 4096, 0, 4096, 5000, asynchronous)

function schedule(controller, id, destination = offset) {
    let read
    const result = controller.tryReadStreamChunk(id, destination, 4, (slot, requestId, generation) => {
        read = controller.readPendingChunkRequest(slot, requestId, generation)
    })
    assert.equal(result, HTTP_RPC_RESULT_PENDING)
    assert.ok(read)
    return read
}

test('small descriptors attach at an offset into the shared Wasm heap', () => {
    const memory = heap()
    assert.ok(HTTP_RPC_STORAGE_BYTES < 132 * 1024)
    assert.equal(createHttpRpcStorage().byteLength, HTTP_RPC_STORAGE_BYTES)
    const guest = attachHttpRpcController(memory, 4096)
    const page = attachHttpRpcController(memory, 4096)
    const id = begin(guest)
    assert.equal(page.readBeginRequest(guest.findSlotByRequestId(id)).requestId, id)
    assert.throws(() => attachHttpRpcController(memory, memory.byteLength - 4), RangeError)
})

test('async saturation reserves the pager slot and cancelled reads cannot publish after slot reuse', () => {
    const controller = attachHttpRpcController(createHttpRpcStorage())
    const requests = Array.from({length: controller.slotCount - 1}, () => begin(controller))
    assert.equal(new Set(requests).size, requests.length)
    assert.ok(requests.every(id => id > 0))
    assert.equal(begin(controller), HTTP_RPC_RESULT_NO_FREE_SLOT)
    const pagerRequest = begin(controller, false)
    assert.ok(pagerRequest > 0)
    assert.equal(controller.findSlotByRequestId(pagerRequest), 0)

    const closed = requests[0]
    const slot = controller.findSlotByRequestId(closed)
    assert.ok(controller.markStarted(slot, closed))
    const old = schedule(controller, closed)
    assert.ok(controller.closeRequest(closed))
    assert.equal(begin(controller), HTTP_RPC_RESULT_NO_FREE_SLOT)
    assert.ok(controller.reclaimClosedRequests())
    const replacement = begin(controller)
    assert.ok(replacement > 0)
    assert.notEqual(replacement, closed)
    assert.equal(controller.findSlotByRequestId(replacement), slot)
    assert.equal(controller.findSlotByRequestId(closed), -1)
    assert.ok(controller.markStarted(slot, replacement))
    schedule(controller, replacement)

    const memory = heap()
    assert.equal(controller.markStarted(slot, closed), false)
    assert.equal(controller.completeFailure(slot, closed, HTTP_RPC_RESULT_TIMEOUT, old.generation), false)
    assert.equal(controller.writeChunk(old, new Uint8Array([42]), memory), false)
    assert.equal(new Uint8Array(memory)[offset], 0)
})

test('simultaneous reads publish to the lease before observation and preserve terminal status', () => {
    const shared = createHttpRpcStorage()
    const guest = attachHttpRpcController(shared)
    const page = attachHttpRpcController(shared)
    const [copy, timeout, cancelled] = Array.from({length: 3}, () => begin(guest))
    for (const id of [copy, timeout, cancelled]) assert.ok(page.markStarted(guest.findSlotByRequestId(id), id))
    const [first, timedOut, cancelledRead] = [copy, timeout, cancelled].map(id => schedule(guest, id))
    const memory = heap()
    const destination = new Uint8Array(memory, offset, 4)

    assert.ok(page.completeFailure(timedOut.slotId, timeout, HTTP_RPC_RESULT_TIMEOUT, timedOut.generation))
    assert.ok(page.completeFailure(cancelledRead.slotId, cancelled, HTTP_RPC_RESULT_CANCELLED, cancelledRead.generation))
    assert.equal(guest.tryReadStreamChunk(timeout, offset, 4), HTTP_RPC_RESULT_TIMEOUT)
    assert.equal(guest.tryReadStreamChunk(cancelled, offset, 4), HTTP_RPC_RESULT_CANCELLED)
    assert.ok(guest.getRequestFlags(timeout) & HTTP_RPC_FLAG_ERROR)
    assert.ok(guest.getRequestFlags(cancelled) & HTTP_RPC_FLAG_CANCELLED)
    assert.deepEqual(destination, new Uint8Array(4))

    assert.ok(page.writeChunk(first, new Uint8Array([1, 3, 5, 7]), memory))
    assert.deepEqual(destination, new Uint8Array([1, 3, 5, 7]))
    assert.equal(guest.tryReadStreamChunk(copy, offset, 4), 4)
    const next = schedule(guest, copy)
    assert.equal(page.writeChunk(first, new Uint8Array([42]), memory), false)
    assert.ok(page.markEof(next.slotId, copy, next.generation))
    assert.equal(guest.tryReadStreamChunk(copy, offset, 4), 0)
})

test('a short shared backing fails without modifying the Wasm destination', () => {
    const controller = attachHttpRpcController(createHttpRpcStorage())
    const memory = heap()
    const id = begin(controller)
    assert.ok(controller.markStarted(controller.findSlotByRequestId(id), id))
    const end = memory.byteLength - 1
    assert.equal(controller.writeChunk(schedule(controller, id, end), new Uint8Array([42]), memory), false)
    assert.equal(controller.tryReadStreamChunk(id, end, 4), HTTP_RPC_RESULT_INVALID_REQUEST)
    assert.equal(new Uint8Array(memory)[end], 0)
})

test('closing a claimed write joins its publication before the destination can be reused', async () => {
    const storage = createHttpRpcStorage()
    const controller = attachHttpRpcController(storage)
    const memory = heap()
    const id = begin(controller)
    assert.ok(controller.markStarted(controller.findSlotByRequestId(id), id))
    const read = schedule(controller, id)
    const moduleUrl = new URL('../../Podish.Browser/frontend/public/http-rpc-shared.mjs', import.meta.url).href
    const code = `
        import {parentPort, workerData} from 'node:worker_threads';
        import {attachHttpRpcController} from ${JSON.stringify(moduleUrl)};
        const set = Uint8Array.prototype.set;
        Uint8Array.prototype.set = function (bytes) {
            parentPort.postMessage('publishing');
            Atomics.wait(new Int32Array(workerData.delay), 0, 0, 100);
            return set.call(this, bytes);
        };
        attachHttpRpcController(workerData.storage).writeChunk(
            workerData.read, new Uint8Array([11, 22, 33, 44]), workerData.memory);
    `
    const worker = new Worker(new URL(`data:text/javascript,${encodeURIComponent(code)}`), {
        workerData: {storage, read, memory, delay: new SharedArrayBuffer(4)},
    })
    try {
        assert.deepEqual(await once(worker, 'message'), ['publishing'])
        assert.ok(controller.closeRequest(id))
        assert.deepEqual(new Uint8Array(memory, offset, 4), new Uint8Array([11, 22, 33, 44]))
        assert.ok(controller.reclaimClosedRequests())
    } finally {
        await worker.terminate()
    }
})
