import assert from 'node:assert/strict';
import { test } from 'node:test';
import { GlesOp, BrowserGlesContract } from '../public/gles-contract.mjs';
import { commandAngleGles, commandAngleGlesResidentInput, prepareAngleWebGpuProbe, GlesPayloadOffset, GlesWords, ProbeStatus }
    from '../public/angle-webgpu-probe.mjs';

// Exercise the actual caller's SAB framing and Atomics reply contract, using a
// synchronous worker stand-in only to make the returned bytes observable.
test('only proven input-only GLES payloads bypass SAB copy-back', async () => {
    const initial = Uint8Array.of(1, 2, 3, 4, 5, 6);
    const output = Uint8Array.of(7, 8, 9, 10, 11, 12);
    const args = Uint32Array.from({ length: GlesWords }, (_, i) => i + 1);
    let posts = 0, reply = 0, status = ProbeStatus.Complete, expectedOp;
    let verifyPayload = staged => { assert.deepEqual(staged, initial); staged.set(output); };
    globalThis.self = { crossOriginIsolated: true };
    globalThis.Worker = class {
        postMessage(message) {
            if (message.prepare) {
                this.onmessage({ data: { ready: true } });
                return;
            }
            posts++;
            const { glesOp, context, draw, read, response } = message;
            assert.equal(glesOp, expectedOp);
            assert.deepEqual([context, draw, read], [4, 5, 6]);
            assert.deepEqual(new Uint32Array(response, 8, GlesWords), args);
            const staged = new Uint8Array(response, GlesPayloadOffset);
            verifyPayload(staged);
            new Int32Array(response, 0, 2)[1] = reply;
            Atomics.store(new Int32Array(response, 0, 1), 0, status);
        }
        terminate() {}
    };
    try {
        assert.equal(await prepareAngleWebGpuProbe(), true);
        const invoke = (op, expected, expectedResult) => {
            expectedOp = op;
            const payload = initial.slice();
            assert.equal(commandAngleGles(op, 4, 5, 6, args, payload), expectedResult);
            assert.deepEqual(payload, expected);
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

        // Queries, maps, readback with gaps, mixed reflection, and commands
        // without a reviewed direction (even the internal index range) retain
        // exact response bytes and raw return values.
        for (const op of [GlesOp.GlReadPixels, GlesOp.GlMapBufferRange, GlesOp.GlGetIntegerv,
            GlesOp.GlGetUniformIndices, GlesOp.GlGetActiveUniformsiv, GlesOp.GlUnmapBuffer,
            GlesOp.GlDeleteBuffers, BrowserGlesContract.ClientIndexRange, 9999]) {
            reply = 42;
            invoke(op, output, 42);
        }

        // Resident pages may be scattered, and must arrive in guest order.
        const heap = Uint8Array.of(0, 4, 5, 6, 0, 0, 1, 2, 3, 0);
        const unchanged = heap.slice();
        const segments = Uint32Array.of(6, 3, 1, 3);
        const resident = (op, descriptor = segments, length = 6) =>
            commandAngleGlesResidentInput(op, 4, 5, 6, args, heap, descriptor, length);
        for (const op of [GlesOp.GlTexImage2D, GlesOp.GlTexSubImage2D]) {
            expectedOp = op;
            reply = 0;
            assert.equal(resident(op), 0);
            reply = -12;
            assert.equal(resident(op), -12);
            assert.deepEqual(heap, unchanged, 'no SAB reply writes into MMU backing');
        }
        const beforeInvalid = posts;
        for (const [descriptor, length] of [
            [Uint32Array.of(6, 3, 1, 4), 6],
            [Uint32Array.of(6, 3), 6],
            [Uint32Array.of(9, 6), 6],
            [Uint32Array.of(6, 0, 1, 6), 6],
            [Uint32Array.of(6), 6],
            [segments, 0],
            [segments, 64 * 1024 * 1024 + 1],
        ]) assert.equal(resident(GlesOp.GlTexImage2D, descriptor, length), -22);
        assert.equal(resident(GlesOp.GlReadPixels), -22);
        assert.equal(posts, beforeInvalid, 'invalid descriptors never reach ANGLE');

        // Recoverable allocation failure in the compressed CPU staging path
        // must return ENOMEM, without posting a worker command or modifying
        // the guest payload. This is a controlled failure, not a RAM stress test.
        const SharedBuffer = globalThis.SharedArrayBuffer;
        try {
            globalThis.SharedArrayBuffer = class {
                constructor() { throw new RangeError("test staging allocation failure"); }
            };
            for (const op of [GlesOp.GlCompressedTexImage2D, GlesOp.GlCompressedTexSubImage2D,
                GlesOp.GlCompressedTexImage3D, GlesOp.GlCompressedTexSubImage3D])
                invoke(op, initial, -12);
            assert.equal(resident(GlesOp.GlTexImage2D), -12);
            assert.equal(posts, beforeInvalid);
        } finally {
            globalThis.SharedArrayBuffer = SharedBuffer;
        }

        // Failed worker status must not copy back even for an output command.
        status = ProbeStatus.Failed;
        invoke(GlesOp.GlReadPixels, initial, -5);
        invoke(GlesOp.GlTexImage2D, initial, -5);
        assert.equal(resident(GlesOp.GlTexImage2D), -5);
        assert.deepEqual(heap, unchanged);

        // Exercise the exact 2160x2400 and 4096-square tight RGBA8 payload
        // lengths on the real SAB framing path (not a GPU performance test).
        status = ProbeStatus.Complete;
        reply = 0;
        expectedOp = GlesOp.GlTexImage2D;
        for (const length of [2160 * 2400 * 4, 4096 * 4096 * 4]) {
            const bigHeap = new Uint8Array(length + 8);
            const half = length / 2;
            bigHeap[0] = 31;
            bigHeap[half - 1] = 32;
            bigHeap[half + 8] = 41;
            bigHeap[length + 7] = 42;
            verifyPayload = staged => {
                assert.equal(staged.length, length);
                assert.deepEqual([staged[0], staged[half - 1], staged[half], staged[length - 1]],
                    [41, 42, 31, 32]);
                staged[0] = 99;
            };
            assert.equal(commandAngleGlesResidentInput(expectedOp, 4, 5, 6, args, bigHeap,
                Uint32Array.of(half + 8, half, 0, half), length), 0);
            assert.equal(bigHeap[half + 8], 41);
        }
    } finally {
        delete globalThis.Worker;
        delete globalThis.self;
    }
});
