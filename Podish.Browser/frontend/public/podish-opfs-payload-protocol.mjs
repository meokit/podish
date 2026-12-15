// A synchronous transfer pins a Wasm view until completion. Queued requests
// own a separate mailbox and keep their bytes across Wasm memory growth.
export const PayloadState = Object.freeze({ Pending: 0, Complete: 1, Active: 2, Cancelled: 3, Retired: 4 });
export const PAYLOAD_COMPLETION_BYTES = 16;
export const PAYLOAD_RESULT_OFFSET = 8;
export const PAYLOAD_QUEUE_LIMIT = 16;
export const PAYLOAD_QUEUE_BYTES = 64 * 1024;

export function validPayloadRequest(op, offset, length) {
    if (!Number.isSafeInteger(offset) || offset < 0 || !Number.isInteger(length) ||
        length < 0 || offset > Number.MAX_SAFE_INTEGER - length) return false;
    switch (op) {
        case 'readQueued': return length > 0 && length <= 4096;
        case 'writeQueued': return length > 0 && length <= PAYLOAD_QUEUE_BYTES;
        case 'openQueued': return length === 0 && offset >= 1 && offset <= 6; // FileMode
        case 'truncateQueued': return length === 0;
        case 'flushQueued':
        case 'closeQueued':
        case 'removeQueued': return length === 0 && offset === 0;
        default: return false;
    }
}

// The 32-bit word before the Float64 result records completion.
// Both workers use the same epoch. Unsigned deltas cover the 30 s timeout.
export const PAYLOAD_TIME_OFFSET = 4;
export const payloadMicros = () => Math.floor((performance.timeOrigin + performance.now()) * 1000) >>> 0;
