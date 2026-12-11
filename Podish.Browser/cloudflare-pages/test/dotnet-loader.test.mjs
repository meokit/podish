import assert from 'node:assert/strict'
import {test} from 'node:test'
import {onRequestGet, onRequestHead} from '../functions/_framework/dotnet.js.ts'

test('stable loader alias reuses the asset but is never browser-cacheable', async () => {
    const content = 'export const dotnet = {}'
    const response = await onRequestGet({next: async () => new Response(content, {
        headers: {
            'Content-Type': 'application/javascript',
            'Cache-Control': 'public, max-age=14400',
            'ETag': '"release-hash"',
        },
    })})
    assert.equal(await response.text(), content)
    assert.equal(response.headers.get('cache-control'), 'no-store, max-age=0, must-revalidate')
    assert.equal(response.headers.get('content-type'), 'application/javascript')
    assert.equal(response.headers.get('etag'), '"release-hash"')
    assert.equal(response.headers.get('cross-origin-opener-policy'), 'same-origin')
    assert.equal(response.headers.get('cross-origin-embedder-policy'), 'require-corp')
    assert.equal(response.headers.get('cross-origin-resource-policy'), 'same-origin')
})

test('HEAD and 304 preserve the static asset response status without a body', async () => {
    for (const status of [200, 304, 404]) {
        const response = await onRequestHead({next: async () => new Response(null, {status})})
        assert.equal(response.status, status)
        assert.equal(await response.text(), '')
        assert.match(response.headers.get('cache-control'), /no-store/)
    }
})
