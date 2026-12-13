import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';

// Execute the actual EM_JS bodies with the signed i32 that Wasm passes to JS.
function binding(file, name) {
    const path = new URL('../../../libfibercpu/src/jit/' + file, import.meta.url);
    const source = readFileSync(path, 'utf8');
    const begin = source.indexOf(', ' + name + ',');
    assert.ok(begin >= 0);
    const body = source.slice(source.indexOf('{', begin) + 1).split(/\n\s*\}\);/)[0];
    return new Function('HEAPU8', 'wasmMemory', 'wasmTable', 'ptr', 'len',
        'const pending = 0, slot = 0, table_slot = 0, read_slow_idx = -1, write_slow_idx = -1;\n' + body);
}

test('synchronous JIT installation and reuse profiling above 2 GiB', () => {
    const memory = new WebAssembly.Memory({ initial: 36864, maximum: 65536, shared: true });
    const heap = new Uint8Array(memory.buffer);
    const offset = 0x81000000;
    // (module (func (export "f")))
    const bytes = Uint8Array.from(Buffer.from('0061736d0100000001040160000003020100070501016600000a040102000b', 'hex'));
    heap.set(bytes, offset);
    const table = new WebAssembly.Table({ initial: 1, element: 'anyfunc' });
    const args = [heap, memory, table, offset | 0, bytes.length];
    for (const [file, name] of [['arm_direct_jit.cpp', 'InstallBrowserModule'],
        ['wasm_runtime.cpp', 'fiber_wasm_compile_and_install_js']]) {
        table.set(0, null);
        assert.equal(binding(file, name)(...args), 1);
        assert.equal(typeof table.get(0), 'function');
        table.get(0)();
    }
    try {
        binding('wasm_runtime.cpp', 'fiber_wasm_profile_install_js')(...args);
        assert.deepEqual(globalThis.__podishWasmReuseProfile.slots.get(0).bytes, bytes);
    } finally {
        delete globalThis.__podishWasmReuseProfile;
    }
});
