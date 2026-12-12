import test from 'node:test'
import assert from 'node:assert/strict'
import {createHash, webcrypto} from 'node:crypto'
import {gzipSync} from 'node:zlib'
import {fetchGzipPackBlock, validateGzipPack} from '../src/image-cache-compression.js'

globalThis.crypto ??= webcrypto
const sha = bytes => createHash('sha256').update(bytes).digest('hex')
const raw = Buffer.from('hello '.repeat(1000))
const zipped = gzipSync(raw)
const packHash = sha(zipped)
const blob = {size: raw.length, blocks: [sha(raw)], pack: {encoding: 'gzip',
    path: `packs/${packHash}.gzpack`, sha256: packHash, size: zipped.length,
    chunks: [{offset: 0, length: zipped.length}]}}
const image = 'https://example.test/root/image.json'
const response = (body = zipped, headers = {}) => new Response(body, {status: 206,
    headers: {'Content-Range': `bytes 0-${zipped.length - 1}/${zipped.length}`, ...headers}})

test('fetches range and verifies decompressed bytes', async () => {
    const result = await fetchGzipPackBlock(blob, image, 0, {fetchImpl: async (url, opts) => {
        assert.equal(url, `https://example.test/root/packs/${packHash}.gzpack`)
        assert.equal(opts.headers.Range, `bytes=0-${zipped.length - 1}`)
        assert.equal(opts.cache, 'no-store')
        return response()
    }})
    assert.deepEqual(Buffer.from(result), raw)
})

test('uses validated URL and cancels rejected response body', async () => {
    const url = validateGzipPack(blob, image)
    let cancelled = false
    const stream = new ReadableStream({cancel() { cancelled = true }})
    await assert.rejects(fetchGzipPackBlock(blob, image, 0, {packUrl: url,
        fetchImpl: async actual => {
            assert.equal(actual, url)
            return new Response(stream, {status: 200})
        }}))
    assert.equal(cancelled, true)
})

test('rejects unsafe descriptors and encoded or incorrect responses', async () => {
    assert.throws(() => validateGzipPack({...blob, pack: {...blob.pack, path: '../oops'}}, image))
    assert.throws(() => validateGzipPack({...blob, pack: {...blob.pack, chunks: [{offset: 1, length: 1}]}}, image))
    await assert.rejects(fetchGzipPackBlock(blob, image, 0, {fetchImpl: async () => response(zipped, {'Content-Encoding': 'gzip'})}))
    await assert.rejects(fetchGzipPackBlock(blob, image, 0, {fetchImpl: async () => new Response(zipped)}))
    await assert.rejects(fetchGzipPackBlock(blob, image, 0, {fetchImpl: async () => response(zipped.subarray(1))}))
    await assert.rejects(fetchGzipPackBlock({...blob, blocks: ['0'.repeat(64)]}, image, 0, {fetchImpl: async () => response()}))
})
