import test from 'node:test'
import assert from 'node:assert/strict'
import {beginTailscaleLogin, discoverTailscaleControlKey, officialAuthorizationUrl} from '../src/tailscale-login.js'

const key = 'mkey:' + 'ab'.repeat(32)
const url = 'https://login.tailscale.com/a/fixture-token'
const okFetch = async () => ({
    ok: true,
    url: 'https://controlplane.tailscale.com/key?v=131',
    text: async () => JSON.stringify({publicKey: key}),
})

function fixture(events = [], authUrl = url) {
    let started, stopped = 0, resumed = 0
    const control = {
        poll: async () => ({state: events.shift() ?? 'Idle', reason: url, unsafeDetail: 'fixture-secret'}),
        authUrl: async () => authUrl,
        continueAuthorization: async () => { resumed++ },
        netmap: async () => ({Node: {StableID: 'fixture'}, Stale: false}),
        stop: async () => { stopped++ },
        exportPrivateIdentity: () => assert.fail('Product called private identity export'),
    }
    return {
        control,
        client: {startControlSession: async config => {
            started = config
            return control
        }},
        get started() { return started },
        get stopped() { return stopped },
        get resumed() { return resumed },
    }
}

test('discover official public key without credentials, redirects or cache', async () => {
    let called
    const fetchImpl = async (address, options) => {
        called = {address, options}
        return okFetch()
    }
    assert.equal(await discoverTailscaleControlKey({fetchImpl}), key)
    assert.equal(called.address, 'https://controlplane.tailscale.com/key?v=131')
    assert.equal(called.options.credentials, 'omit')
    assert.equal(called.options.redirect, 'error')
    assert.equal(called.options.cache, 'no-store')
    assert.equal(called.options.referrerPolicy, 'no-referrer')
    assert.equal(called.options.mode, 'cors')
    for (const response of [
        {ok: false},
        {ok: true, url: 'https://unrelated.invalid/key', text: async () => JSON.stringify({publicKey: key})},
        {ok: true, text: async () => 'broken'},
        {ok: true, text: async () => JSON.stringify({publicKey: 'mkey:' + '00'.repeat(32)})},
        {ok: true, text: async () => JSON.stringify({publicKey: 'fixture-secret'})},
    ]) await assert.rejects(discoverTailscaleControlKey({fetchImpl: async () => response}),
        /^Error: Could not discover the Tailscale control key\.$/)
})

test('official auth URLs accept only exact HTTPS origins and no credentials or fragments', () => {
    assert.equal(officialAuthorizationUrl(url), url)
    assert.equal(officialAuthorizationUrl('https://controlplane.tailscale.com/a/fixture'),
        'https://controlplane.tailscale.com/a/fixture')
    for (const raw of [
        '', 'javascript:alert(1)', 'http://login.tailscale.com/a/fixture',
        'https://login.tailscale.com.evil.invalid/a/fixture-secret',
        'https://login.tailscale.com@evil.invalid/a/fixture-secret',
        'https://evil.invalid@login.tailscale.com/a/fixture-secret',
        'https://login.tailscale.com:444/a/fixture',
        'https://login.tailscale.com/a/fixture#secret',
        'https://login.tailscale.com/a/fixt\nure',
        'https://login.tailscale.com\\a\\fixture',
    ]) assert.throws(() => officialAuthorizationUrl(raw), /Tailscale authorization/)
})

test('interactive login preserves one control session, explicitly follows up, never exposes a key', async () => {
    const f = fixture(['Connecting', 'AuthNeeded', 'Idle', 'Idle', 'Registered', 'Netmap', 'MapChanged'])
    const login = await beginTailscaleLogin(f.client, {fetchImpl: okFetch})
    assert.deepEqual(f.started, {url: 'wss://controlplane.tailscale.com/ts2021',
        controlPublic: key, hostname: 'andish-browser'})
    assert.equal((await login.poll()).state, 'Connecting')
    const authEvent = await login.poll()
    assert.equal(authEvent.state, 'AuthNeeded')
    assert.ok(!JSON.stringify(authEvent).includes('fixture-token'))
    assert.ok(!JSON.stringify(authEvent).includes('fixture-secret'))
    assert.equal(await login.authorizationUrl(), url)
    assert.equal((await login.poll()).state, 'AuthNeeded')
    assert.equal(f.resumed, 0)
    assert.throws(() => login.getControlSession(), /No fresh authorized/)
    await assert.rejects(login.netmap(), /No fresh authorized/)
    await login.followup()
    assert.equal(f.resumed, 1)
    assert.equal(login.state, 'Authorizing')
    await assert.rejects(login.authorizationUrl(), /not awaiting/)
    await assert.rejects(login.followup(), /not awaiting/)
    assert.equal((await login.poll()).state, 'Authorizing')
    assert.equal((await login.poll()).state, 'Registered')
    await assert.rejects(login.netmap(), /No fresh authorized/)
    assert.equal((await login.poll()).state, 'Netmap')
    assert.equal((await login.netmap()).Node.StableID, 'fixture')
    assert.equal(login.getControlSession(), f.control)
    assert.equal((await login.poll()).state, 'MapChanged')
    await assert.rejects(login.netmap(), /No fresh authorized/)
    assert.throws(() => login.getControlSession(), /No fresh authorized/)
    const first = login.stop()
    assert.equal(first, login.stop())
    await first
    assert.equal(f.stopped, 1)
    assert.throws(() => login.poll(), /stopped/)
})

test('a new authorization URL requires deliberate followup again', async () => {
    const f = fixture(['AuthNeeded', 'AuthNeeded', 'Unauthorized'])
    const login = await beginTailscaleLogin(f.client, {fetchImpl: okFetch})
    await login.poll()
    await login.followup()
    assert.equal(f.resumed, 1)
    assert.equal((await login.poll()).state, 'AuthNeeded')
    assert.equal(f.resumed, 1)
    await login.followup()
    assert.equal(f.resumed, 2)
    const denied = await login.poll()
    assert.equal(denied.state, 'Unauthorized')
    assert.match(denied.reason, /denied/)
    assert.equal(f.stopped, 1)
    assert.throws(() => login.getControlSession(), /No fresh authorized/)
})

test('an invalid authorization origin closes the session without resuming or leaking the URL', async () => {
    const f = fixture(['AuthNeeded'], 'https://evil.invalid/fixture-secret')
    const login = await beginTailscaleLogin(f.client, {fetchImpl: okFetch})
    await login.poll()
    await assert.rejects(login.followup(), /^Error: Invalid or unavailable Tailscale authorization URL\.$/)
    assert.equal(f.resumed, 0)
    assert.equal(f.stopped, 1)
    assert.equal(login.state, 'ProtocolError')
})

test('cancellation closes the pending control session and forbids reuse', async () => {
    const f = fixture(['AuthNeeded'])
    const abort = new AbortController()
    const login = await beginTailscaleLogin(f.client, {fetchImpl: okFetch, signal: abort.signal})
    await login.poll()
    abort.abort()
    await login.stop()
    assert.equal(f.stopped, 1)
    assert.equal(login.state, 'Stopped')
    assert.throws(() => login.authorizationUrl(), /stopped/)
    assert.throws(() => login.followup(), /stopped/)
})

test('concurrent login operations are rejected', async () => {
    const f = fixture(['AuthNeeded'])
    const login = await beginTailscaleLogin(f.client, {fetchImpl: okFetch})
    const poll = login.poll()
    assert.throws(() => login.poll(), /operation already running/)
    await poll
    await login.stop()
})
