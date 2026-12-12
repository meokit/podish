// User-authorized login UI shared by the Linux and Android settings.
import {useCallback, useEffect, useRef, useState} from 'react'
import {beginTailscaleLogin} from './tailscale-login.js'
import {createPodishWorkerClient} from './worker-client.js'

const idle = {phase: 'idle', message: '', link: '', exits: [], selection: '', tailnetOnly: false}
const publicHost = name => typeof name === 'string' ? name.slice(0, 253) : 'Exit node'

const disconnected = {...idle, phase: 'disconnected',
    message: 'Tailscale connection lost. The guest is still running. Sign in again to reconnect.'}

async function closeAttempt(record) {
    record.abort.abort()
    if (record.ownsClient) {
        record.client.terminate()
        return
    }
    // The existing guest owns this worker. Release only the network attempt.
    await record.starting?.catch(() => {})
    await record.client.stopTailnetRelay().catch(() => {})
    await record.preparing?.catch(() => {})
    await record.login?.stop().catch(() => {})
}

export function useTailnetNetwork(hostname = 'podish-browser') {
    const active = useRef(null)
    const guest = useRef(null)
    const closing = useRef(null)
    const [view, setView] = useState(idle)
    const current = record => active.current === record
    function update(record, next) {
        if (current(record)) setView(previous => ({...previous, ...next}))
    }
    function dispose(record) {
        if (current(record)) active.current = null
        const task = closeAttempt(record)
        closing.current = task
        return task.finally(() => { if (closing.current === task) closing.current = null })
    }

    async function cancel() {
        const record = active.current
        if (record) {
            setView({...idle, phase: 'closing', message: 'Disconnecting…'})
            await dispose(record)
        }
        setView(idle)
    }

    useEffect(() => () => {
        guest.current?.onTailnetDisconnect(null)
        const record = active.current
        active.current = null
        if (record) void closeAttempt(record)
    }, [])

    async function fail(record, message) {
        if (!current(record)) return
        setView({...idle, phase: 'closing', message: 'Closing the failed connection…'})
        await dispose(record)
        if (!active.current && (!record.guestClient || guest.current === record.client))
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
        if (active.current || closing.current) return
        const guestClient = guest.current
        let client
        try { client = guestClient ?? createPodishWorkerClient() }
        catch {
            setView({...idle, phase: 'failed', message: 'Could not initialize the Browser runtime.'})
            return
        }
        const record = {abort: new AbortController(), client, guestClient, ownsClient: !guestClient,
            login: null, map: null, starting: null, preparing: null}
        active.current = record
        update(record, {...idle, phase: 'connecting', message: 'Connecting to Tailscale…'})
        try {
            await client.ready
            if (!current(record)) return
            record.starting = beginTailscaleLogin(client, {hostname, signal: record.abort.signal})
            record.login = await record.starting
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
        if (!record || record.preparing || view.phase !== 'select' || !view.selection) return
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
            record.preparing = record.client.startLiveTailnetRelay(record.login.getControlSession(), region, choice?.key ?? null)
            await record.preparing
            if (!current(record)) return
            if (record.guestClient) {
                active.current = null
                setView({...idle, phase: 'attached', message: 'Connected through DERP.'})
            } else {
                update(record, {phase: 'ready', message: choice ?
                    'The guest will use the selected exit node.' : 'Connected to the Tailnet. No Internet exit selected.'})
            }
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
        setView({...idle, phase: 'attached', message: 'Connected through DERP.'})
        return record.client
    }
    const attachGuest = useCallback(client => {
        guest.current = client
        client.onTailnetDisconnect(() => {
            if (guest.current === client) setView(disconnected)
        })
    }, [])

    const guestEnded = useCallback(() => {
        const client = guest.current
        guest.current = null
        client?.onTailnetDisconnect(null)
        const record = active.current
        if (record?.guestClient === client && client) {
            active.current = null
            void closeAttempt(record)
        }
        setView(previous => record?.ownsClient ? previous : idle)
    }, [])

    async function disconnect() {
        const client = guest.current
        if (!client) return
        setView({...idle, phase: 'closing', message: 'Disconnecting…'})
        try {
            await client.stopTailnetRelay()
            if (guest.current === client) setView(idle)
        } catch {
            if (guest.current === client)
                setView({...idle, phase: 'failed', message: 'Could not close the Tailscale connection.'})
        }
    }

    return {
        view, signIn, followup, cancel, disconnect, selectExit, prepareRelay, takeClient, attachGuest, guestEnded,
        blocksStart: !['idle', 'ready', 'disconnected', 'attached'].includes(view.phase),
    }
}
