import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';
import { test } from 'node:test';
import { invokeGles } from '../public/angle-webgpu-gles.mjs';
import { GlesOp, GlToken as GL } from '../public/gles-contract.mjs';

const commands = {
    [GlesOp.GlTexImage2D]: ['glTexImage2D', 'iiiiiiiip'],
    [GlesOp.GlTexSubImage2D]: ['glTexSubImage2D', 'iiiiiiiip'],
};
const usage = { COPY_SRC: 4, COPY_DST: 8 };
const pixels = new Uint8Array(new SharedArrayBuffer(64 * 64 * 4));
pixels.fill(23);
const imageArgs = Uint32Array.of(GL.GL_TEXTURE_2D, 0, GL.GL_RGBA, 64, 64, 0,
    GL.GL_RGBA, GL.GL_UNSIGNED_BYTE, 0, 0, 0);
const subArgs = Uint32Array.of(GL.GL_TEXTURE_2D, 0, 3, 5, 64, 64,
    GL.GL_RGBA, GL.GL_UNSIGNED_BYTE, 0, 0, 0);

test('external invocation does not allocate an ANGLE payload; fallback is untouched and scoped', async () => {
    const prevBuffer = globalThis.GPUBuffer, prevUsage = globalThis.GPUBufferUsage;
    globalThis.GPUBuffer = class {};
    globalThis.GPUBufferUsage = usage;
    let allocs = 0, frees = 0, privateCalls = 0, normalCalls = 0;
    let action = 'complete';
    const angle = {
        HEAPU8: new Uint8Array(pixels.length + 16),
        _malloc(length) { assert.equal(length, pixels.length); ++allocs; return 8; },
        _free(ptr) { assert.equal(ptr, 8); ++frees; },
        _GL_TexImage2D(...args) {
            ++normalCalls;
            assert.equal(args[8], 8);
            assert.deepEqual(angle.HEAPU8.subarray(8, 8 + pixels.length), pixels);
        },
        _podish_angle_webgpu_upload_2d(...args) {
            const source = angle.podishExternalUpload;
            ++privateCalls;
            assert.equal(source.payload, pixels);
            assert.equal(source.token, args[11]);
            assert.equal(args[12], pixels.length);
            assert.equal(source.claimed, false);
            if (args[0] === 1) assert.deepEqual(args.slice(3, 9), [0, 3, 5, 64, 64, 0]);
            else assert.deepEqual(args.slice(3, 9), [GL.GL_RGBA, 0, 0, 64, 64, 0]);
            if (action === 'complete') source.claimed = true;
            if (action === 'consumed-fallback') { source.claimed = true; return 0; }
            if (action === 'throw') throw new Error('controlled failure');
            return action === 'fallback' ? 0 : 1;
        },
    };
    const call = (op = GlesOp.GlTexImage2D, args = imageArgs, bytes = pixels) =>
        invokeGles(angle, commands, op, args, bytes);
    try {
        assert.equal(await call(), 0);
        assert.equal(await call(GlesOp.GlTexSubImage2D, subArgs), 0);
        assert.deepEqual([allocs, frees, privateCalls], [0, 0, 2]);
        assert.equal(angle.podishExternalUpload, undefined);
        // A handled GL validation error need not claim bytes; never retry.
        action = 'validation-error';
        assert.equal(await call(), 0);
        assert.equal(allocs, 0);
        action = 'fallback';
        assert.equal(await call(), 0);
        assert.deepEqual([allocs, frees, normalCalls], [1, 1, 1]);
        assert.equal(angle.podishExternalUpload, undefined);
        action = 'consumed-fallback';
        assert.equal(await call(), -5);
        assert.equal(allocs, 1);
        action = 'throw';
        await assert.rejects(call(), /controlled failure/);
        assert.equal(angle.podishExternalUpload, undefined);
        const pending = { token: 99 };
        angle.podishExternalUpload = pending;
        assert.equal(await call(), -5);
        assert.equal(angle.podishExternalUpload, pending);
        delete angle.podishExternalUpload;
        // The normal path remains for non-SAB and PBO commands.
        let previousCalls = privateCalls;
        assert.equal(await call(GlesOp.GlTexImage2D, imageArgs, pixels.slice()), 0);
        const pbo = imageArgs.slice(); pbo[10] = 1;
        assert.equal(await call(GlesOp.GlTexImage2D, pbo), 0);
        assert.equal(privateCalls, previousCalls);
    } finally {
        if (prevBuffer === undefined) delete globalThis.GPUBuffer; else globalThis.GPUBuffer = prevBuffer;
        if (prevUsage === undefined) delete globalThis.GPUBufferUsage; else globalThis.GPUBufferUsage = prevUsage;
    }
});

const librarySource = fs.readFileSync(new URL('../../../android/angle-webgpu/external-upload-library.js', import.meta.url), 'utf8');
function mappedFixture(rowBytes, rows) {
    const pitch = Math.ceil(rowBytes / 256) * 256, length = rowBytes * rows, allocation = pitch * rows;
    const payload = new Uint8Array(new SharedArrayBuffer(length + 16), 8, length);
    for (let i = 0; i < length; ++i) payload[i] = (i % 251) + 1;
    class Buffer {
        constructor() {
            this.size = allocation; this.usage = usage.COPY_SRC | usage.COPY_DST; this.mapState = 'mapped';
            this.range = new ArrayBuffer(allocation); this.calls = 0;
            new Uint8Array(this.range).fill(0xa5);
        }
        getMappedRange(offset, size) {
            assert.deepEqual([offset, size], [0, allocation]);
            ++this.calls; return this.range;
        }
    }
    const buffer = new Buffer(), library = {}, callbacks = { 4: [] };
    const source = { token: 7, payload, claimed: false };
    const context = vm.createContext({
        LibraryManager: { library }, mergeInto: Object.assign, Module: { podishExternalUpload: source },
        WebGPU: { getJsObject: id => id === 4 ? buffer : undefined, Internals: { bufferOnUnmaps: callbacks } },
        GPUBuffer: Buffer, GPUBufferUsage: usage, ArrayBuffer, SharedArrayBuffer, Uint8Array,
    });
    vm.runInContext(librarySource, context);
    const invoke = (args = [4, 7, length, rowBytes, rows, pitch, allocation]) =>
        library.podish_write_external_upload(...args);
    return { payload, buffer, source, context, callbacks, invoke, rowBytes, rows, pitch, allocation, length };
}

test('external source mapped exactly once, aligned and pitched, without shadow or ANGLE heap', () => {
    for (const [bytes, rows] of [[256, 16], [8640, 3]]) {
        const f = mappedFixture(bytes, rows);
        const original = f.payload.slice();
        assert.equal(f.invoke(), 1);
        assert.equal(f.source.claimed, true);
        assert.equal(f.buffer.calls, 1);
        assert.deepEqual(f.callbacks[4], []);
        const target = new Uint8Array(f.buffer.range);
        for (let row = 0; row < f.rows; ++row) {
            assert.deepEqual(target.subarray(row * f.pitch, row * f.pitch + f.rowBytes),
                f.payload.subarray(row * f.rowBytes, (row + 1) * f.rowBytes));
            assert.ok(target.subarray(row * f.pitch + f.rowBytes, (row + 1) * f.pitch).every(b => b === 0));
        }
        assert.deepEqual(f.payload, original);
        assert.equal(f.invoke(), -1, 'source cannot be reused');
        assert.equal(f.buffer.calls, 1);
    }
});

test('invalid external source or mapped staging fails without misleading success', () => {
    for (const change of [
        f => { f.source.token = 8; },
        f => { f.source.payload = f.payload.slice(); },
        f => { f.context.Module.podishExternalUpload = undefined; },
        f => { f.buffer.mapState = 'unmapped'; },
        f => { f.buffer.size += 4; },
        f => { f.callbacks[4].push(() => {}); },
    ]) {
        const f = mappedFixture(8640, 3);
        change(f);
        assert.equal(f.invoke(), -1);
        assert.equal(f.buffer.calls, 0);
    }
    const f = mappedFixture(8640, 3);
    assert.equal(f.invoke([4, 7, f.length, f.rowBytes, f.rows, f.pitch + 256, f.allocation]), -1);
    assert.equal(f.buffer.calls, 0);
    f.buffer.getMappedRange = () => { ++f.buffer.calls; throw new RangeError('controlled map failure'); };
    assert.equal(f.invoke(), -1);
    assert.equal(f.source.claimed, true);
    assert.equal(f.buffer.calls, 1);
});

test('resident scatter spans disjoint backing chunks and padded rows', () => {
    for (const [bytes, rows] of [[256, 16], [8640, 3]]) {
        const f = mappedFixture(bytes, rows);
        const backing = new SharedArrayBuffer(f.length + 32);
        const first = new Uint8Array(backing, 7, 513);
        const second = new Uint8Array(backing, 535, f.length - 513);
        first.set(f.payload.subarray(0, 513));
        second.set(f.payload.subarray(513));
        delete f.source.payload;
        f.source.segments = [first, second];
        assert.equal(f.invoke(), 1);
        assert.equal(f.buffer.calls, 1);
        const target = new Uint8Array(f.buffer.range);
        for (let row=0; row<rows; row++) {
            assert.deepEqual(target.subarray(row*f.pitch, row*f.pitch+bytes),
                f.payload.subarray(row*bytes, (row+1)*bytes));
            assert.ok(target.subarray(row*f.pitch+bytes, (row+1)*f.pitch).every(b=>b===0));
        }
        assert.equal(f.invoke(), -1);
    }
});

test('external buffer consumes a mapped range or aligned queue segments, never retries a claimed source', () => {
    const length = 256 * 1024, backing = new SharedArrayBuffer(length + 64);
    const first = new Uint8Array(backing,8,length/2), second = new Uint8Array(backing,length/2+32,length/2);
    first.fill(31); second.fill(73);
    class Buffer {
        constructor() {
            this.size = length+16; this.usage = usage.COPY_DST; this.mapState = 'mapped';
            this.bytes = new Uint8Array(this.size);
        }
        getMappedRange(offset,size) { assert.deepEqual([offset,size],[8,length]); return this.range; }
    }
    class Queue {
        calls = 0;
        writeBuffer(buffer,offset,segment,start,size) {
            this.calls++; assert.equal(start,0); assert.equal(size,segment.length);
            buffer.bytes.set(segment,offset);
        }
    }
    const buffer = new Buffer(), queue = new Queue(), library = {}, callbacks = {4:[]};
    buffer.range = new ArrayBuffer(length);
    const source = {token:7,segments:[first,second],claimed:false};
    const context = vm.createContext({
        LibraryManager:{library}, mergeInto:Object.assign, Module:{podishExternalBufferUpload:source},
        WebGPU:{getJsObject:id=>id===4?buffer:id===5?queue:undefined,Internals:{bufferOnUnmaps:callbacks}},
        GPUBuffer:Buffer,GPUQueue:Queue,GPUBufferUsage:usage,ArrayBuffer,SharedArrayBuffer,Uint8Array
    });
    vm.runInContext(librarySource,context);
    const invoke = (q=0) => library.podish_write_external_buffer(4,q,7,8,length,buffer.size);
    assert.equal(invoke(),1);
    assert.equal(source.claimed,true);
    assert.equal(source.route,'mapped');
    assert.deepEqual(new Uint8Array(buffer.range).subarray(0,length/2),first);
    assert.deepEqual(new Uint8Array(buffer.range).subarray(length/2),second);
    assert.equal(invoke(),-1);
    source.claimed=false; buffer.mapState='unmapped';
    // Multiple spans refuse before claim even when aligned.
    assert.equal(invoke(5),0); assert.equal(queue.calls,0); assert.equal(source.claimed,false);
    const contiguous = new Uint8Array(backing,0,length);
    source.segments=[contiguous];
    assert.equal(invoke(5),1);
    assert.equal(queue.calls,1);
    assert.equal(source.route,'queue');
    assert.deepEqual(buffer.bytes.subarray(8,8+length),contiguous);
    // A scattered source may instead be consumed by the owned GPU staging map.
    source.claimed=false;
    source.segments=[new Uint8Array(backing,7,3),new Uint8Array(backing,16,length-3)];
    assert.equal(invoke(5),0);
    assert.equal(queue.calls,1);
    assert.equal(source.claimed,false);
    buffer.mapState='mapped'; buffer.usage=usage.COPY_SRC|usage.COPY_DST;
    assert.equal(invoke(),1);
    assert.equal(source.claimed,true);
    assert.equal(source.route,'staging');
});
