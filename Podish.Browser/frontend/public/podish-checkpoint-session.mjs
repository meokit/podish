import {abortSnapshot, closeSnapshot, commitSnapshot, createSnapshot, openSnapshot} from './podish-snapshots.mjs';
import {SnapshotSha256} from './podish-snapshot-sha256.mjs';

const layerDigest = /^sha256:[0-9a-f]{64}$/;

async function getImageIdentity(rawUrl) {
    const url = new URL(rawUrl, self.location.href);
    if (url.origin !== self.location.origin || url.username || url.password || url.search || url.hash)
        throw new Error('Snapshot image must be served from the same origin.');
    const manifest = await fetch(url, {redirect: 'error'});
    if (!manifest.ok) throw new Error('Snapshot image manifest is unavailable.');
    const image = await manifest.json();
    if (!layerDigest.test(image.ManifestDigest) || image.Architecture !== 'arm64' ||
        !Array.isArray(image.Layers) || !image.Layers.length || image.Layers.length > 128)
        throw new Error('Snapshots require an indexed AArch64 Linux image.');

    const indices = new SnapshotSha256();
    for (const layer of image.Layers) {
        const indexUrl = new URL(layer.IndexPath, url);
        if (typeof layer.IndexPath !== 'string' || indexUrl.origin !== url.origin || !layerDigest.test(layer.Digest))
            throw new Error('Invalid snapshot image index.');
        const response = await fetch(indexUrl, {redirect: 'error'});
        if (!response.ok || !response.body) throw new Error('Snapshot image index is unavailable.');
        const hash = new SnapshotSha256();
        const reader = response.body.getReader();
        try {
            while (true) {
                const {done, value} = await reader.read();
                if (done) break;
                hash.update(value);
            }
        } finally {
            reader.releaseLock();
        }
        indices.update(new TextEncoder().encode(layer.Digest + hash.hex()));
    }
    return {
        url: url.href,
        dependencies: {
            architecture: 'aarch64', imageDigest: image.ManifestDigest, indexDigest: indices.hex(),
            mountFingerprint: 'browser-linux-layerfs-tmpfs-v1', deviceAbi: 'linux-aarch64-v1',
            displayBackend: 'none', dataMode: 'temporary', snapshotAbi: 1,
        },
    };
}

function checked(result) {
    const parsed = JSON.parse(result);
    if (!parsed.ok) throw new Error(parsed.error || 'Guest checkpoint operation failed.');
    return parsed;
}

export function createCheckpointSession() {
    let session;
    let launching = false;
    let saving = false;

    async function start(browser, imageUrl, exe, args, snapshotId) {
        if (session || launching || !Array.isArray(args) || args.some(arg => typeof arg !== 'string'))
            throw new Error('Invalid snapshot launch or Worker is already in use.');
        launching = true;
        let opened;
        try {
            const {url, dependencies} = await getImageIdentity(imageUrl);
            if (snapshotId != null) opened = await openSnapshot(snapshotId, dependencies);
            const result = checked(await browser.StartSnapshotLinux(url, exe, JSON.stringify(args), opened?.token ?? 0));
            session = {id: result.containerId, dependencies, opened};
            return result;
        } catch (error) {
            if (opened) closeSnapshot(snapshotId, opened.token);
            throw error;
        } finally {
            launching = false;
        }
    }

    async function ready(browser) {
        if (!session) throw new Error('There is no checkpoint-capable session.');
        const opened = session.opened;
        session.opened = null;
        try {
            return checked(await browser.WaitSnapshotReady());
        } finally {
            if (opened) closeSnapshot(opened.manifest.snapshotId, opened.token);
        }
    }

    async function save(browser, sessionId, requestId, name) {
        if (!session || session.id !== sessionId || saving)
            throw new Error('Checkpoint session is unavailable or a save is already running.');
        saving = true;
        let staging;
        let frozen = false;
        let committed = false;
        try {
            staging = await createSnapshot({...session.dependencies, name, requestId});
            checked(await browser.CaptureSnapshot(staging.token));
            frozen = true;
            const manifest = await commitSnapshot(staging.snapshotId, staging.token);
            committed = true;
            checked(browser.FinishSnapshot(true));
            return manifest;
        } catch (error) {
            if (frozen && !committed) checked(browser.FinishSnapshot(error.code === 'COMMIT_UNKNOWN'));
            throw error;
        } finally {
            saving = false;
            if (staging && !committed)
                await abortSnapshot(staging.snapshotId, staging.token).catch(() => {});
        }
    }

    return {get active() { return session != null; }, start, ready, save};
}
