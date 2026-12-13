// Browser-only immutable prepared image cache. No guest/private data lives
// here. Every object (including cached blocks) is verified against the
// trusted sidecar for the selected image. No persistence is required to boot.
import {fetchGzipPackBlock, validateGzipPack} from './image-cache-compression.js'

const BLOCK_SIZE = 1024 * 1024
const MAX_METADATA = 64 * 1024 * 1024
const DEFAULT_RAM_BUDGET = 128 * 1024 * 1024
const OPFS_METADATA_CONCURRENCY = 32
const OPFS_BATCH_SIZE = 8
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

function cacheKey({sha256, size}) {
    return sha256 + ':' + size
}

async function hash(bytes) {
    const value = await globalThis.crypto.subtle.digest('SHA-256', bytes)
    return Array.from(new Uint8Array(value), b => b.toString(16).padStart(2, '0')).join('')
}

async function verify(bytes, descriptor, metrics, prefix) {
    if (bytes.byteLength !== descriptor.size) return false
    const start = performance.now()
    try {
        return await hash(bytes) === descriptor.sha256
    } finally {
        metrics[prefix + 'HashCalls']++
        metrics[prefix + 'HashBytes'] += bytes.byteLength
        metrics[prefix + 'HashMs'] += performance.now() - start
    }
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

export function imageCacheOptions(search = globalThis.location?.search ?? '') {
    const params = new URLSearchParams(search)
    const requested = params.get('imageCache')
    const mode = requested === 'off' || requested === 'preload' ? requested : 'on'
    const raw = Number(params.get('imageCacheMiB'))
    const budget = params.has('imageCacheMiB') && Number.isInteger(raw) && raw >= 1 && raw <= 16384
        ? raw * 1024 * 1024 : 2048 * 1024 * 1024
    const ramMiB = Number(params.get('imageCacheRamMiB'))
    const memoryMiB = Number(params.get('imageCacheMemoryMiB'))
    let ramBudget = DEFAULT_RAM_BUDGET
    if (params.has('imageCacheRamMiB') && Number.isInteger(ramMiB) && ramMiB >= 0 && ramMiB <= 1024)
        ramBudget = ramMiB * BLOCK_SIZE
    else if (!params.has('imageCacheRamMiB') && params.has('imageCacheMemoryMiB') &&
        Number.isInteger(memoryMiB) && memoryMiB >= 0 && memoryMiB <= 32)
        ramBudget = memoryMiB * BLOCK_SIZE
    const policy = params.get('imageIo')
    return {
        mode, budget, ramBudget, memoryBudget: ramBudget,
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
        this.metrics = {
            opfsReadCalls: 0, opfsReadBytes: 0, opfsReadMs: 0,
            opfsHashCalls: 0, opfsHashBytes: 0, opfsHashMs: 0,
            opfsPutCalls: 0, opfsPutMs: 0,
            opfsWriteCalls: 0, opfsWriteMs: 0,
            opfsEntriesCalls: 0, opfsEntriesFiles: 0, opfsEntriesMs: 0,
        }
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
            const entries = (await this.entries({strict: true})).sort((a, b) => a.timestamp - b.timestamp)
            let total = entries.reduce((sum, entry) => sum + entry.size, 0)
            for (const entry of entries) {
                if (total <= this.budget) break
                await this.directory.removeEntry(entry.name)
                total -= entry.size
            }
        })
    }

    async get(descriptor) {
        let bytes
        const start = performance.now()
        try {
            const handle = await this.directory.getFileHandle(descriptor.sha256)
            const file = await handle.getFile()
            if (file.size !== descriptor.size) return null
            bytes = new Uint8Array(await file.arrayBuffer())
            this.metrics.opfsReadBytes += bytes.byteLength
        } catch {
            return null
        } finally {
            this.metrics.opfsReadCalls++
            this.metrics.opfsReadMs += performance.now() - start
        }
        try {
            return await verify(bytes, descriptor, this.metrics, 'opfs') ? bytes : null
        } catch {
            return null
        }
    }

    async entries({strict = false} = {}) {
        const start = performance.now()
        const entries = []
        const pending = []
        let failure
        async function readEntry(name, handle) {
            try {
                const file = await handle.getFile()
                return {name, size: file.size, timestamp: file.lastModified}
            } catch (error) {
                // A disappeared entry is harmless. A strict inventory must
                // account for every other file before making space for a write.
                if (strict && error.name !== 'NotFoundError') failure ??= error
                return null
            }
        }
        async function collectEntries() {
            for (const entry of await Promise.all(pending)) {
                if (entry) entries.push(entry)
            }
            pending.length = 0
            if (failure) throw failure
        }
        try {
            for await (const [name, handle] of this.directory.entries()) {
                if (handle.kind !== 'file' || !HEX.test(name)) continue
                this.metrics.opfsEntriesFiles++
                pending.push(readEntry(name, handle))
                if (pending.length === OPFS_METADATA_CONCURRENCY) await collectEntries()
            }
            await collectEntries()
            return entries
        } finally {
            // If iteration failed, settle the already issued reads before
            // releasing the inventory's Web Lock.
            await Promise.all(pending)
            this.metrics.opfsEntriesCalls++
            this.metrics.opfsEntriesMs += performance.now() - start
        }
    }

    #batch = null

    async put(descriptor, bytes, {protectedHashes = new Set()} = {}) {
        if (descriptor.size > this.budget || descriptor.size !== bytes.byteLength) return false
        const start = performance.now()
        this.metrics.opfsPutCalls++
        try {
            return await new Promise(resolve => {
                const job = {descriptor, bytes, protectedHashes, resolve}
                if (this.#batch && this.#batch.length < OPFS_BATCH_SIZE) {
                    this.#batch.push(job)
                } else {
                    this.#batch = [job]
                    void this.#publish(this.#batch)
                }
            })
        } finally {
            this.metrics.opfsPutMs += performance.now() - start
        }
    }

    async #publish(batch) {
        try {
            await this.locks.request(CACHE_LOCK, async () => {
                // Only reuse space accounting inside this exclusive lock. Admit
                // arrivals during I/O, but never wait for more work under lock.
                let free = 0
                for (const job of batch) {
                    try {
                        const remaining = await this.#write(job, free)
                        job.resolve(remaining !== null)
                        free = remaining ?? 0
                    } catch {
                        free = 0
                        job.resolve(false)
                    }
                }
                if (this.#batch === batch) this.#batch = null
            })
        } catch {
            if (this.#batch === batch) this.#batch = null
            for (const job of batch) job.resolve(false)
        }
    }

    async #write({descriptor, bytes, protectedHashes}, free) {
        if (await this.get(descriptor)) return free
        const remove = async name => {
            try {
                await this.directory.removeEntry(name)
            } catch (error) {
                if (error.name !== 'NotFoundError') throw error
            }
        }
        // Removing a corrupt object can only increase our lower bound on free
        // space. Re-inventory for eviction to include earlier writes in this batch.
        await remove(descriptor.sha256)
        let candidates
        const inventory = async () => {
            const entries = await this.entries({strict: true})
            free = this.budget - entries.reduce((sum, entry) => sum + entry.size, 0)
            candidates = entries.filter(entry => !protectedHashes.has(entry.name))
                .sort((a, b) => a.timestamp - b.timestamp)
        }
        const evictOldest = async () => {
            if (!candidates) await inventory()
            const victim = candidates.shift()
            if (!victim) return false
            await remove(victim.name)
            free += victim.size
            return true
        }
        if (free < descriptor.size) await inventory()
        while (free < descriptor.size) {
            if (!await evictOldest()) return null
        }
        for (;;) {
            let stream
            const writeStart = performance.now()
            try {
                const handle = await this.directory.getFileHandle(descriptor.sha256, {create: true})
                stream = await handle.createWritable()
                await stream.write(bytes)
                await stream.close()
                return free - descriptor.size
            } catch (error) {
                await stream?.abort().catch(() => {})
                await remove(descriptor.sha256)
                if (error.name !== 'QuotaExceededError' || !await evictOldest()) return null
            } finally {
                this.metrics.opfsWriteCalls++
                this.metrics.opfsWriteMs += performance.now() - writeStart
            }
        }
    }
}

export class PreparedImageCache {
    #ram = new Map()
    #inFlight = new Map()
    #disposed = false
    #pendingWrites = new Map()
    #onAbort = () => this.dispose()

    constructor(imageUrl, {
        store, fetcher = globalThis.fetch.bind(globalThis), signal,
        policy = 'parallel', memoryBudget, ramBudget = memoryBudget ?? DEFAULT_RAM_BUDGET,
        trace = false, profile, mode, compression = true,
    } = {}) {
        this.imageUrl = new URL(imageUrl, globalThis.location?.href)
        this.store = store
        this.fetcher = fetcher
        this.signal = signal
        assert(Number.isSafeInteger(ramBudget) && ramBudget >= 0, 'invalid memory cache budget')
        this.ramBudget = policy === 'baseline' ? 0 : ramBudget
        this.blobs = new Map()
        this.metadata = new Map()
        this.counters = {
            // Keep the original hit/cacheBytes fields as OPFS hit metrics.
            hits: 0, misses: 0, networkBytes: 0, cacheBytes: 0, storedBytes: 0,
            opfsHits: 0, opfsBytes: 0, ramHits: 0, ramBytes: 0,
            ramResidentBytes: 0, ramPeakBytes: 0, ramEvictions: 0,
            networkMs: 0, networkHashCalls: 0, networkHashBytes: 0, networkHashMs: 0,
            policy: policy === 'baseline' ? 'baseline' : 'parallel',
            prefetchIssued: 0, prefetchDemandHits: 0, prefetchErrors: 0,
            demandBlockReads: 0, demandBytes: 0, wireBlockBytes: 0, compressedBlocks: 0, packFallbacks: 0,
        }
        this.compression = compression
        this.packUrls = new Map()
        this.failedPacks = new Set()
        this.parallel = mode !== 'preload' && this.counters.policy === 'parallel'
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
        if (trace) this.counters.demandTrace = []
        signal?.addEventListener('abort', this.#onAbort, {once: true})
    }

    get stats() {
        return {
            ...this.counters, ...this.store?.metrics, pendingWrites: this.#pendingWrites.size, ramBudget: this.ramBudget,
            memoryHits: this.counters.ramHits, memoryBytes: this.counters.ramBytes,
            memoryResidentBytes: this.counters.ramResidentBytes, memoryPeakBytes: this.counters.ramPeakBytes,
        }
    }

    dispose() {
        this.#disposed = true
        this.signal?.removeEventListener('abort', this.#onAbort)
        this.#ram.clear()
        this.prefetchMarked.clear()
        this.counters.ramResidentBytes = 0
    }

    #remember(key, bytes) {
        if (this.#disposed || bytes.byteLength > this.ramBudget || this.ramBudget === 0) return
        if (this.#ram.delete(key)) {
            this.#ram.set(key, bytes)
            return
        }
        while (this.counters.ramResidentBytes + bytes.byteLength > this.ramBudget) {
            const [oldKey, oldBytes] = this.#ram.entries().next().value
            this.#ram.delete(oldKey)
            this.prefetchMarked.delete(oldKey)
            this.counters.ramResidentBytes -= oldBytes.byteLength
            this.counters.ramEvictions++
        }
        this.#ram.set(key, bytes)
        this.counters.ramResidentBytes += bytes.byteLength
        this.counters.ramPeakBytes = Math.max(this.counters.ramPeakBytes, this.counters.ramResidentBytes)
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
        const settings = {...imageCacheOptions(), ...options}
        const store = options.store ?? await OpfsImageStore.open(settings.budget)
        const cache = new PreparedImageCache(url, {...settings, store, fetcher})
        try {
            await cache.initialize(sidecar)
            return cache
        } catch (error) {
            cache.dispose()
            throw error
        }
    }

    async initialize(sidecar) {
        assert(sidecar?.version === 1 && sidecar.blockSize === BLOCK_SIZE
            && Array.isArray(sidecar.layers) && sidecar.layers.length > 0, 'unsupported sidecar')
        validateDescriptor(sidecar.image, MAX_METADATA)
        this.metadata.set(this.imageUrl.href, sidecar.image)
        const image = JSON.parse(decoder.decode(await this.#getMetadata(this.imageUrl.href)))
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
                    this.counters.packFallbacks++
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

    async #lookup(descriptor, readNetwork, {required = false, protectedHashes, deferWrite = false} = {}) {
        abortIfNeeded(this.signal)
        assert(!this.#disposed, 'session disposed')
        const key = cacheKey(descriptor)
        // Required/preload callers must verify current persistent storage,
        // even if the same bytes are already verified in this session's RAM.
        const useRam = !required && this.ramBudget > 0
        if (useRam) {
            const bytes = this.#ram.get(key)
            if (bytes) {
                this.#ram.delete(key)
                this.#ram.set(key, bytes)
                this.counters.ramHits++
                this.counters.ramBytes += bytes.length
                return bytes
            }
        }
        // Dedupe overlapping ranges, concurrent reads and prefetches in this
        // client by the verified byte identity (not URL or requested length).
        // Keep required persistence independent from ordinary demand reads.
        const flightKey = required ? 'required:' + key : key
        let promise = this.#inFlight.get(flightKey)
        if (!promise) {
            promise = (async () => {
                // A required read or an LRU miss may race a previous deferred
                // write. Let it settle, then verify the actual file as usual.
                const writing = this.#pendingWrites.get(key)
                if (writing) await writing
                let bytes = await this.store?.get(descriptor)
                if (bytes) {
                    this.counters.hits++
                    this.counters.cacheBytes += bytes.length
                    this.counters.opfsHits++
                    this.counters.opfsBytes += bytes.length
                    return {bytes, persisted: true}
                }
                this.counters.misses++
                const start = performance.now()
                try {
                    bytes = await readNetwork()
                } finally {
                    this.counters.networkMs += performance.now() - start
                }
                abortIfNeeded(this.signal)
                assert(await verify(bytes, descriptor, this.counters, 'network'), 'content digest or size mismatch')
                this.counters.networkBytes += bytes.length
                abortIfNeeded(this.signal)
                if (!this.store) return {bytes, persisted: false}
                const publish = async () => {
                    const persisted = await this.store.put(descriptor, bytes, {protectedHashes})
                    if (persisted) this.counters.storedBytes += bytes.length
                    return persisted
                }
                // Serve verified TAR bytes while OPFS publishes them. Bound
                // retained buffers and backpressure demand when storage lags.
                if (deferWrite && this.parallel && !required && bytes.length <= this.ramBudget &&
                    this.#pendingWrites.size < OPFS_BATCH_SIZE) {
                    this.#pendingWrites.set(key, publish().catch(() => false)
                        .finally(() => this.#pendingWrites.delete(key)))
                    return {bytes, persisted: false}
                }
                return {bytes, persisted: await publish()}
            })().finally(() => this.#inFlight.delete(flightKey))
            this.#inFlight.set(flightKey, promise)
        }
        const result = await promise
        abortIfNeeded(this.signal)
        assert(!this.#disposed, 'session disposed')
        assert(!required || result.persisted, 'persistent cache storage exhausted or unavailable')
        if (useRam) this.#remember(key, result.bytes)
        return result.bytes
    }

    #getMetadata(url, options) {
        const descriptor = this.metadata.get(url)
        assert(descriptor, 'unrecognized metadata')
        return this.#lookup(descriptor, async () => {
            const response = await this.fetcher(url, {signal: this.signal, cache: 'no-cache'})
            assert(response.status === 200, `HTTP ${response.status} reading metadata`)
            return boundedBody(response, descriptor.size)
        }, options)
    }

    async getMetadata(url, options) {
        return (await this.#getMetadata(url, options)).slice()
    }

    blockDescriptor(blob, i) {
        return {
            sha256: blob.blocks[i],
            size: Math.min(BLOCK_SIZE, blob.size - i * BLOCK_SIZE),
        }
    }

    #getBlock(url, i, options) {
        const blob = this.blobs.get(url)
        const descriptor = this.blockDescriptor(blob, i)
        return this.#lookup(descriptor, async () => {
            const packUrl = this.packUrls.get(url)
            if (packUrl && !this.failedPacks.has(url) && blob.pack.chunks[i].length < descriptor.size) {
                try {
                    const bytes = await fetchGzipPackBlock(blob, this.imageUrl.href, i, {
                        signal: this.signal, fetchImpl: this.fetcher, packUrl,
                    })
                    this.counters.wireBlockBytes += blob.pack.chunks[i].length
                    this.counters.compressedBlocks++
                    return bytes
                } catch {
                    abortIfNeeded(this.signal)
                    this.failedPacks.add(url)
                    this.counters.packFallbacks++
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
            this.counters.wireBlockBytes += bytes.byteLength
            return bytes
        }, options)
    }

    async getBlock(url, i, options) {
        return (await this.#getBlock(url, i, options)).slice()
    }

    // A shared bounded speculative queue. Demand never waits for a prefetch
    // slot; overlapping work joins the verified content promise in lookup().
    prefetch(descriptor, read) {
        if (this.#disposed || this.signal?.aborted || this.prefetchActive >= MAX_PREFETCH) return false
        const key = cacheKey(descriptor)
        if (this.#ram.has(key) || this.#inFlight.has(key)) return false
        // Without OPFS, never issue speculation we cannot retain.
        if (descriptor.size > this.ramBudget && (!this.store || descriptor.size > this.store.budget)) return false
        this.prefetchActive++
        this.prefetchMarked.add(key)
        this.counters.prefetchIssued++
        void read().catch(() => {
            this.counters.prefetchErrors++
            this.prefetchMarked.delete(key)
        }).finally(() => {
            this.prefetchActive--
            if (!this.#ram.has(key)) this.prefetchMarked.delete(key)
            this.pumpProfile()
        })
        return true
    }

    prefetchBlock(url, block) {
        const blob = this.blobs.get(url)
        if (block < 0 || block >= blob.blocks.length) return false
        return this.prefetch(this.blockDescriptor(blob, block), () => this.#getBlock(url, block, {deferWrite: true}))
    }

    pumpProfile() {
        // Learn the *order*, not just a static boot bundle. Keep the next few
        // blocks in flight, but only advance the prediction horizon when the
        // guest actually touches a profiled block. Wrong workloads do not
        // force download of the entire training run before starting.
        const end = Math.min(this.profileItems.length, this.profileDemandPosition + 1 + PROFILE_LOOKAHEAD)
        while (!this.#disposed && !this.signal?.aborted && this.prefetchActive < MAX_PREFETCH && this.profileNext < end) {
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
            this.prefetch(this.metadata.get(indexUrl), () => this.#getMetadata(indexUrl))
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
        this.counters.demandBlockReads++
        if (this.prefetchMarked.delete(cacheKey(this.blockDescriptor(blob, block)))) this.counters.prefetchDemandHits++
        if (this.traceSeen && this.traceSeen.size < MAX_TRACE_BLOCKS) {
            if (!this.traceSeen.has(key)) {
                this.traceSeen.add(key)
                this.counters.demandTrace.push([blob.path, block, sha256])
            }
        }
    }

    async #openSource(url, {start, length, signal} = {}) {
        let cancelled = false
        const cancel = () => { cancelled = true }
        if (this.metadata.has(url)) {
            assert(start === undefined, 'metadata must be fetched in full')
            const descriptor = this.metadata.get(url)
            if (this.prefetchMarked.delete(cacheKey(descriptor))) this.counters.prefetchDemandHits++
            const pending = this.#getMetadata(url)
            this.warmIndexes(url)
            const bytes = await pending
            let offset = 0
            return {
                status: 200, cancel,
                async pull(maxLength) {
                    abortIfNeeded(signal)
                    if (cancelled || offset === bytes.length) return null
                    const next = Math.min(bytes.length, offset + maxLength)
                    const view = bytes.subarray(offset, next)
                    offset = next
                    return view
                },
            }
        }
        const blob = this.blobs.get(url)
        if (!blob) return null
        assert(Number.isSafeInteger(start) && start >= 0 && Number.isSafeInteger(length) && length >= 0,
            'TAR read requires a bounded byte range')
        let offset = Math.min(start, blob.size)
        const end = offset + Math.min(length, blob.size - offset)
        let lastIndex = -1
        let block
        const cache = this
        return {
            // A caller whose requested range passes the TAR length sees EOF.
            status: 206, cancel,
            async pull(maxLength) {
                abortIfNeeded(signal)
                if (cancelled || offset >= end) return null
                const index = Math.floor(offset / BLOCK_SIZE)
                const skip = offset - index * BLOCK_SIZE
                if (index !== lastIndex) {
                    cache.noteDemand(url, index)
                    const pending = cache.#getBlock(url, index, {deferWrite: true})
                    cache.pumpProfile()
                    if (cache.parallel) {
                        const last = Math.min(Math.floor((end - 1) / BLOCK_SIZE), index + MAX_PREFETCH)
                        for (let next = index + 1; next <= last; next++) cache.prefetchBlock(url, next)
                    }
                    block = await pending
                    lastIndex = index
                }
                if (cancelled) return null
                abortIfNeeded(signal)
                const n = Math.min(maxLength, end - offset, block.length - skip)
                assert(n > 0, 'short verified block')
                cache.counters.demandBytes += n
                offset += n
                return block.subarray(skip, skip + n)
            },
        }
    }

    // Trusted RPC consumer. The callback copies from the verified view
    // synchronously into a claimed Wasm destination before returning.
    async openHttpReader(url, options) {
        const source = await this.#openSource(url, options)
        if (!source) return null
        return {
            status: source.status,
            cancel: source.cancel,
            async readInto(maxLength, consume) {
                assert(Number.isSafeInteger(maxLength) && maxLength > 0, 'invalid RPC read length')
                const bytes = await source.pull(maxLength)
                if (bytes === null) return false
                consume(bytes)
                return true
            },
        }
    }

    async response(url, options) {
        const source = await this.#openSource(url, options)
        if (!source) return null
        const stream = new ReadableStream({
            async pull(controller) {
                const bytes = await source.pull(Infinity)
                if (bytes === null) controller.close()
                else controller.enqueue(bytes.slice())
            },
            // Public consumers receive independently owned bytes.
            cancel: source.cancel,
        }, {highWaterMark: 0})
        return new Response(stream, {status: source.status})
    }

    async preload({concurrency = 4, onProgress = () => {}} = {}) {
        assert(this.store, 'preload requires OPFS and Web Locks')
        const items = new Map()
        for (const [url, descriptor] of this.metadata) {
            items.set(descriptor.sha256, {descriptor, read: options => this.#getMetadata(url, options)})
        }
        for (const [url, blob] of this.blobs) {
            for (let i = 0; i < blob.blocks.length; i++) {
                const descriptor = this.blockDescriptor(blob, i)
                items.set(descriptor.sha256, {descriptor, read: options => this.#getBlock(url, i, options)})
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
