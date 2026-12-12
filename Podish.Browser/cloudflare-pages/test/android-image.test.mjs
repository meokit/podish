import assert from 'node:assert/strict'
import {test} from 'node:test'
import {serveAndroidObject} from '../lib/android-image.ts'

const fileName = 'a'.repeat(64) + '.tar'
const content = new Uint8Array([1, 2, 3, 4, 5, 6])
function fixture(path = [fileName], method = 'GET', range = null, prefix = 'andish/android') {
    const calls = []
    const metadata = {size: content.length, httpEtag: '"abc"', httpMetadata: {
        contentType: 'application/octet-stream',
    }}
    const bucket = {
        async head(key) { calls.push(['head', key]); return metadata },
        async get(key, options) {
            calls.push(['get', key, options])
            const r = options?.range
            const bytes = r?.suffix ? content.slice(-r.suffix)
                : r ? content.slice(r.offset, r.offset + r.length) : content
            return {...metadata, body: bytes}
        },
    }
    return {calls, context: {
        params: {path}, env: {ROOTFS_BUCKET: bucket, ANDROID_IMAGE_PREFIX: prefix},
        request: new Request('https://andish.meokit.com/android/blobs/' + fileName,
            {method, headers: range ? {Range: range} : {}}),
    }}
}

test('range GET serves canonical R2 bytes', async () => {
    const {context, calls} = fixture([fileName], 'GET', 'bytes=2-4')
    const r = await serveAndroidObject(context, 'blobs')
    assert.equal(r.status, 206)
    assert.equal(r.headers.get('content-range'), 'bytes 2-4/6')
    assert.equal(r.headers.get('content-length'), '3')
    assert.equal(r.headers.get('cross-origin-resource-policy'), 'same-origin')
    assert.deepEqual(new Uint8Array(await r.arrayBuffer()), content.slice(2, 5))
    assert.equal(calls[0][1], 'andish/android/blobs/' + fileName)
})

test('HEAD needs only R2 metadata', async () => {
    const {context, calls} = fixture([fileName], 'HEAD')
    const r = await serveAndroidObject(context, 'blobs')
    assert.equal(r.status, 200)
    assert.equal(r.headers.get('content-length'), '6')
    assert.equal(await r.text(), '')
    assert.equal(calls.length, 1)
})

test('invalid range is rejected without reading object', async () => {
    const {context, calls} = fixture([fileName], 'GET', 'bytes=6-7')
    const r = await serveAndroidObject(context, 'blobs')
    assert.equal(r.status, 416)
    assert.equal(r.headers.get('content-range'), 'bytes */6')
    assert.equal(calls.length, 1)
})

test('only canonical object names are exposed by configured Android route', async () => {
    for (const path of [['..', fileName], ['rootfs.tar'], ['other/' + fileName], ['%2e%2e']]) {
        const {context, calls} = fixture(path)
        assert.equal((await serveAndroidObject(context, 'blobs')).status, 404)
        assert.equal(calls.length, 0)
    }
    const {context, calls} = fixture([fileName], 'GET', null, '')
    assert.equal((await serveAndroidObject(context, 'blobs')).status, 404)
    assert.equal(calls.length, 0)
})

test('gzip pack range is opaque immutable content and only canonical names are exposed', async () => {
    const pack = 'b'.repeat(64) + '.gzpack'
    const {context, calls} = fixture([pack], 'GET', 'bytes=1-3')
    const r = await serveAndroidObject(context, 'packs')
    assert.equal(r.status, 206)
    assert.equal(r.headers.get('content-range'), 'bytes 1-3/6')
    assert(r.headers.get('cache-control').includes('no-transform'))
    assert.equal(r.headers.get('content-type'), 'application/octet-stream')
    assert.equal(r.headers.get('content-encoding'), null)
    assert.deepEqual(new Uint8Array(await r.arrayBuffer()), content.slice(1, 4))
    assert.equal(calls[0][1], 'andish/android/packs/' + pack)
    for (const path of [[fileName], ['../' + pack], ['..', pack]]) {
        const rejected = fixture(path)
        assert.equal((await serveAndroidObject(rejected.context, 'packs')).status, 404)
        assert.equal(rejected.calls.length, 0)
    }
})

test('startup snapshot routes serve only canonical immutable byte ranges', async () => {
    const name = 'c'.repeat(64) + '.podish-snapshot'
    const {context, calls} = fixture([name], 'GET', 'bytes=1-3')
    const response = await serveAndroidObject(context, 'snapshots')
    assert.equal(response.status, 206)
    assert.equal(response.headers.get('content-range'), 'bytes 1-3/6')
    assert.match(response.headers.get('cache-control'), /no-transform/)
    assert.equal(response.headers.get('content-encoding'), null)
    assert.deepEqual(new Uint8Array(await response.arrayBuffer()), content.slice(1, 4))
    assert.equal(calls[0][1], 'andish/android/snapshots/' + name)
    for (const path of [[fileName], ['../' + name], ['..', name]]) {
        const rejected = fixture(path)
        assert.equal((await serveAndroidObject(rejected.context, 'snapshots')).status, 404)
        assert.equal(rejected.calls.length, 0)
    }
})
