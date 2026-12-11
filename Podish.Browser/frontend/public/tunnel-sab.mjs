// A packet-oriented SPSC sidecar, separate from the terminal byte ring.
// Like sab-ring.mjs: read/write cursors, rejected writes, reserved header word.
export const TUNNEL_SLOT_COUNT = 16
export const TUNNEL_PACKET_CAPACITY = 1536
export const TUNNEL_WOULD_BLOCK = -4
export const TUNNEL_MSG_SIZE = -7

const HEADER_WORDS = 4
const READ = 0, WRITE = 1, DROPPED = 2
const STRIDE = 4 + TUNNEL_PACKET_CAPACITY
const STORAGE_BYTES = HEADER_WORDS * 4 + TUNNEL_SLOT_COUNT * STRIDE

export function createTunnelRingStorage() {
    return new SharedArrayBuffer(STORAGE_BYTES)
}

export function attachTunnelRing(buffer) {
    if (!(buffer instanceof SharedArrayBuffer) || buffer.byteLength !== STORAGE_BYTES)
        throw new Error('Invalid tunnel ring storage')
    const header = new Int32Array(buffer, 0, HEADER_WORDS)
    const data = new Uint8Array(buffer, HEADER_WORDS * 4)
    const lengths = new Int32Array(buffer, HEADER_WORDS * 4)
    const offset = cursor => (cursor % TUNNEL_SLOT_COUNT) * STRIDE
    const readable = () => (Atomics.load(header, WRITE) - Atomics.load(header, READ)) >>> 0

    function tryWrite(packet) {
        if (!packet?.length || packet.length > TUNNEL_PACKET_CAPACITY) {
            Atomics.add(header, DROPPED, 1)
            return TUNNEL_MSG_SIZE
        }
        const write = Atomics.load(header, WRITE) >>> 0
        const read = Atomics.load(header, READ) >>> 0
        if (((write - read) >>> 0) >= TUNNEL_SLOT_COUNT) {
            Atomics.add(header, DROPPED, 1)
            return TUNNEL_WOULD_BLOCK
        }
        const at = offset(write)
        data.set(packet, at + 4)
        Atomics.store(lengths, at / 4, packet.length)
        // Publish only after the complete payload and length are stored.
        Atomics.store(header, WRITE, (write + 1) >>> 0)
        return packet.length
    }

    function tryReadInto(destination) {
        const read = Atomics.load(header, READ) >>> 0
        if (read === (Atomics.load(header, WRITE) >>> 0)) return 0
        const at = offset(read)
        const length = Atomics.load(lengths, at / 4)
        if (length <= 0 || length > TUNNEL_PACKET_CAPACITY || length > destination.length)
            return TUNNEL_MSG_SIZE // don't consume or truncate
        destination.set(data.subarray(at + 4, at + 4 + length))
        // The producer may reuse the slot only after this store.
        Atomics.store(header, READ, (read + 1) >>> 0)
        return length
    }

    function tryRead() {
        if (!readable()) return null
        const packet = new Uint8Array(TUNNEL_PACKET_CAPACITY)
        const length = tryReadInto(packet)
        if (length <= 0) throw new Error('Invalid tunnel packet in ring')
        return packet.subarray(0, length)
    }

    return {
        buffer,
        tryWrite,
        tryReadInto,
        tryRead,
        writable: () => TUNNEL_SLOT_COUNT - readable(),
        stats: () => ({queued: readable(), dropped: Atomics.load(header, DROPPED) >>> 0}),
        // Only while both sides are quiescent (before starting a new pump).
        reset() { header.fill(0) },
    }
}

// Stop is host-owned; the worker publishes wait telemetry for qualification.
// Control is independent of ring capacity, so stop wakes even on full queues.
const STOP = 0, WAITING = 1, WAITS = 2, NOTIFIED = 3, LAST_WAIT_US = 4
const CONTROL_WORDS = 5

export function createTunnelControlStorage() {
    return new SharedArrayBuffer(CONTROL_WORDS * 4)
}

export function attachTunnelControl(buffer) {
    if (!(buffer instanceof SharedArrayBuffer) || buffer.byteLength !== CONTROL_WORDS * 4)
        throw new Error('Invalid tunnel control storage')
    const words = new Int32Array(buffer)
    return {
        buffer,
        reset() { words.fill(0) },
        requestStop() { Atomics.store(words, STOP, 1) },
        stopped: () => Atomics.load(words, STOP) !== 0,
        beginWait() {
            Atomics.add(words, WAITS, 1)
            Atomics.store(words, WAITING, 1)
        },
        endWait(notified, elapsedMs) {
            if (notified) {
                Atomics.store(words, LAST_WAIT_US, Math.min(0x7fffffff, Math.round(elapsedMs * 1000)))
                Atomics.add(words, NOTIFIED, 1)
            }
            Atomics.store(words, WAITING, 0)
        },
        stats: () => ({
            stopped: Atomics.load(words, STOP) !== 0,
            waiting: Atomics.load(words, WAITING) !== 0,
            waits: Atomics.load(words, WAITS) >>> 0,
            notified: Atomics.load(words, NOTIFIED) >>> 0,
            lastWaitUs: Atomics.load(words, LAST_WAIT_US) >>> 0,
        }),
    }
}
