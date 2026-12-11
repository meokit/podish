import test from 'node:test'
import assert from 'node:assert/strict'
import {createHash} from 'node:crypto'
import {gzipSync} from 'node:zlib'
import {PreparedImageCache, imageCacheOptions} from '../src/image-cache.js'

const B = 1024 * 1024
const url = 'https://test.invalid/root/image.json'
const tarUrl = new URL('blobs/a.tar', url).href
const sha = bytes => createHash('sha256').update(bytes).digest('hex')
const descriptor = bytes => ({sha256: sha(bytes), size: bytes.length})
const encode = data => new TextEncoder().encode(JSON.stringify(data))
const pause = ms => new Promise(resolve => setTimeout(resolve, ms))

function fixture({policy = 'parallel', memoryBudget, profile, mode, store, signal, maxBlocks = 12, packed = false} = {}) {
    const index = encode([])
    const image = encode({Layers: [{BlobPath: 'blobs/a.tar', IndexPath: 'indexes/a.json'}]})
    const tar = Buffer.concat(Array.from({length: maxBlocks}, (_, i) =>
        Buffer.alloc(i === maxBlocks - 1 ? B - 11 : B, i + 1)))
    const blocks = Array.from({length: maxBlocks}, (_, i) => tar.subarray(i * B, (i + 1) * B))
    const blob = {path: 'blobs/a.tar', ...descriptor(tar), blocks: blocks.map(sha)}
    let pack
    if (packed) {
        let offset = 0
        const frames = blocks.map(bytes => gzipSync(bytes))
        const chunks = frames.map(bytes => {
            const chunk = {offset, length: bytes.length}
            offset += bytes.length
            return chunk
        })
        pack = Buffer.concat(frames)
        blob.pack = {encoding: 'gzip', path: 'packs/' + sha(pack) + '.gzpack', ...descriptor(pack), chunks}
    }
    const sidecar = {version: 1, blockSize: B, image: descriptor(image), layers: [
        {blob, index: {path: 'indexes/a.json', ...descriptor(index)}},
    ]}
    sidecar.prefetchProfiles = {
        test: blocks.map((_, i) => [blob.path, i, blob.blocks[i]]),
        stale: [[blob.path, 0, '0'.repeat(64)]],
    }
    const requests = []
    const state = {active: 0, peak: 0, delay: 0, corruptPack: false, failRawBlock: -1}
    const fetcher = async (address, options) => {
        if (address === url) return new Response(image)
        if (address === new URL('indexes/a.json', url).href) return new Response(index)
        const isPack = packed && address === new URL(blob.pack.path, url).href
        assert(isPack || address === tarUrl, address)
        const [start, end] = options.headers.Range.match(/\d+/g).map(Number)
        const source = isPack ? pack : tar
        requests.push({start, end, isPack})
        state.active++
        state.peak = Math.max(state.peak, state.active)
        try {
            if (state.delay) await pause(state.delay)
            options.signal?.throwIfAborted()
            if (isPack && state.corruptPack) return new Response('bad')
            if (!isPack && start / B === state.failRawBlock) return new Response('unavailable', {status: 503})
            return new Response(source.subarray(start, end + 1), {
                status: 206, headers: {'Content-Range': `bytes ${start}-${end}/${source.length}`},
            })
        } finally {
            state.active--
        }
    }
    const cache = new PreparedImageCache(url, {policy, fetcher, memoryBudget, profile, trace: true, mode, store, signal})
    const read = async (start, length = 17) => {
        const response = await cache.response(tarUrl, {start, length})
        const result = Buffer.from(await response.arrayBuffer())
        assert.deepEqual(result, tar.subarray(start, start + length))
        return result
    }
    const settle = async () => {
        for (let i = 0; i < 1000; i++) {
            if (!cache.inFlight.size && !cache.prefetchActive) return
            await pause(2)
        }
        throw new Error('cache work did not settle')
    }
    return {cache, sidecar, requests, state, read, settle}
}

test('verified memory LRU is bounded and avoids repeated network/OPFS reads', async () => {
    const f = fixture({memoryBudget: 2 * B})
    await f.cache.initialize(f.sidecar)
    await f.settle()
    await f.read(0)
    await f.read(7)
    assert.equal(f.requests.length, 1)
    assert.equal(f.cache.stats.memoryHits, 1)
    // Mutating a delivered stream chunk cannot corrupt the cached block.
    const contaminated = await (await f.cache.response(tarUrl, {start: 3, length: 1})).body.getReader().read()
    contaminated.value[0] = 99
    await f.read(3)
    await f.read(B)
    await f.read(2 * B)
    await f.read(0)
    assert.equal(f.requests.length, 4)
    assert(f.cache.stats.memoryResidentBytes <= 2 * B)
    assert(f.cache.stats.memoryPeakBytes <= 2 * B)
})

test('range crossing blocks is parallel only in optimized policy, with overlap deduplication', async () => {
    for (const policy of ['baseline', 'parallel']) {
        const f = fixture({policy})
        await f.cache.initialize(f.sidecar)
        await f.settle()
        f.state.delay = 40
        await f.read(B - 8, 16)
        await f.settle()
        assert.equal(f.requests.length, 2)
        assert.equal(f.state.peak, policy === 'baseline' ? 1 : 2)
        assert.deepEqual(f.cache.stats.demandTrace.map(item => item[1]), [0, 1])
    }
    const f = fixture({policy: 'parallel'})
    await f.cache.initialize(f.sidecar)
    await Promise.all([f.read(17), f.read(25)])
    assert.equal(f.requests.length, 1)
})

test('default policy never speculates beyond the requested data without a profile', async () => {
    const f = fixture()
    await f.cache.initialize(f.sidecar)
    await f.read(0)
    await f.read(4 * B)
    assert.equal(f.requests.length, 2)
    await f.read(5 * B)
    await f.settle()
    assert.deepEqual(f.requests.map(item => item.start), [0, 4 * B, 5 * B])
    await f.read(6 * B)
    await f.settle()
    assert.deepEqual(f.requests.map(item => item.start), [0, 4 * B, 5 * B, 6 * B])
})

test('rolling profile prefetches at most the initial horizon until demand advances it', async () => {
    const bad = fixture({profile: 'stale'})
    await assert.rejects(bad.cache.initialize(bad.sidecar), /stale prefetch item/)
    const f = fixture({profile: 'test'})
    f.state.delay = 5
    await f.cache.initialize(f.sidecar)
    await f.settle()
    assert.equal(f.requests.length, 8)
    assert(f.state.peak <= 3)
    await f.read(3 * B)
    await f.settle()
    assert.equal(f.requests.length, 12)
    assert(f.cache.stats.prefetchDemandHits > 0)
})

test('failed speculative reads do not leave a poisoned block in the cache', async () => {
    const f = fixture({profile: 'test'})
    f.state.failRawBlock = 2
    await f.cache.initialize(f.sidecar)
    await f.settle()
    assert.equal(f.cache.stats.prefetchErrors, 1)
    f.state.failRawBlock = -1
    await f.read(2 * B)
    await f.settle()
    assert.equal(f.requests.filter(item => item.start === 2 * B).length, 2)
})

test('session abort releases verified resident payloads and stops speculation', async () => {
    const controller = new AbortController()
    const f = fixture({signal: controller.signal})
    await f.cache.initialize(f.sidecar)
    await f.read(0)
    assert(f.cache.stats.memoryResidentBytes >= B)
    controller.abort()
    assert.equal(f.cache.stats.memoryResidentBytes, 0)
    assert.equal(f.cache.memory.size, 0)
    await assert.rejects(f.read(B), {name: 'AbortError'})
})

test('RAM-only verified objects do not bypass full predownload persistence', async () => {
    let writable = false
    const stored = new Map()
    const store = {
        budget: 16 * B, get: async d => stored.get(d.sha256),
        put: async (d, bytes) => {
            if (!writable) return false
            stored.set(d.sha256, bytes)
            return true
        },
    }
    const f = fixture({mode: 'preload', store, maxBlocks: 2})
    await f.cache.initialize(f.sidecar)
    await f.read(0)
    await assert.rejects(f.cache.preload(), /persistent cache storage/)
    writable = true
    const result = await f.cache.preload()
    assert.equal(result.completedBytes, result.totalBytes)
    assert.equal(stored.size, 4)
})

test('optional compressed transfer is transparent, verified, and falls back to raw once', async () => {
    const f = fixture({packed: true, maxBlocks: 3})
    await f.cache.initialize(f.sidecar)
    await f.read(0)
    assert.equal(f.cache.stats.compressedBlocks, 1)
    assert(f.cache.stats.wireBlockBytes < B)
    f.state.corruptPack = true
    await f.read(B)
    await f.read(2 * B, B)
    assert.equal(f.cache.stats.packFallbacks, 1)
    assert.equal(f.requests.filter(item => item.isPack).length, 2)
    assert.equal(f.requests.filter(item => !item.isPack).length, 2)
    assert.equal(f.cache.stats.demandBytes, (B - 11) + 34)
})

test('query controls retain baseline, bounded cache and explicit profile options', () => {
    assert.equal(imageCacheOptions('').policy, 'parallel')
    const options = imageCacheOptions('?imageIo=baseline&imageCache=off&imageCacheCompression=off&imageCacheTrace=1')
    assert.equal(options.policy, 'baseline')
    assert.equal(options.mode, 'off')
    assert.equal(options.compression, false)
    assert.equal(options.trace, true)
    assert.equal(imageCacheOptions('?imageCacheMemoryMiB=8').memoryBudget, 8 * B)
    assert.equal(imageCacheOptions('?imageCacheMemoryMiB=999').memoryBudget, 32 * B)
    for (const retired of ['memory', 'adaptive']) {
        assert.equal(imageCacheOptions('?imageIo=' + retired).policy, 'parallel')
    }
})

test('serial baseline does not start a workload profile', async () => {
    const f = fixture({policy: 'baseline', profile: 'test'})
    await f.cache.initialize(f.sidecar)
    await f.settle()
    assert.equal(f.requests.length, 0)
    await f.read(0)
    await f.settle()
    assert.equal(f.requests.length, 1)
})
