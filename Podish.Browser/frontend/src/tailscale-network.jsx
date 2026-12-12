export function TailnetNetworkPanel({tailnet, busy}) {
    const {view} = tailnet
    const canSignIn = ['idle', 'disconnected', 'failed'].includes(view.phase)
    return <section className="android-panel android-tailnet">
        <h2>Tailscale</h2>
        {view.message && <p role="status" className={['disconnected', 'failed'].includes(view.phase) ? 'android-warning' : 'android-hint'}>{view.message}</p>}
        {canSignIn && <button type="button" className="android-secondary" disabled={busy}
            onClick={() => void tailnet.signIn()}>{view.phase === 'idle' ? 'Sign in with Tailscale' : 'Sign in again'}</button>}
        {view.phase === 'auth' && <>
            <a className="android-secondary" href={view.link} target="_blank" rel="noopener noreferrer">Open Tailscale authorization ↗</a>{' '}
            <button type="button" className="android-primary" disabled={busy} onClick={() => void tailnet.followup()}>Continue after authorization</button>
        </>}
        {view.phase === 'select' && <div className="android-config">
            <label>Network route<select value={view.selection} onChange={e => tailnet.selectExit(e.target.value)} disabled={busy}>
                <option value="">Choose a route</option>
                <option value="tailnet-only">Tailnet only (no Internet exit)</option>
                {view.exits.map(exit => <option key={exit.key} value={exit.key}>{exit.label}</option>)}
            </select></label>
            <button type="button" className="android-primary" disabled={busy || !view.selection}
                onClick={() => void tailnet.prepareRelay()}>Connect selected route</button>
        </div>}
        {!['idle', 'attached', 'disconnected', 'closing'].includes(view.phase) && <button type="button" className="android-secondary"
            onClick={() => void tailnet.cancel()}>{view.phase === 'failed' ? 'Dismiss' : 'Cancel'}</button>}
        {view.phase === 'attached' && <button type="button" className="android-secondary" disabled={busy}
            onClick={() => void tailnet.disconnect()}>Disconnect Tailscale</button>}
    </section>
}
