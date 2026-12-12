import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';
import { test } from 'node:test';
import { invokeGles, deliverReadback } from '../public/angle-webgpu-gles.mjs';
import { GlesOp, GlToken as GL } from '../public/gles-contract.mjs';

const usage = { MAP_READ: 1, COPY_DST: 8 };
const librarySource = fs.readFileSync(new URL('../../../android/angle-webgpu/external-upload-library.js', import.meta.url), 'utf8');

test('direct ReadPixels mapped rows, reversed rows and bounded untouched fallback', () => {
    const Module = {};
    const LibraryManager = { library: {} };
    class GPUBuffer {
        constructor() {
            this.size = 512 * 3;
            this.usage = usage.MAP_READ | usage.COPY_DST;
            this.mapState = 'mapped';
            this.data = new ArrayBuffer(this.size);
            this.calls = 0;
        }
        getMappedRange(offset, size) {
            assert.equal(offset, 0);
            assert.equal(size, this.size);
            ++this.calls;
            return this.data;
        }
    }
    const buffer = new GPUBuffer();
    const source = new Uint8Array(buffer.data);
    for (let row = 0; row < 3; ++row) source.fill(row + 10, row * 512, row * 512 + 260);
    const callbacks = [];
    vm.runInNewContext(librarySource, { Module, LibraryManager, mergeInto: Object.assign,
        WebGPU: { getJsObject: () => buffer, Internals: { bufferOnUnmaps: { 1: callbacks } } },
        GPUBuffer, GPUBufferUsage: usage, Uint8Array, ArrayBuffer, SharedArrayBuffer });
    const direct = LibraryManager.library.podish_read_external_pixels;
    const backing = new Uint8Array(new SharedArrayBuffer(788));
    backing.fill(99);
    const reset = () => Module.podishReadPixelsOutput = {
        address: 32, bytes: backing.subarray(4, 784), attempted: false, complete: false, deliver: deliverReadback
    };
    reset();
    assert.equal(direct(1, 33, 260, 3, 512, 1536, 0), 0);
    assert.equal(direct(1, 32, 260, 3, 256, 1536, 0), 0);
    assert.equal(buffer.calls, 0);
    assert.equal(direct(1, 32, 260, 3, 512, 1536, 1), 1);
    assert.equal(Module.podishReadPixelsOutput.complete, true);
    for (let row = 0; row < 3; ++row)
        assert.ok(backing.subarray(4 + row * 260, 4 + (row + 1) * 260).every(x => x === 12 - row));
    assert.ok(backing.subarray(0, 4).every(x => x === 99));
    assert.ok(backing.subarray(784).every(x => x === 99));
    assert.equal(direct(1, 32, 260, 3, 512, 1536, 0), 0);
    reset();
    callbacks.push(() => {});
    assert.equal(direct(1, 32, 260, 3, 512, 1536, 0), 0);
    callbacks.pop();
    buffer.getMappedRange = () => { throw new Error('map failed'); };
    assert.equal(direct(1, 32, 260, 3, 512, 1536, 0), -1);
    assert.equal(Module.podishReadPixelsOutput.attempted, true);
    assert.equal(Module.podishReadPixelsOutput.complete, false);
});

test('readback invocation: direct completion, native fallback, and failed attempt', async () => {
    const length = 512 * 128 * 4;
    const bytes = new Uint8Array(new SharedArrayBuffer(length));
    const heap = new Uint8Array(length + 16);
    const commands = { [GlesOp.GlReadPixels]: ['glReadPixels', 'iiiiiip'] };
    const args = Uint32Array.of(0, 0, 512, 128, GL.GL_RGBA, GL.GL_UNSIGNED_BYTE, 0, 0, 0, 0, 0);
    let mode = 'direct', calls = 0, frees = 0;
    const angle = {
        HEAPU8: heap, _malloc: () => 8, _free: () => ++frees,
        _GL_ReadPixels(...values) {
            ++calls;
            assert.equal(values[6], 8);
            const output = angle.podishReadPixelsOutput;
            if (mode === 'direct') {
                output.attempted = output.complete = true;
                output.bytes.fill(7);
            } else if (mode === 'fallback') {
                assert.ok(heap.subarray(8, 8 + length).every(x => x === 9));
                heap.fill(8, 8, 8 + length);
            } else {
                output.attempted = true;
            }
        }
    };
    const call = () => invokeGles(angle, commands, GlesOp.GlReadPixels, args, bytes);
    assert.equal(await call(), 0);
    assert.ok(bytes.every(x => x === 7));
    assert.equal(angle.podishReadPixelsOutput, undefined);
    mode = 'fallback';
    bytes.fill(9);
    assert.equal(await call(), 0);
    assert.ok(bytes.every(x => x === 8));
    mode = 'error';
    assert.equal(await call(), -5);
    assert.equal(angle.podishReadPixelsOutput, undefined);
    assert.equal(calls, 3);
    assert.equal(frees, 3);
});

test('matched ANGLE snapshots pixels only when the native pack path can write', async () => {
    const length = 512 * 128 * 4, address = 8;
    const payload = new Uint8Array(new SharedArrayBuffer(length));
    const guest = new Uint8Array(new SharedArrayBuffer(length));
    const heap = new Uint8Array(length + 16);
    const commands = { [GlesOp.GlReadPixels]: ['glReadPixels', 'iiiiiip'] };
    const args = Uint32Array.of(0, 0, 512, 128, GL.GL_RGBA, GL.GL_UNSIGNED_BYTE, 0, 0, 0, 0, 0);
    const mapped = new Uint8Array(length);
    mapped.fill(8);
    const LibraryManager = { library: {} };
    let mode, snapshots, stagedBytes, mappedBytes, direct;
    const angle = {
        podishLazyReadbackFallback: true,
        HEAPU8: heap, _malloc: () => address, _free: () => {},
        async _GL_ReadPixels(...values) {
            assert.equal(values[6], address);
            const output = angle.podishReadPixelsOutput;
            assert.ok(heap.subarray(address, address + length).every(x => x === 92));
            if (mode === 'mapped') {
                output.attempted = true;
                assert.equal(deliverReadback(output, mapped, length, 1, length, false,
                    await output.chooseTarget()), 1);
            } else if (mode !== 'no-op') {
                // ANGLE advances the pointer when the requested rectangle is clipped.
                const seed = LibraryManager.library.podish_seed_read_pixels_fallback;
                assert.equal(seed(address + length), 0);
                const result = await seed(address + 12);
                if (mode === 'denied') {
                    assert.equal(result, -1);
                    return;
                }
                assert.equal(result, 1);
                assert.ok(heap.subarray(address, address + length).every(x => x === 17));
                heap.fill(6, address + 12, address + 16);
            }
        },
    };
    vm.runInNewContext(librarySource, { Module: angle, LibraryManager, mergeInto: Object.assign,
        Asyncify: { handleAsync: callback => callback() } });
    const output = {
        chooseTarget: async () => [guest.subarray(0, 17), guest.subarray(17)],
        seedFallback: async () => {
            ++snapshots;
            if (mode === 'denied') return false;
            payload.set(guest);
            return true;
        },
        markDirect: () => direct = true,
        recordHeapCopy: n => stagedBytes += n,
        recordMappedCopy: n => mappedBytes += n,
    };
    for (mode of ['mapped', 'fallback', 'no-op', 'denied']) {
        direct = false;
        snapshots = stagedBytes = mappedBytes = 0;
        heap.fill(92); guest.fill(17); payload.fill(19);
        const result = await invokeGles(angle, commands, GlesOp.GlReadPixels, args, payload, null, null, output);
        assert.equal(result, mode === 'denied' ? -5 : 0);
        assert.equal(direct, mode === 'mapped' || mode === 'no-op');
        assert.equal(snapshots, mode === 'fallback' || mode === 'denied' ? 1 : 0);
        assert.equal(stagedBytes, mode === 'fallback' ? length * 2 : 0);
        assert.equal(mappedBytes, mode === 'mapped' ? length : 0);
        assert.ok(guest.every(x => x === (mode === 'mapped' ? 8 : 17)));
        if (mode === 'fallback') {
            assert.ok(payload.subarray(0, 12).every(x => x === 17));
            assert.ok(payload.subarray(12, 16).every(x => x === 6));
            assert.ok(payload.subarray(16).every(x => x === 17));
        } else assert.ok(payload.every(x => x === 19));
    }
});

test('two-phase reply publishes writable segments only after GPU readiness', async () => {
    const { prepareAngleWebGpuProbe, submitAngleReadback, pollAngleReadback,
        decideAngleReadback, finishAngleReadback, GlesWords, GlesPayloadOffset, ProbeStatus, ReadbackControlWords,
        ReadbackState }
        = await import('../public/angle-webgpu-probe.mjs');
    const length = 256 * 1024;
    const scratch = new Uint8Array(new SharedArrayBuffer(length + 32));
    scratch.fill(13);
    const payload = scratch.subarray(12, 12 + length);
    payload.fill(11);
    const args = new Uint32Array(GlesWords);
    args.set([0, 0, 512, 128, GL.GL_RGBA, GL.GL_UNSIGNED_BYTE]);
    const backing = new Uint8Array(new SharedArrayBuffer(length + 32));
    backing.fill(19);
    const desc = Uint32Array.of(7, length);
    const irq = new SharedArrayBuffer(8);
    let request, decisions = 0;
    globalThis.self = { crossOriginIsolated: true };
    globalThis.Worker = class {
        postMessage(message) {
            if (message.prepare) { this.onmessage({data:{ready:true}}); return; }
            if (message.readbackDecision) {
                ++decisions;
                assert.equal(message.readbackDecision, request.readback.token);
                const output = new Int32Array(request.readback.control);
                if (message.phase === ReadbackState.SeedFallback) {
                    assert.equal(message.seeded, true);
                    assert.equal(message.commit, null);
                    assert.ok(request.readback.payload.every(x => x === 23));
                    Atomics.store(output, 0, ReadbackState.Ready);
                    return;
                }
                if (message.commit) {
                    assert.equal(message.commit.backing, backing.buffer);
                    assert.notEqual(message.commit.descriptors.buffer, desc.buffer);
                    backing.fill(25, 7, 7 + length);
                    Atomics.store(output, 1, 1);
                } else {
                    request.readback.payload.fill(28);
                }
                const result = new Int32Array(request.response, 0, 2);
                result[1] = 0;
                Atomics.store(result, 0, ProbeStatus.Complete);
                Atomics.store(output, 0, 2);
                Atomics.notify(output, 0);
                return;
            }
            request = structuredClone(message);
            assert.equal(request.response.byteLength, GlesPayloadOffset);
            assert.equal(request.readback.control.byteLength, ReadbackControlWords * 4);
            assert.equal(request.readback.payload.byteOffset, 12);
            assert.equal(request.readback.payload.length, length);
            assert.notEqual(request.readback.payload.buffer, payload.buffer);
            assert.equal(message.readback.backing, undefined);
            assert.equal(message.readback.descriptors, undefined);
        }
        terminate() {}
    };
    try {
        assert.equal(await prepareAngleWebGpuProbe(), true);
        const submit = () => submitAngleReadback(GlesOp.GlReadPixels, 1, 2, 3, args, payload, irq);
        const token = submit();
        assert.ok(token > 0);
        assert.equal(decideAngleReadback(token, backing, desc), -22);
        assert.equal(pollAngleReadback(token), -2147483648);
        await new Promise(resolve => setTimeout(resolve, 1));
        assert.equal(decisions, 0);
        const control = new Int32Array(request.readback.control);
        Atomics.store(control, 0, 1);
        Atomics.notify(control, 0);
        assert.equal(pollAngleReadback(token), 1);
        assert.equal(decideAngleReadback(token, backing, Uint32Array.of(100, length)), -22);
        assert.equal(decideAngleReadback(token, backing, desc), 0);
        const direct = new Int32Array(1);
        assert.equal(pollAngleReadback(token), 2);
        assert.equal(finishAngleReadback(token, direct), 0);
        assert.equal(direct[0], 1);
        assert.ok(payload.every(x => x === 11));
        assert.ok(backing.subarray(7, 7 + length).every(x => x === 25));
        assert.ok(backing.subarray(0, 7).every(x => x === 19));
        assert.equal(decideAngleReadback(token, backing, desc), -22);
        const fallback = submit();
        Atomics.store(new Int32Array(request.readback.control), 0, ReadbackState.SeedFallback);
        assert.equal(pollAngleReadback(fallback), ReadbackState.SeedFallback);
        assert.equal(decideAngleReadback(fallback, backing, desc), -22);
        payload.fill(23);
        assert.equal(decideAngleReadback(fallback), 0);
        assert.equal(pollAngleReadback(fallback), ReadbackState.Ready);
        assert.equal(decideAngleReadback(fallback), 0);
        assert.equal(finishAngleReadback(fallback, direct), 0);
        assert.equal(direct[0], 0);
        assert.ok(payload.every(x => x === 28));
        assert.ok(scratch.subarray(0, 12).every(x => x === 13));
        assert.ok(scratch.subarray(12 + length).every(x => x === 13));
        assert.equal(decisions, 3);
    } finally {
        delete globalThis.self;
        delete globalThis.Worker;
    }
});

test('read-only native map delivers output without reading the native mapping shadow', async () => {
    const length = 256 * 1024, payload = new Uint8Array(length);
    const args = Uint32Array.of(GL.GL_ARRAY_BUFFER, 0, length, GL.GL_MAP_READ_BIT, 0, 0, 0, 0, 0, 0, 0);
    const commands = { [GlesOp.GlMapBufferRange]: ['glMapBufferRange', 'iiii'] };
    const angle = {
        HEAPU8: new Uint8Array(length + 16),
        _GL_MapBufferRange() {
            const slot = angle.podishReadPixelsOutput;
            if (slot) {
                assert.equal(slot.kind, 'buffer');
                slot.attempted = true;
                slot.deliver(slot, new Uint8Array(length).fill(6), length, 1, length, false, null);
            } else angle.HEAPU8.fill(8, 8, 8 + length);
            return 8;
        }
    };
    assert.equal(await invokeGles(angle, commands, GlesOp.GlMapBufferRange, args, payload), 8);
    assert.ok(payload.every(v => v === 6));
    assert.equal(angle.podishReadPixelsOutput, undefined);
    args[3] |= GL.GL_MAP_WRITE_BIT;
    assert.equal(await invokeGles(angle, commands, GlesOp.GlMapBufferRange, args, payload), 8);
    assert.ok(payload.every(v => v === 8));
});
