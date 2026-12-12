import {useEffect, useRef, useState} from 'react'
import {desktopTouchHandlers} from './desktop-touch.js'
import {defaultDevice, defaultBrowserHwTimeoutMultiplier, effectiveDataQuotaBytes, policy, readPreferences, runtimeBlocker, savePreferences, validateDevice, withDataVolumeId} from './android-device-config.js'
import {resetAndroidData} from './android-data-reset.js'
import {attachAndroidDisplay, useAndroidCanvas} from './android-display.js'
import {createPodishWorkerClient} from './worker-client.js'
import {EXIT_CLOSED, formatExitNotice, parseExitPacket} from './exit-notice.js'
import {TailnetNetworkPanel} from './tailscale-network.jsx'
import {useTailnetNetwork} from './use-tailnet-network.js'

const activeStates = new Set(['preparing', 'loading', 'waiting', 'display', 'stopping'])
const statusNames = {
    idle: 'Ready to start', preparing: 'Preparing runtime', loading: 'Loading Android',
    waiting: 'Starting Android', display: 'First frame received', stopping: 'Stopping Android',
    stopped: 'Stopped', cancelled: 'Cancelled', failed: 'Session failed', exited: 'Session exited'
}

function loadInitial() {
    const orientation = globalThis.matchMedia?.('(max-width: 700px) and (orientation: portrait)').matches ? 'portrait' : 'landscape'
    try {
        const device = readPreferences(localStorage, undefined, orientation)
        return {device: {...device, browserHostNavigation: device.browserHostNavigation ?? true}, error: ''}
    }
    catch (error) {
        return {device: withDataVolumeId({...defaultDevice(), orientation, browserHostNavigation: true}, 'andish-' + (globalThis.crypto?.randomUUID?.() ?? Date.now())),
            error: `Saved settings could not be read: ${error.message}`}
    }
}

function Icon({name}) {
    return <svg viewBox="0 0 24 24" width="24" height="24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
        {name === 'back' && <path d="m15 5-11 7 11 7Z"/>}
        {name === 'home' && <circle cx="12" cy="12" r="7"/>}
        {name === 'recents' && <rect x="5" y="5" width="14" height="14" rx="2"/>}
        {name === 'settings' && <><path d="m10 3-.5 2.4-2 .9-2.1-1.3-2 3.5 1.9 1.7v2.3l-1.9 1.7 2 3.5 2.1-1.3 2 .9.5 2.4h4l.5-2.4 2-.9 2.1 1.3 2-3.5-1.9-1.7v-2.3l1.9-1.7-2-3.5-2.1 1.3-2-.9L14 3Z"/><circle cx="12" cy="11.3" r="3"/></>}
        {name === 'device' && <><rect x="7" y="2" width="10" height="20" rx="2.5"/><path d="M11 19h2"/></>}
    </svg>
}

function Preferences({draft, onChange, disabled, advanced = true}) {
    const update = (field, value) => onChange({...draft, [field]: value})
    return <fieldset className="android-config" disabled={disabled}>
        <label>Screen orientation
            <select value={draft.orientation} onChange={e => update('orientation', e.target.value)}>
                {Object.keys(policy.orientations).map(key => <option key={key} value={key}>{key === 'landscape' ? 'Landscape' : 'Portrait'}</option>)}
            </select>
        </label>
        <label>Memory
            <select value={draft.memoryMiB} onChange={e => update('memoryMiB', Number(e.target.value))}>
                {policy.memoryMiB.map(value => <option key={value} value={value}>{value / 1024} GiB{value === 1536 ? ' (recommended)' : ''}</option>)}
            </select>
        </label>
        {advanced && <details className="android-advanced">
            <summary>Advanced settings</summary>
            <label>Prepared image path<input value={draft.imagePath} maxLength={512} spellCheck={false} onChange={e => update('imagePath', e.target.value)}/></label>
            <label>Persistent data volume ID<input value={draft.dataVolumeId ?? ''} maxLength={80} spellCheck={false} onChange={e => onChange(withDataVolumeId(draft, e.target.value))} placeholder="Empty = temporary session"/></label>
            {draft.dataVolumeId && <label>Data quota (bytes, 0 = unlimited)<input type="number" min="0" step="1" max={Number.MAX_SAFE_INTEGER} value={effectiveDataQuotaBytes(draft)} onChange={e => update('dataQuotaBytes', Number(e.target.value))}/></label>}
            <label className="android-toggle"><input type="checkbox" checked={!draft.browserHostNavigation} onChange={e => update('browserHostNavigation', !e.target.checked)}/> Show Android's own navigation bar</label>
            <label>Requested frame rate<select value={draft.fps} onChange={e => update('fps', Number(e.target.value))}>{policy.fps.map(value => <option key={value} value={value}>{value} fps</option>)}</select></label>
            <label>External storage mode<select value={draft.externalStorage ?? 'guest'} onChange={e => update('externalStorage', e.target.value)}><option value="guest">Guest default</option><option value="bind">Direct bind (patched vold)</option><option value="fuse">FUSE (patched vold)</option></select></label>
            <label>Framework timeout multiplier<select value={draft.browserHwTimeoutMultiplier ?? defaultBrowserHwTimeoutMultiplier} onChange={e => update('browserHwTimeoutMultiplier', Number(e.target.value))}>{policy.hwTimeoutMultipliers.map(value => <option key={value} value={value}>{value}×</option>)}</select></label>
        </details>}
    </fieldset>
}

function SettingsDialog({children, onClose}) {
    const ref = useRef(null)
    useEffect(() => {
        const dialog = ref.current
        dialog.showModal()
        return () => dialog.close()
    }, [])
    return <dialog ref={ref} className="android-dialog" aria-label="Emulator settings" onCancel={e => {e.preventDefault(); onClose()}}>
        <div className="android-dialog-heading"><h2>Settings</h2><button type="button" className="android-secondary" onClick={onClose}>Done</button></div>
        {children}
    </dialog>
}

export default function AndroidDevices({dedicatedAndroid = false}) {
    const [initial] = useState(loadInitial)
    const [draft, setDraft] = useState(initial.device)
    const [storageError, setStorageError] = useState(initial.error)
    const [notice, setNotice] = useState('')
    const [status, setStatus] = useState('idle')
    const [frameSeen, setFrameSeen] = useState(false)
    const [detail, setDetail] = useState('')
    const [log, setLog] = useState('')
    const [settingsDraft, setSettingsDraft] = useState(null)
    const [resetting, setResetting] = useState(false)
    const {canvas, canvasKey, freshCanvas} = useAndroidCanvas()
    const desktopPointer = useRef(null)
    const current = useRef(null)
    const resetInProgress = useRef(false)
    const logBuffer = useRef('')
    const logTimer = useRef(null)
    const tailnet = useTailnetNetwork('andish-browser')
    const busy = activeStates.has(status)
    const invalid = validateDevice(draft)
    const displayVisible = frameSeen && busy
    const blocker = runtimeBlocker()
    const dimensions = policy.orientations[draft.orientation] || policy.orientations.landscape
    const brand = dedicatedAndroid ? 'Andish' : 'Podish'

    function appendLog(message) {
        logBuffer.current = (logBuffer.current + message).slice(-48000)
        if (logTimer.current === null)
            logTimer.current = setTimeout(() => {
                logTimer.current = null
                setLog(logBuffer.current)
            }, 250)
    }

    async function resetVolume(id) {
        if (resetInProgress.current) return
        resetInProgress.current = true
        setResetting(true)
        setNotice('')
        try {
            await resetAndroidData(id)
            setNotice('Android data reset. The next launch will start fresh.')
        } catch (error) {
            setNotice(`Data reset failed: ${error.message}`)
        } finally {
            resetInProgress.current = false
            setResetting(false)
        }
    }

    function finish(session, state, message, cleanStop = false) {
        if (current.current !== session) return
        current.current = null
        clearTimeout(session.stopTimer)
        session.client?.terminate()
        tailnet.guestEnded()
        desktopPointer.current = null
        setSettingsDraft(null)
        setFrameSeen(false)
        setStatus(state)
        setDetail(message)
        appendLog(`\n[Podish] ${message}\n`)
        if (session.resetVolume) void resetVolume(session.resetVolume)
        else if (session.restart) {
            setDraft(session.restart)
            // A failed close must not automatically reopen uncertain storage.
            if (cleanStop && !session.tailnet) void start(session.restart)
        }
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
        if (!busy && !resetting) return
        const warn = event => {
            event.preventDefault()
            event.returnValue = ''
        }
        globalThis.addEventListener('beforeunload', warn)
        return () => globalThis.removeEventListener('beforeunload', warn)
    }, [busy, resetting])

    async function start(profile = draft) {
        if (validateDevice(profile) || blocker || current.current || resetInProgress.current || tailnet.blocksStart) return
        try {
            savePreferences(localStorage, profile)
            setStorageError('')
        } catch (error) {
            setStorageError(`Settings could not be saved: ${error.message}. Allow local storage before starting.`)
            return
        }
        setDraft(profile)
        const session = {client: null, stage: 'preparing', stopTimer: null, resetVolume: null, restart: null, tailnet: tailnet.view.phase === 'ready'}
        current.current = session
        desktopPointer.current = null
        logBuffer.current = ''
        setLog('')
        setNotice('')
        setDetail('Preparing Android…')
        setFrameSeen(false)
        setSettingsDraft(null)
        setStatus('preparing')
        try {
            const selected = tailnet.takeClient()
            if (session.tailnet && !selected) throw new Error('Tailscale connection lost; sign in again.')
            const client = selected ?? createPodishWorkerClient()
            session.client = client
            tailnet.attachGuest(client)
            client.onError(error => finish(session, 'failed', error.message))
            const terminalDecoder = new TextDecoder()
            client.onOutput((_, chunk) => {
                if (current.current === session) appendLog(terminalDecoder.decode(chunk, {stream: true}))
            })
            client.onLog((level, message) => {
                if (current.current === session && level >= 2) appendLog(message + '\n')
            })
            client.onControl(payload => {
                const packet = parseExitPacket(payload)
                if (!packet) return
                finish(session, session.stage === 'stopping' ? 'stopped' : packet.code === 0 ? 'exited' : 'failed',
                    formatExitNotice({
                        code: packet.code, hasVolume: Boolean(profile.dataVolumeId),
                        storageStatus: packet.storageStatus, storageMessage: packet.storageMessage
                    }), session.stage === 'stopping' && (!profile.dataVolumeId || packet.storageStatus === EXIT_CLOSED))
            })
            client.onFrame(({width, height}) => {
                if (current.current !== session || session.stage === 'stopping') return
                session.stage = 'display'
                setFrameSeen(true)
                setStatus('display')
                setDetail('')
                appendLog(`\n[Podish] First display frame: ${width} × ${height}\n`)
            })
            await client.ready
            if (current.current !== session) return
            session.stage = 'loading'
            setStatus('loading')
            setDetail('Reading the Android image…')
            const imageUrl = new URL(profile.imagePath, location.origin)
            if (imageUrl.origin !== location.origin) throw new Error('Image must be same-origin.')
            const webGpu = new URLSearchParams(location.search).get('angleWebGpu')
            const hardware = await attachAndroidDisplay(client, freshCanvas, {
                preferWebGpu: webGpu !== '0', requireWebGpu: webGpu === '1',
            })
            if (current.current !== session) return
            const method = hardware ? 'StartAndroidDeviceWithWebGpu' : 'StartAndroidDevice'
            const result = JSON.parse(await client.invoke(method, [imageUrl.href, JSON.stringify(profile), 24, 80]))
            if (current.current !== session) return
            if (!result.ok) throw new Error(result.error || 'Image could not be started.')
            session.stage = 'waiting'
            setStatus('waiting')
            setDetail('First boot may take several minutes.')
            appendLog(`[Podish] Session ${result.containerId} created; waiting for frames.\n`)
            void client.writeResize(24, 80)
            client.startRunLoop()
        } catch (error) { finish(session, 'failed', String(error.message || error)) }
    }

    function stop(resetId = null, restart = null) {
        const session = current.current
        if (!session || session.stage === 'stopping') return
        session.resetVolume = resetId
        session.restart = restart
        if (session.stage === 'preparing' || session.stage === 'loading') {
            finish(session, 'cancelled', 'Launch cancelled.')
            return
        }
        session.stage = 'stopping'
        setStatus('stopping')
        setDetail('Closing Android and its data volume…')
        // Wait for the worker's storage-close terminal packet before releasing
        // it. The reset worker independently refuses any still-leased volume.
        session.stopTimer = setTimeout(() => finish(session, 'stopped', 'Worker did not acknowledge stop; persistent data may require recovery.'), 15000)
        void session.client.stopSession().catch(() => finish(session, 'stopped', 'Worker terminated; persistent data may require recovery.'))
    }

    function requestReset() {
        const id = draft.dataVolumeId
        if (!id || invalid || resetting || status === 'stopping') return
        if (!globalThis.confirm(`Permanently erase all Android apps, files and settings in “${id}”? This cannot be undone.`)) return
        if (current.current) stop(id)
        else void resetVolume(id)
    }

    function openSettings() {
        const pointer = desktopPointer.current
        desktopPointer.current = null
        if (pointer) current.current?.client?.writeTouch(pointer.x, pointer.y, false)
        setSettingsDraft({...draft})
    }

    const changed = settingsDraft && JSON.stringify(settingsDraft) !== JSON.stringify(draft)
    function applySettings() {
        if (!changed || validateDevice(settingsDraft) || status === 'stopping') return
        if (!draft.dataVolumeId && !globalThis.confirm('Restart Android? Temporary guest data will be lost.')) return
        // Persist the explicitly applied choice even if the guest stop fails.
        try {
            savePreferences(localStorage, settingsDraft)
        } catch (error) {
            setStorageError(`Settings could not be saved: ${error.message}`)
            return
        }
        stop(null, settingsDraft)
    }

    const diagnostics = <details className="android-diagnostics"><summary>Diagnostics</summary><pre>{log || 'No boot output yet.'}</pre></details>
    const resetButton = <button type="button" className="android-danger" disabled={!draft.dataVolumeId || Boolean(invalid) || resetting || status === 'stopping'} onClick={requestReset}>{resetting ? 'Resetting data…' : 'Reset Android data'}</button>

    return <main className={`android-app${busy ? ' android-running' : ''}`}>
        {!busy && <div className="android-welcome">
            <div className="android-card">
                <div className="android-welcome-icon"><Icon name="device"/></div>
                <div className="android-intro"><h1>Welcome to {brand}</h1><p>Android 13, right in your browser.</p></div>
                <Preferences draft={draft} onChange={setDraft} disabled={resetting}/>
                <TailnetNetworkPanel tailnet={tailnet} busy={resetting}/>
                {(invalid || blocker || storageError) && <p className="android-warning" role="alert">{invalid || blocker || storageError}</p>}
                {notice && <p className="android-hint" role="status">{notice}</p>}
                {status !== 'idle' && <p className="android-session-detail" role="status"><strong className="android-status">{statusNames[status]}</strong><br/>{detail}</p>}
                <button type="button" className="android-primary" disabled={Boolean(invalid || blocker || resetting || tailnet.blocksStart)} onClick={() => void start()}>Start Android <span aria-hidden="true">→</span></button>
                <div className="android-card-footer"><p className="android-hint">{draft.dataVolumeId ? 'Your apps and data are saved on this device.' : 'Temporary session · data is discarded on stop.'}</p>{resetButton}</div>
                {status !== 'idle' && diagnostics}
            </div>
            {!dedicatedAndroid && <a className="android-linux-link" href="/">Linux console ↗</a>}
        </div>}

        {/* Keep the canvas mounted while the session and its settings sheet are open. */}
        <section className="android-stage" hidden={!busy} aria-label="Android session">
            <div className="android-display" style={{'--guest-aspect': dimensions.width / dimensions.height}}>
                <canvas key={canvasKey} ref={canvas} width={dimensions.width} height={dimensions.height} aria-label="Android guest display" className={displayVisible ? '' : 'android-canvas-hidden'} {...desktopTouchHandlers(desktopPointer, (x, y, pressed) => current.current?.client?.writeTouch(x, y, pressed), () => current.current?.stage === 'display' && !settingsDraft)}/>
                {busy && status !== 'display' && <div className="android-screen-message" role="status"><span className="android-spinner" aria-hidden="true"/><strong className="android-status">{statusNames[status]}</strong><p className="android-session-detail">{detail}</p></div>}
                {status === 'display' && <span className="android-sr-only android-status" role="status">First frame received</span>}
            </div>
            {!settingsDraft && tailnet.view.phase === 'disconnected' &&
                <p className="android-warning" role="status">Tailscale disconnected. Open Settings to sign in again.</p>}
            <nav className="android-nav" aria-label="Android navigation">
                {[['back', 'Back', 158], ['home', 'Home', 172], ['recents', 'Recent apps', 580]].map(([icon, label, key]) => <button type="button" key={key} aria-label={label} title={label} disabled={status !== 'display'} onClick={() => current.current?.client?.writeNavigation(key)}><Icon name={icon}/></button>)}
                <button type="button" className="android-settings-button" aria-label="Settings" title="Settings" onClick={openSettings}><Icon name="settings"/></button>
            </nav>
        </section>

        {settingsDraft && busy && <SettingsDialog onClose={() => setSettingsDraft(null)}>
            <p className="android-hint">Display and memory changes take effect on the next boot.</p>
            <Preferences draft={settingsDraft} onChange={setSettingsDraft} disabled={status === 'stopping'} advanced={false}/>
            <TailnetNetworkPanel tailnet={tailnet} busy={status !== 'display'}/>
            {storageError && <p className="android-warning" role="alert">{storageError}</p>}
            {changed && <button type="button" className="android-primary android-wide android-apply" disabled={status === 'stopping' || Boolean(validateDevice(settingsDraft))} onClick={applySettings}>{current.current?.tailnet || status === 'preparing' || status === 'loading' ? 'Apply & stop' : 'Apply & restart'}</button>}
            <button type="button" className="android-secondary android-wide" disabled={status === 'stopping'} onClick={() => {
                if (draft.dataVolumeId || globalThis.confirm('Stop Android? Temporary guest data will be lost.')) stop()
            }}>{status === 'preparing' || status === 'loading' ? 'Cancel launch' : 'Stop Android'}</button>
            {resetButton}
            {diagnostics}
        </SettingsDialog>}
    </main>
}
