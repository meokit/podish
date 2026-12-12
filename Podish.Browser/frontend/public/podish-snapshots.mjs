import {openStagingFileHandle, flushStagingFile, closeDataVolume} from './podish-data-volume.mjs';
import {SnapshotSha256} from './podish-snapshot-sha256.mjs';

const ROOT = 'podish-snapshots-v1', EXPORTS = 'podish-snapshot-exports-v1';
const MAGIC = new TextEncoder().encode('PODISHSNAP1\n');
const CHUNK = 1024 * 1024, MAX_MANIFEST = 64 * 1024, MAX_STATE = 512 * 1024 ** 2;
const sessions = new Map();
const fields = ['architecture', 'imageDigest', 'indexDigest', 'mountFingerprint', 'deviceAbi', 'displayBackend', 'dataMode', 'snapshotAbi'];
const decoder = new TextDecoder('utf-8', {fatal: true});
function fail(message, code = 'CORRUPT') { const error = new Error(message); error.code = code; throw error; }
function validId(id) { if (typeof id !== 'string' || !/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/.test(id)) fail('Invalid snapshot ID'); }
async function parent(create = false) { return (await navigator.storage.getDirectory()).getDirectoryHandle(ROOT, {create}); }
async function acquire(id, create = false) {
    validId(id);
    if (sessions.has(id)) fail('Snapshot is in use', 'BUSY');
    const directory = await (await parent(create)).getDirectoryHandle(id, {create});
    const lock = await directory.getFileHandle('lease.lock', {create: true});
    let lease;
    try { lease = await lock.createSyncAccessHandle(); } catch { fail('Snapshot is in use', 'BUSY'); }
    const session = {directory, lease}; sessions.set(id, session); return session;
}
function release(id) { const s = sessions.get(id); if (!s) return; sessions.delete(id); s.lease.close(); }
function validate(m, expected = {}) {
    if (!m || m.formatVersion !== 1 || m.snapshotAbi !== 1 || m.dataMode !== 'temporary' ||
        typeof m.name !== 'string' || m.name.length > 1024 || typeof m.requestId !== 'string' || m.requestId.length > 1024 ||
        typeof m.createdAt !== 'string' || !Number.isFinite(Date.parse(m.createdAt)) ||
        !m.state || !Number.isSafeInteger(m.state.byteLength) || m.state.byteLength <= 0 || m.state.byteLength > MAX_STATE ||
        !/^[0-9a-f]{64}$/.test(m.state.sha256)) fail('Invalid snapshot manifest');
    for (const key of fields) {
        if (key !== 'snapshotAbi' && (typeof m[key] !== 'string' || !m[key] || m[key].length > 1024)) fail(`Invalid ${key}`);
        if (expected[key] !== undefined && m[key] !== expected[key]) fail(`Incompatible snapshot ${key}`, 'INCOMPATIBLE_IMAGE');
    }
    return m;
}
async function readManifest(directory) {
    const file = await (await directory.getFileHandle('commit.json')).getFile();
    if (file.size > MAX_MANIFEST) fail('Snapshot manifest is too large');
    try { return validate(JSON.parse(await file.text())); } catch (error) { if (error.code) throw error; fail('Invalid snapshot manifest'); }
}
async function hashFile(file, start = 0, length = file.size - start, onChunk) {
    const hash = new SnapshotSha256();
    for (let offset = 0; offset < length; offset += CHUNK) {
        const bytes = new Uint8Array(await file.slice(start + offset, start + Math.min(length, offset + CHUNK)).arrayBuffer());
        if (bytes.length !== Math.min(CHUNK, length - offset)) fail('Truncated snapshot');
        hash.update(bytes); if (onChunk) await onChunk(bytes);
    }
    return hash.hex();
}
async function verifyState(directory, manifest) {
    const file = await (await directory.getFileHandle('state.bin')).getFile();
    if (file.size !== manifest.state.byteLength || await hashFile(file) !== manifest.state.sha256) fail('Snapshot state checksum mismatch');
    return file;
}
async function cleanup(directory) {
    const names = []; for await (const name of directory.keys()) if (name !== 'lease.lock') names.push(name);
    for (const name of names) await directory.removeEntry(name, {recursive: true});
}
export async function createSnapshot(metadata) {
    const snapshotId = crypto.randomUUID(), session = await acquire(snapshotId, true);
    try {
        session.metadata = {...metadata, formatVersion: 1, snapshotAbi: metadata.snapshotAbi ?? 1,
            dataMode: metadata.dataMode ?? 'temporary', createdAt: metadata.createdAt ?? new Date().toISOString()};
        validate({...session.metadata, state: {byteLength: 1, sha256: '0'.repeat(64)}});
        session.token = await openStagingFileHandle(await session.directory.getFileHandle('state.bin', {create: true}));
        return {snapshotId, token: session.token};
    } catch (error) { await cleanup(session.directory).catch(() => {}); release(snapshotId); throw error; }
}
export async function commitSnapshot(id, token) {
    const s = sessions.get(id); if (!s || s.token !== token || !s.metadata) fail('Invalid snapshot staging session');
    let outcomeUnknown = false;
    try {
        flushStagingFile(token); closeDataVolume(token); s.token = undefined;
        const file = await (await s.directory.getFileHandle('state.bin')).getFile();
        if (!file.size || file.size > MAX_STATE) fail('Snapshot state size is outside supported limits');
        const manifest = validate({...s.metadata, state: {byteLength: file.size, sha256: await hashFile(file)}});
        const bytes = new TextEncoder().encode(JSON.stringify(manifest)); if (bytes.length > MAX_MANIFEST) fail('Snapshot manifest is too large');
        const handle = await s.directory.getFileHandle('commit.json', {create: true});
        const writable = await handle.createWritable();
        try {
            await writable.write(bytes);
            try { await writable.close(); }
            catch (error) {
                // close() may have published despite reporting failure. Never thaw the
                // source until the exact manifest is known to be absent or present.
                let published;
                try {
                    const actual = new Uint8Array(await (await handle.getFile()).arrayBuffer());
                    published = actual.length === bytes.length && bytes.every((byte, i) => actual[i] === byte);
                } catch {
                    outcomeUnknown = true;
                    const uncertain = new Error('Snapshot commit outcome could not be determined');
                    uncertain.code = 'COMMIT_UNKNOWN'; uncertain.cause = error; throw uncertain;
                }
                if (!published) throw error;
            }
        } catch (error) { await writable.abort().catch(() => {}); throw error; }
        return {...manifest, snapshotId: id};
    } catch (error) {
        if (s.token !== undefined) { try { closeDataVolume(s.token); } catch {} s.token = undefined; }
        if (!outcomeUnknown) await cleanup(s.directory).catch(() => {});
        throw error;
    } finally { release(id); }
}
export async function abortSnapshot(id, token) {
    const s = sessions.get(id); if (!s || s.token !== token) fail('Invalid snapshot staging session');
    let failure;
    try { try { closeDataVolume(token); } catch (error) { failure = error; } await cleanup(s.directory); }
    finally { release(id); }
    if (failure) throw failure;
}
export async function openSnapshot(id, expectedDependencies = {}) {
    const s = await acquire(id);
    try {
        const manifest = validate(await readManifest(s.directory), expectedDependencies);
        await verifyState(s.directory, manifest);
        s.token = await openStagingFileHandle(await s.directory.getFileHandle('state.bin'));
        return {manifest: {...manifest, snapshotId: id}, token: s.token};
    } catch (error) { release(id); throw error; }
}
export function closeSnapshot(id, token) {
    const s = sessions.get(id); if (!s || s.token !== token) fail('Invalid snapshot session');
    try { closeDataVolume(token); } finally { release(id); }
}
export async function listSnapshots() {
    let root; try { root = await parent(); } catch (e) { if (e.name === 'NotFoundError') return []; throw e; }
    const result = [];
    for await (const [id, entry] of root.entries()) {
        if (entry.kind !== 'directory') continue;
        try { validId(id); const manifest = await readManifest(entry); result.push({...manifest, snapshotId: id, byteLength: manifest.state.byteLength}); }
        catch { /* Incomplete or invalid entries are never listed. */ }
    }
    return result.sort((a,b) => b.createdAt.localeCompare(a.createdAt));
}
export async function deleteSnapshot(id) {
    const s = await acquire(id);
    try { await s.directory.removeEntry('commit.json').catch(e => { if (e.name !== 'NotFoundError') throw e; }); await cleanup(s.directory); }
    finally { release(id); }
}
export async function exportSnapshot(id) {
    const s = await acquire(id); let output, name;
    try {
        const manifest = await readManifest(s.directory), state = await verifyState(s.directory, manifest);
        const bytes = new TextEncoder().encode(JSON.stringify(manifest));
        const header = new Uint8Array(MAGIC.length + 4); header.set(MAGIC); new DataView(header.buffer).setUint32(MAGIC.length, bytes.length);
        const dir = await (await navigator.storage.getDirectory()).getDirectoryHandle(EXPORTS, {create: true});
        name = crypto.randomUUID() + '.podish-snapshot';
        output = await (await dir.getFileHandle(name, {create: true})).createWritable();
        await output.write(header); await output.write(bytes); await hashFile(state, 0, state.size, chunk => output.write(chunk));
        await output.close(); output = undefined;
        return {name, file: await (await dir.getFileHandle(name)).getFile()};
    } catch (error) { if (output) await output.abort().catch(() => {}); if (name) await discardSnapshotExport(name).catch(() => {}); throw error; }
    finally { release(id); }
}
export async function discardSnapshotExport(name) {
    if (typeof name !== 'string' || !/^[0-9a-f-]{36}\.podish-snapshot$/.test(name)) fail('Invalid export name');
    const dir = await (await navigator.storage.getDirectory()).getDirectoryHandle(EXPORTS); await dir.removeEntry(name);
}
export async function importSnapshot(file, expectedDependencies = {}) {
    if (!file || !Number.isSafeInteger(file.size) || file.size < MAGIC.length + 4) fail('Invalid snapshot package');
    const head = new Uint8Array(await file.slice(0, MAGIC.length + 4).arrayBuffer());
    if (!MAGIC.every((b,i) => head[i] === b)) fail('Unsupported snapshot package', 'UNSUPPORTED_FORMAT');
    const size = new DataView(head.buffer).getUint32(MAGIC.length);
    if (!size || size > MAX_MANIFEST || MAGIC.length + 4 + size > file.size) fail('Invalid package manifest size');
    let manifest;
    try { manifest = validate(JSON.parse(decoder.decode(await file.slice(MAGIC.length + 4, MAGIC.length + 4 + size).arrayBuffer())), expectedDependencies); }
    catch (error) { if (error.code) throw error; fail('Invalid package manifest'); }
    const start = MAGIC.length + 4 + size;
    if (file.size - start !== manifest.state.byteLength) fail('Invalid package state length');
    const id = crypto.randomUUID(), s = await acquire(id, true);
    let output;
    try {
        output = await (await s.directory.getFileHandle('state.bin', {create: true})).createWritable();
        const digest = await hashFile(file, start, manifest.state.byteLength, chunk => output.write(chunk));
        if (digest !== manifest.state.sha256) fail('Snapshot state checksum mismatch');
        await output.close(); output = undefined;
        const commit = await (await s.directory.getFileHandle('commit.json', {create: true})).createWritable();
        try { await commit.write(JSON.stringify(manifest)); await commit.close(); } catch (error) { await commit.abort().catch(() => {}); throw error; }
        return {...manifest, snapshotId: id};
    } catch (error) { if (output) await output.abort().catch(() => {}); await cleanup(s.directory).catch(() => {}); throw error; }
    finally { release(id); }
}
