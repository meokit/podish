// Exercise the browser marshaler with the command table emitted by the shared
// GLES inventory. Run with the generated gles-commands.mjs path as argv[2].
import assert from 'node:assert/strict';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { invokeGles } from '../../Podish.Browser/frontend/public/angle-webgpu-gles.mjs';

const { default: commands } = await import(pathToFileURL(resolve(process.argv[2])));
const opcode = name => Object.keys(commands).find(op => commands[op][0] === name);
const heap = new Uint8Array(64);
const calls = [];
const angle = {
    HEAPU8: heap,
    _malloc: () => 8,
    _free: p => calls.push(['free', p]),
    _GL_ClearColor: (...args) => calls.push(args),
    _GL_GetIntegerv: (pname, p) => {
        assert.equal(pname, 0x0d33);
        new DataView(heap.buffer).setInt32(p, 4096, true);
    },
};
const args = new Uint32Array(11);
new Float32Array(args.buffer).set([0.25, 0.5, 0.75, 1]);
await invokeGles(angle, commands, opcode('glClearColor'), args, new Uint8Array(0));
assert.deepEqual(calls[0], [0.25, 0.5, 0.75, 1]);
args[0] = 0x0d33;
const payload = new Uint8Array(4);
await invokeGles(angle, commands, opcode('glGetIntegerv'), args, payload);
assert.equal(new DataView(payload.buffer).getInt32(0, true), 4096);
assert.deepEqual(calls.at(-1), ['free', 8]);
console.log('PASS: Wasm ANGLE generated manifest scalar/float and staged pointer dispatch');
