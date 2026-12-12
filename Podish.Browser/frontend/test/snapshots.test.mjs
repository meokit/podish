import {test} from 'node:test';
import assert from 'node:assert/strict';
import {SnapshotSha256} from '../public/podish-snapshot-sha256.mjs';
import {createSnapshot, commitSnapshot, openSnapshot, closeSnapshot, listSnapshots, deleteSnapshot, exportSnapshot, importSnapshot} from '../public/podish-snapshots.mjs';
import {dataVolumeImports} from '../public/podish-data-volume.mjs';

let closeCommitMode;
class FileHandle {
    constructor(name) { this.name = name; this.kind = 'file'; this.bytes = new Uint8Array(); this.locked = false; }
    async getFile() { return new Blob([this.bytes]); }
    async createSyncAccessHandle() {
        if (this.locked) throw new Error('locked'); this.locked = true;
        return {getSize: () => this.bytes.length, flush() {}, close: () => { this.locked = false; },
            write: (bytes, {at}) => { const b = new Uint8Array(Math.max(this.bytes.length, at + bytes.length)); b.set(this.bytes); b.set(bytes, at); this.bytes = b; return bytes.length; },
            read: (bytes, {at}) => { const b = this.bytes.subarray(at, at + bytes.length); bytes.set(b); return b.length; }};
    }
    async createWritable() {
        const chunks = []; return {write: async b => chunks.push(typeof b === 'string' ? new TextEncoder().encode(b) : new Uint8Array(b)),
            close: async () => { if (this.name === 'commit.json' && closeCommitMode === 'before') throw new Error('commit failed'); this.bytes = new Uint8Array(await new Blob(chunks).arrayBuffer()); if (this.name === 'commit.json' && closeCommitMode === 'after') throw new Error('commit reported failure'); }, abort: async () => {}};
    }
}
class Directory {
    constructor() { this.kind = 'directory'; this.items = new Map(); }
    async getDirectoryHandle(name, {create = false} = {}) { return this.get(name, create, () => new Directory()); }
    async getFileHandle(name, {create = false} = {}) { return this.get(name, create, () => new FileHandle(name)); }
    get(name, create, factory) { if (!this.items.has(name) && create) this.items.set(name, factory()); if (!this.items.has(name)) throw Object.assign(new Error('missing'), {name: 'NotFoundError'}); return this.items.get(name); }
    async removeEntry(name) { if (!this.items.delete(name)) throw Object.assign(new Error('missing'), {name: 'NotFoundError'}); }
    async *keys() { yield* this.items.keys(); }
    async *entries() { yield* this.items.entries(); }
}
const root = new Directory();
Object.defineProperty(globalThis, 'navigator', {value: {storage: {getDirectory: async () => root}}, configurable: true});
const metadata = {name:'test', requestId:'request', architecture:'aarch64', imageDigest:'image', indexDigest:'index', mountFingerprint:'mount', deviceAbi:'device', displayBackend:'none'};

test('incremental SHA-256 standard vector', () => {
    assert.equal(new SnapshotSha256().update(new TextEncoder().encode('abc')).hex(), 'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad');
});
test('commit, lease, export, import, integrity and deletion', async () => {
    const {snapshotId, token} = await createSnapshot(metadata);
    assert.deepEqual(await listSnapshots(), []);
    const bytes = new TextEncoder().encode('guest state');
    assert.equal(dataVolumeImports(() => bytes).dataVolumeWrite(token, 0, 0, bytes.length), bytes.length);
    const manifest = await commitSnapshot(snapshotId, token);
    assert.equal(manifest.state.byteLength, bytes.length);
    assert.equal((await listSnapshots()).length, 1);
    const opened = await openSnapshot(snapshotId, {imageDigest:'image'});
    await assert.rejects(openSnapshot(snapshotId), /in use/);
    closeSnapshot(snapshotId, opened.token);
    await assert.rejects(openSnapshot(snapshotId, {imageDigest:'wrong'}), /Incompatible/);
    const {file} = await exportSnapshot(snapshotId);
    const imported = await importSnapshot(file, {imageDigest:'image'});
    assert.notEqual(imported.snapshotId, snapshotId);
    const damaged = new Uint8Array(await file.arrayBuffer()); damaged[damaged.length - 1] ^= 1;
    await assert.rejects(importSnapshot(new Blob([damaged])), /checksum/);
    assert.equal((await listSnapshots()).length, 2);
    await deleteSnapshot(snapshotId); await deleteSnapshot(imported.snapshotId);
    assert.deepEqual(await listSnapshots(), []);
});

test('failed commits clean staging and release the lease', async () => {
    const empty = await createSnapshot(metadata);
    await assert.rejects(commitSnapshot(empty.snapshotId, empty.token), /size/);
    const dir = await (await root.getDirectoryHandle('podish-snapshots-v1')).getDirectoryHandle(empty.snapshotId);
    assert.deepEqual([...dir.items.keys()], ['lease.lock']);
    const staged = await createSnapshot(metadata);
    const bytes = new TextEncoder().encode('state');
    dataVolumeImports(() => bytes).dataVolumeWrite(staged.token, 0, 0, bytes.length);
    closeCommitMode = 'before';
    try { await assert.rejects(commitSnapshot(staged.snapshotId, staged.token), /commit failed/); }
    finally { closeCommitMode = undefined; }
    const failedDir = await (await root.getDirectoryHandle('podish-snapshots-v1')).getDirectoryHandle(staged.snapshotId);
    assert.deepEqual([...failedDir.items.keys()], ['lease.lock']);
    await deleteSnapshot(staged.snapshotId);
});
test('a published manifest wins over an ambiguous close failure', async () => {
    const staged = await createSnapshot(metadata);
    const bytes = new TextEncoder().encode('state');
    dataVolumeImports(() => bytes).dataVolumeWrite(staged.token, 0, 0, bytes.length);
    closeCommitMode = 'after';
    try { assert.equal((await commitSnapshot(staged.snapshotId, staged.token)).snapshotId, staged.snapshotId); }
    finally { closeCommitMode = undefined; }
    const opened = await openSnapshot(staged.snapshotId);
    closeSnapshot(staged.snapshotId, opened.token);
    await deleteSnapshot(staged.snapshotId);
});
