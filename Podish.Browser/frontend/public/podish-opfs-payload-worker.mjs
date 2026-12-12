// The emulator worker runs synchronous VFS calls. OPFS handle acquisition and
// directory deletion are asynchronous, so a dedicated child worker owns the
// bounded pool and communicates through a single bounded synchronous mailbox.
const maxHandles = 48;
const handles = new Map();
let directory, mailbox, state, result, bytes;

function errno(error) {
    if (error?.name === 'NotFoundError') return -2;
    if (error?.name === 'QuotaExceededError') return -28;
    return -5;
}

async function getHandle(name, create = false) {
    let access = handles.get(name);
    if (access) {
        handles.delete(name);
        handles.set(name, access);
        return access;
    }
    if (handles.size >= maxHandles) {
        const oldest = handles.keys().next().value;
        closeHandle(oldest);
    }
    const file = await directory.getFileHandle(name, {create});
    access = await file.createSyncAccessHandle();
    handles.set(name, access);
    return access;
}

function closeHandle(name) {
    const access = handles.get(name);
    if (!access) return;
    handles.delete(name);
    try { access.flush(); }
    finally { access.close(); }
}

async function exists(name) {
    if (handles.has(name)) return true;
    try { await directory.getFileHandle(name); return true; }
    catch (error) { if (error.name === 'NotFoundError') return false; throw error; }
}

async function operation({op, name, offset, length, mode}) {
    if (op === 'closeAll') {
        let rc = 0;
        for (const key of [...handles.keys()]) {
            try { closeHandle(key); } catch (error) { rc = errno(error); }
        }
        return rc;
    }
    if (!/^[0-9]+\.bin$/.test(name)) return -5;
    if (op === 'exists') return Number(await exists(name));
    if (op === 'delete') {
        closeHandle(name);
        if (await exists(name)) await directory.removeEntry(name);
        return 0;
    }
    if (op === 'open') {
        if (mode === 1 && await exists(name)) return -17;
        const access = await getHandle(name, mode === 1 || mode === 2 || mode === 4 || mode === 6);
        if (mode === 2 || mode === 5) access.truncate(0);
        return 0;
    }
    const access = await getHandle(name);
    switch (op) {
        case 'size': return access.getSize();
        case 'read': return access.read(bytes.subarray(0, length), {at: offset});
        case 'write': return access.write(bytes.subarray(0, length), {at: offset});
        case 'truncate': access.truncate(offset); return 0;
        case 'flush': access.flush(); return 0;
        default: return -5;
    }
}

self.onmessage = async ({data}) => {
    if (data.op === 'init') {
        try {
            if (typeof data.volumeId !== 'string' || !/^[a-zA-Z0-9_-]{1,80}$/.test(data.volumeId))
                throw new Error('Invalid data volume ID');
            const storage = await navigator.storage.getDirectory();
            const parent = await storage.getDirectoryHandle('podish-data-volumes-v1');
            const volume = await parent.getDirectoryHandle(data.volumeId);
            directory = await volume.getDirectoryHandle('live');
            mailbox = data.mailbox;
            state = new Int32Array(mailbox, 0, 1);
            result = new Float64Array(mailbox, 8, 1);
            bytes = new Uint8Array(mailbox, 16);
            self.postMessage({ready: true});
        } catch (error) {
            self.postMessage({ready: false, error: String(error)});
        }
        return;
    }
    try { result[0] = await operation(data); }
    catch (error) { result[0] = errno(error); }
    finally {
        Atomics.store(state, 0, 1);
        Atomics.notify(state, 0);
    }
};
