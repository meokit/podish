function invoke(method, ...args) {
    const worker = new Worker(new URL('./podish-snapshot-library-worker.mjs', import.meta.url), {type: 'module'});
    return new Promise((resolve, reject) => {
        worker.addEventListener('message', ({data}) => {
            if (data?.ok) resolve(data.result);
            else reject(Object.assign(new Error(data?.error || 'Snapshot storage operation failed.'), {code: data?.code}));
        }, {once: true});
        worker.addEventListener('error', event => reject(new Error(event.message || 'Snapshot storage worker failed.')), {once: true});
        worker.addEventListener('messageerror', () => reject(new Error('Invalid snapshot storage response.')), {once: true});
        worker.postMessage({method, args});
    }).finally(() => worker.terminate());
}

export function listSnapshots() {
    return invoke('list');
}

export function deleteSnapshot(id) {
    return invoke('delete', id);
}

export function exportSnapshot(id) {
    return invoke('export', id);
}

export function discardSnapshotExport(name) {
    return invoke('discardExport', name);
}

export function importSnapshot(file, expectedDependencies) {
    return invoke('import', file, expectedDependencies);
}
