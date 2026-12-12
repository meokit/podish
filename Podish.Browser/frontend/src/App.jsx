import {desktopTouchHandlers} from './desktop-touch.js'
import {attachAndroidDisplay, useAndroidCanvas} from './android-display.js'
import {policy as androidPolicy} from './android-device-config.js'
import {useCallback, useEffect, useMemo, useRef, useState} from 'react'
import {Terminal} from '@xterm/xterm'
import {FitAddon} from '@xterm/addon-fit'
import {WebglAddon} from '@xterm/addon-webgl'
import {
    attachDesktop,
    callWorker,
    decoder,
    encoder,
    onWorkerNetworkActivityChange,
    podishWorker,
    replaceLegacyWorker,
    terminateLegacyWorker,
    startSessionRunLoop,
    wakeSessionRuntime,
    writeSessionInput,
    writeSessionResize,
    writeSessionTouch
} from './worker-client'
import {getTerminalTheme} from './color-scheme'
import {TailnetNetworkPanel} from './tailscale-network.jsx'
import {useTailnetNetwork} from './use-tailnet-network.js'

const CONTROL_SESSION_EXITED = 2

function logStartup(message, ...args) {
    console.info(`[podish/browser] ${message}`, ...args)
}

function getImageUrlBase() {
    const configuredBase = globalThis.ImageUrlBase
    const base = typeof configuredBase === 'string' && configuredBase.trim().length > 0
        ? configuredBase.trim()
        : '/rootfs/'
    return base.endsWith('/') ? base : `${base}/`
}

function getDefaultImageJsonUrl() {
    return new URL('image.json', new URL(getImageUrlBase(), globalThis.location.href)).toString()
}

async function decompressGzip(compressedBytes) {
    const ds = new DecompressionStream('gzip')
    const blob = new Blob([compressedBytes])
    const decompressed = blob.stream().pipeThrough(ds)
    const reader = decompressed.getReader()
    const chunks = []
    let totalLength = 0
    while (true) {
        const {done, value} = await reader.read()
        if (done) break
        chunks.push(value)
        totalLength += value.byteLength
    }
    const result = new Uint8Array(totalLength)
    let offset = 0
    for (const chunk of chunks) {
        result.set(chunk, offset)
        offset += chunk.byteLength
    }
    return result
}

const statusConfig = {
    idle: {text: 'Idle', color: 'status-idle', dot: 'status-dot-idle'},
    downloading: {text: 'Downloading', color: 'status-downloading', dot: 'status-dot-downloading animate-pulse'},
    booting: {text: 'Booting', color: 'status-booting', dot: 'status-dot-booting animate-pulse'},
    running: {text: 'Running', color: 'status-running', dot: 'status-dot-running animate-pulse-slow'},
    stopped: {text: 'Stopped', color: 'status-stopped', dot: 'status-dot-stopped'},
    error: {text: 'Error', color: 'status-error', dot: 'status-dot-error'},
}

function StatusBadge({status, networkActive = false}) {
    const cfg = statusConfig[status] || statusConfig.idle
    const diskLampActive = networkActive && status !== 'idle' && status !== 'error' && status !== 'stopped'
    return (
        <span
            className={`status-badge inline-flex items-center gap-2 rounded-full px-2.5 py-1 text-xs font-medium ${cfg.color} ${
                diskLampActive ? 'status-badge-network' : ''
            }`}
        >
            <span className={`h-2 w-2 rounded-full ${cfg.dot} ${diskLampActive ? 'status-dot-network' : ''}`}/>
            <span className="hidden min-[420px]:inline">{cfg.text}</span>
        </span>
    )
}

function ImportRootfsModal({open, busy, selectedFileName, onPickFile, onCancel, onConfirm}) {
    if (!open)
        return null

    return (
        <div className="modal-overlay fixed inset-0 z-50 flex items-center justify-center p-4 backdrop-blur-sm">
            <div className="glass-panel border-theme w-full max-w-lg rounded-2xl p-6 shadow-2xl">
                <div className="flex items-start justify-between gap-4">
                    <div className="space-y-2">
                        <p className="text-theme-accent-soft text-xs font-semibold uppercase tracking-[0.24em]">
                            Import Rootfs
                        </p>
                        <h2 className="text-theme-primary text-xl font-semibold">
                            Choose a custom Linux rootfs
                        </h2>
                        <p className="text-theme-muted text-sm leading-6">
                            Select a <span className="text-theme-primary font-mono">.tar</span>, <span
                            className="text-theme-primary font-mono">.tar.gz</span>, or <span
                            className="text-theme-primary font-mono">.tgz</span> archive. Once confirmed, this tab will boot directly from that rootfs.
                        </p>
                    </div>
                    <button
                        type="button"
                        onClick={onCancel}
                        disabled={busy}
                        className="modal-dismiss rounded-full px-3 py-1 text-xs font-medium transition disabled:cursor-not-allowed disabled:opacity-40"
                    >
                        Cancel
                    </button>
                </div>

                <label
                    className={`mt-6 flex cursor-pointer flex-col items-center justify-center gap-3 rounded-2xl border border-dashed px-5 py-10 text-center transition ${
                        busy
                            ? 'file-dropzone-disabled cursor-not-allowed opacity-60'
                            : 'file-dropzone'
                    }`}
                >
                    <input
                        type="file"
                        accept=".tar,.tar.gz,.tgz,application/x-tar,application/gzip"
                        className="hidden"
                        disabled={busy}
                        onChange={event => onPickFile(event.target.files?.[0] ?? null)}
                    />
                    <span className="text-theme-primary text-sm font-medium">
                        {selectedFileName || 'Click to choose a rootfs archive'}
                    </span>
                    <span className="text-theme-subtle text-xs">
                        Supports plain tar archives and gzip-compressed tarballs.
                    </span>
                </label>

                <div className="mt-6 flex items-center justify-between gap-4">
                    <p className="text-theme-subtle text-xs">
                        No file selected means this tab will fall back to the default rootfs.
                    </p>
                    <div className="flex items-center gap-3">
                        <button
                            type="button"
                            onClick={onCancel}
                            disabled={busy}
                            className="button-secondary rounded-xl px-4 py-2 text-sm font-medium transition disabled:cursor-not-allowed disabled:opacity-40"
                        >
                            Use Default Instead
                        </button>
                        <button
                            type="button"
                            onClick={onConfirm}
                            disabled={busy || !selectedFileName}
                            className="button-primary rounded-xl px-4 py-2 text-sm font-semibold transition disabled:cursor-not-allowed disabled:opacity-40"
                        >
                            {busy ? 'Starting...' : 'Start from Rootfs'}
                        </button>
                    </div>
                </div>
            </div>
        </div>
    )
}

export default function App() {
    const terminalRef = useRef(null)
    const {canvas: desktopRef, canvasKey, freshCanvas} = useAndroidCanvas()
    const desktopPointer = useRef(null)
    const xtermRef = useRef(null)
    const fitRef = useRef(null)
    const bootFlowStartedRef = useRef(false)
    const networkFetchCountRef = useRef(0)

    const [status, setStatus] = useState('idle')
    const [workerReady, setWorkerReady] = useState(false)
    const [sessionMessage, setSessionMessage] = useState('No active container')
    const [importModalOpen, setImportModalOpen] = useState(false)
    const [selectedImportFile, setSelectedImportFile] = useState(null)
    const [importFallbackPending, setImportFallbackPending] = useState(false)
    const [networkActive, setNetworkActive] = useState(false)
    const [volumeBusy, setVolumeBusy] = useState(false)
    const [preparedBackup, setPreparedBackup] = useState(null)
    const [settingsOpen, setSettingsOpen] = useState(false)
    const tailnet = useTailnetNetwork()
    const {guestEnded: tailnetGuestEnded, attachGuest: attachTailnetGuest} = tailnet
    const tailnetOwner = useRef(false)

    const searchParams = useMemo(() => new URLSearchParams(globalThis.location?.search || ''), [])
    const importMode = searchParams.get('import') === '1'
    const androidImage = importMode ? null : searchParams.get('android')
    // Opt-in generic Linux diagnostic mode; Android's device library still
    // uses its existing temporary launch path.
    const volumeId = importMode || androidImage ? null : searchParams.get('dataVolume')
    const volumeQuotaBytes = searchParams.has('dataQuotaBytes')
        ? Number(searchParams.get('dataQuotaBytes')) : 1024 * 1024 * 1024
    const angleWebGpuProbe = Boolean(androidImage) && searchParams.get('angleWebGpuProbe') === '1'
    const requireWebGpu = Boolean(androidImage) && searchParams.get('angleWebGpu') === '1'
    const preferWebGpu = Boolean(androidImage) && searchParams.get('angleWebGpu') !== '0' &&
        (!angleWebGpuProbe || requireWebGpu)
    const isBusy = status === 'downloading' || status === 'booting'
    const guestActive = isBusy || status === 'running'
    const prebootNetworkSettings = searchParams.get('network') === 'tailscale'

    const focusTerminal = useCallback(() => {
        xtermRef.current?.focus()
    }, [])

    const trackNetworkRequest = useCallback(async callback => {
        networkFetchCountRef.current += 1
        setNetworkActive(true)
        try {
            return await callback()
        } finally {
            networkFetchCountRef.current = Math.max(0, networkFetchCountRef.current - 1)
            if (networkFetchCountRef.current === 0)
                setNetworkActive(false)
        }
    }, [])

    const settleTerminalLayout = useCallback(async () => {
        fitRef.current?.fit()
        await new Promise(resolve => globalThis.requestAnimationFrame(() => resolve()))
        fitRef.current?.fit()
        return xtermRef.current || {rows: 24, cols: 80}
    }, [])

    const bootWithBytes = useCallback(async (tarBytes, label) => {
        setStatus('booting')
        logStartup('booting imported rootfs', {label, bytes: tarBytes.byteLength})
        xtermRef.current?.writeln(`\x1b[38;5;244mBooting ${label} (${(tarBytes.byteLength / 1024 / 1024).toFixed(1)} MB)...\x1b[0m`)
        try {
            const {rows, cols} = await settleTerminalLayout()
            const bytes = new Uint8Array(tarBytes)
            const result = JSON.parse(await callWorker('StartRootfsTarShell', [bytes, rows, cols], [bytes.buffer]))
            if (!result.ok) {
                xtermRef.current?.writeln(`\x1b[31m✗\x1b[0m Boot failed: ${result.error}`)
                setStatus('error')
                setSessionMessage('Boot failed')
                if (tailnetOwner.current) {
                    terminateLegacyWorker()
                    tailnetOwner.current = false
                    tailnetGuestEnded()
                }
                return
            }
            setStatus('running')
            setSessionMessage(`Container started: ${result.containerId}`)
            void writeSessionResize(rows, cols).catch(() => {
            })
            attachTailnetGuest(podishWorker.current)
            startSessionRunLoop()
        } catch (error) {
            xtermRef.current?.writeln(`\x1b[31m✗\x1b[0m ${error}`)
            setStatus('error')
            setSessionMessage('Boot failed')
            if (tailnetOwner.current) {
                terminateLegacyWorker()
                tailnetOwner.current = false
                tailnetGuestEnded()
            }
        }
    }, [settleTerminalLayout, attachTailnetGuest, tailnetGuestEnded])

    const bootDefault = useCallback(async () => {
        setStatus('downloading')
        logStartup('preparing default browser rootfs')
        let failureMessage = 'Download failed'
        try {
            const imageJsonUrl = androidImage
                ? new URL(androidImage, globalThis.location.href).toString()
                : getDefaultImageJsonUrl()
            if (volumeId !== null) {
                if (!/^[a-zA-Z0-9_-]{1,80}$/.test(volumeId) ||
                    !Number.isSafeInteger(volumeQuotaBytes) || volumeQuotaBytes < 0)
                    throw new Error('Invalid Linux dataVolume or dataQuotaBytes parameter')
            } else {
                const imageResp = await trackNetworkRequest(() => fetch(imageJsonUrl))
                if (!imageResp.ok)
                    throw new Error(`HTTP ${imageResp.status}: ${imageResp.statusText}`)
            }

            setStatus('booting')
            failureMessage = 'Boot failed'
            const {rows, cols} = await settleTerminalLayout()
            logStartup('found OCI metadata, booting streamed rootfs', {imageJsonUrl, rows, cols})
            const hardwareDisplay = androidImage && await attachAndroidDisplay({attachDesktop, invoke: callWorker},
                freshCanvas, {preferWebGpu, requireWebGpu})
            let method = 'StartStoredImageShell'
            if (hardwareDisplay)
                method = 'StartAndroidDesktopWithWebGpu'
            else if (androidImage)
                method = angleWebGpuProbe ? 'StartAndroidDesktopWithAngleWebGpuProbe' : 'StartAndroidDesktop'
            if (volumeId !== null) method = 'StartPersistentStoredImageShell'
            const args = volumeId === null ? [imageJsonUrl, rows, cols]
                : [imageJsonUrl, volumeId, volumeQuotaBytes, rows, cols]
            const result = JSON.parse(await callWorker(method, args))
            if (!result.ok)
                throw new Error(result.error || 'Boot failed')

            setStatus('running')
            setSessionMessage(`Container started: ${result.containerId}`)
            void writeSessionResize(rows, cols).catch(() => {
            })
            attachTailnetGuest(podishWorker.current)
            startSessionRunLoop()
        } catch (error) {
            xtermRef.current?.writeln(`\x1b[31m✗\x1b[0m ${failureMessage}: ${error}`)
            setStatus('error')
            setSessionMessage(failureMessage)
            if (tailnetOwner.current) {
                terminateLegacyWorker()
                tailnetOwner.current = false
                tailnetGuestEnded()
            }
        }
    }, [androidImage, angleWebGpuProbe, preferWebGpu, requireWebGpu, freshCanvas, settleTerminalLayout, trackNetworkRequest,
        volumeId, volumeQuotaBytes, attachTailnetGuest, tailnetGuestEnded])

    const uploadVolumeFile = async event => {
        const file = event.target.files?.[0]
        event.target.value = ''
        if (!file || status !== 'stopped' || volumeBusy) return
        setVolumeBusy(true)
        try {
            await podishWorker.importDataVolumeFile(volumeId, volumeQuotaBytes, file)
            setSessionMessage('File uploaded to /data/inbox; reload to start again')
        } catch (error) {
            setSessionMessage(`Upload failed: ${error.message}`)
        } finally { setVolumeBusy(false) }
    }

    const prepareVolumeBackup = async () => {
        if (status !== 'stopped' || volumeBusy || preparedBackup) return
        setVolumeBusy(true)
        try {
            const archive = await podishWorker.exportDataVolume(volumeId, true)
            setPreparedBackup({url: URL.createObjectURL(archive.file), dispose: archive.dispose})
            setSessionMessage('Stopped data volume backup ready')
        } catch (error) {
            setSessionMessage(`Export failed: ${error.message}`)
        } finally { setVolumeBusy(false) }
    }

    const discardVolumeBackup = async () => {
        if (!preparedBackup) return
        setVolumeBusy(true)
        try {
            await preparedBackup.dispose()
            URL.revokeObjectURL(preparedBackup.url)
            setPreparedBackup(null)
            setSessionMessage('Prepared backup removed; device data unchanged')
        } catch (error) {
            setSessionMessage(`Could not remove prepared backup: ${error.message}`)
        } finally { setVolumeBusy(false) }
    }

    function prepareNextGuest() {
        if (guestActive || tailnet.blocksStart || volumeBusy || preparedBackup) return false
        const connected = tailnet.view.phase === 'ready'
        const selected = tailnet.takeClient()
        if (connected && !selected) {
            setSessionMessage('Tailscale session was lost; sign in again.')
            tailnetGuestEnded()
            return false
        }
        // Every new guest after settings gets a fresh worker, or the exact
        // worker holding its authenticated control session and DERP transport.
        try { replaceLegacyWorker(selected ?? undefined) }
        catch {
            selected?.terminate()
            tailnetGuestEnded()
            setStatus('error')
            setSessionMessage('Could not initialize a new guest worker.')
            return false
        }
        tailnetOwner.current = Boolean(selected)
        setSettingsOpen(false)
        return true
    }

    function startNextGuest() {
        if (guestActive || tailnet.blocksStart || volumeBusy || preparedBackup) return
        if (importMode) {
            setImportFallbackPending(false)
            setSelectedImportFile(null)
            setSettingsOpen(false)
            setImportModalOpen(true)
            return
        }
        if (prepareNextGuest()) void bootDefault()
    }

    function signInForNextGuest() {
        if (!workerReady || isBusy || volumeBusy || preparedBackup) return
        if (!guestActive) terminateLegacyWorker()
        void tailnet.signIn()
    }

    const openImportTab = useCallback(() => {
        const importUrl = new URL(globalThis.location.href)
        importUrl.searchParams.set('import', '1')
        globalThis.open(importUrl.toString(), '_blank', 'noopener,noreferrer')
    }, [])

    const handleImportFallback = () => {
        if (importFallbackPending || !prepareNextGuest())
            return

        setImportFallbackPending(true)
        setImportModalOpen(false)
        setSelectedImportFile(null)
        xtermRef.current?.writeln('\x1b[38;5;244mImport cancelled, starting default rootfs instead...\x1b[0m')
        focusTerminal()
        void bootDefault()
    }

    const confirmImportRootfs = async () => {
        if (!selectedImportFile || !prepareNextGuest())
            return

        setImportModalOpen(false)
        setStatus('booting')
        xtermRef.current?.writeln(`\x1b[38;5;244mReading ${selectedImportFile.name}...\x1b[0m`)
        focusTerminal()
        try {
            let tarBytes = new Uint8Array(await selectedImportFile.arrayBuffer())
            if (selectedImportFile.name.endsWith('.gz') || selectedImportFile.name.endsWith('.tgz')) {
                xtermRef.current?.writeln('\x1b[38;5;244mDecompressing gzip...\x1b[0m')
                tarBytes = await decompressGzip(tarBytes)
            }
            await bootWithBytes(tarBytes, selectedImportFile.name)
        } catch (error) {
            xtermRef.current?.writeln(`\x1b[31m✗\x1b[0m Import failed: ${error}`)
            setStatus('error')
            setSessionMessage('Import failed')
            if (tailnetOwner.current) {
                terminateLegacyWorker()
                tailnetOwner.current = false
                tailnetGuestEnded()
            }
        }
    }

    useEffect(() => {
        let webglAddon = null
        const terminal = new Terminal({
            cursorBlink: true,
            convertEol: true,
            fontFamily: "'JetBrains Mono', monospace",
            fontSize: 14,
            theme: getTerminalTheme(),
        })
        const fitAddon = new FitAddon()
        terminal.loadAddon(fitAddon)
        terminal.open(terminalRef.current)

        if (!angleWebGpuProbe && !preferWebGpu) {
            try {
                webglAddon = new WebglAddon()
                terminal.loadAddon(webglAddon)
                webglAddon.onContextLoss(() => {
                    try {
                        webglAddon?.dispose()
                    } catch {
                        // The browser has already lost the WebGL context.
                    }
                    webglAddon = null
                    fitAddon.fit()
                })
            } catch {
                // Keep the terminal's default renderer if WebGL is unavailable.
            }
        }

        fitAddon.fit()
        terminal.focus()

        terminal.writeln('\x1b[1;38;5;99m  ____           _ _     _     \x1b[0m')
        terminal.writeln('\x1b[1;38;5;99m |  _ \\ ___   __| (_)___| |__  \x1b[0m')
        terminal.writeln('\x1b[1;38;5;99m | |_) / _ \\ / _` | / __| \'_ \\ \x1b[0m')
        terminal.writeln('\x1b[1;38;5;99m |  __/ (_) | (_| | \\__ \\ | | |\x1b[0m')
        terminal.writeln('\x1b[1;38;5;99m |_|   \\___/ \\__,_|_|___/_| |_|\x1b[0m')
        terminal.writeln('')
        terminal.writeln(androidImage
            ? '\x1b[38;5;244m Android 13 boot console\x1b[0m'
            : '\x1b[38;5;244m x86 Linux in your browser — powered by WebAssembly\x1b[0m')
        terminal.writeln('\x1b[38;5;244m GitHub: https://github.com/meokit/podish\x1b[0m')
        terminal.writeln('\x1b[38;5;244m AltStore: https://github.com/meokit/podish-altstore\x1b[0m')
        terminal.writeln('')

        xtermRef.current = terminal
        fitRef.current = fitAddon

        if (prebootNetworkSettings) {
            setWorkerReady(true)
            setSettingsOpen(true)
        } else podishWorker.ready
            .then(async () => {
                logStartup('.NET runtime ready')
                const info = await callWorker('GetRuntimeInfo')
                logStartup('runtime info', info)
                if (importMode)
                    terminal.writeln('\x1b[38;5;244mPlease choose a custom rootfs to continue.\x1b[0m')
                setWorkerReady(true)
            })
            .catch(error => {
                terminal.writeln(`\x1b[31m✗\x1b[0m Worker bootstrap failed: ${error}`)
                setStatus('error')
            })

        if (globalThis.document?.fonts?.ready) {
            void globalThis.document.fonts.ready.then(() => {
                fitAddon.fit()
                terminal.focus()
            })
        }

        const wakeRuntime = () => wakeSessionRuntime()
        const onResize = () => fitAddon.fit()
        const onPointerDown = () => {
            terminal.focus()
            wakeRuntime()
        }
        const onWindowFocus = () => wakeRuntime()
        const onPageShow = () => wakeRuntime()
        const onVisibilityChange = () => {
            if (globalThis.document?.visibilityState === 'visible')
                wakeRuntime()
        }
        globalThis.addEventListener('resize', onResize)
        globalThis.addEventListener('focus', onWindowFocus)
        globalThis.addEventListener('pageshow', onPageShow)
        globalThis.document?.addEventListener('visibilitychange', onVisibilityChange)
        const terminalElement = terminalRef.current
        terminalElement?.addEventListener('pointerdown', onPointerDown)

        const onData = data => {
            const bytes = encoder.encode(data)
            void writeSessionInput(bytes).catch(() => {
            })
        }
        const dataDisposable = terminal.onData(onData)

        podishWorker.onOutput((kind, chunk) => {
            if (chunk?.length)
                xtermRef.current?.write(decoder.decode(chunk, {stream: true}))
        })
        podishWorker.onControl(payload => {
            if (!payload?.length)
                return
            if (payload[0] !== CONTROL_SESSION_EXITED || payload.length < 5)
                return
            const exitCode = new DataView(payload.buffer, payload.byteOffset, payload.byteLength).getInt32(1, true)
            xtermRef.current?.writeln(`\r\n\x1b[38;5;244m[process exited: ${exitCode}]\x1b[0m`)
            setStatus('stopped')
            if (tailnetOwner.current) {
                tailnetOwner.current = false
                // Guest owns the relay through its final storage-close packet.
                // Then close both transports and release the ephemeral identity.
                terminateLegacyWorker()
            } else {
                void podishWorker.current?.stopTailnetRelay().catch(() => {})
            }
            tailnetGuestEnded()
            setSessionMessage(`Process exited with code ${exitCode}`)
        })
        podishWorker.onError(() => {
            setStatus('error')
            setSessionMessage('Guest worker stopped unexpectedly.')
            terminateLegacyWorker()
            tailnetOwner.current = false
            tailnetGuestEnded()
        })
        onWorkerNetworkActivityChange(setNetworkActive)

        const resizeDisposable = terminal.onResize(() => {
            const {rows, cols} = terminal
            void writeSessionResize(rows, cols).catch(() => {
            })
        })

        return () => {
            globalThis.removeEventListener('resize', onResize)
            globalThis.removeEventListener('focus', onWindowFocus)
            globalThis.removeEventListener('pageshow', onPageShow)
            globalThis.document?.removeEventListener('visibilitychange', onVisibilityChange)
            terminalElement?.removeEventListener('pointerdown', onPointerDown)
            dataDisposable.dispose()
            resizeDisposable.dispose()
            onWorkerNetworkActivityChange(null)
            terminateLegacyWorker()
            try {
                webglAddon?.dispose()
            } catch {
                // The terminal is being disposed regardless.
            }
            terminal.dispose()
            xtermRef.current = null
            fitRef.current = null
        }
    }, [androidImage, angleWebGpuProbe, preferWebGpu, importMode, prebootNetworkSettings, tailnetGuestEnded])

    useEffect(() => {
        if (!workerReady || bootFlowStartedRef.current)
            return

        bootFlowStartedRef.current = true
        if (prebootNetworkSettings) return
        if (importMode) {
            setImportModalOpen(true)
            return
        }

        void bootDefault()
    }, [bootDefault, importMode, workerReady, prebootNetworkSettings])

    return (
        <div className="app-shell flex h-dvh min-h-0 flex-col overflow-hidden">
            <ImportRootfsModal
                open={importModalOpen}
                busy={isBusy}
                selectedFileName={selectedImportFile?.name || ''}
                onPickFile={setSelectedImportFile}
                onCancel={handleImportFallback}
                onConfirm={confirmImportRootfs}
            />

            {settingsOpen && <div className="modal-overlay fixed inset-0 z-50 flex items-center justify-center p-4 backdrop-blur-sm">
                <section className="linux-network-settings glass-panel border-theme w-full max-w-lg rounded-2xl p-6 shadow-2xl max-h-[90dvh] overflow-auto" role="dialog" aria-label="Terminal settings" aria-modal="true">
                    <div className="flex items-center justify-between gap-4 mb-3">
                        <h2 className="text-theme-primary text-xl font-semibold">Settings</h2>
                        <button type="button" className="modal-dismiss rounded-full px-3 py-1 text-xs font-medium" onClick={() => setSettingsOpen(false)}>Done</button>
                    </div>
                    <TailnetNetworkPanel tailnet={{...tailnet, signIn: signInForNextGuest}}
                        busy={!workerReady || isBusy || volumeBusy || Boolean(preparedBackup)}/>
                    {!guestActive && <button type="button" className="button-primary rounded-xl px-4 py-2 text-sm font-semibold mt-4"
                        disabled={!workerReady || tailnet.blocksStart || volumeBusy || Boolean(preparedBackup)}
                        onClick={startNextGuest}>{tailnet.view.phase === 'ready' ? 'Start with Tailscale' : 'Start guest without Tailscale'}</button>}
                    <p className="text-theme-muted text-xs mt-3" role="status">{sessionMessage}</p>
                </section>
            </div>}

            {!settingsOpen && tailnet.view.phase === 'disconnected' &&
                <p className="text-theme-muted px-4 py-2 text-sm" role="status">Tailscale disconnected. Open Settings to sign in again.</p>}
            <header className="glass z-10 flex items-center justify-between px-4 py-3 sm:px-6">
                <div className="flex min-w-0 items-center gap-3">
                    <h1 className="app-wordmark hidden bg-clip-text text-lg font-bold tracking-tight text-transparent sm:block">
                        Podish
                    </h1>
                    <span className="text-theme-muted hidden truncate text-xs font-mono md:inline">
                        x86 Linux in WebAssembly
                    </span>
                    <span className="text-theme-subtle hidden text-xs md:inline">•</span>
                    <span className="text-theme-muted hidden truncate text-xs font-mono lg:inline">
                        {sessionMessage}
                    </span>
                </div>
                <div className="flex items-center gap-3">
                    {importMode && !importFallbackPending && status === 'idle' && (
                        <span className="text-theme-accent-soft hidden text-[11px] uppercase tracking-[0.2em] sm:inline">
                            Import Mode
                        </span>
                    )}
                    <StatusBadge status={status} networkActive={networkActive}/>
                    {!hardwareDisplay && <button type="button" className="import-link text-sm font-medium underline underline-offset-4 transition"
                        onClick={() => setSettingsOpen(true)}>Settings</button>}
                    <a href="?devices=android" className="import-link text-sm font-medium underline underline-offset-4 transition">
                        Android devices
                    </a>
                    <button
                        type="button"
                        onClick={openImportTab}
                        className="import-link hidden text-sm font-medium underline underline-offset-4 transition sm:inline-block"
                    >
                        Import rootfs
                    </button>
                    <a
                        href="https://github.com/meokit/podish"
                        target="_blank"
                        rel="noopener noreferrer"
                        className="text-theme-muted hover:text-theme-primary transition flex items-center justify-center ml-2"
                        title="View source on GitHub"
                    >
                        <svg viewBox="0 0 24 24" className="h-5 w-5" fill="currentColor">
                            <path d="M12 0c-6.626 0-12 5.373-12 12 0 5.302 3.438 9.8 8.207 11.387.599.111.793-.261.793-.577v-2.234c-3.338.726-4.033-1.416-4.033-1.416-.546-1.387-1.333-1.756-1.333-1.756-1.089-.745.083-.729.083-.729 1.205.084 1.839 1.237 1.839 1.237 1.07 1.834 2.807 1.304 3.492.997.107-.775.418-1.305.762-1.604-2.665-.305-5.467-1.334-5.467-5.931 0-1.311.469-2.381 1.236-3.221-.124-.303-.535-1.524.117-3.176 0 0 1.008-.322 3.301 1.23.957-.266 1.983-.399 3.003-.404 1.02.005 2.047.138 3.006.404 2.291-1.552 3.297-1.23 3.297-1.23.653 1.653.242 2.874.118 3.176.77.84 1.235 1.911 1.235 3.221 0 4.609-2.807 5.624-5.479 5.921.43.372.823 1.102.823 2.222v3.293c0 .319.192.694.801.576 4.765-1.589 8.199-6.086 8.199-11.386 0-6.627-5.373-12-12-12z"/>
                        </svg>
                    </a>
                </div>
            </header>

            {volumeId !== null && (
                <section className="glass flex flex-wrap items-center gap-3 px-4 py-2 text-xs">
                    <span className="text-theme-primary">Linux data volume (SilkFS): {volumeId} · {volumeQuotaBytes === 0 ? "unlimited" : `${volumeQuotaBytes} bytes quota`}</span>
                    {status === 'stopped' && (
                        <>
                            <label className="import-link">
                                Upload file to /data/inbox
                                <input aria-label="Upload file to data volume" type="file"
                                       disabled={volumeBusy || tailnet.view.phase !== 'idle'} onChange={uploadVolumeFile}/>
                            </label>
                            {!preparedBackup ? (
                                <button type="button" className="import-link underline" disabled={volumeBusy || tailnet.view.phase !== 'idle'}
                                        onClick={prepareVolumeBackup}>Prepare /data backup</button>
                            ) : (
                                <>
                                    <a className="import-link underline" href={preparedBackup.url}
                                       download={`${volumeId}-data.tar.gz`}>Download backup</a>
                                    <button type="button" className="import-link underline" disabled={volumeBusy}
                                            onClick={discardVolumeBackup}>Remove prepared backup</button>
                                </>
                            )}
                        </>
                    )}
                    <span className="text-theme-muted" role="status">{volumeBusy ? 'Working…' : sessionMessage}</span>
                </section>
            )}
            <main className="flex min-h-0 flex-1 flex-col px-0 pb-0 pt-0 sm:px-4 sm:pb-4 sm:pt-3">
                {androidImage && (
                    <canvas key={canvasKey} ref={desktopRef} width={androidPolicy.orientations.landscape.width} height={androidPolicy.orientations.landscape.height} aria-label="Android desktop"
                            {...desktopTouchHandlers(desktopPointer, writeSessionTouch)}
                            className="mx-auto mb-3 max-h-[65dvh] max-w-full touch-none bg-black"/>
                )}
                <div
                    ref={terminalRef}
                    onClick={focusTerminal}
                    className="terminal-shell terminal-container animate-glow flex-1 overflow-hidden rounded-none sm:rounded-xl"
                />
            </main>
        </div>
    )
}
