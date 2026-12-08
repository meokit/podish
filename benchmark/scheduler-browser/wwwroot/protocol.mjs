// Test-only framing layered on the production SAB packet ring and IRQ module.
// All measured messages travel through those modules, not postMessage.
import { attachQueue, createQueueStorage, EVENT_INPUT_BYTES, EVENT_OUTPUT_BYTES } from "./sab-ring.mjs";
import { attachInterruptController, createInterruptControllerStorage,
    IRQ_INPUT_READY, IRQ_OUTPUT_READY, IRQ_OUTPUT_DRAINED, IRQ_TIMER, IRQ_TIMER_CONTROL } from "./interrupt-controller.mjs";

export { EVENT_INPUT_BYTES, EVENT_OUTPUT_BYTES, IRQ_INPUT_READY, IRQ_OUTPUT_READY,
    IRQ_OUTPUT_DRAINED, IRQ_TIMER, IRQ_TIMER_CONTROL };
export const INPUT_CAPACITY = 64 * 1024;
export const OUTPUT_CAPACITY = 1024 * 1024;
export const TIMER_NONE = 0, TIMER_ARM = 1, TIMER_CANCEL = 2;
export const HOST_MASK = IRQ_OUTPUT_READY | IRQ_TIMER_CONTROL;

export function makeStorage() {
    return {
        input: createQueueStorage(INPUT_CAPACITY),
        output: createQueueStorage(OUTPUT_CAPACITY),
        irq: createInterruptControllerStorage(),
        timer: new SharedArrayBuffer(12),
    };
}
export function attachStorage(storage) {
    return {
        input: attachQueue(storage.input, INPUT_CAPACITY),
        output: attachQueue(storage.output, OUTPUT_CAPACITY),
        irq: attachInterruptController(storage.irq),
        timer: new Int32Array(storage.timer, 0, 3),
    };
}
export function commonClock(pageOrigin) {
    // Subtract origins before adding the small performance.now() term.
    // Record original timeOrigins and cross-realm probe brackets separately.
    return (performance.timeOrigin - pageOrigin) + performance.now();
}
export function requestPayload(id, publishMs) {
    const data = new Uint8Array(12), view = new DataView(data.buffer);
    view.setInt32(0, id, true); view.setFloat64(4, publishMs, true);
    return data;
}
export function parseRequest(packet) {
    if (!packet || packet.eventType !== EVENT_INPUT_BYTES || packet.payload.length !== 12)
        throw new Error("invalid request packet");
    const view = new DataView(packet.payload.buffer, packet.payload.byteOffset, 12);
    return { id: view.getInt32(0, true), publishMs: view.getFloat64(4, true) };
}
export function parseReply(packet) {
    if (!packet || packet.eventType !== EVENT_OUTPUT_BYTES || packet.payload.length !== 4)
        throw new Error("invalid reply packet");
    return new DataView(packet.payload.buffer, packet.payload.byteOffset, 4).getInt32(0, true);
}
// Same 3-word timer control contract as podish-worker.mjs / worker-client.js.
export function armTimer(state, delayMs) {
    Atomics.store(state.timer, 1, delayMs | 0);
    Atomics.store(state.timer, 0, TIMER_ARM);
    state.irq.signal(IRQ_TIMER_CONTROL);
}
export function cancelTimer(state) {
    Atomics.store(state.timer, 0, TIMER_CANCEL);
    state.irq.signal(IRQ_TIMER_CONTROL);
}
export function takeTimerCommand(state) {
    const command = Atomics.exchange(state.timer, 0, TIMER_NONE);
    return { command, delayMs: Atomics.load(state.timer, 1) | 0 };
}
export function scheduleFor(variant, amount, seed, startMs) {
    if (!["5ms", "20ms", "burst", "retry"].includes(variant)) throw new Error("cadence");
    // Reproducible initial phase in 1..3 ms; identical cadence, not .NET Random's algorithm.
    const offset = 1 + ((Math.imul(seed | 0, 1664525) + 1013904223) >>> 0) % 3;
    let due = startMs + offset;
    return Array.from({ length: amount }, (_, i) => {
        due += variant === "5ms" ? 5 : variant === "20ms" ? 20
            : variant === "burst" && i % 4 === 0 ? 20 : variant === "retry" && i === 0 ? 5 : 0;
        return { id: i, dueMs: due, publishMs: null, committedMs: null, signalMs: null, receiveMs: null };
    });
}
