// Browser-only immutable prepared image cache. No guest/private data lives
// here. Every object (including cached blocks) is verified against the
// trusted sidecar for the selected image. No persistence is required to boot.
const BLOCK_SIZE = 1024 * 1024
const MAX_METADATA = 64 * 1024 * 1024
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
    return {mode, budget}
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
    constructor(imageUrl, {store, fetcher = globalThis.fetch.bind(globalThis), signal} = {}) {
        this.imageUrl = new URL(imageUrl, globalThis.location?.href)
        this.store = store
        this.fetcher = fetcher
        this.signal = signal
        this.blobs = new Map()
        this.metadata = new Map()
        this.inFlight = new Map()
        this.stats = {hits: 0, misses: 0, networkBytes: 0, cacheBytes: 0, storedBytes: 0}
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
            this.metadata.set(indexUrl, index)
        }
    }

    async lookup(descriptor, readNetwork, {required = false, protectedHashes} = {}) {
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
                    return {bytes, persisted: true}
                }
                this.stats.misses++
                bytes = await readNetwork()
                abortIfNeeded(this.signal)
                assert(await verify(bytes, descriptor), 'content digest or size mismatch')
                this.stats.networkBytes += bytes.length
                const persisted = await this.store?.put(descriptor, bytes, {protectedHashes}) ?? false
                if (persisted) this.stats.storedBytes += bytes.length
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
            return boundedBody(response, descriptor.size)
        }, options)
    }

    async response(url, {start, length, signal} = {}) {
        if (this.metadata.has(url)) {
            assert(start === undefined, 'metadata must be fetched in full')
            return byteResponse(await this.getMetadata(url))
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
                const block = await cache.getBlock(url, i)
                if (cancelled) return
                abortIfNeeded(signal)
                const n = Math.min(end - offset, block.length - skip)
                assert(n > 0, 'short verified block')
                controller.enqueue(block.subarray(skip, skip + n))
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
