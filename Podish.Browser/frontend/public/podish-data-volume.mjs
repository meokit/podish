// This module is only loaded in the dedicated emulator worker. OPFS handles stay
// private to the host; the guest sees a normal inode-based filesystem.
const volumes = new Map();
let nextToken = 1;
const EIO = -5;
const ENOSPC = -28;
function errno(error) {
    return error?.name === 'QuotaExceededError' ? ENOSPC : EIO;
}

export async function openDataVolume(id) {
    if (typeof id !== 'string' || !/^[a-zA-Z0-9_-]{1,80}$/.test(id))
        throw new Error('Invalid data volume ID');
    if (!navigator.storage?.getDirectory)
        throw new Error('OPFS persistent data storage is unavailable');
    const storage = await navigator.storage.getDirectory();
    const directory = await storage.getDirectoryHandle('podish-data-volumes-v1', {create: true});
    const file = await directory.getFileHandle(id + '.volume', {create: true});
    const access = await file.createSyncAccessHandle(); // default exclusive read/write lease
    const token = nextToken++;
    volumes.set(token, access);
    return token;
}

export function closeDataVolume(token) {
    const access = volumes.get(token);
    if (!access) return;
    volumes.delete(token);
    access.close();
}

export function dataVolumeImports(getHeap) {
    function operation(token, action) {
        const access = volumes.get(token);
        if (!access) return EIO;
        try { return action(access); }
        catch (error) { return errno(error); }
    }
    function transferBuffer(pointer, length) {
        const heap = getHeap();
        const start = pointer >>> 0;
        if (!Number.isSafeInteger(length) || length < 0 || start + length > heap.length)
            throw new RangeError('Data volume I/O buffer outside Wasm memory');
        return heap.subarray(start, start + length);
    }
    function transfer(token, offset, ptr, length, method) {
        if (!Number.isSafeInteger(offset) || offset < 0) return EIO;
        return operation(token, access => access[method](transferBuffer(ptr, length), {at: offset}));
    }
    return {
        dataVolumeLength: token => operation(token, access => access.getSize()),
        dataVolumeRead: (token, offset, pointer, length) => transfer(token, offset, pointer, length, 'read'),
        dataVolumeWrite: (token, offset, pointer, length) => transfer(token, offset, pointer, length, 'write'),
        dataVolumeFlush: token => operation(token, access => { access.flush(); return 0; }),
        dataVolumeClose: closeDataVolume,
    };
}
