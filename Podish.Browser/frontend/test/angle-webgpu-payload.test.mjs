import assert from 'node:assert/strict';
import { test } from 'node:test';
import { GlesOp, BrowserGlesContract } from '../public/gles-contract.mjs';
import { commandAngleGles, prepareAngleWebGpuProbe, GlesPayloadOffset, GlesWords, ProbeStatus }
    from '../public/angle-webgpu-probe.mjs';

// Exercise the actual caller's SAB framing and Atomics reply contract, using a
// synchronous worker stand-in only to make the returned bytes observable.
test('only proven input-only GLES payloads bypass SAB copy-back', async () => {
    const initial = Uint8Array.of(1, 2, 3, 4, 5, 6);
    const output = Uint8Array.of(7, 8, 9, 10, 11, 12);
    const args = Uint32Array.from({ length: GlesWords }, (_, i) => i + 1);
    let reply = 0, status = ProbeStatus.Complete, expectedOp;
    globalThis.self = { crossOriginIsolated: true };
    globalThis.Worker = class {
        postMessage(message) {
            if (message.prepare) {
                this.onmessage({ data: { ready: true } });
                return;
            }
            const { glesOp, context, draw, read, response } = message;
            assert.equal(glesOp, expectedOp);
            assert.deepEqual([context, draw, read], [4, 5, 6]);
            assert.deepEqual(new Uint32Array(response, 8, GlesWords), args);
            const staged = new Uint8Array(response, GlesPayloadOffset);
            assert.deepEqual(staged, initial);
            staged.set(output);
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
            GlesOp.GlTexImage3D, GlesOp.GlTexSubImage3D, GlesOp.GlBufferData, GlesOp.GlBufferSubData]) {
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

        // Failed worker status must not copy back even for an output command.
        status = ProbeStatus.Failed;
        invoke(GlesOp.GlReadPixels, initial, -5);
        invoke(GlesOp.GlTexImage2D, initial, -5);
    } finally {
        delete globalThis.Worker;
        delete globalThis.self;
    }
});
