import assert from 'node:assert/strict';
import { test } from 'node:test';
import { GlesOp, BrowserGlesContract } from '../public/gles-contract.mjs';
import { commandAngleGles, prepareAngleWebGpuProbe, GlesPayloadOffset, GlesWords, ProbeStatus }
    from '../public/angle-webgpu-probe.mjs';

// Shared payload writes are observable even when structured clone produces
// a different wrapper. The independent reply contains argument words only.
test('generic GLES shares the bounded caller view and allocates only a command header', async () => {
    const initial = Uint8Array.of(1, 2, 3, 4, 5, 6);
    const output = Uint8Array.of(7, 8, 9, 10, 11, 12);
    const args = Uint32Array.from({ length: GlesWords }, (_, i) => i + 1);
    let posts = 0, reply = 0, status = ProbeStatus.Complete, expectedOp;
    let verifyPayload = borrowed => assert.deepEqual(borrowed, initial);
    globalThis.self = { crossOriginIsolated: true };
    globalThis.Worker = class {
        postMessage(message) {
            if (message.prepare) {
                this.onmessage({ data: { ready: true } });
                return;
            }
            posts++;
            const { glesOp, context, draw, read, response, borrowedPayload } = structuredClone(message);
            assert.equal(glesOp, expectedOp);
            assert.deepEqual([context, draw, read], [4, 5, 6]);
            assert.equal(response.byteLength, GlesPayloadOffset);
            assert.deepEqual(new Uint32Array(response, 8, GlesWords), args);
            assert.equal(borrowedPayload.byteOffset, 8);
            verifyPayload(borrowedPayload);
            new Int32Array(response, 0, 2)[1] = reply;
            Atomics.store(new Int32Array(response, 0, 1), 0, status);
        }
        terminate() {}
    };
    try {
        assert.equal(await prepareAngleWebGpuProbe(), true);
        const invoke = (op, expected, expectedResult) => {
            expectedOp = op;
            const backing = new Uint8Array(new SharedArrayBuffer(initial.length + 16));
            backing.fill(29);
            const payload = backing.subarray(8, 8 + initial.length);
            payload.set(initial);
            assert.equal(commandAngleGles(op, 4, 5, 6, args, payload), expectedResult);
            assert.deepEqual(payload, expected);
            assert.ok(backing.subarray(0, 8).every(x => x === 29));
            assert.ok(backing.subarray(8 + initial.length).every(x => x === 29));
        };
        for (const op of [GlesOp.GlTexImage2D, GlesOp.GlTexSubImage2D,
            GlesOp.GlTexImage3D, GlesOp.GlTexSubImage3D,
            GlesOp.GlCompressedTexImage2D, GlesOp.GlCompressedTexSubImage2D,
            GlesOp.GlCompressedTexImage3D, GlesOp.GlCompressedTexSubImage3D, GlesOp.GlBufferData, GlesOp.GlBufferSubData]) {
            reply = 0;
            invoke(op, initial, 0);
            reply = -12;
            invoke(op, initial, -12);
        }

        verifyPayload = borrowed => { assert.deepEqual(borrowed, initial); borrowed.set(output); };
        for (const op of [GlesOp.GlReadPixels, GlesOp.GlMapBufferRange, GlesOp.GlGetIntegerv,
            GlesOp.GlGetUniformIndices, GlesOp.GlGetActiveUniformsiv, GlesOp.GlUnmapBuffer,
            GlesOp.GlDeleteBuffers, BrowserGlesContract.ClientIndexRange, 9999]) {
            reply = 42;
            invoke(op, output, 42);
        }

        const beforeInvalid = posts;
        const SharedBuffer = globalThis.SharedArrayBuffer;
        try {
            globalThis.SharedArrayBuffer = class {
                static [Symbol.hasInstance](instance) { return instance instanceof SharedBuffer; }
                constructor(size) {
                    if (size === GlesPayloadOffset) throw new RangeError("test reply allocation failure");
                    return new SharedBuffer(size);
                }
            };
            for (const op of [GlesOp.GlCompressedTexImage2D, GlesOp.GlCompressedTexSubImage2D,
                GlesOp.GlCompressedTexImage3D, GlesOp.GlCompressedTexSubImage3D])
                invoke(op, initial, -12);
            assert.equal(posts, beforeInvalid);
        } finally {
            globalThis.SharedArrayBuffer = SharedBuffer;
        }

        verifyPayload = borrowed => assert.deepEqual(borrowed, initial);
        status = ProbeStatus.Failed;
        invoke(GlesOp.GlReadPixels, initial, -5);
        invoke(GlesOp.GlTexImage2D, initial, -5);

        // The reply stays the same size for both large RGBA8 dimensions.
        status = ProbeStatus.Complete;
        reply = 0;
        expectedOp = GlesOp.GlTexImage2D;
        for (const length of [2160 * 2400 * 4, 4096 * 4096 * 4]) {
            const bigHeap = new Uint8Array(new SharedArrayBuffer(length + 16)).subarray(8, length + 8);
            const half = length / 2;
            bigHeap[0] = 31;
            bigHeap[half - 1] = 32;
            bigHeap[half] = 41;
            bigHeap[length - 1] = 42;
            verifyPayload = staged => {
                assert.equal(staged.length, length);
                assert.deepEqual([staged[0], staged[half - 1], staged[half], staged[length - 1]],
                    [31, 32, 41, 42]);
            };
            assert.equal(commandAngleGles(expectedOp, 4, 5, 6, args, bigHeap), 0);
            assert.equal(bigHeap[0], 31);
        }
    } finally {
        delete globalThis.Worker;
        delete globalThis.self;
    }
});
