// Browser-only immutable prepared image cache. No guest/private data lives
// here. Every object (including cached blocks) is verified against the
// trusted sidecar for the selected image. No persistence is required to boot.
import {fetchGzipPackBlock, validateGzipPack} from './image-cache-compression.js'

const BLOCK_SIZE = 1024 * 1024
const MAX_METADATA = 64 * 1024 * 1024
const DEFAULT_MEMORY_BUDGET = 32 * BLOCK_SIZE
const MAX_PREFETCH = 3
const MAX_PROFILE_BLOCKS = 128
const PROFILE_LOOKAHEAD = 8
const MAX_TRACE_BLOCKS = 2048
const CACHE_DIRECTORY = 'podish-image-cache-v1'
const CACHE_LOCK = 'podish-image-cache-v1-write'
const HEX = /^[a-f0-9]{64}$/
const decoder = new TextDecoder('utf-8', {fatal: true})

function assert(condition, message) {
    if (!condition) throw new Error(`Image cache: ${message}`)
}

function abortIfNeeded(signal) {
    signal?.throwIfAborted()
}

async function hash(bytes) {
    const value = await globalThis.crypto.subtle.digest('SHA-256', bytes)
    return Array.from(new Uint8Array(value), b => b.toString(16).padStart(2, '0')).join('')
}

async function verify(bytes, descriptor) {
    return bytes.byteLength === descriptor.size && await hash(bytes) === descriptor.sha256
}

function sameStoreUrl(path, imageUrl) {
    assert(typeof path === 'string' && path.length > 0 && !path.startsWith('/')
        && !path.split('/').includes('..') && !/[:?#%\\]/.test(path), 'unsafe sidecar store path')
    const result = new URL(path, imageUrl)
    assert(result.origin === imageUrl.origin, 'cross-origin store path')
    return result.href
}

function validateDescriptor(value, maxSize, allowEmpty = false) {
    assert(value && HEX.test(value.sha256) && Number.isSafeInteger(value.size)
        && value.size >= (allowEmpty ? 0 : 1) && value.size <= maxSize, 'invalid content descriptor')
}

async function boundedBody(response, maxLength) {
    assert(response.body, 'response has no body')
    const input = response.body.getReader()
    const parts = []
    let size = 0
    try {
        while (true) {
            const {done, value} = await input.read()
            if (done) break
            size += value.byteLength
            assert(size <= maxLength, 'response exceeds expected size')
            parts.push(value)
        }
    } finally {
        await input.cancel().catch(() => {})
        input.releaseLock()
    }
    const result = new Uint8Array(size)
    let offset = 0
    for (const part of parts) {
        result.set(part, offset)
        offset += part.length
    }
    return result
}

function byteResponse(bytes) {
    return new Response(bytes, {status: 200})
}

export function imageCacheOptions(search = globalThis.location?.search ?? '') {
    const params = new URLSearchParams(search)
    const requested = params.get('imageCache')
    const mode = requested === 'off' || requested === 'preload' ? requested : 'on'
    const raw = Number(params.get('imageCacheMiB'))
    const budget = params.has('imageCacheMiB') && Number.isInteger(raw) && raw >= 1 && raw <= 16384
        ? raw * 1024 * 1024 : 2048 * 1024 * 1024
    const memoryMiB = Number(params.get('imageCacheMemoryMiB'))
    const memoryBudget = params.has('imageCacheMemoryMiB') && Number.isInteger(memoryMiB)
        && memoryMiB >= 0 && memoryMiB <= DEFAULT_MEMORY_BUDGET / BLOCK_SIZE
        ? memoryMiB * BLOCK_SIZE : DEFAULT_MEMORY_BUDGET
    const policy = params.get('imageIo')
    return {
        mode, budget, memoryBudget,
        policy: policy === 'baseline' ? 'baseline' : 'parallel',
        trace: params.get('imageCacheTrace') === '1',
        profile: params.get('imageCacheProfile') || undefined,
        compression: params.get('imageCacheCompression') !== 'off',
    }
}

// OPFS uses content hashes as opaque filenames. createWritable publishes only
// on close; a failed write cannot publish an unverified new object. Mutations
// are serialized across tabs with Web Locks; if not supported use no store.
export class OpfsImageStore {
    constructor(directory, locks, budget) {
        this.directory = directory
        this.locks = locks
        this.budget = budget
    }

    static async open(budget) {
        if (!globalThis.navigator?.storage?.getDirectory || !globalThis.navigator?.locks
            || !globalThis.crypto?.subtle) return null
        try {
            const root = await globalThis.navigator.storage.getDirectory()
            const directory = await root.getDirectoryHandle(CACHE_DIRECTORY, {create: true})
            const store = new OpfsImageStore(directory, globalThis.navigator.locks, budget)
            await store.trim()
            return store
        } catch {
            return null
        }
    }

    async trim() {
        await this.locks.request(CACHE_LOCK, async () => {
            const entries = (await this.entries()).sort((a, b) => a.timestamp - b.timestamp)
            let total = entries.reduce((sum, entry) => sum + entry.size, 0)
            for (const entry of entries) {
                if (total <= this.budget) break
                await this.directory.removeEntry(entry.name)
                total -= entry.size
            }
        })
    }

    async get(descriptor) {
        try {
            const handle = await this.directory.getFileHandle(descriptor.sha256)
            const file = await handle.getFile()
            if (file.size !== descriptor.size) return null
            const bytes = new Uint8Array(await file.arrayBuffer())
            return await verify(bytes, descriptor) ? bytes : null
        } catch {
            return null
        }
    }

    async remove(name) {
        await this.directory.removeEntry(name).catch(() => {})
    }

    async entries() {
        const entries = []
        for await (const [name, handle] of this.directory.entries()) {
            if (handle.kind !== 'file' || !HEX.test(name)) continue
            try {
                const file = await handle.getFile()
                entries.push({name, size: file.size, timestamp: file.lastModified})
            } catch {
                // Another process or the browser may have removed it.
            }
        }
        return entries
    }

    async put(descriptor, bytes, {protectedHashes = new Set()} = {}) {
        if (descriptor.size > this.budget) return false
        return this.locks.request(CACHE_LOCK, async () => {
            try {
                // Concurrent sessions may already have published this object.
                if (await this.get(descriptor)) return true
                await this.remove(descriptor.sha256)
                const entries = (await this.entries()).sort((a, b) => a.timestamp - b.timestamp)
                let total = entries.reduce((sum, entry) => sum + entry.size, 0)
                const candidates = entries.filter(entry => !protectedHashes.has(entry.name))
                async function evictOldest(store) {
                    if (!candidates.length) return false
                    const entry = candidates.shift()
                    await store.directory.removeEntry(entry.name)
                    total -= entry.size
                    return true
                }
                while (total + descriptor.size > this.budget) {
                    if (!await evictOldest(this)) return false
                }
                for (;;) {
                    let stream
                    try {
                        const handle = await this.directory.getFileHandle(descriptor.sha256, {create: true})
                        stream = await handle.createWritable()
                        await stream.write(bytes)
                        await stream.close()
                        return true
                    } catch (error) {
                        await stream?.abort().catch(() => {})
                        await this.remove(descriptor.sha256)
                        if (error.name !== 'QuotaExceededError' || !await evictOldest(this)) return false
                    }
                }
            } catch {
                return false
            }
        }).catch(() => false)
    }
}

export class PreparedImageCache {
    constructor(imageUrl, {
        store, fetcher = globalThis.fetch.bind(globalThis), signal,
        policy = 'parallel', memoryBudget = DEFAULT_MEMORY_BUDGET,
        trace = false, profile, mode, compression = true,
    } = {}) {
        this.imageUrl = new URL(imageUrl, globalThis.location?.href)
        this.store = store
        this.fetcher = fetcher
        this.signal = signal
        this.blobs = new Map()
        this.metadata = new Map()
        this.inFlight = new Map()
        this.compression = compression
        this.packUrls = new Map()
        this.failedPacks = new Set()
        this.policy = policy === 'baseline' ? 'baseline' : 'parallel'
        this.memoryBudget = this.policy === 'baseline' ? 0 : Number.isSafeInteger(memoryBudget)
            ? Math.max(0, Math.min(DEFAULT_MEMORY_BUDGET, memoryBudget)) : DEFAULT_MEMORY_BUDGET
        this.memory = new Map() // verified immutable bytes, oldest first
        this.memoryBytes = 0
        this.parallel = mode !== 'preload' && this.policy === 'parallel'
        this.profile = this.parallel ? profile : undefined
        this.prefetchActive = 0
        this.prefetchMarked = new Set()
        this.profileItems = []
        this.profilePositions = new Map()
        this.profileNext = 0
        this.profileDemandPosition = -1
        this.indexOrder = []
        this.indexAttempted = new Set()
        this.traceSeen = trace ? new Set() : null
        this.stats = {
            hits: 0, misses: 0, networkBytes: 0, cacheBytes: 0, storedBytes: 0,
            policy: this.policy, memoryHits: 0, memoryBytes: 0, memoryResidentBytes: 0,
            memoryPeakBytes: 0, prefetchIssued: 0, prefetchDemandHits: 0, prefetchErrors: 0,
            demandBlockReads: 0, demandBytes: 0, wireBlockBytes: 0, compressedBlocks: 0, packFallbacks: 0,
        }
        if (trace) this.stats.demandTrace = []
        // The page can retain a terminated client object. Free its payload
        // tier promptly, rather than waiting for the surrounding UI to GC it.
        this.signal?.addEventListener('abort', () => {
            this.memory.clear()
            this.memoryBytes = 0
            this.stats.memoryResidentBytes = 0
            this.prefetchMarked.clear()
        }, {once: true})
    }

    static async prepare(imageUrl, options = {}) {
        const url = new URL(imageUrl, globalThis.location?.href)
        // The legacy loader allows arbitrary URLs. Only opt in for the
        // prepared, same-origin store convention with no mutable URL options.
        if (url.pathname.split('/').pop() !== 'image.json'
            || url.search || url.hash || url.origin !== globalThis.location?.origin) return null
        if (!globalThis.crypto?.subtle) return null
        const sidecarUrl = new URL('image-cache.json', url)
        const fetcher = options.fetcher ?? globalThis.fetch.bind(globalThis)
        let response
        try {
            response = await fetcher(sidecarUrl, {signal: options.signal, cache: 'no-cache'})
        } catch (error) {
            abortIfNeeded(options.signal)
            console.info('[podish/image-cache] sidecar unavailable; using legacy reads', error.message)
            return null
        }
        if (!response.ok) {
            await response.body?.cancel().catch(() => {})
            return null
        }
        const contentType = response.headers.get('Content-Type') ?? ''
        if (contentType.includes('text/html')) {
            await response.body?.cancel().catch(() => {})
            return null // dev SPA fallback for absent sidecar
        }
        const sidecar = JSON.parse(decoder.decode(await boundedBody(response, MAX_METADATA)))
        const store = options.store ?? await OpfsImageStore.open(options.budget ?? imageCacheOptions().budget)
        const cache = new PreparedImageCache(url, {...options, store, fetcher})
        await cache.initialize(sidecar)
        return cache
    }

    async initialize(sidecar) {
        assert(sidecar?.version === 1 && sidecar.blockSize === BLOCK_SIZE
            && Array.isArray(sidecar.layers) && sidecar.layers.length > 0, 'unsupported sidecar')
        validateDescriptor(sidecar.image, MAX_METADATA)
        this.metadata.set(this.imageUrl.href, sidecar.image)
        const image = JSON.parse(decoder.decode(await this.getMetadata(this.imageUrl.href)))
        assert(Array.isArray(image.Layers) && sidecar.layers.length === image.Layers.length, 'image layers differ')
        for (let i = 0; i < image.Layers.length; i += 1) {
            const {blob, index} = sidecar.layers[i]
            const layer = image.Layers[i]
            validateDescriptor(blob, Number.MAX_SAFE_INTEGER)
            validateDescriptor(index, MAX_METADATA)
            assert(blob.path === layer.BlobPath && index.path === layer.IndexPath, 'sidecar paths differ from image')
            assert(Array.isArray(blob.blocks) && blob.blocks.length === Math.ceil(blob.size / BLOCK_SIZE)
                && blob.blocks.every(value => HEX.test(value)), 'invalid block hashes')
            const blobUrl = sameStoreUrl(blob.path, this.imageUrl)
            const indexUrl = sameStoreUrl(index.path, this.imageUrl)
            const previous = this.blobs.get(blobUrl)
            const previousIndex = this.metadata.get(indexUrl)
            assert(!previous || (previous.sha256 === blob.sha256 && previous.size === blob.size
                && JSON.stringify(previous.blocks) === JSON.stringify(blob.blocks)), 'conflicting blob identity')
            assert(!previousIndex || (previousIndex.sha256 === index.sha256 && previousIndex.size === index.size),
                'conflicting metadata identity')
            assert(!this.metadata.has(blobUrl) && !this.blobs.has(indexUrl), 'blob/metadata URL collision')
            this.blobs.set(blobUrl, blob)
            this.packUrls.delete(blobUrl)
            if (this.compression && blob.pack && typeof globalThis.DecompressionStream === 'function') {
                // Optional representation: malformed/unavailable packs may
                // never weaken the raw, hash-verified fallback.
                try {
                    this.packUrls.set(blobUrl, validateGzipPack(blob, this.imageUrl.href))
                } catch {
                    this.stats.packFallbacks++
                }
            }
            this.metadata.set(indexUrl, index)
            if (!previousIndex) this.indexOrder.push(indexUrl)
        }
        if (this.profile) {
            const profiles = sidecar.prefetchProfiles
            assert(profiles && Object.hasOwn(profiles, this.profile), 'unknown prefetch profile')
            const items = profiles[this.profile]
            assert(Array.isArray(items) && items.length <= MAX_PROFILE_BLOCKS, 'invalid prefetch profile')
            for (const item of items) {
                assert(Array.isArray(item) && item.length === 3, 'invalid prefetch item')
                const [path, block, sha256] = item
                const url = sameStoreUrl(path, this.imageUrl)
                const blob = this.blobs.get(url)
                assert(blob && Number.isSafeInteger(block) && block >= 0
                    && block < blob.blocks.length && blob.blocks[block] === sha256, 'stale prefetch item')
                const key = url + '#' + block
                assert(!this.profilePositions.has(key), 'duplicate prefetch item')
                this.profilePositions.set(key, this.profileItems.length)
                this.profileItems.push({url, block})
            }
        }
        // Warm the first indexes while the worker starts mounting the image.
        // No unbounded fanout for large multi-layer Android images.
        this.warmIndexes(this.imageUrl.href)
        this.pumpProfile()
    }

    remember(descriptor, bytes) {
        if (this.signal?.aborted || !this.memoryBudget || bytes.byteLength > this.memoryBudget) return
        const old = this.memory.get(descriptor.sha256)
        if (old) {
            this.memoryBytes -= old.byteLength
            this.memory.delete(descriptor.sha256)
        }
        while (this.memoryBytes + bytes.byteLength > this.memoryBudget) {
            const key = this.memory.keys().next().value
            this.memoryBytes -= this.memory.get(key).byteLength
            this.memory.delete(key)
            this.prefetchMarked.delete(key)
        }
        this.memory.set(descriptor.sha256, bytes)
        this.memoryBytes += bytes.byteLength
        this.stats.memoryResidentBytes = this.memoryBytes
        this.stats.memoryPeakBytes = Math.max(this.stats.memoryPeakBytes, this.memoryBytes)
    }

    async lookup(descriptor, readNetwork, {required = false, protectedHashes} = {}) {
        abortIfNeeded(this.signal)
        // Only reuse verified bytes in this particular session. Preload must
        // still establish actual persistence, not just a RAM hit.
        const resident = !required && this.memory.get(descriptor.sha256)
        if (resident && resident.byteLength === descriptor.size) {
            this.memory.delete(descriptor.sha256)
            this.memory.set(descriptor.sha256, resident)
            this.stats.memoryHits++
            this.stats.memoryBytes += resident.byteLength
            return resident
        }
        // Dedupe overlapping ranges, concurrent reads and prefetches in this
        // client by the verified byte identity (not URL or requested length).
        let promise = this.inFlight.get(descriptor.sha256)
        if (!promise) {
            promise = (async () => {
                abortIfNeeded(this.signal)
                let bytes = await this.store?.get(descriptor)
                if (bytes) {
                    this.stats.hits++
                    this.stats.cacheBytes += bytes.length
                    this.remember(descriptor, bytes)
                    return {bytes, persisted: true}
                }
                this.stats.misses++
                bytes = await readNetwork()
                abortIfNeeded(this.signal)
                assert(await verify(bytes, descriptor), 'content digest or size mismatch')
                this.stats.networkBytes += bytes.length
                const persisted = await this.store?.put(descriptor, bytes, {protectedHashes}) ?? false
                if (persisted) this.stats.storedBytes += bytes.length
                this.remember(descriptor, bytes)
                return {bytes, persisted}
            })().finally(() => this.inFlight.delete(descriptor.sha256))
            this.inFlight.set(descriptor.sha256, promise)
        }
        const result = await promise
        assert(!required || result.persisted, 'persistent cache storage exhausted or unavailable')
        return result.bytes
    }

    getMetadata(url, options) {
        const descriptor = this.metadata.get(url)
        assert(descriptor, 'unrecognized metadata')
        return this.lookup(descriptor, async () => {
            const response = await this.fetcher(url, {signal: this.signal, cache: 'no-cache'})
            assert(response.status === 200, `HTTP ${response.status} reading metadata`)
            return boundedBody(response, descriptor.size)
        }, options)
    }

    blockDescriptor(blob, i) {
        return {
            sha256: blob.blocks[i],
            size: Math.min(BLOCK_SIZE, blob.size - i * BLOCK_SIZE),
        }
    }

    getBlock(url, i, options) {
        const blob = this.blobs.get(url)
        const descriptor = this.blockDescriptor(blob, i)
        return this.lookup(descriptor, async () => {
            const packUrl = this.packUrls.get(url)
            if (packUrl && !this.failedPacks.has(url) && blob.pack.chunks[i].length < descriptor.size) {
                try {
                    const bytes = await fetchGzipPackBlock(blob, this.imageUrl.href, i, {
                        signal: this.signal, fetchImpl: this.fetcher, packUrl,
                    })
                    this.stats.wireBlockBytes += blob.pack.chunks[i].length
                    this.stats.compressedBlocks++
                    return bytes
                } catch {
                    abortIfNeeded(this.signal)
                    this.failedPacks.add(url)
                    this.stats.packFallbacks++
                }
            }
            const start = i * BLOCK_SIZE
            const end = start + descriptor.size - 1
            const response = await this.fetcher(url, {
                headers: {Range: `bytes=${start}-${end}`},
                signal: this.signal,
                cache: 'no-cache',
            })
            // Never skip an entire blob for a missing range. Accept 200 only
            // for an entire known blob; reject malformed or mismatched ranges.
            const expected = `bytes ${start}-${end}/${blob.size}`
            if (!(response.status === 206 && response.headers.get('Content-Range') === expected)
                && !(response.status === 200 && start === 0 && descriptor.size === blob.size)) {
                await response.body?.cancel().catch(() => {})
                throw new Error(`Image cache: unexpected range response ${response.status}: ${expected}`)
            }
            const bytes = await boundedBody(response, descriptor.size)
            this.stats.wireBlockBytes += bytes.byteLength
            return bytes
        }, options)
    }

    // A shared bounded speculative queue. Demand never waits for a prefetch
    // slot; overlapping work joins the verified content promise in lookup().
    prefetch(descriptor, read) {
        if (this.signal?.aborted || this.prefetchActive >= MAX_PREFETCH) return false
        if (this.memory.has(descriptor.sha256) || this.inFlight.has(descriptor.sha256)) return false
        // Without OPFS, never issue speculation we cannot retain.
        if (descriptor.size > this.memoryBudget && (!this.store || descriptor.size > this.store.budget)) return false
        this.prefetchActive++
        this.prefetchMarked.add(descriptor.sha256)
        this.stats.prefetchIssued++
        void read().catch(() => {
            this.stats.prefetchErrors++
            this.prefetchMarked.delete(descriptor.sha256)
        }).finally(() => {
            this.prefetchActive--
            if (!this.memory.has(descriptor.sha256)) this.prefetchMarked.delete(descriptor.sha256)
            this.pumpProfile()
        })
        return true
    }

    prefetchBlock(url, block) {
        const blob = this.blobs.get(url)
        if (block < 0 || block >= blob.blocks.length) return false
        return this.prefetch(this.blockDescriptor(blob, block), () => this.getBlock(url, block))
    }

    pumpProfile() {
        // Learn the *order*, not just a static boot bundle. Keep the next few
        // blocks in flight, but only advance the prediction horizon when the
        // guest actually touches a profiled block. Wrong workloads do not
        // force download of the entire training run before starting.
        const end = Math.min(this.profileItems.length, this.profileDemandPosition + 1 + PROFILE_LOOKAHEAD)
        while (!this.signal?.aborted && this.prefetchActive < MAX_PREFETCH && this.profileNext < end) {
            const {url, block} = this.profileItems[this.profileNext++]
            this.prefetchBlock(url, block)
        }
    }

    warmIndexes(url) {
        if (!this.parallel) return
        const start = url === this.imageUrl.href ? 0 : this.indexOrder.indexOf(url) + 1
        for (let i = start; i < Math.min(this.indexOrder.length, start + MAX_PREFETCH); i++) {
            const indexUrl = this.indexOrder[i]
            if (this.indexAttempted.has(indexUrl)) continue
            if (this.prefetchActive >= MAX_PREFETCH) break
            this.indexAttempted.add(indexUrl)
            this.prefetch(this.metadata.get(indexUrl), () => this.getMetadata(indexUrl))
        }
    }

    noteDemand(url, block) {
        const blob = this.blobs.get(url)
        const sha256 = blob.blocks[block]
        const key = url + '#' + block
        const position = this.profilePositions.get(key)
        if (position !== undefined && position > this.profileDemandPosition) {
            this.profileDemandPosition = position
            this.profileNext = Math.max(this.profileNext, position + 1)
        }
        this.stats.demandBlockReads++
        if (this.prefetchMarked.delete(sha256)) this.stats.prefetchDemandHits++
        if (this.traceSeen && this.traceSeen.size < MAX_TRACE_BLOCKS) {
            if (!this.traceSeen.has(key)) {
                this.traceSeen.add(key)
                this.stats.demandTrace.push([blob.path, block, sha256])
            }
        }
    }

    async response(url, {start, length, signal} = {}) {
        if (this.metadata.has(url)) {
            assert(start === undefined, 'metadata must be fetched in full')
            const descriptor = this.metadata.get(url)
            if (this.prefetchMarked.delete(descriptor.sha256)) this.stats.prefetchDemandHits++
            const pending = this.getMetadata(url)
            this.warmIndexes(url)
            return byteResponse(await pending)
        }
        const blob = this.blobs.get(url)
        if (!blob) return null
        assert(Number.isSafeInteger(start) && start >= 0 && Number.isSafeInteger(length) && length >= 0,
            'TAR read requires a bounded byte range')
        let offset = Math.min(start, blob.size)
        const end = offset + Math.min(length, blob.size - offset)
        const cache = this
        let cancelled = false
        const stream = new ReadableStream({
            async pull(controller) {
                if (cancelled) return
                abortIfNeeded(signal)
                if (offset >= end) {
                    controller.close()
                    return
                }
                const i = Math.floor(offset / BLOCK_SIZE)
                const skip = offset - i * BLOCK_SIZE
                cache.noteDemand(url, i)
                const pending = cache.getBlock(url, i)
                cache.pumpProfile()
                if (cache.parallel) {
                    const last = Math.min(Math.floor((end - 1) / BLOCK_SIZE), i + MAX_PREFETCH)
                    for (let next = i + 1; next <= last; next++) cache.prefetchBlock(url, next)
                }
                const block = await pending
                if (cancelled) return
                abortIfNeeded(signal)
                const n = Math.min(end - offset, block.length - skip)
                assert(n > 0, 'short verified block')
                cache.stats.demandBytes += n
                // Do not expose a mutable view of session-verified bytes to
                // stream consumers (or allow them to detach its buffer).
                controller.enqueue(cache.memoryBudget ? block.slice(skip, skip + n) : block.subarray(skip, skip + n))
                offset += n
            },
            cancel() { cancelled = true },
        }, {highWaterMark: 0})
        // The RPC reader expects EOF if its requested window passes TAR EOF;
        // do not create Content-Range for an empty body.
        return new Response(stream, {status: 206})
    }

    async preload({concurrency = 4, onProgress = () => {}} = {}) {
        assert(this.store, 'preload requires OPFS and Web Locks')
        const items = new Map()
        for (const [url, descriptor] of this.metadata) {
            items.set(descriptor.sha256, {descriptor, read: options => this.getMetadata(url, options)})
        }
        for (const [url, blob] of this.blobs) {
            for (let i = 0; i < blob.blocks.length; i++) {
                const descriptor = this.blockDescriptor(blob, i)
                items.set(descriptor.sha256, {descriptor, read: options => this.getBlock(url, i, options)})
            }
        }
        const tasks = [...items.values()]
        const totalBytes = tasks.reduce((sum, item) => sum + item.descriptor.size, 0)
        assert(totalBytes <= this.store.budget, 'preload would exceed image cache budget')
        // Protect this image's entries from eviction by this preload. Other
        // tabs may still evict them; final verification is a point-in-time
        // result, not a persistent offline pin or lease guarantee.
        const protectedHashes = new Set(items.keys())
        let cursor = 0
        let completedBytes = 0
        let failure
        onProgress({completedBytes, totalBytes})
        async function worker() {
            try {
                while (!failure && cursor < tasks.length) {
                    const item = tasks[cursor++]
                    await item.read({required: true, protectedHashes})
                    completedBytes += item.descriptor.size
                    onProgress({completedBytes, totalBytes})
                }
            } catch (error) {
                failure ??= error
            }
        }
        await Promise.all(Array.from({length: Math.max(1, Math.min(8, concurrency | 0))}, worker))
        if (failure) throw failure
        for (const item of tasks) {
            abortIfNeeded(this.signal)
            assert(await this.store.get(item.descriptor), 'preloaded cache was evicted')
        }
        return {completedBytes, totalBytes}
    }
}
