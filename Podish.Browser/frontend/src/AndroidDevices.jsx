import {desktopTouchHandlers} from './desktop-touch.js'
import {useEffect, useRef, useState} from 'react'
import {defaultDevice, defaultBrowserHwTimeoutMultiplier, effectiveDataQuotaBytes, policy, readLibrary, runtimeBlocker, saveLibrary, validateDevice, withDataVolumeId} from './android-device-config.js'
import {createPodishWorkerClient} from './worker-client.js'
import {attachAndroidDisplay, useAndroidCanvas} from './android-display.js'
import {formatExitNotice, parseExitPacket} from './exit-notice.js'
import {useTailnetQualification, TailnetQualificationPanel} from './tailscale-qualification.jsx'

const activeStates = new Set(['preparing', 'loading', 'waiting', 'display', 'stopping'])
const statusNames = {
    idle: 'Not running', preparing: 'Preparing runtime', loading: 'Loading image',
    waiting: 'Session started · waiting for display', display: 'First frame received',
    stopping: 'Stopping session', stopped: 'Stopped', cancelled: 'Cancelled',
    failed: 'Session failed', exited: 'Session exited'
}
const maxLogLength = 48000

function DeviceIcon({portrait = false}) {
    return <svg width="34" height="34" viewBox="0 0 36 36" fill="none" aria-hidden="true">
        <rect x={portrait ? 10 : 4} y={portrait ? 3 : 9} width={portrait ? 16 : 28} height={portrait ? 30 : 18} rx="5" stroke="currentColor" strokeWidth="1.7"/>
        <path d={portrait ? 'M16 28h4' : 'M14 23h8'} stroke="currentColor" strokeWidth="1.7" strokeLinecap="round"/>
        <circle cx="18" cy={portrait ? 14 : 15} r="3" fill="currentColor" opacity=".65"/>
    </svg>
}

function loadInitial() {
    try { return {items: readLibrary(globalThis.localStorage), error: ''} }
    catch (error) { return {items: [], error: `Saved profiles could not be read: ${error.message}. Export any new profile before leaving this page.`} }
}

function saveDownload(device) {
    const link = document.createElement('a')
    const url = URL.createObjectURL(new Blob([JSON.stringify(device, null, 2) + '\n'], {type: 'application/json'}))
    link.href = url
    link.download = 'podish-android-device.json'
    link.click()
    setTimeout(() => URL.revokeObjectURL(url), 1000)
}

export default function AndroidDevices({dedicatedAndroid = false}) {
    const [initial] = useState(loadInitial)
    const [items, setItems] = useState(initial.items)
    const [selected, setSelected] = useState(initial.items[0]?.id ?? null)
    const [draft, setDraft] = useState(initial.items[0]?.device ?? null)
    const [storageError, setStorageError] = useState(initial.error)
    const [notice, setNotice] = useState('')
    const [status, setStatus] = useState('idle')
    const [frameSeen, setFrameSeen] = useState(false)
    const [detail, setDetail] = useState('')
    const [log, setLog] = useState('')
    const [showLog, setShowLog] = useState(false)
    const [network, setNetwork] = useState(false)
    const {canvas, canvasKey, freshCanvas} = useAndroidCanvas()
    const desktopPointer = useRef(null)
    const current = useRef(null)
    const logBuffer = useRef('')
    const logTimer = useRef(null)
    const importInput = useRef(null)
    const busy = activeStates.has(status)
    const searchParams = new URLSearchParams(globalThis.location.search)
    const webGpuOption = searchParams.get('angleWebGpu')
    const tailnet = useTailnetQualification(searchParams.get('tailnet-qualification') === '1')
    const saved = items.find(item => item.id === selected)?.device
    const dirty = Boolean(draft && (!saved || JSON.stringify(saved) !== JSON.stringify(draft)))
    const invalid = draft ? validateDevice(draft) : ''
    const displayVisible = status === 'display' || (status === 'stopping' && frameSeen)
    const blocker = runtimeBlocker()
    const dimensions = policy.orientations[draft?.orientation] || policy.orientations.landscape

    function appendLog(message) {
        logBuffer.current = (logBuffer.current + message).slice(-maxLogLength)
        if (logTimer.current === null)
            logTimer.current = setTimeout(() => {
                logTimer.current = null
                setLog(logBuffer.current)
            }, 250)
    }

    function finish(session, state, message) {
        if (current.current !== session) return
        current.current = null
        clearTimeout(session.stopTimer)
        session.client?.terminate()
        tailnet.guestEnded()
        setNetwork(false)
        setStatus(state)
        setDetail(message)
        appendLog(`\n[Podish] ${message}\n`)
    }

    useEffect(() => {
        const wake = () => current.current?.client?.signalSchedulerWake()
        globalThis.addEventListener('focus', wake)
        globalThis.addEventListener('pageshow', wake)
        document.addEventListener('visibilitychange', wake)
        return () => {
            globalThis.removeEventListener('focus', wake)
            globalThis.removeEventListener('pageshow', wake)
            document.removeEventListener('visibilitychange', wake)
            const session = current.current
            current.current = null
            clearTimeout(session?.stopTimer)
            session?.client?.terminate()
            clearTimeout(logTimer.current)
        }
    }, [])

    useEffect(() => {
        if (!busy && !dirty) return
        const warn = event => {
            event.preventDefault()
            event.returnValue = ''
        }
        globalThis.addEventListener('beforeunload', warn)
        return () => globalThis.removeEventListener('beforeunload', warn)
    }, [busy, dirty])

    function clearSession() {
        desktopPointer.current = null
        setFrameSeen(false)
        setStatus('idle')
        setDetail('')
        setNotice('')
        setLog('')
        logBuffer.current = ''
    }

    function mayDiscard() {
        return !dirty || globalThis.confirm('Discard unsaved device changes?')
    }

    function selectDevice(item) {
        if (busy || !mayDiscard()) return
        setSelected(item.id)
        setDraft({...item.device})
        clearSession()
    }

    function createDevice(imported) {
        if (busy || !mayDiscard()) return
        if (items.length >= 40) {
            setNotice('The local library has reached its 40-profile limit.')
            return
        }
        setSelected(null)
        setDraft(imported ?? defaultDevice())
        clearSession()
    }

    function saveDevice() {
        if (!draft || invalid || busy) return
        if (!selected && items.length >= 40) return
        const id = selected ?? (globalThis.crypto?.randomUUID?.() || `local-${Date.now()}-${Math.random().toString(36).slice(2)}`)
        const updated = selected
            ? items.map(item => item.id === selected ? {id, device: {...draft}} : item)
            : [...items, {id, device: {...draft}}]
        try {
            if (initial.error) throw new Error('The unreadable library was left untouched.')
            saveLibrary(globalThis.localStorage, updated)
            setStorageError('')
        } catch (error) {
            setStorageError(`Local storage unavailable: ${error.message}. This profile is only kept in this tab; export it to retain it.`)
        }
        setItems(updated)
        setSelected(id)
        setNotice('Settings saved. They apply at the next start.')
    }

    function removeDevice() {
        if (busy || !selected || !globalThis.confirm('Remove this saved profile? No guest image files will be deleted.')) return
        const updated = items.filter(item => item.id !== selected)
        try {
            if (initial.error) throw new Error('The unreadable library was left untouched.')
            saveLibrary(globalThis.localStorage, updated); setStorageError('')
        }
        catch (error) { setStorageError(`Could not update local storage: ${error.message}`) }
        setItems(updated)
        setSelected(updated[0]?.id ?? null)
        setDraft(updated[0]?.device ?? null)
        clearSession()
    }

    async function importDevice(file) {
        if (!file || busy) return
        try {
            if (file.size > 4096) throw new Error('Profile exceeds 4 KiB.')
            const imported = JSON.parse(await file.text())
            const error = validateDevice(imported)
            if (error) throw new Error(error)
            createDevice(imported)
        } catch (error) { setNotice(`Import failed: ${error.message}`) }
    }

    async function start() {
        if (!draft || invalid || busy || dirty || blocker || current.current || tailnet.blocksStart) return
        const session = {client: null, stage: 'preparing', stopTimer: null}
        current.current = session
        desktopPointer.current = null
        logBuffer.current = ''
        setLog('')
        setNotice('')
        setDetail(draft.dataVolumeId ? 'Starting with persistent /data.' : 'Starting a new, temporary guest.')
        setFrameSeen(false)
        setStatus('preparing')
        try {
            const client = tailnet.takeClient() ?? createPodishWorkerClient()
            session.client = client
            client.onError(error => finish(session, 'failed', error.message))
            const terminalDecoder = new TextDecoder()
            client.onOutput((_, chunk) => {
                if (current.current === session) appendLog(terminalDecoder.decode(chunk, {stream: true}))
            })
            client.onLog((level, message) => {
                if (current.current === session && level >= 2) appendLog(message + '\n')
            })
            client.onNetworkActivityChange(value => {
                if (current.current === session) setNetwork(value)
            })
            client.onControl(payload => {
                const packet = parseExitPacket(payload)
                if (!packet) return
                finish(session, session.stage === 'stopping' ? 'stopped' : packet.code === 0 ? 'exited' : 'failed',
                    formatExitNotice({
                        code: packet.code,
                        hasVolume: Boolean(draft.dataVolumeId),
                        storageStatus: packet.storageStatus,
                        storageMessage: packet.storageMessage
                    }))
            })
            client.onFrame(({width, height}) => {
                if (current.current !== session || session.stage === 'stopping') return
                session.stage = 'display'
                setFrameSeen(true)
                setStatus('display')
                const renderer = session.webGpu ? 'WebGPU' : 'Wayland'
                setDetail(`Received a ${width} × ${height} ${renderer} frame. Android may still be starting.`)
                appendLog(`\n[Podish] First ${renderer} frame: ${width} × ${height}\n`)
            })
            await client.ready
            if (current.current !== session) return
            session.stage = 'loading'
            setStatus('loading')
            setDetail('Reading prepared image metadata and indexes…')
            const imageUrl = new URL(draft.imagePath, globalThis.location.origin)
            if (imageUrl.origin !== globalThis.location.origin) throw new Error('Image must be same-origin.')
            session.webGpu = await attachAndroidDisplay(client, freshCanvas, {
                preferWebGpu: webGpuOption !== '0', requireWebGpu: webGpuOption === '1'
            })
            if (current.current !== session) return
            const method = session.webGpu ? 'StartAndroidDeviceWithWebGpu' : 'StartAndroidDevice'
            const result = JSON.parse(await client.invoke(method, [imageUrl.href, JSON.stringify(draft), 24, 80]))
            if (current.current !== session) return
            if (!result.ok) throw new Error(result.error || 'Image could not be started.')
            session.stage = 'waiting'
            setStatus('waiting')
            setDetail('Guest session created. Android cold boot can take several minutes.')
            appendLog(`[Podish] Session ${result.containerId} created; waiting for frames.\n`)
            // Preserve the legacy console's initial resize/wake notification.
            void client.writeResize(24, 80)
            client.startRunLoop()
        } catch (error) { finish(session, 'failed', String(error.message || error)) }
    }

    function stop() {
        const session = current.current
        if (!session || session.stage === 'stopping') return
        if (!globalThis.confirm(draft.dataVolumeId ? 'Stop this session? Persistent /data will be retained.' : 'Stop this temporary session? Guest changes will be discarded.')) return
        if (session.stage === 'preparing' || session.stage === 'loading') {
            finish(session, 'cancelled', 'Preparation cancelled; worker released.')
            return
        }
        session.stage = 'stopping'
        setStatus('stopping')
        setDetail('Requesting guest stop…')
        // The worker closes storage before it posts the terminal packet, and that
        // can take longer than the old five seconds. Wait longer than the worker's
        // worst case (5 s ring retry + close), and only kill when no terminal came.
        session.stopTimer = setTimeout(() => finish(session, 'stopped', draft.dataVolumeId
            ? 'Stop did not acknowledge and the terminal event was not delivered; worker terminated. Persistent data may require recovery.'
            : 'Stop did not acknowledge and the terminal event was not delivered; worker terminated. Temporary guest data discarded.'), 15000)
        void session.client.stopSession().catch(() => finish(session, 'stopped', draft.dataVolumeId ? 'Worker terminated. Persistent data may require recovery.' : 'Worker terminated. Temporary guest data discarded.'))
    }

    const update = (field, value) => setDraft(previous => ({...previous, [field]: value}))

    return <div className="android-app">
        <header className="android-header">
            <div className="android-brand"><span className="android-mark" aria-hidden="true">{dedicatedAndroid ? 'A' : 'P'}</span><div><strong>{dedicatedAndroid ? 'Andish' : 'Podish'}</strong><small>ANDROID WORKSPACE</small></div></div>
            <div className="android-header-right"><span className="android-tag"><span className="android-dot"/> Preview</span>{!dedicatedAndroid && <a href="/" onClick={event => {
                if ((busy || dirty) && !globalThis.confirm('Leave this workspace? Active guest and unsaved changes will be discarded.')) event.preventDefault()
            }}>Linux console ↗</a>}</div>
        </header>
        <div className="android-workspace">
            <aside className="android-library">
                <div className="android-library-head"><div><span className="android-kicker">LIBRARY</span><h2>Devices <span>{items.length}</span></h2></div><button type="button" className="android-icon-button" title="Create device" aria-label="Create device" disabled={busy || items.length >= 40} onClick={() => createDevice()}>+</button></div>
                <div className="android-device-list">
                    {items.map(item => <button type="button" key={item.id} disabled={busy} aria-pressed={selected === item.id}
                        onClick={() => selectDevice(item)} className={`android-device-item ${selected === item.id ? 'selected' : ''}`}>
                        <span className="android-device-icon"><DeviceIcon portrait={item.device.orientation === 'portrait'}/></span><span className="android-device-text"><strong>{item.device.name}</strong><small>Android 13 · ARM64</small></span>
                        {selected === item.id && <span className={`android-dot ${busy ? 'running' : ''}`}/>}
                    </button>)}
                    {!selected && draft && <div className="android-device-item selected"><span className="android-device-icon"><DeviceIcon/></span><span className="android-device-text"><strong>New device</strong><small>Unsaved profile</small></span></div>}
                    {!items.length && !draft && <p className="android-empty-list">Your saved profiles appear here.</p>}
                </div>
                <button type="button" className="android-secondary android-import" disabled={busy || items.length >= 40} onClick={() => importInput.current.click()}>Import profile <span>↗</span></button>
                <input ref={importInput} type="file" accept=".json,application/json" hidden onChange={event => {void importDevice(event.target.files?.[0]); event.target.value = ''}}/>
                <div className="android-library-footer"><span className="android-kicker">LOCAL WORKSPACE</span><p>Profiles stay in this browser. Persistent /data is optional.</p></div>
            </aside>
            <main className="android-main">
                {(storageError || notice) && <div className={`android-notice ${storageError ? 'warning' : ''}`} role="status">{storageError || notice}</div>}
                {!draft ? <section className="android-welcome">
                    <span className="android-kicker">ANDROID 13 / API 33</span>
                    <div className="android-welcome-icon"><DeviceIcon/></div>
                    <h1>Make room for<br/>a little Android.</h1>
                    <p>Create a lightweight device profile for a prepared ARM64 image and start a local session.</p>
                    <button className="android-primary" type="button" onClick={() => createDevice()}>+ Create your first device</button>
                    <small>Preview · experimental single touch · no APK installation yet</small>
                </section> : <>
                    <div className="android-main-heading"><div><div className="android-kicker">DEVICE / ANDROID 13</div><h1>{draft.name || 'New device'}</h1><p>ARM64 · {draft.dataVolumeId ? 'Persistent storage' : 'Temporary storage'}</p></div>
                        <div className="android-heading-actions"><button type="button" className="android-secondary" disabled={busy || Boolean(invalid)} onClick={() => saveDownload(draft)}>Export JSON</button>
                            {selected && <button type="button" className="android-text-button" disabled={busy} onClick={removeDevice}>Remove</button>}</div></div>
                    <div className="android-device-grid">
                        <section className="android-panel android-preview">
                            <div className="android-panel-head"><div><span className="android-kicker">SESSION</span><h2>Display</h2></div><span className={`android-status ${status}`} role="status"><span className="android-dot"/>{statusNames[status]}</span></div>
                            <div className="android-screen-zone">
                                <div className={`android-screen ${draft.orientation === 'portrait' ? 'android-portrait' : ''}`} style={{aspectRatio: `${dimensions.width} / ${dimensions.height}`}}>
                                    <canvas key={canvasKey} ref={canvas} width={dimensions.width} height={dimensions.height} aria-label="Android guest display" {...desktopTouchHandlers(desktopPointer, (x, y, pressed) => current.current?.client?.writeTouch(x, y, pressed), () => current.current?.stage === 'display')} className={displayVisible ? '' : 'android-canvas-hidden'}/>
                                    {!displayVisible && <div className="android-screen-message"><DeviceIcon portrait={draft.orientation === 'portrait'}/><strong>{busy ? 'Waiting for guest frames' : 'Display offline'}</strong><small>{dimensions.width} × {dimensions.height} · {policy.dpi} dpi</small></div>}
                                </div>
                            </div>
                            <div className="android-session-detail" role="status">{detail || 'Start a saved device to view actual guest frames.'}{network && <span className="android-network"> · Streaming image</span>}</div>
                            <div className="android-session-actions">
                                {busy ? <button type="button" className="android-stop" disabled={status === 'stopping'} onClick={stop}>{status === 'preparing' || status === 'loading' ? 'Cancel launch' : 'Stop session'}</button> :
                                    <button type="button" className="android-primary" disabled={Boolean(invalid || dirty || blocker || tailnet.blocksStart)} onClick={() => void start()}><span aria-hidden="true">▶</span> Start device</button>}
                                <button type="button" className="android-secondary" aria-expanded={showLog} onClick={() => setShowLog(value => !value)}>{showLog ? 'Hide diagnostics' : 'Diagnostics'}</button>
                            </div>
                            {blocker && <p className="android-warning">{blocker}</p>}
                            {!busy && dirty && <p className="android-hint">Save this profile before starting.</p>}
                        </section>
                        <section className="android-panel android-config">
                            <div className="android-panel-head"><div><span className="android-kicker">PROFILE</span><h2>Device settings</h2></div><span className="android-mini-tag">{busy ? 'Locked' : dirty ? 'Unsaved' : 'Saved'}</span></div>
                            <fieldset disabled={busy}>
                                <label>Device name<input value={draft.name} maxLength={60} onChange={event => update('name', event.target.value)}/></label>
                                <label>Prepared image path<input value={draft.imagePath} maxLength={512} onChange={event => update('imagePath', event.target.value)} spellCheck={false} autoComplete="off" placeholder="/android/image.json"/></label>
                                <p className="android-hint">Same-origin image.json with Android 13 software Wayland HWC. <a href="https://github.com/meokit/podish" target="_blank" rel="noreferrer">Build source ↗</a></p>
                                <div className="android-field"><span>Guest memory budget</span><div className="android-segments">{policy.memoryMiB.map(value => <button type="button" key={value} aria-pressed={draft.memoryMiB === value} onClick={() => update('memoryMiB', value)}>{value / 1024} GiB</button>)}</div><p className="android-hint">1.5 GiB reference. Other budgets are experimental; not total host memory.</p></div>
                                <div className="android-field"><span>Screen orientation</span><div className="android-segments">{Object.entries(policy.orientations).map(([key, size]) => <button type="button" key={key} aria-pressed={draft.orientation === key} onClick={() => update('orientation', key)}><span>{key === 'landscape' ? 'Landscape' : 'Portrait'}</span><small>{size.width} × {size.height}</small></button>)}</div></div>
                                <label>Persistent data volume ID<input value={draft.dataVolumeId ?? ''} maxLength={80} spellCheck={false} autoComplete="off" onChange={event => setDraft(value => withDataVolumeId(value, event.target.value))} placeholder="Optional · per-device ID"/></label>
                                {draft.dataVolumeId && <label>Data quota (bytes, 0 = unlimited)<input type="number" min="0" step="1" max={Number.MAX_SAFE_INTEGER} value={effectiveDataQuotaBytes(draft)} onChange={event => update('dataQuotaBytes', Number(event.target.value))}/></label>}
                                <p className="android-hint">Persistent mode uses an immutable prepared image and a separate OPFS SilkFS /data. The default 4 GiB logical quota is independent of guest memory and does not reserve browser disk space. Choose a unique ID per device; reusing an ID reopens that volume.</p>
                                {draft.dataVolumeId ? effectiveDataQuotaBytes(draft) === 0 &&
                                    <p className="android-hint">An unlimited volume has no logical capacity limit; available space is unknown to the guest. Use a finite quota for Android package installation.</p> :
                                    <p className="android-hint">Temporary storage shares the guest memory budget. For large APKs and retained app data, choose persistent storage.</p>}
                                <label>External storage mode<select value={draft.externalStorage ?? 'guest'} onChange={event => update('externalStorage', event.target.value)}><option value="guest">Guest default</option><option value="bind">Direct bind (patched vold)</option><option value="fuse">FUSE (patched vold)</option></select></label>
                                <details className="android-advanced"><summary>Advanced preferences</summary><div className="android-field"><span>Requested frame rate</span><div className="android-segments">{policy.fps.map(value => <button type="button" key={value} aria-pressed={draft.fps === value} onClick={() => update('fps', value)}>{value} fps</button>)}</div><p className="android-hint">Guest boot property, not measured FPS.</p></div><label>Framework timeout multiplier<select value={draft.browserHwTimeoutMultiplier ?? defaultBrowserHwTimeoutMultiplier} onChange={event => update('browserHwTimeoutMultiplier', Number(event.target.value))}>{policy.hwTimeoutMultipliers.map(value => <option key={value} value={value}>{value}×{value === defaultBrowserHwTimeoutMultiplier ? ' (default)' : value === 1 ? ' (unscaled)' : ''}</option>)}</select></label><p className="android-hint">Browser only. Applied on the next Android boot.</p></details>
                            </fieldset>
                            {invalid && <p className="android-warning" role="alert">{invalid}</p>}
                            <button type="button" className="android-save" disabled={busy || Boolean(invalid) || !dirty} onClick={saveDevice}>{selected ? 'Save changes' : 'Save device'}</button>
                        </section>
                    </div>
                    <section className="android-capabilities"><div><span className="android-kicker">MANAGED BY PODISH</span><h2>Runtime profile</h2></div><dl><div><dt>Processor</dt><dd>1 vCPU · Exact Wasm profile</dd></div><div><dt>Graphics</dt><dd>Software / Wayland SHM</dd></div><div><dt>Storage</dt><dd>{draft.dataVolumeId ? 'Read-only root + SilkFS /data' : 'Temporary tmpfs'}</dd></div><div><dt>Network</dt><dd>{['ready', 'attached'].includes(tailnet.view.phase) ? 'Live Tailnet (qualification)' : 'Browser host bridge'}</dd></div></dl><p>Single-touch input is experimental. Audio, APK installation, and pause are not available in this preview. Hardware graphics remain experimental.</p></section>
                    <TailnetQualificationPanel tailnet={tailnet} busy={busy}/>
                    {showLog && <section className="android-panel android-diagnostics"><div className="android-panel-head"><div><span className="android-kicker">LOCAL LOGS</span><h2>Boot diagnostics</h2></div><button type="button" className="android-secondary" disabled={!log || !navigator.clipboard} onClick={() => void navigator.clipboard.writeText(log).then(() => setNotice('Diagnostics copied. Review for private paths before sharing.'), error => setNotice(`Copy failed: ${error.message}`))}>Copy output</button></div><pre>{log || 'No boot output yet.'}</pre><p className="android-hint">Last 48,000 characters; not saved or uploaded. Engine output may include image paths.</p></section>}
                </>}
            </main>
        </div>
    </div>
}
