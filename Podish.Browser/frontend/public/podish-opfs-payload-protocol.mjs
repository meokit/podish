// A synchronous call uses the volume's control mailbox. Once Active, it
// must keep its Wasm view pinned until Complete. Queued reads each own a
// separate mailbox followed by their bytes and can be cancelled even then.
export const PayloadState = Object.freeze({ Pending: 0, Complete: 1, Active: 2, Cancelled: 3 });
export const PAYLOAD_COMPLETION_BYTES = 16;
export const PAYLOAD_RESULT_OFFSET = 8;
export const PAYLOAD_READ_LIMIT = 16;
export const PAYLOAD_READ_BYTES = 4096;
