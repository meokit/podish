import {createJitCompiler} from './jit-compiler-client.mjs';
import {attachInterruptController, HOST_CONTROL_WORDS, HOST_JIT_READY_INDEX,
    HOST_JIT_RECEIVED_INDEX, IRQ_JIT_READY} from './interrupt-controller.mjs';

try {
    const memory = new WebAssembly.Memory({initial: 1, maximum: 3, shared: true});
    const descriptor = {buffer: memory.buffer, byteOffset: 64};
    const control = new Int32Array(descriptor.buffer, descriptor.byteOffset, HOST_CONTROL_WORDS);
    const irq = attachInterruptController(descriptor);
    const client = await createJitCompiler(descriptor);
    // The IRQ view is fixed in the original prefix, and the job is in a new
    // page. No source bytes are sent via an ordinary ArrayBuffer.
    memory.grow(1);
    const bytes = Uint8Array.of(0,97,115,109,1,0,0,0,1,5,1,96,0,1,127,3,2,1,0,
        7,5,1,1,102,0,0,10,6,1,4,0,65,42,11);
    const ptr = 65536 + 128;
    new Uint8Array(memory.buffer, ptr, bytes.length).set(bytes);
    let module, error;
    if (!client.submit(1, memory.buffer, ptr, bytes.length, (m,e) => { module = m; error = e; }))
        throw new Error('submit failed');
    // Block the owner event loop exactly as a synchronous scheduler does.
    // The nested worker can still finish, signal and wake the owner.
    if (irq.waitSync(IRQ_JIT_READY, 10000) !== IRQ_JIT_READY)
        throw new Error('missing JIT IRQ');
    if (Atomics.load(control, HOST_JIT_READY_INDEX) !== 1 ||
        Atomics.load(control, HOST_JIT_RECEIVED_INDEX) !== 0 || module !== undefined)
        throw new Error('receipt ran before owner yielded');
    await client.waitForReceipt();
    if (error || !(module instanceof WebAssembly.Module) ||
        Atomics.load(control, HOST_JIT_RECEIVED_INDEX) !== 1)
        throw new Error(error || 'missing structured-cloned module');
    const answer = new WebAssembly.Instance(module).exports.f();
    if (answer !== 42) throw new Error('wrong module result');
    self.postMessage({ok:true, answer, ready:Atomics.load(control, HOST_JIT_READY_INDEX),
        received:Atomics.load(control, HOST_JIT_RECEIVED_INDEX), memoryBytes: memory.buffer.byteLength});
} catch (error) {
    self.postMessage({ok:false, error:String(error), stack:error?.stack});
}
