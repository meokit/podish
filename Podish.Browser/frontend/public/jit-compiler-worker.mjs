// Trusted same-origin driver. A submitted region is immutable, native-owned
// linear memory until this worker sends its terminal receipt. Only this
// region is read; only the shared control words are written.
import {attachInterruptController, HOST_CONTROL_WORDS, HOST_JIT_READY_INDEX, IRQ_JIT_READY}
    from './interrupt-controller.mjs';

let control, irq;
self.onmessage = async ({data}) => {
    if (data.type === 'init') {
        const {buffer, byteOffset} = data.control;
        control = new Int32Array(buffer, byteOffset, HOST_CONTROL_WORDS);
        irq = attachInterruptController(data.control);
        self.postMessage({type: 'ready'});
        return;
    }
    if (data.type !== 'compile' || !control) return;
    const {ticket, backing, ptr, length} = data;
    let result;
    try {
        if (!(backing instanceof SharedArrayBuffer) || !Number.isSafeInteger(ptr) ||
            !Number.isSafeInteger(length) || ptr < 0 || length <= 0 || ptr + length > backing.byteLength)
            throw new Error('Invalid pinned JIT source region');
        // No message payload copy. V8 accepts this shared view directly;
        // engines rejecting shared BufferSource get a single local copy.
        const bytes = new Uint8Array(backing, ptr, length);
        let module;
        try { module = await WebAssembly.compile(bytes); }
        catch (error) {
            if (!(error instanceof TypeError)) throw error;
            module = await WebAssembly.compile(bytes.slice());
        }
        result = {type: 'compiled', ticket, module};
    } catch (error) {
        result = {type: 'compiled', ticket, error: String(error)};
    }
    try {
        self.postMessage(result);
    } catch (error) {
        self.postMessage({type: 'compiled', ticket, error: String(error)});
    }
    // Publication order matters: enqueue the structured-cloned module first,
    // then publish the sequence/IRQ. No guest or CLR callback is invoked.
    Atomics.add(control, HOST_JIT_READY_INDEX, 1);
    irq.signal(IRQ_JIT_READY);
};
