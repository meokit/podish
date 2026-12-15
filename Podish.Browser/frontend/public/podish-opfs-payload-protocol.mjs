// A synchronous call uses the volume's control mailbox. Once Active, it
// must keep its Wasm view pinned until Complete. Queued reads each own a
// separate mailbox followed by their bytes and can be cancelled even then.
export const PayloadState = Object.freeze({ Pending: 0, Complete: 1, Active: 2, Cancelled: 3, Retired: 4 });
export const PAYLOAD_COMPLETION_BYTES = 16;
export const PAYLOAD_RESULT_OFFSET = 8;
export const PAYLOAD_READ_LIMIT = 16;
export const PAYLOAD_READ_BYTES = 4096;

// The unused 32-bit word before the Float64 result records completion.
// Both workers use the same epoch. Unsigned deltas cover the 30 s timeout.
export const PAYLOAD_TIME_OFFSET = 4;
export const payloadMicros = () => Math.floor((performance.timeOrigin + performance.now()) * 1000) >>> 0;
