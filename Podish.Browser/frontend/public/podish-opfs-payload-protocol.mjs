// Single synchronous request per volume. Pending can be cancelled by its
// owner. Active means the child has claimed the Wasm view until Complete.
export const PayloadState = Object.freeze({ Pending: 0, Complete: 1, Active: 2, Cancelled: 3 });
export const PAYLOAD_COMPLETION_BYTES = 16;
export const PAYLOAD_RESULT_OFFSET = 8;
