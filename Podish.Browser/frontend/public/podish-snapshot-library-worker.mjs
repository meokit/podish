import {deleteSnapshot, discardSnapshotExport, exportSnapshot, importSnapshot, listSnapshots} from './podish-snapshots.mjs';

const operations = new Map([
    ['list', listSnapshots],
    ['delete', deleteSnapshot],
    ['export', exportSnapshot],
    ['discardExport', discardSnapshotExport],
    ['import', importSnapshot],
]);

self.onmessage = async ({data}) => {
    try {
        const operation = operations.get(data?.method);
        if (!operation || !Array.isArray(data.args))
            throw new Error('Unknown snapshot library operation');
        self.postMessage({ok: true, result: await operation(...data.args)});
    } catch (error) {
        self.postMessage({ok: false, error: error.message, code: error.code ?? error.name});
    }
};
