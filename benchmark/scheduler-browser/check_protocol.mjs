// Run against staged wwwroot, using the copied production JS ring + IRQ modules.
// This is an offline transport/protocol check, NOT a Browser scheduling measurement.
import assert from "node:assert/strict";
import {pathToFileURL} from "node:url";
import {resolve} from "node:path";
const site=process.argv[2];
if (!site) throw Error("usage: node check_protocol.mjs <staged wwwroot>");
const {makeStorage,attachStorage,requestPayload,parseRequest,parseReply,scheduleFor,
    armTimer,cancelTimer,takeTimerCommand,EVENT_INPUT_BYTES,EVENT_OUTPUT_BYTES,
    IRQ_INPUT_READY,IRQ_OUTPUT_READY,IRQ_OUTPUT_DRAINED,IRQ_TIMER,IRQ_TIMER_CONTROL,
    TIMER_ARM,TIMER_CANCEL,TIMER_NONE,HOST_MASK} =
    await import(pathToFileURL(resolve(site,"protocol.mjs")));
const shared=makeStorage(), host=attachStorage(shared), guest=attachStorage(shared);
let due=scheduleFor("burst",24,20261208,1000);
assert.equal(due.length,24);
assert.equal(due[0].dueMs,due[3].dueMs);
assert.equal(due[4].dueMs-due[3].dueMs,20);
assert.deepEqual(due,scheduleFor("burst",24,20261208,1000));
assert.equal(scheduleFor("5ms",2,1,0)[1].dueMs-scheduleFor("5ms",2,1,0)[0].dueMs,5);
// 130 IDs into real SPSC ring with one coalesced IRQ.
// Simulate a bounded 128 packet consumer, then production-like retry signal;
// this checks JS protocol only, actual C# bridge retry is for Browser smoke.
for(let i=0;i<130;i++) assert.equal(host.input.tryWritePacketLossy(EVENT_INPUT_BYTES,requestPayload(i,i+.125)),20);
host.irq.signal(IRQ_INPUT_READY);
assert.equal(guest.irq.waitSync(IRQ_INPUT_READY,0),IRQ_INPUT_READY);
for(let i=0;i<128;i++) assert.deepEqual(parseRequest(guest.input.tryReadPacket()),{id:i,publishMs:i+.125});
guest.irq.signal(IRQ_INPUT_READY);
assert.equal(guest.irq.take(IRQ_INPUT_READY),IRQ_INPUT_READY);
for(let i=128;i<130;i++) assert.deepEqual(parseRequest(guest.input.tryReadPacket()),{id:i,publishMs:i+.125});
assert.equal(guest.input.tryReadPacket(),null);
for(let i=0;i<130;i++){
    const data=new Uint8Array(4);new DataView(data.buffer).setInt32(0,i,true);
    assert.equal(guest.output.tryWritePacketLossy(EVENT_OUTPUT_BYTES,data),12);
}
guest.irq.signal(IRQ_OUTPUT_READY);
assert.equal(await host.irq.wait(HOST_MASK,0),IRQ_OUTPUT_READY);
for(let i=0;i<130;i++) assert.equal(parseReply(host.output.tryReadPacket()),i);
assert.equal(host.output.tryReadPacket(),null);
host.irq.signal(IRQ_OUTPUT_DRAINED);
assert.equal(guest.irq.take(IRQ_OUTPUT_DRAINED),IRQ_OUTPUT_DRAINED);
assert.equal(host.input.droppedWrites(),0);assert.equal(host.output.droppedWrites(),0);
armTimer(guest,17);
assert.equal(host.irq.take(IRQ_TIMER_CONTROL),IRQ_TIMER_CONTROL);
assert.deepEqual(takeTimerCommand(host),{command:TIMER_ARM,delayMs:17});
host.irq.signal(IRQ_TIMER);
assert.equal(guest.irq.waitSync(IRQ_TIMER,0),IRQ_TIMER);
cancelTimer(guest);
assert.equal(host.irq.take(IRQ_TIMER_CONTROL),IRQ_TIMER_CONTROL);
assert.equal(takeTimerCommand(host).command,TIMER_CANCEL);
assert.equal(takeTimerCommand(host).command,TIMER_NONE);
assert.throws(()=>parseRequest({eventType:EVENT_INPUT_BYTES,payload:new Uint8Array(4)}));
assert.throws(()=>parseReply({eventType:EVENT_OUTPUT_BYTES,payload:new Uint8Array(12)}));
console.log("PASS: production SAB ring/IRQ framing, IDs, coalesced 130-packet JS control, timer arm/cancel; no Wasm or browser run");
