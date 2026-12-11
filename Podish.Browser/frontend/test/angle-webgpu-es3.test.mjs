import assert from 'node:assert/strict';
import { pathToFileURL, fileURLToPath } from 'node:url';
import { join, resolve } from 'node:path';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { execFileSync } from 'node:child_process';
import { invokeGles } from '../public/angle-webgpu-gles.mjs';

// Default Node discovery verifies the current generator. Supplying a
// manifest explicitly permits the same test against archived RED modules.
const repo = fileURLToPath(new URL('../../../', import.meta.url));
const scratch = process.argv[2] ? null : await mkdtemp(join(tmpdir(), 'podish-es3-manifest-'));
let commands;
try {
    const manifest = process.argv[2] ? resolve(process.argv[2]) : join(scratch, 'gles-commands.mjs');
    if (scratch) execFileSync(process.env.PYTHON ?? 'python3', [
        join(repo, 'android/angle-webgpu/gles-exports.py'),
        join(repo, 'graphics/guest/include/GLES3/gl3.h'), manifest,
    ], { stdio: ['ignore','ignore','inherit'] });
    ({ default: commands } = await import(pathToFileURL(manifest)));
} finally {
    if (scratch) await rm(scratch, {recursive:true, force:true});
}
const required = [
    [85,'glCompressedTexImage2D'],[86,'glCompressedTexSubImage2D'],
    [211,'glCompressedTexImage3D'],[212,'glCompressedTexSubImage3D'],
    [120,'glGetAttachedShaders'],[125,'glGetFloatv'],[208,'glTexImage3D'],[209,'glTexSubImage3D'],
    [213,'glGenQueries'],[214,'glDeleteQueries'],[222,'glDrawBuffers'],[238,'glGetIntegeri_v'],[241,'glBindBufferRange'],[242,'glBindBufferBase'],
    [262,'glClearBufferiv'],[263,'glClearBufferuiv'],[264,'glClearBufferfv'],[265,'glClearBufferfi'],
    [268,'glGetUniformIndices'],[269,'glGetActiveUniformsiv'],[270,'glGetUniformBlockIndex'],
    [271,'glGetActiveUniformBlockiv'],[272,'glGetActiveUniformBlockName'],[273,'glUniformBlockBinding'],
    [276,'glFenceSync'],[277,'glIsSync'],[278,'glDeleteSync'],[279,'glClientWaitSync'],[280,'glWaitSync'],
    [281,'glGetInteger64v'],[282,'glGetSynciv'],[283,'glGetInteger64i_v'],[284,'glGetBufferParameteri64v'],
    [305,'glInvalidateFramebuffer'],[306,'glInvalidateSubFramebuffer'],
];
let missing=0;
for (const [op,name] of required) {
    if (commands[op]?.[0]!==name) {
        console.error('MISSING',op,name);missing++;
    }
}
assert.equal(missing,0,'ES3 manifest missing entries');
for (const op of [218,219,243,302,303]) assert.equal(commands[op],undefined,
    'entry requires a non-stub ANGLE backend implementation');

const heap = new Uint8Array(8192);
const view = new DataView(heap.buffer);
let frees=0;
const native = {
    HEAPU8: heap,
    _malloc: size => { assert.ok(size>0 && size<=4096); return 1024; },
    _free: at => { assert.equal(at,1024); frees++; },
    UTF8ToString: at => new TextDecoder().decode(heap.subarray(at,heap.indexOf(0,at))),
    _GL_GetAttachedShaders(program,maxCount,count,out) {
        assert.equal(program,2);assert.equal(maxCount,3);
        view.setInt32(count,2,true);
        view.setUint32(out,11,true);view.setUint32(out+4,14,true);
    },
    _GL_GetUniformBlockIndex(program, name) {
        assert.equal(program,2);assert.equal(native.UTF8ToString(name),'Scene');
        return 0xffffffff;
    },
    _GL_GetUniformIndices(program,count,names,out) {
        assert.equal(program,2);assert.equal(count,2);
        assert.deepEqual([native.UTF8ToString(view.getUint32(names,true)),native.UTF8ToString(view.getUint32(names+4,true))],['a','long']);
        view.setUint32(out,3,true);view.setUint32(out+4,0xffffffff,true);
    },
    _GL_GetActiveUniformsiv(program,count,indices,pname,out) {
        assert.equal(program,2);assert.equal(count,2);assert.equal(pname,0x8a3b);
        assert.deepEqual([view.getUint32(indices,true),view.getUint32(indices+4,true)],[4,18]);
        view.setInt32(out,16,true);view.setInt32(out+4,32,true);
    },
    _GL_GetActiveUniformBlockiv(program,index,pname,out) {
        assert.equal(program,2);assert.equal(index,1);assert.equal(pname,0x8a43);
        view.setInt32(out,4,true);view.setInt32(out+4,18,true);
    },
    _GL_GetActiveUniformBlockName(program,index,size,length,name) {
        assert.deepEqual([program,index,size],[2,1,8]);
        view.setInt32(length,5,true);heap.set(new TextEncoder().encode('Scene\0'),name);
    },
    _GL_TexImage3D(...args) {
        assert.deepEqual(args.slice(0,-1),[0x806f,0,0x8058,1,1,1,0,0x1908,0x1401]);
        assert.deepEqual([...heap.slice(args.at(-1),args.at(-1)+4)],[1,2,3,4]);
    },
    _GL_TexSubImage3D(...args) {
        assert.deepEqual(args.slice(0,-1),[0x806f,0,1,2,3,1,1,1,0x1908,0x1401]);
        assert.deepEqual([...heap.slice(args.at(-1),args.at(-1)+4)],[1,2,3,4]);
    },
    _GL_GenQueries(count,at) {
        assert.equal(count,2);
        view.setUint32(at,10,true);view.setUint32(at+4,20,true);
    },
    _GL_DeleteQueries(count,at) {
        assert.equal(count,2);
        assert.deepEqual([view.getUint32(at,true),view.getUint32(at+4,true)],[10,20]);
    },
    _GL_DrawBuffers(count,at) {
        assert.equal(count,2);
        assert.deepEqual([view.getUint32(at,true),view.getUint32(at+4,true)],[0x8ce0,0x8ce1]);
    },
    _GL_ClearBufferfv(buffer,draw,at) {
        assert.deepEqual([buffer,draw],[0x1800,1]);
        assert.deepEqual([...new Float32Array(heap.buffer,at,4)],[0.25,0.5,0.75,1]);
    },
    _GL_InvalidateSubFramebuffer(target,count,at,...rect) {
        assert.deepEqual([target,count,...rect],[0x8d40,1,1,2,3,4]);
        assert.equal(view.getUint32(at,true),0x8ce0);
    },
};
const ints=(...x)=>new Uint8Array(Uint32Array.from(x).buffer);
const words=x=>[...new Uint32Array(x.buffer,x.byteOffset,x.byteLength/4)];
const utf8=x=>new TextEncoder().encode(x);
const call = (op, args, payload = new Uint8Array(0), syncs) => {
    const words = Uint32Array.from([...args,...Array(11-args.length).fill(0)]);
    return invokeGles(native,commands,op,words,payload,syncs);
};
const attached=ints(0,0,0,0x12345678);
await call(120,[2,3],attached);
assert.deepEqual(words(attached),[2,11,14,0x12345678]);
assert.equal((await call(270,[2],utf8('Scene\0')))>>>0,0xffffffff);
const names=new Uint8Array(23);
names.set(ints(0,0,16,18));names.set(utf8('a\0long\0'),16);
assert.equal(await call(268,[2,2],names),0);
assert.deepEqual(words(names.slice(0,8)),[3,0xffffffff]);
const offsets=ints(4,18,0,0);
await call(269,[2,2,0,0x8a3b],offsets);
assert.deepEqual(words(offsets),[4,18,16,32]);
const indices=ints(0,0);
await call(271,[2,1,0x8a43],indices);
assert.deepEqual(words(indices),[4,18]);
const name=new Uint8Array(12);
await call(272,[2,1,8],name);
assert.equal(words(name.slice(0,4))[0],5);
assert.equal(new TextDecoder().decode(name.subarray(4,9)),'Scene');
await call(208,[0x806f,0,0x8058,1,1,1,0,0x1908,0x1401],Uint8Array.of(1,2,3,4));
await call(209,[0x806f,0,1,2,3,1,1,1,0x1908,0x1401],Uint8Array.of(1,2,3,4));
await call(222,[2],ints(0x8ce0,0x8ce1));
await call(264,[0x1800,1],new Uint8Array(Float32Array.from([0.25,0.5,0.75,1]).buffer));
await call(306,[0x8d40,1,0,1,2,3,4],ints(0x8ce0));
const queries=ints(0,0);
await call(213,[2],queries);
assert.deepEqual(words(queries),[10,20]);
await call(214,[2],queries);
assert.equal(frees,13);
console.log('PASS: ES3 manifest and reflection/array/3D/clear/invalidation payloads');
const compressedCases = [
    [85,[0xde1,0,0x93b0,4,4,0,16]],
    [86,[0xde1,0,0,0,4,4,0x93b0,16]],
    [211,[0x8c1a,0,0x93b0,4,4,1,0,16]],
    [212,[0x8c1a,0,0,0,0,4,4,1,0x93b0,16]],
];
for (const [op, scalars] of compressedCases) {
    const input = Uint8Array.from({length:16},(_,i)=>i+1);
    const original = input.slice();
    let pointer;
    native['_GL_'+commands[op][0].slice(2)] = (...args) => {
        assert.deepEqual(args.slice(0,-1),scalars);
        pointer=args.at(-1);
        if(pointer===1024){
            assert.deepEqual(heap.slice(pointer,pointer+16),original);
            heap.fill(0,pointer,pointer+16); // must not copy back const input
        }
    };
    assert.equal(await call(op,[...scalars,0],input),0);
    assert.equal(pointer,1024);
    assert.deepEqual(input,original);
    assert.equal(await call(op,[...scalars,3]),0); // PBO byte offset
    assert.equal(pointer,3);
    assert.equal(await call(op,[...scalars,0]),0); // null/zero offset
    assert.equal(pointer,0);
}
console.log('PASS: ASTC CPU payload, PBO offset and null-pointer routing');


const { GlesSyncGroup } = await import('../public/angle-webgpu-gles.mjs');
let resolveWork, rejectWork, flushes=0;
const queue = { onSubmittedWorkDone: () => new Promise((resolve,reject) => {resolveWork=resolve;rejectWork=reject;}) };
const group = new GlesSyncGroup(queue);
const valid=new Set();
let lastTimeout;
Object.assign(native,{
    _GL_FenceSync(condition,flags) {
        if(condition!==0x9117 || flags!==0) return 0;
        valid.add(9);return 9;
    },
    _GL_Flush() {flushes++;},
    _GL_IsSync(sync) {return Number(valid.has(sync));},
    _GL_DeleteSync(sync) {valid.delete(sync);},
    _GL_ClientWaitSync(sync,flags,timeout) {
        lastTimeout=timeout;
        return valid.has(sync)&&flags<=1?0x911a:0x911d; // pinned ANGLE stub always claims done
    },
    _GL_WaitSync(sync,flags,timeout) {
        assert.ok(valid.has(sync));
        assert.equal(flags,0);assert.equal(timeout,0xffffffffffffffffn);
    },
    _GL_GetSynciv(sync,pname,count,length,values) {
        assert.equal(pname,0x9114);
        if(valid.has(sync)&&count) {
            view.setInt32(length,1,true);view.setInt32(values,0x9119,true);
        }
    },
});
const first = await call(276,[0x9117,0],new Uint8Array(0),group);
assert.equal(first,1);
assert.equal(flushes,1,'fence flushes actual GPU commands');
const status=new Uint8Array(8);
await call(282,[first,0x9114,1],status,group);
assert.deepEqual(words(status),[1,0x9118],'pending status does not trust ANGLE stub');
assert.equal(await call(279,[first,0,0,0],new Uint8Array(0),group),0x911b);
assert.equal(lastTimeout,0n);
assert.equal(await call(279,[first,0,1000000,0],new Uint8Array(0),group),0x911b,'real finite timeout');
assert.equal(await call(279,[first,2,0,0],new Uint8Array(0),group),0x911d,'preserve native validation');
const waited=call(279,[first,1,0x12345678,0x1],new Uint8Array(0),group);
setTimeout(resolveWork,1);
assert.equal(await waited,0x911c);
assert.equal(lastTimeout,0x112345678n,'full 64-bit timeout transported');
assert.equal(flushes,2,'client wait flush flag honored');
await call(282,[first,0x9114,1],status,group);
assert.deepEqual(words(status),[1,0x9119]);
assert.equal(await call(279,[first,0,0,0],new Uint8Array(0),group),0x911a);
await call(280,[first,0,0xffffffff,0xffffffff],new Uint8Array(0),group);
await call(278,[first],new Uint8Array(0),group);
assert.equal(await call(277,[first],new Uint8Array(0),group),0);
const second = await call(276,[0x9117,0],new Uint8Array(0),group);
assert.equal(second,2);
rejectWork(new Error('device lost'));
await Promise.resolve();
assert.equal(await call(279,[second,0,0,0],new Uint8Array(0),group),0x911d,'rejected queue never signals success');
await call(278,[second],new Uint8Array(0),group);
// Native Wasm handles can use all 32 bits; the worker's signed reply and
// guest token are never the raw handle.
native._GL_FenceSync = () => { valid.add(0xfffffffe);return -2; };
const high=await call(276,[0x9117,0],new Uint8Array(0),group);
assert.equal(high,3);
assert.equal(await call(277,[high],new Uint8Array(0),group),1);
await call(278,[high],new Uint8Array(0),group);
assert.equal(valid.has(0xfffffffe),false);
resolveWork();
console.log('PASS: actual queue-backed sync wait/status/delete and 64-bit timeout');
// Verify GL_OES_texture_npot is passed through to guest GL_EXTENSIONS queries.
const extBytes = new TextEncoder().encode('GL_OES_rgb8_rgba8 GL_OES_texture_npot GL_UNSUPPORTED_FOO\0');
heap.set(extBytes, 2048);
native._GL_GetString = name => (name === 0x1f03 ? 2048 : 0);
const extOut = new Uint8Array(128);
assert.equal(await call(135, [0x1f03], extOut), 0);
const advertised = new TextDecoder().decode(extOut.subarray(0, extOut.indexOf(0)));
assert.equal(advertised, 'GL_OES_rgb8_rgba8 GL_OES_texture_npot');
console.log('PASS: GL_OES_texture_npot exposed in guest GL_EXTENSIONS');
