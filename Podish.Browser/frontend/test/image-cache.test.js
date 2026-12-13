import test from 'node:test'
import assert from 'node:assert/strict'
import {createHash} from 'node:crypto'
import {setImmediate} from 'node:timers'
import {imageCacheOptions, OpfsImageStore, PreparedImageCache} from '../src/image-cache.js'

const MiB = 1024 * 1024
const imageUrl = 'https://image.test/rootfs/image.json'
const blobUrl = 'https://image.test/rootfs/layer.tar'
const descriptor = bytes => ({size: bytes.byteLength, sha256: createHash('sha256').update(bytes).digest('hex')})
const fileError = name => new DOMException(name, name)

// Exercise the production Web Lock / file publication code without starting
// a browser. Distinct store objects can share both a directory and lock.
class MemoryLocks {
    tail = Promise.resolve()
    request(_, callback) {
        const result = this.tail.then(callback)
        this.tail = result.catch(() => {})
        return result
    }
}

class MemoryDirectory {
    files = new Map()
    clock = 0
    quota = Infinity
    getFileFailure = null
    closeGate = null
    get size() { return [...this.files.values()].reduce((sum, file) => sum + file.bytes.length, 0) }
    async getFileHandle(name, {create = false} = {}) {
        if (!this.files.has(name)) {
            if (!create) throw fileError('NotFoundError')
            this.files.set(name, {bytes: new Uint8Array(0), timestamp: ++this.clock})
        }
        const directory = this
        return {
            kind: 'file',
            async getFile() {
                if (directory.getFileFailure === name) throw fileError('NotReadableError')
                const file = directory.files.get(name)
                if (!file) throw fileError('NotFoundError')
                return {
                    size: file.bytes.length,
                    lastModified: file.timestamp,
                    arrayBuffer: async () => file.bytes.slice().buffer,
                }
            },
            async createWritable() {
                let pending
                return {
                    async write(bytes) {
                        pending = bytes.slice()
                    },
                    async close() {
                        if (directory.closeGate) await directory.closeGate
                        const previous = directory.files.get(name)?.bytes.length ?? 0
                        if (directory.size - previous + pending.length > directory.quota)
                            throw fileError('QuotaExceededError')
                        directory.files.set(name, {bytes: pending, timestamp: ++directory.clock})
                    },
                    async abort() { pending = null },
                }
            },
        }
    }
    async removeEntry(name) {
        if (!this.files.delete(name)) throw fileError('NotFoundError')
    }
    async *entries() {
        for (const name of this.files.keys()) yield [name, await this.getFileHandle(name)]
    }
}

function fixture({store, signal, ramBudget = 2 * MiB, blocks = [
    new Uint8Array(MiB).fill(7), new Uint8Array(MiB).fill(11), new Uint8Array(19).fill(13),
]} = {}) {
    const parts = blocks.map(descriptor)
    const blob = {size: parts.reduce((n, p) => n + p.size, 0), blocks: parts.map(p => p.sha256)}
    const requests = []
    const fetcher = async (_, {headers}) => {
        const [, lo, hi] = /^bytes=(\d+)-(\d+)$/.exec(headers.Range)
        const start = Number(lo)
        const end = Number(hi)
        requests.push(start)
        return new Response(blocks[start / MiB], {
            status: 206,
            headers: {'Content-Range': `bytes ${start}-${end}/${blob.size}`},
        })
    }
    const cache = new PreparedImageCache(imageUrl, {store, signal, ramBudget, fetcher})
    cache.blobs.set(blobUrl, blob)
    return {cache, requests, parts, blocks}
}

test('image cache supports a separate RAM budget', () => {
    assert.equal(imageCacheOptions('').ramBudget, 128 * MiB)
    const {mode, budget, ramBudget} = imageCacheOptions('?imageCacheRamMiB=0&imageCacheMiB=42')
    assert.deepEqual({mode, budget, ramBudget}, {
        mode: 'on', budget: 42 * MiB, ramBudget: 0,
    })
    assert.equal(imageCacheOptions('?imageCacheRamMiB=-1').ramBudget, 128 * MiB)
})

test('verified RAM cache gives independent caller-owned bytes and dedupes overlapping reads', async () => {
    const {cache, requests} = fixture()
    const first = await Promise.all([
        cache.getBlock(blobUrl, 0), cache.getBlock(blobUrl, 0),
    ])
    first[0][0] = 233
    assert.equal(first[1][0], 7)
    const response = await cache.response(blobUrl, {start: 0, length: 12})
    const chunk = (await response.body.getReader().read()).value
    chunk.fill(99)
    const follow = await cache.response(blobUrl, {start: 4, length: 15})
    assert.deepEqual(new Uint8Array(await follow.arrayBuffer()), new Uint8Array(15).fill(7))
    assert.deepEqual(requests, [0])
    assert.equal(cache.stats.ramHits, 2)
    assert.equal(cache.stats.ramBytes, 2 * MiB)
    assert.equal(cache.stats.networkHashCalls, 1)
    assert.equal(cache.stats.networkHashBytes, MiB)
    assert.equal(cache.stats.ramResidentBytes, MiB)
})

test('the HTTP reader borrows each verified block across bounded Wasm writes', async () => {
    const {cache, requests} = fixture()
    const reader = await cache.openHttpReader(blobUrl, {start: MiB - 6, length: 10})
    assert.equal(reader.status, 206)
    const memory = new WebAssembly.Memory({initial: 1, maximum: 2, shared: true})
    const destination = new Uint8Array(memory.buffer, 64, 10)
    const ranges = []
    let offset = 0
    const consume = bytes => {
        ranges.push({buffer: bytes.buffer, offset: bytes.byteOffset})
        destination.set(bytes, offset)
        offset += bytes.byteLength
    }
    assert.equal(await reader.readInto(4, consume), true)
    assert.equal(await reader.readInto(4, consume), true)
    assert.equal(await reader.readInto(4, consume), true)
    assert.equal(await reader.readInto(4, consume), false)
    assert.deepEqual(destination, Uint8Array.of(7, 7, 7, 7, 7, 7, 11, 11, 11, 11))
    assert.equal(ranges[0].buffer, ranges[1].buffer)
    assert.equal(ranges[1].offset, ranges[0].offset + 4)
    assert.notEqual(ranges[1].buffer, ranges[2].buffer)
    assert.deepEqual(requests, [0, MiB])
})

test('LRU eviction uses exact byte sizes, including the last short TAR block', async () => {
    const {cache, requests} = fixture({ramBudget: MiB + 19})
    await cache.getBlock(blobUrl, 0)
    await cache.getBlock(blobUrl, 2)
    await cache.getBlock(blobUrl, 2)
    await cache.getBlock(blobUrl, 1)
    assert.equal(cache.stats.ramResidentBytes, MiB + 19)
    assert.equal(cache.stats.ramEvictions, 1)
    await cache.getBlock(blobUrl, 2)
    await cache.getBlock(blobUrl, 0)
    assert.deepEqual(requests, [0, 2 * MiB, MiB, 0])
    assert.equal(cache.stats.ramPeakBytes, MiB + 19)
    assert.equal(cache.stats.ramEvictions, 2)
    cache.dispose()
    assert.equal(cache.stats.ramResidentBytes, 0)
    await assert.rejects(cache.getBlock(blobUrl, 0), /disposed/)
})

test('RAM disabled retains OPFS verification, warm session revalidates corruption', async () => {
    const directory = new MemoryDirectory()
    const store = new OpfsImageStore(directory, new MemoryLocks(), 4 * MiB)
    const cold = fixture({store})
    const block = cold.parts[0]
    await cold.cache.getBlock(blobUrl, 0)
    directory.files.get(block.sha256).bytes.fill(0)
    assert.equal((await cold.cache.getBlock(blobUrl, 0))[0], 7)
    assert.deepEqual(cold.requests, [0])

    // A different session never trusts the old session's RAM or digest.
    const warm = fixture({store, ramBudget: 0})
    await warm.cache.getBlock(blobUrl, 0)
    await warm.cache.getBlock(blobUrl, 0)
    assert.deepEqual(warm.requests, [0])
    assert.equal(warm.cache.stats.opfsHits, 1)
    assert.equal(warm.cache.stats.ramResidentBytes, 0)
    assert.ok(warm.cache.stats.opfsReadCalls >= 5)
    assert.ok(warm.cache.stats.opfsHashCalls >= 3)
    assert.equal((await store.get(block))[0], 7)
})

test('RAM keys include size and new bytes must pass trusted SHA-256 verification', async () => {
    const {cache, parts} = fixture()
    await cache.getBlock(blobUrl, 0)
    // An inconsistent descriptor with the same hash but a different size
    // may not retrieve a previous verified full block.
    cache.blobs.set(blobUrl, {size: 19, blocks: [parts[0].sha256]})
    cache.fetcher = async () => new Response(new Uint8Array(19), {
        status: 206, headers: {'Content-Range': 'bytes 0-18/19'},
    })
    await assert.rejects(cache.getBlock(blobUrl, 0), /digest|size/)
    assert.equal(cache.stats.ramHits, 0)
    assert.equal(cache.stats.ramResidentBytes, MiB)
})

test('preload bypasses RAM, awaits durable writes, and does not pollute LRU', async () => {
    const directory = new MemoryDirectory()
    const store = new OpfsImageStore(directory, new MemoryLocks(), 4 * MiB)
    const {cache, requests, parts} = fixture({store})
    await cache.preload()
    assert.equal(cache.stats.ramResidentBytes, 0)
    assert.equal(directory.size, 2 * MiB + 19)
    assert.equal(requests.length, 3)
    await cache.getBlock(blobUrl, 0)
    assert.equal(cache.stats.ramResidentBytes, MiB)
    await directory.removeEntry(parts[0].sha256)
    await cache.preload()
    assert.equal(requests.length, 4)
    assert.equal(directory.size, 2 * MiB + 19)
    assert.equal(cache.stats.ramResidentBytes, MiB)
    assert.equal(cache.stats.ramHits, 0)

    // RAM may still serve verified bytes after OPFS quota failure, but it
    // cannot satisfy required persistence.
    await directory.removeEntry(parts[0].sha256)
    directory.quota = directory.size
    await assert.rejects(cache.preload(), /persistent cache storage exhausted/)
    assert.equal((await cache.getBlock(blobUrl, 0))[0], 7)
})

test('abort clears the cache and an in-flight read cannot repopulate it', async () => {
    const controller = new AbortController()
    const directory = new MemoryDirectory()
    const store = new OpfsImageStore(directory, new MemoryLocks(), 4 * MiB)
    const {cache} = fixture({store, signal: controller.signal})
    await cache.getBlock(blobUrl, 2)
    let finish
    directory.closeGate = new Promise(resolve => { finish = resolve })
    const pending = cache.getBlock(blobUrl, 0)
    controller.abort()
    finish()
    await assert.rejects(pending, {name: 'AbortError'})
    assert.equal(cache.stats.ramResidentBytes, 0)
})

test('concurrent OPFS publications and tabs enforce their budget under lock', async () => {
    const directory = new MemoryDirectory()
    const locks = new MemoryLocks()
    const bytes = [1, 2, 3, 4, 5].map(value => new Uint8Array(8).fill(value))
    const desc = bytes.map(descriptor)
    const tab1 = new OpfsImageStore(directory, locks, 24)
    assert.deepEqual(await Promise.all(desc.slice(0, 3).map((d, i) => tab1.put(d, bytes[i]))), [true, true, true])
    assert.equal(tab1.metrics.opfsEntriesCalls, 1)
    assert.equal(directory.size, 24)

    const tab2 = new OpfsImageStore(directory, locks, 16)
    assert.equal(await tab2.put(desc[3], bytes[3]), true)
    assert.equal(directory.size, 16)
    assert.equal(await tab1.put(desc[4], bytes[4]), true)
    assert.equal(tab1.metrics.opfsEntriesCalls, 2)
    assert.equal(directory.size, 24)
    assert.ok(await tab1.get(desc[4]))
})

test('OPFS inventory bounds parallel metadata reads and drains them before failing', async () => {
    let active = 0
    let peak = 0
    const directory = {
        async *entries() {
            for (let i = 0; i < 64; i += 1) {
                yield [i.toString(16).padStart(64, '0'), {
                    kind: 'file',
                    async getFile() {
                        active++
                        peak = Math.max(peak, active)
                        await new Promise(resolve => setImmediate(resolve))
                        active--
                        if (i === 32) throw fileError('NotReadableError')
                        return {size: 8, lastModified: i}
                    },
                }]
            }
        },
    }
    const store = new OpfsImageStore(directory, new MemoryLocks(), 512)
    await assert.rejects(store.entries({strict: true}), {name: 'NotReadableError'})
    assert.equal(peak, 32)
    assert.equal(active, 0)
})

test('OPFS writes respect protected hashes, quota failure and failed inventory accounting', async () => {
    const directory = new MemoryDirectory()
    const store = new OpfsImageStore(directory, new MemoryLocks(), 16)
    const bytes = [1, 2, 3].map(value => new Uint8Array(8).fill(value))
    const desc = bytes.map(descriptor)
    assert.equal(await store.put(desc[0], bytes[0]), true)
    directory.quota = 8
    assert.equal(await store.put(desc[1], bytes[1], {protectedHashes: new Set([desc[0].sha256])}), false)
    assert.equal(directory.size, 8)
    assert.ok(await store.get(desc[0]))
    assert.equal(await store.put(desc[1], bytes[1]), true)
    assert.equal(directory.size, 8)
    assert.equal(await store.get(desc[0]), null)
    assert.ok(await store.get(desc[1]))

    directory.quota = Infinity
    directory.getFileFailure = desc[1].sha256
    assert.equal(await store.put(desc[2], bytes[2]), false)
    assert.equal(directory.size, 8)
})

test('parallel demand can consume verified bytes before close, preload waits for publication', async () => {
    const directory = new MemoryDirectory()
    const store = new OpfsImageStore(directory, new MemoryLocks(), 4 * MiB)
    const {cache, requests} = fixture({store, blocks: [new Uint8Array(MiB).fill(11)]})
    let finish
    directory.closeGate = new Promise(resolve => { finish = resolve })
    const response = await cache.response(blobUrl, {start: 0, length: 4})
    assert.deepEqual(new Uint8Array(await response.arrayBuffer()), new Uint8Array(4).fill(11))
    assert.equal(cache.stats.pendingWrites, 1)
    assert.equal(cache.stats.storedBytes, 0)
    const preload = cache.preload()
    await new Promise(resolve => setImmediate(resolve))
    assert.equal(directory.size, 0)
    finish()
    await preload
    assert.equal(directory.size, MiB)
    assert.equal(cache.stats.pendingWrites, 0)
    assert.equal(cache.stats.storedBytes, MiB)
    assert.deepEqual(requests, [0])
})

test('OPFS batches yield the lock and recheck protected entries on quota pressure', async () => {
    const directory = new MemoryDirectory()
    const locks = new MemoryLocks()
    const store = new OpfsImageStore(directory, locks, 256)
    const bytes = Array.from({length: 10}, (_, i) => new Uint8Array(8).fill(i))
    directory.quota = 8
    const protectedHashes = new Set([descriptor(bytes[0]).sha256])
    assert.deepEqual(await Promise.all(bytes.slice(0, 2).map(b =>
        store.put(descriptor(b), b, {protectedHashes}))), [true, false])
    assert.ok(await store.get(descriptor(bytes[0])))
    directory.quota = Infinity
    const before = store.metrics.opfsEntriesCalls
    assert.ok((await Promise.all(bytes.slice(1).map(b => store.put(descriptor(b), b)))).every(Boolean))
    assert.equal(store.metrics.opfsEntriesCalls - before, 2)
    assert.equal(directory.size, 80)
})
