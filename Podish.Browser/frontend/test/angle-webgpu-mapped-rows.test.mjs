import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';
import { test } from 'node:test';

const librarySource = fs.readFileSync(new URL('../../../android/angle-webgpu/mapped-rows-library.js', import.meta.url), 'utf8');
const rowBytes = 2160 * 4, rows = 3, pitch = 8704, allocationSize = rows * pitch;
const source = 17, pointer = 1;
const usage = { COPY_SRC: 4, COPY_DST: 8 };

function makeFixture() {
    const heap = new Uint8Array(source + rowBytes * rows + 7);
    for (let i = 0; i < rowBytes * rows; ++i)
        heap[source + i] = (i % 253) + 1;
    class MockBuffer {
        constructor() {
            this.mapState = 'mapped';
            this.usage = usage.COPY_SRC | usage.COPY_DST;
            this.size = allocationSize;
            this.mapped = new ArrayBuffer(allocationSize);
            new Uint8Array(this.mapped).fill(0xa5);
            this.calls = 0;
        }
        getMappedRange(offset, size) {
            assert.equal(offset, 0);
            assert.equal(size, allocationSize);
            this.calls++;
            return this.mapped;
        }
    }
    const buffer = new MockBuffer();
    const callbacks = { [pointer]: [] };
    const library = {};
    const context = vm.createContext({
        LibraryManager: { library },
        mergeInto: Object.assign,
        HEAPU8: heap,
        ArrayBuffer,
        GPUBuffer: MockBuffer,
        GPUBufferUsage: usage,
        WebGPU: { getJsObject: id => id === pointer ? buffer : undefined, Internals: { bufferOnUnmaps: callbacks } },
    });
    vm.runInContext(librarySource, context);
    const invoke = (args = [pointer, source, rowBytes, rows, pitch, allocationSize]) => library.podish_write_mapped_rows(...args);
    return { heap, buffer, callbacks, context, invoke };
}

test('one mapped range receives tight RGBA8 rows in order, with zero destination padding', () => {
    const { heap, buffer, callbacks, invoke } = makeFixture();
    const original = heap.slice();
    assert.equal(invoke(), 1);
    assert.equal(buffer.calls, 1);
    const dst = new Uint8Array(buffer.mapped);
    for (let row = 0; row < rows; ++row) {
        assert.deepEqual(dst.subarray(row * pitch, row * pitch + rowBytes),
            heap.subarray(source + row * rowBytes, source + (row + 1) * rowBytes));
        assert.ok(dst.subarray(row * pitch + rowBytes, (row + 1) * pitch).every(byte => byte === 0));
    }
    assert.deepEqual(heap, original);
    assert.deepEqual(callbacks[pointer], [], 'no Emdawn shadow copy-back callbacks');
});

test('unsupported interface leaves the mapped buffer untouched for the original fallback', () => {
    const { context, buffer, invoke } = makeFixture();
    context.GPUBuffer = undefined;
    assert.equal(invoke(), 0);
    assert.equal(buffer.calls, 0);
    assert.ok(new Uint8Array(buffer.mapped).every(byte => byte === 0xa5));
});

test('invalid lengths, span, mapping state and staging ownership are rejected before mapping', () => {
    const args = [pointer, source, rowBytes, rows, pitch, allocationSize];
    // Tight/padded layout mismatches and lengths outside the bounded source.
    for (const [index, value] of [
        [0, 0], [1, 0], [1, source + 8], [2, 0], [2, rowBytes - 1],
        [3, 0], [3, 0x7fffffff], [4, rowBytes], [4, pitch + 256],
        [5, allocationSize - 4], [5, 64 * 1024 * 1024 + 1],
    ]) {
        const { buffer, invoke } = makeFixture();
        const invalid = args.slice();
        invalid[index] = value;
        assert.equal(invoke(invalid), -1);
        assert.equal(buffer.calls, 0);
    }
    for (const change of [
        f => { f.buffer.mapState = 'unmapped'; },
        f => { f.buffer.size += 4; },
        f => { f.buffer.usage = usage.COPY_SRC; },
        f => { f.callbacks[pointer].push(() => {}); },
        f => { delete f.callbacks[pointer]; },
        f => { f.context.WebGPU.getJsObject = () => null; },
    ]) {
        const fixture = makeFixture();
        change(fixture);
        assert.equal(fixture.invoke(), -1);
        assert.equal(fixture.buffer.calls, 0);
    }
});

test('mapping failure or partial copy failure returns failure, never fallback', () => {
    {
        const { buffer, invoke } = makeFixture();
        buffer.getMappedRange = () => { ++buffer.calls; throw new RangeError('controlled map failure'); };
        assert.equal(invoke(), -1);
        assert.equal(buffer.calls, 1);
    }
    {
        const { buffer, invoke } = makeFixture();
        buffer.getMappedRange = () => { ++buffer.calls; return new ArrayBuffer(4); };
        assert.equal(invoke(), -1);
        assert.equal(buffer.calls, 1);
    }
    {
        const { context, buffer, invoke } = makeFixture();
        let copies = 0;
        context.Uint8Array = class extends Uint8Array {
            set(bytes, offset) {
                if (++copies === 2)
                    throw new RangeError('controlled copy failure');
                super.set(bytes, offset);
            }
        };
        assert.equal(invoke(), -1);
        assert.equal(buffer.calls, 1);
        assert.equal(copies, 2);
    }
});
