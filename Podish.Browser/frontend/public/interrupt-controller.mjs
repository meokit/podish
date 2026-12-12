const IRQ_SEQ_INDEX = 0
const IRQ_FLAGS_INDEX = 1
const IRQ_I32_COUNT = 2

export const IRQ_INPUT_READY = 1 << 0
export const IRQ_OUTPUT_READY = 1 << 1
export const IRQ_OUTPUT_DRAINED = 1 << 2
export const IRQ_TIMER = 1 << 3
export const IRQ_SCHEDULER_WAKE = 1 << 4
export const IRQ_LOG_READY = 1 << 5
export const IRQ_HTTP_RPC = 1 << 6
export const IRQ_TIMER_CONTROL = 1 << 7
export const IRQ_TUNNEL = 1 << 8 // host -> worker: ingress, freed egress, stop
export const IRQ_TUNNEL_OUTPUT = 1 << 9 // worker -> host: egress
export const IRQ_DERP = 1 << 10 // host -> worker: transport status / ingress / space
export const IRQ_DERP_OUTPUT = 1 << 11 // worker -> host: stream egress
export const IRQ_CONTROL = 1 << 12 // host -> worker: control transport status / ingress / space
export const IRQ_CONTROL_OUTPUT = 1 << 13 // worker -> host: control stream egress
export const IRQ_JIT_READY = 1 << 14 // compiler -> owner: a module receipt is queued

// Shared native control ABI: first two words retain the ordinary IRQ layout.
export const HOST_CONTROL_WORDS = 5
export const HOST_JIT_READY_INDEX = 2
export const HOST_JIT_RECEIVED_INDEX = 3
export const HOST_JIT_ACTIVE_INDEX = 4

const WAIT_SLICE_MS = 100

// A committed status survives a missed notification. Preserve the caller's deadline.
export function waitForSharedStatus(state, index, expected, timeoutMs = -1) {
    const deadline = timeoutMs < 0 ? Infinity : performance.now() + timeoutMs
    while (Atomics.load(state, index) === expected) {
        const remaining = deadline - performance.now()
        if (remaining <= 0)
            break
        Atomics.wait(state, index, expected, Math.min(remaining, WAIT_SLICE_MS))
    }
    return Atomics.load(state, index)
}

export function createInterruptControllerStorage() {
    const buffer = new SharedArrayBuffer(IRQ_I32_COUNT * 4)
    const i32 = new Int32Array(buffer)
    Atomics.store(i32, IRQ_SEQ_INDEX, 0)
    Atomics.store(i32, IRQ_FLAGS_INDEX, 0)
    return buffer
}

export function isInterruptControllerStorage(storage) {
    if (storage instanceof SharedArrayBuffer) return storage.byteLength === IRQ_I32_COUNT * 4
    const buffer = storage?.buffer
    const byteOffset = storage?.byteOffset
    return buffer instanceof SharedArrayBuffer && Number.isSafeInteger(byteOffset) &&
        byteOffset >= 0 && byteOffset % 4 === 0 && byteOffset + IRQ_I32_COUNT * 4 <= buffer.byteLength
}

export function attachInterruptController(storage) {
    if (!isInterruptControllerStorage(storage)) throw new TypeError('Invalid IRQ storage')
    const buffer = storage instanceof SharedArrayBuffer ? storage : storage.buffer
    const byteOffset = storage instanceof SharedArrayBuffer ? 0 : storage.byteOffset
    const i32 = new Int32Array(buffer, byteOffset, IRQ_I32_COUNT)

    function signal(bits) {
        if (!bits)
            return 0

        Atomics.or(i32, IRQ_FLAGS_INDEX, bits)
        const seq = Atomics.add(i32, IRQ_SEQ_INDEX, 1) + 1
        Atomics.notify(i32, IRQ_SEQ_INDEX)
        return seq
    }

    function take(mask = -1) {
        const normalizedMask = mask >>> 0
        while (true) {
            const flags = Atomics.load(i32, IRQ_FLAGS_INDEX) >>> 0
            const matched = flags & normalizedMask
            if (!matched)
                return 0
            const next = flags & ~matched
            if (Atomics.compareExchange(i32, IRQ_FLAGS_INDEX, flags, next) === flags)
                return matched
        }
    }

    function consume() {
        return take(0xFFFFFFFF)
    }

    function getRemainingTimeout(startedAt, timeoutMs) {
        if (timeoutMs < 0)
            return -1

        const elapsed = Date.now() - startedAt
        if (elapsed >= timeoutMs)
            return 0
        return timeoutMs - elapsed
    }

    function getWaitSliceMs(startedAt, timeoutMs) {
        const remaining = getRemainingTimeout(startedAt, timeoutMs)
        if (remaining < 0)
            return WAIT_SLICE_MS
        return Math.min(remaining, WAIT_SLICE_MS)
    }

    function waitSync(mask = 0xFFFFFFFF, timeoutMs = -1, observeWait = null) {
        const startedAt = timeoutMs >= 0 ? Date.now() : 0
        while (true) {
            const seq = Atomics.load(i32, IRQ_SEQ_INDEX)
            const pending = take(mask)
            if (pending)
                return pending

            const waitTimeoutMs = getWaitSliceMs(startedAt, timeoutMs)
            if (waitTimeoutMs === 0)
                return take(mask)

            const outcome = Atomics.wait(i32, IRQ_SEQ_INDEX, seq, waitTimeoutMs)

            const matched = take(mask)
            observeWait?.(outcome, matched)
            if (matched)
                return matched
            if (timeoutMs >= 0 && getRemainingTimeout(startedAt, timeoutMs) === 0)
                return 0
        }
    }

    async function wait(mask = 0xFFFFFFFF, timeoutMs = -1) {
        const startedAt = timeoutMs >= 0 ? Date.now() : 0
        while (true) {
            const seq = Atomics.load(i32, IRQ_SEQ_INDEX)
            const pending = take(mask)
            if (pending)
                return pending

            const waitTimeoutMs = getWaitSliceMs(startedAt, timeoutMs)
            if (waitTimeoutMs === 0)
                return take(mask)

            if (typeof Atomics.waitAsync === 'function') {
                const result = Atomics.waitAsync(i32, IRQ_SEQ_INDEX, seq, waitTimeoutMs)
                if (result.async)
                    await result.value
            } else {
                await new Promise(resolve => globalThis.setTimeout(resolve, waitTimeoutMs))
            }

            const matched = take(mask)
            if (matched)
                return matched
            if (timeoutMs >= 0 && getRemainingTimeout(startedAt, timeoutMs) === 0)
                return 0
        }
    }

    return {
        buffer,
        byteOffset,
        storage,
        signal,
        take,
        consume,
        waitSync,
        wait,
    }
}
