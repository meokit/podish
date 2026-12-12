import {HOST_CONTROL_WORDS, HOST_JIT_READY_INDEX, HOST_JIT_RECEIVED_INDEX,
    HOST_JIT_ACTIVE_INDEX} from './interrupt-controller.mjs';

// All callbacks here are JavaScript-only. In particular, a received module
// does not invoke the managed runtime or install a Wasm table entry.
export async function createJitCompiler(controlDescriptor) {
    const {buffer, byteOffset} = controlDescriptor;
    const control = new Int32Array(buffer, byteOffset, HOST_CONTROL_WORDS);
    const worker = new Worker(new URL('./jit-compiler-worker.mjs', import.meta.url), {type: 'module'});
    const pending = new Map();
    const waiters = [];
    function wakeReceiptWaiters() {
        for (const resolve of waiters.splice(0)) resolve();
    }
    function finish(ticket, module, error) {
        const callback = pending.get(ticket);
        if (!callback) return;
        pending.delete(ticket);
        try { callback(module, error); }
        finally {
            Atomics.add(control, HOST_JIT_RECEIVED_INDEX, 1);
            wakeReceiptWaiters();
        }
    }
    try {
        await new Promise((resolve, reject) => {
            worker.onmessage = ({data}) => {
                if (data.type === 'ready') resolve();
                else if (data.type === 'compiled') finish(data.ticket >>> 0, data.module, data.error);
            };
            worker.onerror = error => reject(error);
            worker.postMessage({type: 'init', control: controlDescriptor});
        });
    } catch (error) {
        worker.terminate();
        throw error;
    }
    worker.onerror = error => {
        // The normal worker catches compile/clone failures itself. A fatal
        // driver error retires outstanding requests without entering Wasm.
        for (const ticket of [...pending.keys()]) finish(ticket, null, String(error.message ?? error));
        Atomics.store(control, HOST_JIT_ACTIVE_INDEX, 0);
        wakeReceiptWaiters();
    };
    Atomics.store(control, HOST_JIT_ACTIVE_INDEX, 1);
    return {
        submit(ticket, backing, ptr, length, callback) {
            if (!Atomics.load(control, HOST_JIT_ACTIVE_INDEX) || pending.has(ticket)) return false;
            pending.set(ticket, callback);
            try {
                worker.postMessage({type: 'compile', ticket, backing, ptr, length});
                return true;
            } catch (error) {
                pending.delete(ticket);
                console.error('[WasmJIT] compiler dispatch failed:', error);
                return false;
            }
        },
        waitForReceipt() {
            // The caller already saw a ready sequence. The Promise is only
            // waiting for the queued JS message, not compilation itself.
            if ((Atomics.load(control, HOST_JIT_READY_INDEX) -
                 Atomics.load(control, HOST_JIT_RECEIVED_INDEX) | 0) <= 0)
                return undefined;
            return new Promise(resolve => waiters.push(resolve));
        },
    };
}
