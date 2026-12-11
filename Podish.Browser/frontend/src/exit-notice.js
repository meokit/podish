// Terminal-exit notice: the guest exit code and the storage close result are
// separate facts. "Persistent /data retained" is only truthful when the volume
// actually flushed and closed; a failed flush or a timeout must say so instead.

export const EXIT_NO_VOLUME = 0
export const EXIT_CLOSED = 1
export const EXIT_FAILED = 2

export function parseExitPacket(payload) {
    if (!payload || payload[0] !== 2 || payload.length < 5) return null
    const view = new DataView(payload.buffer, payload.byteOffset, payload.byteLength)
    const code = view.getInt32(1, true)
    const storageStatus = payload.length >= 6 ? payload[5] : EXIT_FAILED
    let storageMessage = ''
    if (payload.length > 6) {
        try {
            storageMessage = new TextDecoder().decode(payload.subarray(6))
        } catch {
            storageMessage = ''
        }
    }
    return {code, storageStatus, storageMessage}
}

// Builds the same binary control packet the ring path carries, for the
// explicit take path after the worker sees the session end.
export function encodeExitPacket({code, storageStatus, storageMessage = ''}) {
    const text = new TextEncoder().encode(storageMessage)
    const payload = new Uint8Array(6 + text.length)
    payload[0] = 2
    new DataView(payload.buffer).setInt32(1, code, true)
    payload[5] = storageStatus
    payload.set(text, 6)
    return payload
}

export function formatExitNotice({code, hasVolume, storageStatus, storageMessage}) {
    const base = `Guest exited with code ${code}.`
    if (!hasVolume) return `${base} Temporary guest data discarded.`
    if (storageStatus === EXIT_CLOSED)
        return `${base} Persistent /data retained.`
    const reason = storageMessage || (storageStatus === EXIT_NO_VOLUME
        ? 'the volume close completion was not reported'
        : 'flush/close failed')
    return `${base} Persistent /data was NOT retained: ${reason}. Data may be incomplete; the diagnostic log was kept.`
}
