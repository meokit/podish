import assert from 'node:assert/strict';
import { test } from 'node:test';
import { GlesOp } from '../public/gles-contract.mjs';
import { prepareAngleWebGpuProbe, submitAngleResidentUpload, pollAngleResidentUpload,
    ProbeStatus, GlesWords, GlesPayloadOffset } from '../public/angle-webgpu-probe.mjs';
import { residentUploadSource, residentUploadWaitUs } from '../public/resident-upload-source.mjs';

test('initial wait policy is bounded and can explicitly disable sync waits', () => {
    assert.equal(residentUploadWaitUs(16384, null), 500);
    assert.equal(residentUploadWaitUs(262144, null), 500);
    assert.equal(residentUploadWaitUs(262145, null), 0);
    assert.equal(residentUploadWaitUs(64*1024*1024, null), 0);
    assert.equal(residentUploadWaitUs(16384, '0'), 0);
    assert.equal(residentUploadWaitUs(16384, '100000'), 2000);
    assert.equal(residentUploadWaitUs(16384, 'invalid'), 0);
});

test('external read sends only descriptors, settles once, and permits asynchronous progress', async () => {
    const backing = new SharedArrayBuffer(8192), heap = new Uint8Array(backing);
    heap.set([1,2,3,4], 20);
    heap.set([5,6,7,8], 100);
    const args = new Uint32Array(GlesWords), irq = new SharedArrayBuffer(8);
    const desc = Uint32Array.of(20,4,100,4);
    let posts = 0, request;
    globalThis.self = {crossOriginIsolated:true};
    globalThis.Worker = class {
        postMessage(message) {
            if (message.prepare) { this.onmessage({data:{ready:true}}); return; }
            posts++;
            request = message;
        }
        terminate() {}
    };
    try {
        assert.equal(await prepareAngleWebGpuProbe(), true);
        const submit = (descriptors=desc, length=8) => submitAngleResidentUpload(
            GlesOp.GlTexImage2D, 2, 3, 4, args, heap, descriptors, length, irq, 0);
        for (const [descriptor, length] of [
            [Uint32Array.of(8192,1),1], [Uint32Array.of(20,4,100,5),8],
            [Uint32Array.of(20,4),8], [Uint32Array.of(20,0,100,8),8],
            [Uint32Array.of(20),8], [desc,0], [desc,64*1024*1024+1],
        ]) assert.equal(submit(descriptor,length), -22);
        assert.equal(posts,0);
        const token = submit();
        assert.ok(token > 0);
        assert.equal(request.response.byteLength,GlesPayloadOffset);
        assert.equal(request.residentUpload.backing,backing);
        assert.notEqual(request.residentUpload.descriptors.buffer,desc.buffer);
        assert.deepEqual(residentUploadSource(backing,desc,8).segments.map(segment => Array.from(segment)),
            [[1,2,3,4], [5,6,7,8]]);
        assert.equal(pollAngleResidentUpload(token),-2147483648);
        assert.equal(submit(),-95);
        let other = false;
        await new Promise(resolve => setTimeout(() => {other=true;resolve();},1));
        assert.equal(other,true);
        const words = new Int32Array(request.response,0,2);
        words[1] = 0;
        Atomics.store(words,0,ProbeStatus.Complete);
        Atomics.notify(words,0);
        assert.equal(pollAngleResidentUpload(token),0);
        assert.equal(pollAngleResidentUpload(token),-2147483648);
        const next=submit();
        assert.ok(next>token);
        Atomics.store(new Int32Array(request.response,0,1),0,ProbeStatus.Failed);
        assert.equal(pollAngleResidentUpload(next),-5);
    } finally {
        delete globalThis.self;
        delete globalThis.Worker;
    }
});

test('resident buffer dispatch uses one ANGLE allocation and normal GLES entry', async () => {
    const { invokeGles } = await import('../public/angle-webgpu-gles.mjs');
    const { residentBufferUpload } = await import('../public/resident-upload-source.mjs');
    const backing = new SharedArrayBuffer(12288);
    const source = new Uint8Array(backing);
    source.fill(21, 19, 2067);
    source.fill(47, 8192, 10240);
    const resident = residentUploadSource(backing, Uint32Array.of(19,2048,8192,2048),4096);
    const expected = new Uint8Array(4096);
    expected.fill(21, 0, 2048);
    expected.fill(47, 2048);
    const args = new Uint32Array(GlesWords);
    const commands = {
        [GlesOp.GlBufferData]: ['glBufferData','iipi'],
        [GlesOp.GlBufferSubData]: ['glBufferSubData','iiip']
    };
    args[0] = 0x8892;
    args[1] = 4096;
    args[3] = 0x88e4;
    let allocs = 0, frees = 0, calls = 0;
    const angle = {
        HEAPU8: new Uint8Array(8),
        _malloc(length) {
            assert.equal(length,4096); ++allocs;
            // Simulate allocation-induced memory growth.
            this.HEAPU8 = new Uint8Array(8192); return 32;
        },
        _free(ptr) { assert.equal(ptr,32); ++frees; },
        _GL_BufferData(target,size,ptr,usage) {
            assert.deepEqual([target,size,ptr,usage],[0x8892,4096,32,0x88e4]);
            assert.deepEqual(angle.HEAPU8.subarray(32,4128),expected);
            ++calls;
        },
        _GL_BufferSubData(target,offset,size,ptr) {
            assert.deepEqual([target,offset,size,ptr],[0x8892,16,4096,32]);
            assert.deepEqual(angle.HEAPU8.subarray(32,4128),expected);
            ++calls;
        }
    };
    assert.equal(await invokeGles(angle,commands,GlesOp.GlBufferData,args,new Uint8Array(),null,resident),0);
    args[1] = 16;
    args[2] = 4096;
    assert.equal(await invokeGles(angle,commands,GlesOp.GlBufferSubData,args,new Uint8Array(),null,resident),0);
    assert.deepEqual([allocs,frees,calls],[2,2,2]);
    assert.equal(await invokeGles(angle,commands,GlesOp.GlBufferData,args,new Uint8Array(),null,resident),-22);
    assert.equal(residentBufferUpload(GlesOp.GlBufferSubData,args,16*1024*1024+1),false);
    assert.equal(await invokeGles(angle,commands,GlesOp.GlBufferSubData,args,new Uint8Array(1),null,resident),-22);
    assert.deepEqual([allocs,frees,calls],[2,2,2]);
    // Native validation/exception never replays the call; allocation retires.
    angle._GL_BufferSubData = () => { throw new Error('controlled native failure'); };
    await assert.rejects(invokeGles(angle,commands,GlesOp.GlBufferSubData,args,new Uint8Array(),null,resident));
    assert.deepEqual([allocs,frees],[3,3]);
});

test('resident texture compatibility upload copies retained segments into the ANGLE allocation', async () => {
    const { invokeGles } = await import('../public/angle-webgpu-gles.mjs');
    const shared = new Uint8Array(new SharedArrayBuffer(8192));
    shared.fill(31, 10, 1034);
    shared.fill(61, 2050, 5122);
    const resident = residentUploadSource(shared.buffer, Uint32Array.of(10, 1024, 2050, 3072), 4096);
    const args = Uint32Array.of(0x0de1, 0, 0x1908, 32, 32, 0, 0x1908, 0x1401, 0, 0, 0);
    const commands = { [GlesOp.GlTexImage2D]: ['glTexImage2D', 'iiiiiiiip'] };
    const writes = [];
    let calls = 0, frees = 0;
    const heap = new Uint8Array(8192);
    heap.set = function (source, offset) {
        writes.push([source.byteOffset, source.byteLength, offset]);
        Uint8Array.prototype.set.call(this, source, offset);
    };
    const angle = {
        HEAPU8: heap,
        _malloc(length) { assert.equal(length, 4096); return 32; },
        _free(address) { assert.equal(address, 32); ++frees; },
        _GL_TexImage2D(...values) {
            assert.equal(values[8], 32);
            assert.ok(heap.subarray(32, 1056).every(x => x === 31));
            assert.ok(heap.subarray(1056, 4128).every(x => x === 61));
            ++calls;
        },
    };
    assert.equal(await invokeGles(angle, commands, GlesOp.GlTexImage2D, args,
        new Uint8Array(), null, resident), 0);
    assert.deepEqual(writes, [[10, 1024, 32], [2050, 3072, 1056]]);
    assert.deepEqual([calls, frees], [1, 1]);
});

test('resident mapped-buffer writes use the owned range without a new allocation', async () => {
    const { invokeGles } = await import('../public/angle-webgpu-gles.mjs');
    const backing = new SharedArrayBuffer(8192);
    const data = new Uint8Array(backing);
    data.fill(19, 0, 4096);
    const resident = residentUploadSource(backing, Uint32Array.of(0,4096),4096);
    const args = new Uint32Array(GlesWords);
    const commands = {
        [GlesOp.GlUnmapBuffer]: ['glUnmapBuffer','i'],
        [GlesOp.GlFlushMappedBufferRange]: ['glFlushMappedBufferRange','iii']
    };
    args[0] = 0x88ec;
    args[9] = 8192;
    args[10] = 256;
    let calls = 0;
    const angle = {
        HEAPU8: new Uint8Array(16384),
        _malloc() { throw new Error('unexpected allocation'); },
        _GL_FlushMappedBufferRange(target,offset,size) {
            assert.deepEqual([target,offset,size],[0x88ec,4096,4096]);
            assert.equal(angle.HEAPU8[256+4096],19);
            assert.equal(angle.HEAPU8[256+4095],0);
            ++calls;
        },
        _GL_UnmapBuffer(target) {
            assert.equal(target,0x88ec);
            assert.equal(angle.HEAPU8[256],19);
            ++calls;
            return 1;
        }
    };
    args[1] = 4096; args[2] = 4096;
    assert.equal(await invokeGles(angle,commands,GlesOp.GlFlushMappedBufferRange,args,new Uint8Array(),null,resident),0);
    args[1] = 4097;
    assert.equal(await invokeGles(angle,commands,GlesOp.GlFlushMappedBufferRange,args,new Uint8Array(),null,resident),-22);
    args[9] = 4096;
    assert.equal(await invokeGles(angle,commands,GlesOp.GlUnmapBuffer,args,new Uint8Array(),null,resident),1);
    assert.equal(calls,2);
});

test('private external buffer entry claims once, and only untouched refusal stages', async () => {
    const { invokeGles } = await import('../public/angle-webgpu-gles.mjs');
    const length = 256 * 1024;
    const source = residentUploadSource(new SharedArrayBuffer(length), Uint32Array.of(0,length),length);
    const args = new Uint32Array(GlesWords);
    args[0] = 0x8892; args[1] = length; args[3] = 0x88e4;
    const commands = {
        [GlesOp.GlBufferData]: ['glBufferData','iipi'],
        [GlesOp.GlUnmapBuffer]: ['glUnmapBuffer','i']
    };
    let fallback = 0, privateCalls = 0, action = 'claim';
    const angle = {
        HEAPU8: new Uint8Array(length+8),
        _malloc() { ++fallback; return 4; }, _free() {},
        _GL_BufferData() {},
        _GL_UnmapBuffer() { return 1; },
        _podish_angle_webgpu_upload_buffer(op,target,offset,usage,token,bytes,pointer,mappingLength) {
            ++privateCalls;
            const r = this.podishExternalBufferUpload;
            assert.equal(r.token,token);
            assert.equal(r.segments,source.segments);
            assert.equal(bytes,length);
            if (op === 2) assert.deepEqual([pointer,mappingLength],[4,length]);
            if (action === 'error') return 1; // normal validation error, never retry
            if (action === 'refuse') return 0;
            r.claimed = true;
            return action === 'claimed-refuse' ? 0 : op === 2 ? 2 : 1;
        }
    };
    const invoke = (op=GlesOp.GlBufferData) => invokeGles(angle,commands,op,args,new Uint8Array(),null,source);
    assert.equal(await invoke(),0);
    assert.equal(fallback,0);
    assert.equal(angle.podishExternalBufferUpload,undefined);
    action='error'; assert.equal(await invoke(),0); assert.equal(fallback,0);
    action='refuse'; assert.equal(await invoke(),0); assert.equal(fallback,1);
    action='claimed-refuse'; assert.equal(await invoke(),-5); assert.equal(fallback,1);
    action='claim'; args[9]=length; args[10]=4;
    assert.equal(await invoke(GlesOp.GlUnmapBuffer),1);
    assert.equal(privateCalls,5);
    assert.equal(angle.podishExternalBufferUpload,undefined);
});
