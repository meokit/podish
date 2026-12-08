// Independent external publisher and timer/output pump. No Wasm instance.
// Its event loop remains available when the emulator's JS thread is blocked.
import { attachStorage, commonClock, requestPayload, parseReply, scheduleFor, takeTimerCommand,
    EVENT_INPUT_BYTES, HOST_MASK, IRQ_INPUT_READY, IRQ_OUTPUT_READY, IRQ_OUTPUT_DRAINED,
    IRQ_TIMER, IRQ_TIMER_CONTROL, TIMER_ARM, TIMER_CANCEL } from "./protocol.mjs";

let storage, origin, spec, rows = [], receives = [], port, timer = null, publishing = false;
let index = 0, publicationTimer = null, hostTimerArms = 0, hostTimerCancels = 0, hostTimerFires = 0;
let parkedAtMs = null, hostParkedReceivedMs = null, failed = false;
const now = () => commonClock(origin);
function snapshot() {
    return { rows, receives, parkedAtMs, hostParkedReceivedMs, hostTimerArms, hostTimerCancels, hostTimerFires,
        inputDrops:storage.input.droppedWrites(), outputDrops:storage.output.droppedWrites(),
        waitAsync:typeof Atomics.waitAsync === "function", timeOrigin:performance.timeOrigin };
}
function failure(e) {
    if (failed) return;
    failed = true;
    self.postMessage({type:"failure", error:String(e?.stack ?? e), host:snapshot()});
}
function pumpTimer() {
    const {command, delayMs} = takeTimerCommand(storage);
    if (command === TIMER_CANCEL) {
        hostTimerCancels++;
        if (timer !== null) { clearTimeout(timer); timer = null; }
    } else if (command === TIMER_ARM) {
        hostTimerArms++;
        if (timer !== null) clearTimeout(timer);
        timer = setTimeout(() => {
            timer = null; hostTimerFires++; storage.irq.signal(IRQ_TIMER);
        }, Math.max(0, delayMs));
    }
}
function drainOutput() {
    let drained = false;
    for (;;) {
        const packet = storage.output.tryReadPacket();
        if (!packet) break;
        const id = parseReply(packet);
        if (id !== receives.length || id >= spec.amount) throw new Error("reply missing/duplicate/out of order");
        const receiveMs = now();
        receives.push({id, receiveMs});
        if (spec.kind !== "timer") {
            if (!rows[id] || rows[id].publishMs === null) throw new Error("reply before publish");
            rows[id].receiveMs = receiveMs;
        }
        drained = true;
    }
    if (drained) storage.irq.signal(IRQ_OUTPUT_DRAINED);
    if (receives.length === spec.amount) self.postMessage({type:"host-result",host:snapshot()});
}
async function pump() {
    try {
        while (!failed) {
            const flags = await storage.irq.wait(HOST_MASK);
            if (flags & IRQ_OUTPUT_READY) drainOutput();
            if (flags & IRQ_TIMER_CONTROL) pumpTimer();
        }
    } catch (e) { failure(e); }
}
function scheduleNext() {
    if (failed || index === rows.length) return;
    const delay = Math.max(0, rows[index].dueMs - now());
    publicationTimer = setTimeout(publishDue, delay);
}
function publishDue() {
    try {
        publicationTimer = null;
        // Catch up due requests / same-time bursts without dropped or coalesced IDs.
        // Each packet is committed before signaling its real IRQ. Avoid busy waiting.
        while (index < rows.length && rows[index].dueMs <= now()) {
            const row = rows[index++];
            row.publishMs = now();
            const rc = storage.input.tryWritePacketLossy(EVENT_INPUT_BYTES, requestPayload(row.id, row.publishMs));
            if (rc !== 20) throw new Error("SAB input ring full");
            row.committedMs = now();
            // Retry control publishes the entire burst then signals once to exercise
            // the real production PacketBudget=128 retry branch if the batch remains queued.
            if (spec.variant !== "retry" || index === rows.length) {
                storage.irq.signal(IRQ_INPUT_READY);
                row.signalMs = now();
            }
        }
        scheduleNext();
    } catch (e) { failure(e); }
}
self.onmessage = ({data}) => {
    try {
        if (data.type === "init") {
            origin = data.origin; spec = data.spec;
            storage = attachStorage(data.storage);
            port = data.guestPort;
            port.onmessage = ({data:message}) => {
                if (message.type !== "parked" || publishing || spec.kind === "fair" || spec.kind === "timer") return;
                publishing = true;
                parkedAtMs = message.atMs;
                hostParkedReceivedMs = now();
                rows = scheduleFor(spec.variant, spec.amount, spec.seed, hostParkedReceivedMs);
                scheduleNext();
            };
            void pump();
            self.postMessage({type:"ready",atMs:now(),timeOrigin:performance.timeOrigin});
        } else if (data.type === "probe") {
            self.postMessage({type:"probe",atMs:now()});
        } else if (data.type === "snapshot") {
            self.postMessage({type:"snapshot",host:snapshot()});
        }
    } catch (e) { failure(e); }
};
