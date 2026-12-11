// Optional gzip-pack transport. The sidecar is trusted like image-cache.json;
// the original per-block SHA-256 remains the authority for returned bytes.
const HEX = /^[a-f0-9]{64}$/
const BLOCK_SIZE = 1024 * 1024

function requireValue(ok, message) {
    if (!ok) throw new Error(`Image cache compression: ${message}`)
}

export function validateGzipPack(blob, imageUrl) {
    const pack = blob?.pack
    requireValue(pack && pack.encoding === 'gzip' && HEX.test(pack.sha256)
        && Number.isSafeInteger(pack.size) && pack.size > 0, 'invalid pack descriptor')
    requireValue(typeof pack.path === 'string' && !pack.path.startsWith('/')
        && !pack.path.split('/').includes('..') && !/[:?#%\\]/.test(pack.path)
        && pack.path === `packs/${pack.sha256}.gzpack`, 'unsafe pack path')
    const base = new URL(imageUrl)
    const url = new URL(pack.path, base)
    requireValue(url.origin === base.origin, 'cross-origin pack')
    requireValue(Number.isSafeInteger(blob.size) && blob.size > 0
        && Array.isArray(blob.blocks) && blob.blocks.length === Math.ceil(blob.size / BLOCK_SIZE)
        && blob.blocks.every(hash => HEX.test(hash)) && Array.isArray(pack.chunks)
        && pack.chunks.length === blob.blocks.length, 'invalid block list')
    let end = 0
    for (const chunk of pack.chunks) {
        requireValue(Number.isSafeInteger(chunk.offset) && chunk.offset === end
            && Number.isSafeInteger(chunk.length) && chunk.length > 0
            && chunk.length <= BLOCK_SIZE + 65536, 'invalid chunk')
        end += chunk.length
        requireValue(Number.isSafeInteger(end) && end <= pack.size, 'chunk outside pack')
    }
    requireValue(end === pack.size, 'pack size mismatch')
    return url.href
}

async function readBounded(stream, expected) {
    requireValue(stream, 'missing response body')
    const reader = stream.getReader()
    const output = new Uint8Array(expected)
    let size = 0
    try {
        for (;;) {
            const {value, done} = await reader.read()
            if (done) break
            requireValue(size + value.byteLength <= expected, 'body too large')
            output.set(value, size)
            size += value.byteLength
        }
        requireValue(size === expected, 'body too short')
        return output
    } finally {
        await reader.cancel().catch(() => {})
        reader.releaseLock()
    }
}

// Returns an uncompressed, verified Uint8Array, or throws; caller owns fallback.
export async function fetchGzipPackBlock(blob, imageUrl, blockIndex, {signal, fetchImpl = fetch, packUrl} = {}) {
    // packUrl is only for URLs previously returned by validateGzipPack for this blob.
    const url = packUrl ?? validateGzipPack(blob, imageUrl)
    requireValue(Number.isInteger(blockIndex) && blockIndex >= 0 && blockIndex < blob.blocks.length,
        'invalid block index')
    requireValue(typeof globalThis.DecompressionStream === 'function', 'gzip decompression unavailable')
    const chunk = blob.pack.chunks[blockIndex]
    const last = chunk.offset + chunk.length - 1
    const response = await fetchImpl(url, {headers: {Range: `bytes=${chunk.offset}-${last}`}, signal, cache: 'no-store'})
    if (!(response.status === 206 && !response.headers.has('Content-Encoding')
        && response.headers.get('Content-Range') === `bytes ${chunk.offset}-${last}/${blob.pack.size}`)) {
        await response.body?.cancel().catch(() => {})
        throw new Error('Image cache compression: invalid range response')
    }
    const compressed = await readBounded(response.body, chunk.length)
    const rawSize = Math.min(BLOCK_SIZE, blob.size - blockIndex * BLOCK_SIZE)
    const raw = await readBounded(new Blob([compressed]).stream().pipeThrough(new DecompressionStream('gzip')), rawSize)
    const digest = new Uint8Array(await crypto.subtle.digest('SHA-256', raw))
    const hash = Array.from(digest, byte => byte.toString(16).padStart(2, '0')).join('')
    requireValue(hash === blob.blocks[blockIndex], 'block digest mismatch')
    return raw
}
