// Product login control-plane adapter. It deliberately does not start a relay,
// change guest routes, persist private identity or accept a shared auth key.
// The caller owns the worker; use stop() before releasing/reusing it.
const controlOrigin = 'https://controlplane.tailscale.com'
const controlKeyUrl = `${controlOrigin}/key?v=131`
const controlWebsocket = 'wss://controlplane.tailscale.com/ts2021'
const loginOrigin = 'https://login.tailscale.com'
const authorizationOrigins = new Set([loginOrigin, controlOrigin])
const terminal = new Set(['Unauthorized', 'ProtocolError', 'Disconnected'])
const knownEvents = new Set(['Idle', 'Connecting', 'AuthNeeded', 'Registered', 'Netmap',
    'MapChanged', ...terminal])

// The low-level control client supports custom test servers. The public login
// UI must only link to the official HTTPS identity provider entry point.
// The URL can contain an authorization token: do not log, persist or include
// it in normal state, diagnostic messages or app-generated exception text.
export function officialAuthorizationUrl(raw) {
    if (typeof raw !== 'string' || !raw || raw.length > 4096 ||
        !/^[\x21-\x7e]+$/.test(raw) || raw.includes('\\') || !raw.startsWith('https://'))
        throw new Error('Invalid Tailscale authorization URL.')
    let url
    try { url = new URL(raw) }
    catch { throw new Error('Invalid Tailscale authorization URL.') }
    if (!authorizationOrigins.has(url.origin) || url.username || url.password || url.hash)
        throw new Error('Unexpected Tailscale authorization origin.')
    return url.href
}

export async function discoverTailscaleControlKey({fetchImpl = globalThis.fetch, signal} = {}) {
    const timeout = new AbortController()
    const timer = setTimeout(() => timeout.abort(), 15000)
    const abort = () => timeout.abort()
    if (signal?.aborted) abort()
    signal?.addEventListener('abort', abort, {once: true})
    try {
        const response = await fetchImpl(controlKeyUrl, {
            mode: 'cors', credentials: 'omit', redirect: 'error',
            cache: 'no-store', referrerPolicy: 'no-referrer', signal: timeout.signal,
        })
        if (!response.ok || (response.url && response.url !== controlKeyUrl))
            throw new Error('Tailscale key discovery failed.')
        const text = await response.text()
        if (text.length > 4096 || timeout.signal.aborted)
            throw new Error('Tailscale key discovery failed.')
        const {publicKey} = JSON.parse(text)
        if (typeof publicKey !== 'string' || !/^mkey:[0-9a-f]{64}$/i.test(publicKey) ||
            /^mkey:0{64}$/i.test(publicKey))
            throw new Error('Tailscale key discovery failed.')
        return publicKey.toLowerCase()
    } catch {
        // Fetch failures may include input URLs; never propagate server bodies.
        throw new Error('Could not discover the Tailscale control key.')
    } finally {
        clearTimeout(timer)
        signal?.removeEventListener('abort', abort)
    }
}

// A user-facing controller can poll this adapter while a device is NOT
// running. Poll results contain only a state and a safe generic reason.
// AuthNeeded: explicitly obtain authorizationUrl() and present a user-clicked
// link with target="_blank" rel="noopener noreferrer", then call followup().
// Authorizing: continue poll() until authorization succeeds or expires.
// Netmap: getControlSession()/netmap() are available, but data-plane readiness
// is a separate qualification gate. MapChanged invalidates the initial map.
export async function beginTailscaleLogin(client, {
    hostname = 'andish-browser', fetchImpl, signal,
} = {}) {
    if (typeof hostname !== 'string' || !/^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/i.test(hostname))
        throw new Error('Choose a valid Tailscale device name.')
    const controlPublic = await discoverTailscaleControlKey({fetchImpl, signal})
    if (signal?.aborted) throw new Error('Tailscale login cancelled.')
    // Rust owns a fresh tab-scoped identity; the product never calls identity
    // export. No user credentials or preauth keys are accepted or supplied.
    let control
    try {
        control = await client.startControlSession({url: controlWebsocket, controlPublic, hostname})
    } catch {
        throw new Error('Could not start Tailscale login.')
    }
    let state = 'Connecting', inFlight = null, stopPromise = null, closePromise = null
    let reason = ''
    function run(operation) {
        if (stopPromise) throw new Error('Tailscale login stopped.')
        if (inFlight) throw new Error('Tailscale login operation already running.')
        const task = Promise.resolve().then(operation)
        inFlight = task
        return task.finally(() => { if (inFlight === task) inFlight = null })
    }
    // Close the transport/session, including any pending followup. This is
    // local disconnect, NOT a promise that the server already deleted the
    // ephemeral device; users can remove it through the Tailscale admin UI.
    function stop() {
        if (!stopPromise) {
            state = 'Stopped'
            reason = ''
            signal?.removeEventListener('abort', onAbort)
            stopPromise = (async () => {
                await closeControl()
                await inFlight?.catch(() => {})
            })()
        }
        return stopPromise
    }
    function closeControl() {
        closePromise ??= Promise.resolve().then(() => control.stop())
        return closePromise
    }
    function onAbort() { void stop().catch(() => {}) }
    signal?.addEventListener('abort', onAbort, {once: true})
    if (signal?.aborted) {
        await stop()
        throw new Error('Tailscale login cancelled.')
    }
    let deadline = performance.now() + 30000
    async function fail(message) {
        state = 'ProtocolError'
        reason = message
        signal?.removeEventListener('abort', onAbort)
        await closeControl()
        return {state, reason}
    }
    return {
        get state() { return state },
        poll(waitMs = 250) {
            return run(async () => {
                if (terminal.has(state)) return {state, reason}
                if (deadline && performance.now() >= deadline)
                    return fail('Tailscale authorization timed out. Sign in again.')
                let event
                try { event = await control.poll(waitMs) }
                catch {
                    if (stopPromise) return {state: 'Stopped', reason: ''}
                    return fail('Tailscale control operation failed.')
                }
                if (stopPromise) return {state: 'Stopped', reason: ''}
                if (event.state === 'Idle') return {state, reason}
                const priorState = state
                state = knownEvents.has(event.state) ? event.state : 'ProtocolError'
                if (state === 'AuthNeeded' && priorState !== 'Authorizing' && priorState !== 'AuthNeeded')
                    deadline = performance.now() + 10 * 60 * 1000
                if (state === 'Registered') deadline = performance.now() + 30000
                if (state === 'Netmap' || state === 'MapChanged') deadline = 0
                reason = state === 'AuthNeeded' ? 'Complete the Tailscale authorization in a new tab.' :
                    state === 'Unauthorized' ? 'Tailscale authorization was denied, expired or requires device approval.' :
                    state === 'MapChanged' ? 'The network configuration changed; reconnect before starting a guest.' :
                    state === 'ProtocolError' ? 'Tailscale control protocol failed.' :
                    state === 'Disconnected' ? 'Disconnected from Tailscale.' : ''
                // Do not expose server-supplied reason/stats/URLs in product UI.
                if (terminal.has(state)) {
                    signal?.removeEventListener('abort', onAbort)
                    await closeControl()
                }
                return {state, reason}
            })
        },
        authorizationUrl() {
            return run(async () => {
                if (state !== 'AuthNeeded') throw new Error('Tailscale login is not awaiting authorization.')
                try {
                    const url = officialAuthorizationUrl(await control.authUrl())
                    if (stopPromise) throw new Error('Tailscale login stopped.')
                    return url
                } catch {
                    if (!stopPromise) await fail('Invalid or unavailable Tailscale authorization URL.')
                    throw new Error('Invalid or unavailable Tailscale authorization URL.')
                }
            })
        },
        followup() {
            return run(async () => {
                if (state !== 'AuthNeeded') throw new Error('Tailscale login is not awaiting authorization.')
                // Validate again, and never give the URL back to Rust. The
                // authenticated control response is the source of truth.
                try { officialAuthorizationUrl(await control.authUrl()) }
                catch {
                    if (!stopPromise) await fail('Invalid or unavailable Tailscale authorization URL.')
                    throw new Error('Invalid or unavailable Tailscale authorization URL.')
                }
                if (stopPromise) throw new Error('Tailscale login stopped.')
                try { await control.continueAuthorization() }
                catch {
                    if (!stopPromise) await fail('Could not continue Tailscale authorization.')
                    throw new Error('Could not continue Tailscale authorization.')
                }
                if (!stopPromise) state = 'Authorizing'
                reason = ''
            })
        },
        netmap() {
            return run(async () => {
                if (state !== 'Netmap') throw new Error('No fresh authorized Tailscale network configuration.')
                const map = await control.netmap()
                if (map?.Stale !== false || stopPromise) {
                    if (!stopPromise) state = 'MapChanged'
                    throw new Error('No fresh authorized Tailscale network configuration.')
                }
                return map
            })
        },
        // Used by the later data-plane integration only after its own checks.
        getControlSession() {
            if (state !== 'Netmap' || inFlight || stopPromise)
                throw new Error('No fresh authorized Tailscale control session.')
            return control
        },
        stop,
    }
}
