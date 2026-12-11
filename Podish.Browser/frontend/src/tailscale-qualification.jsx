// User-authorized login UI for the isolated live Tailnet qualification flow.
// Release never starts this path: check the managed capability before any
// registration. A selected network must succeed; never silently fall back.
import {useEffect, useRef, useState} from 'react'
import {beginTailscaleLogin} from './tailscale-login.js'
import {createPodishWorkerClient} from './worker-client.js'

const idle = {phase: 'idle', message: '', link: '', exits: [], selection: '', tailnetOnly: false}
const publicHost = name => typeof name === 'string' ? name.slice(0, 253) : 'Exit node'

export function useTailnetQualification(enabled) {
    const active = useRef(null)
    const [view, setView] = useState(idle)
    const current = record => active.current === record
    function update(record, next) {
        if (current(record)) setView(previous => ({...previous, ...next}))
    }
    function dispose(record) {
        if (current(record)) active.current = null
        record.abort.abort()
        // stop() may be waiting on a request in a worker; termination ensures
        // the local endpoint and private identity are released immediately.
        void record.login?.stop().catch(() => {})
        record.client.terminate()
    }
    function cancel() {
        if (active.current) dispose(active.current)
        setView(idle)
    }
    useEffect(() => () => {
        const record = active.current
        if (!record) return
        active.current = null
        record.abort.abort()
        void record.login?.stop().catch(() => {})
        record.client.terminate()
    }, [])

    async function fail(record, message) {
        if (!current(record)) return
        dispose(record)
        setView({...idle, phase: 'failed', message})
    }
    async function poll(record) {
        while (current(record)) {
            const event = await record.login.poll(250)
            if (!current(record)) return
            switch (event.state) {
            case 'AuthNeeded': {
                const link = await record.login.authorizationUrl()
                update(record, {phase: 'auth', message: 'Authorize this temporary device on Tailscale.',
                    link})
                return
            }
            case 'Netmap': {
                const map = await record.login.netmap()
                if (!current(record)) return
                record.map = map
                const exits = (map.Peers ?? []).filter(peer =>
                    peer?.ExitNodeOption && peer.Online === true &&
                    peer.AllowedIPs?.includes('0.0.0.0/0') &&
                    /^nodekey:[a-f0-9]{64}$/.test(peer.Key ?? '') &&
                    Number.isInteger(peer.HomeDERP) && peer.HomeDERP > 0
                ).map(peer => ({key: peer.Key, label: publicHost(peer.Hostname || peer.Name), region: peer.HomeDERP}))
                update(record, {phase: 'select', message: 'Authorized. Choose an exit node or Tailnet-only mode.',
                    link: '', exits, selection: '', tailnetOnly: false})
                return
            }
            case 'Unauthorized':
            case 'ProtocolError':
            case 'Disconnected':
            case 'MapChanged':
                return fail(record, event.reason || 'Tailscale authorization did not complete.')
            default:
                break
            }
        }
    }
    async function signIn() {
        if (!enabled || active.current) return
        let client
        try { client = createPodishWorkerClient() }
        catch {
            setView({...idle, phase: 'failed', message: 'Could not initialize the Browser runtime.'})
            return
        }
        const record = {abort: new AbortController(), client, login: null, map: null}
        active.current = record
        update(record, {...idle, phase: 'connecting', message: 'Checking the runtime…'})
        try {
            await record.client.ready
            if (!current(record)) return
            if (!await record.client.invoke('QualificationToolsEnabled', [])) {
                return fail(record, 'Tailscale live routing is not available in this Release runtime.')
            }
            if (!current(record)) return
            record.login = await beginTailscaleLogin(record.client, {signal: record.abort.signal})
            update(record, {message: 'Connecting to the official Tailscale control plane…'})
            await poll(record)
        } catch {
            await fail(record, 'Could not start or complete Tailscale authorization.')
        }
    }
    async function followup() {
        const record = active.current
        if (!record || view.phase !== 'auth') return
        update(record, {phase: 'authorizing', link: '', message: 'Waiting for device authorization…'})
        try {
            await record.login.followup()
            await poll(record)
        } catch {
            await fail(record, 'Could not complete Tailscale authorization.')
        }
    }
    function selectExit(value) {
        setView(previous => ({...previous, selection: value, tailnetOnly: value === 'tailnet-only'}))
    }
    async function prepareRelay() {
        const record = active.current
        if (!record || view.phase !== 'select' || !view.selection) return
        const choice = view.exits.find(exit => exit.key === view.selection)
        if (!choice && !view.tailnetOnly) return
        const regions = (record.map.DERPMap ?? []).filter(region => Number.isInteger(region.RegionID) &&
            region.RegionID > 0 && region.Nodes?.length)
        const region = choice?.region || record.map.Node?.HomeDERP || regions[0]?.RegionID
        if (!regions.some(candidate => candidate.RegionID === region)) {
            return fail(record, 'No supported relay region is available for this network.')
        }
        update(record, {phase: 'preparing', message: 'Checking live network policy and relay…'})
        try {
            await record.client.startLiveTailnetRelay(record.login.getControlSession(), region, choice?.key ?? null)
            update(record, {phase: 'ready', message: choice ?
                'Live Tailnet connection ready. Android will use the selected exit node.' :
                'Live Tailnet connection ready. No public-Internet exit selected.'})
        } catch {
            // Server-supplied errors can contain private network details.
            // Keep UI diagnostics generic; no token, map or endpoint in logs.
            await fail(record, 'Live routing refused: network policy, relay, or authorization is unsupported or stale. Sign in again.')
        }
    }
    function takeClient() {
        if (view.phase !== 'ready' || !active.current) return null
        const record = active.current
        // Guest lifecycle now owns worker and control transport, including
        // fail-closed data-plane shutdown. Do not abort this record here.
        active.current = null
        setView(previous => ({...previous, phase: 'attached', exits: [], selection: '', link: ''}))
        return record.client
    }
    function guestEnded() {
        setView(previous => previous.phase === 'attached' ? idle : previous)
    }
    return {
        enabled, view, signIn, followup, cancel, selectExit, prepareRelay, takeClient, guestEnded,
        blocksStart: enabled && !['idle', 'ready', 'attached'].includes(view.phase),
    }
}

export function TailnetQualificationPanel({tailnet, busy}) {
    if (!tailnet.enabled) return null
    const {view} = tailnet
    return <section className="android-panel android-tailnet">
        <div className="android-panel-head"><div><span className="android-kicker">QUALIFICATION ONLY</span><h2>Tailscale</h2></div></div>
        <p className="android-hint">Use your own Tailscale account. This temporary device is authorized on the official login page. Live routing remains experimental; unsupported policies are refused.</p>
        {view.message && <p role="status" className={view.phase === 'failed' ? 'android-warning' : 'android-hint'}>{view.message}</p>}
        {view.phase === 'idle' && <button type="button" className="android-secondary" disabled={busy}
            onClick={() => void tailnet.signIn()}>Sign in with Tailscale</button>}
        {view.phase === 'auth' && <>
            <a className="android-secondary" href={view.link} target="_blank" rel="noopener noreferrer">Open Tailscale authorization ↗</a>{' '}
            <button type="button" className="android-primary" onClick={() => void tailnet.followup()}>Continue after authorization</button>
        </>}
        {view.phase === 'select' && <div className="android-config">
            <label>Network route<select value={view.selection} onChange={e => tailnet.selectExit(e.target.value)}>
                <option value="">Choose a route</option>
                <option value="tailnet-only">Tailnet only (no Internet exit)</option>
                {view.exits.map(exit => <option key={exit.key} value={exit.key}>{exit.label}</option>)}
            </select></label>
            <button type="button" className="android-primary" disabled={!view.selection}
                onClick={() => void tailnet.prepareRelay()}>Connect selected route</button>
        </div>}
        {!['idle', 'attached'].includes(view.phase) && <button type="button" className="android-secondary"
            onClick={tailnet.cancel}>{view.phase === 'failed' ? 'Dismiss / use offline mode' : 'Disconnect'}</button>}
        {view.phase === 'attached' && <p className="android-hint">The running Android session owns this connection. Stop the guest to disconnect.</p>}
    </section>
}
