// A small dedicated worker can take an OPFS sync-access lease without
// downloading or booting the emulator runtime.
export function resetAndroidData(volumeId) {
    return new Promise((resolve, reject) => {
        const worker = new Worker('/podish-reset-worker.mjs', {type: 'module'})
        const done = (error) => {
            worker.terminate()
            if (error) reject(error)
            else resolve()
        }
        worker.onmessage = ({data}) => done(data.ok ? null : new Error(data.error))
        worker.onerror = event => done(new Error(event.message || 'Data reset worker failed.'))
        worker.postMessage(volumeId)
    })
}
