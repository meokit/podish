import { BrowserGlesContract, GlToken } from './gles-contract.mjs';
export const CLIENT_INDEX_RANGE = BrowserGlesContract.ClientIndexRange;
const CLIENT_ARRAY_TAG = BrowserGlesContract.ClientArrayTag; // internal host transport only

async function clientDraw(angle, gl, values, payload) {
    const view = new DataView(payload.buffer, payload.byteOffset, payload.byteLength);
    if (payload.length < 8) return -22;
    const count = view.getUint32(0, true), indexBytes = view.getUint32(4, true);
    if (count > 32 || 8 + count * 24 + indexBytes > payload.length) return -22;
    const layouts = [];
    let offset = 8 + count * 24;
    for (let i = 0; i < count; i++) {
        const at = 8 + i * 24;
        const [index, size, type, normalized, stride, bytes] =
            Array.from({length: 6}, (_, j) => view.getUint32(at + j * 4, true));
        if (!bytes || offset + bytes > payload.length - indexBytes) return -22;
        layouts.push({index,size,type,normalized,stride,bytes,offset,address:0});
        offset += bytes;
    }
    if (offset + indexBytes !== payload.length) return -22;
    const query = angle._malloc(4);
    if (!query) return -12;
    let previous = 0, indices = 0, bound = false;
    try {
        await angle._GL_GetIntegerv(GlToken.GL_ARRAY_BUFFER_BINDING, query);
        previous = new DataView(angle.HEAPU8.buffer).getUint32(query, true);
        for (const layout of layouts) {
            layout.address = angle._malloc(layout.bytes);
            if (!layout.address) return -12;
            angle.HEAPU8.set(payload.subarray(layout.offset, layout.offset + layout.bytes), layout.address);
        }
        if (indexBytes) {
            indices = angle._malloc(indexBytes);
            if (!indices) return -12;
            angle.HEAPU8.set(payload.subarray(offset), indices);
            values[3] = indices;
        }
        // Native ANGLE consumes the staged client arrays while executing
        // its real draw. Guest addresses never become Wasm addresses.
        if (layouts.length) {
            await angle._GL_BindBuffer(GlToken.GL_ARRAY_BUFFER, 0);
            bound = true;
            for (const l of layouts)
                await angle._GL_VertexAttribPointer(l.index,l.size,l.type,l.normalized,l.stride,l.address);
            await angle._GL_BindBuffer(GlToken.GL_ARRAY_BUFFER, previous);
        }
        return await gl(...values) ?? 0;
    } finally {
        if (bound) {
            // The logical client pointer remains in the guest transport.
            // Never leave a native attribute pointing at freed Wasm memory.
            await angle._GL_BindBuffer(GlToken.GL_ARRAY_BUFFER, 0);
            for (const l of layouts)
                await angle._GL_VertexAttribPointer(l.index,l.size,l.type,l.normalized,l.stride,0);
            await angle._GL_BindBuffer(GlToken.GL_ARRAY_BUFFER, previous);
        }
        for (const l of layouts) if (l.address) angle._free(l.address);
        if (indices) angle._free(indices);
        angle._free(query);
    }
}


// The driver must only advertise extensions it can dispatch. Some clients
// reject a context if an advertised extension has an unresolved entry point.
const guestExtensions = new Set([
    'GL_EXT_EGL_image_external_wrap_modes',
    'GL_OES_EGL_image',
    'GL_OES_EGL_image_external',
    'GL_OES_EGL_image_external_essl3',
    'GL_OES_element_index_uint',
    'GL_OES_packed_depth_stencil',
    'GL_OES_required_internalformat',
    'GL_OES_rgb8_rgba8',
    'GL_OES_surfaceless_context',
    'GL_OES_texture_npot',
    'GL_KHR_texture_compression_astc_ldr',
]);

async function getGuestExtensions(angle) {
    const address = await angle._GL_GetString(GlToken.GL_EXTENSIONS);
    return address ? angle.UTF8ToString(address).split(' ').filter(name => guestExtensions.has(name)) : [];
}

// The pinned ANGLE WebGPU SyncWgpu backend validates sync IDs and flags,
// but its wait/status methods currently report completion unconditionally.
// A browser sync must represent actual WebGPU retirement. The display owns
// one such group per native shared-context group.
export class GlesSyncGroup {
    constructor(queue) {
        this.queue = queue;
        this.fences = new Map();
        this.nextToken = 1;
    }

    async create(angle, gl, values) {
        const native = (await gl(...values)) >>> 0;
        if (!native) return 0; // native validated condition and flags
        if (this.nextToken > 0x7fffffff) {
            await angle._GL_DeleteSync(native);
            return -12; // positive reply token space exhausted
        }
        try {
            // End/submit the render pass preceding the fence. Eager
            // submission is permitted by GLES; it also establishes the
            // correct ordering for server waits on this single GPU queue.
            await angle._GL_Flush();
            const state = { native, status: 0 };
            state.done = this.queue.onSubmittedWorkDone().then(
                () => { state.status = 1; },
                () => { state.status = -1; });
            const token = this.nextToken++;
            this.fences.set(token, state);
            return token;
        } catch (error) {
            await angle._GL_DeleteSync(native);
            throw error;
        }
    }

    async wait(angle, gl, values) {
        const [sync, flags, timeout] = values;
        const state = this.fences.get(sync);
        const validated = await gl(state?.native ?? 0, flags, timeout);
        if (validated === GlToken.GL_WAIT_FAILED) return validated; // GL_WAIT_FAILED
        if (!state || state.status < 0) return GlToken.GL_WAIT_FAILED;
        if (state.status > 0) return GlToken.GL_ALREADY_SIGNALED; // GL_ALREADY_SIGNALED
        if (flags & GlToken.GL_SYNC_FLUSH_COMMANDS_BIT) await angle._GL_Flush();
        if (state.status > 0) return GlToken.GL_CONDITION_SATISFIED; // GL_CONDITION_SATISFIED
        if (state.status < 0) return GlToken.GL_WAIT_FAILED;
        if (timeout === 0n) return GlToken.GL_TIMEOUT_EXPIRED; // GL_TIMEOUT_EXPIRED
        // WebGPU completion uses a Promise. Browser timers have millisecond
        // granularity; ceil to avoid reporting an early timeout. A 64-bit
        // GLES timeout larger than one JS timer chunk is split into chunks.
        let remaining = (timeout + 999999n) / 1000000n;
        while (!state.status && remaining > 0n) {
            const chunk = remaining > 2147483647n ? 2147483647n : remaining;
            let timer;
            try {
                await Promise.race([state.done, new Promise(resolve => {
                    timer = setTimeout(resolve, Number(chunk));
                })]);
            } finally { clearTimeout(timer); }
            remaining -= chunk;
        }
        return state.status < 0 ? GlToken.GL_WAIT_FAILED : state.status > 0 ? GlToken.GL_CONDITION_SATISFIED : GlToken.GL_TIMEOUT_EXPIRED;
    }

    async remove(gl, sync) {
        await gl(this.native(sync));
        this.fences.delete(sync);
        return 0;
    }

    native(sync) {
        return this.fences.get(sync)?.native ?? 0;
    }

    status(sync) {
        return this.fences.get(sync)?.status > 0 ? GlToken.GL_SIGNALED : GlToken.GL_UNSIGNALED; // SIGNALED / UNSIGNALED
    }
}

// A single opaque, host-only source for the active ANGLE call. The normal
// allocation route remains available until the private entry starts executing.
let externalUploadToken = 0;
async function tryExternalTextureUpload(angle, name, args, payload) {
    if (angle.podishExternalUpload !== undefined)
        return -5; // never nest a host source invocation
    if (typeof angle._podish_angle_webgpu_upload_2d !== 'function' ||
        typeof SharedArrayBuffer !== 'function' || !(payload.buffer instanceof SharedArrayBuffer) ||
        typeof GPUBuffer !== 'function' || typeof GPUBufferUsage !== 'object' ||
        payload.length < 4096 || payload.length > 64 * 1024 * 1024 ||
        args[10] || args[0] !== GlToken.GL_TEXTURE_2D || args[6] !== GlToken.GL_RGBA ||
        args[7] !== GlToken.GL_UNSIGNED_BYTE)
        return null;
    const sub = name === 'glTexSubImage2D';
    const width = args[sub ? 4 : 3], height = args[sub ? 5 : 4];
    if (!width || !height || width > 0x7fffffff || height > 0x7fffffff ||
        width * height * 4 !== payload.length)
        return null;
    if (!sub && args[2] !== GlToken.GL_RGBA && args[2] !== GlToken.GL_RGBA8)
        return null;

    externalUploadToken = (externalUploadToken + 1) >>> 0 || 1;
    const source = { token: externalUploadToken, payload, claimed: false };
    angle.podishExternalUpload = source;
    try {
        const status = await angle._podish_angle_webgpu_upload_2d(sub ? 1 : 0, args[0], args[1],
            sub ? 0 : args[2], sub ? args[2] : 0, sub ? args[3] : 0, width, height,
            sub ? 0 : args[5], args[6], args[7], source.token, payload.length);
        // An executed call (including a GL validation error) must not repeat.
        if (status === 1)
            return 0;
        if (status === 0 && !source.claimed)
            return null;
        return -5;
    } finally {
        delete angle.podishExternalUpload;
    }
}

// The guest transport keeps addresses in the emulator. Only the staged payload
// has an address in the ANGLE Wasm module.
export async function invokeGles(angle, commands, op, args, payload, syncGroup = null) {
    if (op === CLIENT_INDEX_RANGE) {
        if (payload.length !== 4 || typeof angle._podish_angle_webgpu_index_range !== 'function') return -38;
        const address = angle._malloc(4);
        if (!address) return -12;
        try {
            const result = await angle._podish_angle_webgpu_index_range(args[0], args[1], args[2], address);
            if (result === 0) payload.set(angle.HEAPU8.subarray(address, address + 4));
            return result;
        } finally { angle._free(address); }
    }
    const command = commands[op];
    if (!command)
        return -38; // ENOSYS
    const [name, signature] = command;
    const gl = angle[`_GL_${name.slice(2)}`];
    const floats = new Float32Array(args.buffer, args.byteOffset, args.length);
    let word = 0;
    const values = Array.from(signature, type => {
        if (type === 'q') {
            const value = BigInt(args[word]) | BigInt(args[word + 1]) << 32n;
            word += 2;
            return value;
        }
        return type === 'f' ? floats[word++] : args[word++];
    });
    if (name === 'glFenceSync')
        return syncGroup ? await syncGroup.create(angle, gl, values) : -38;
    if (name === 'glClientWaitSync')
        return syncGroup ? await syncGroup.wait(angle, gl, values) : -38;
    if (name === 'glDeleteSync')
        return syncGroup ? await syncGroup.remove(gl, values[0]) : -38;
    // GL_WaitSync uses ANGLE's validation and the ordering established by
    // the fence's queue submission; all browser contexts share this queue.
    if (name === 'glIsSync' || name === 'glWaitSync' || name === 'glGetSynciv') {
        if (!syncGroup) return -38;
        values[0] = syncGroup.native(values[0]);
    }
    if ((name === 'glDrawArrays' || name === 'glDrawElements') && args[10] === CLIENT_ARRAY_TAG)
        return await clientDraw(angle, gl, values, payload);


    if (name === 'glGetString' || name === 'glGetStringi') {
        let value;
        if (args[0] === GlToken.GL_EXTENSIONS) {
            const extensions = await getGuestExtensions(angle);
            value = name === 'glGetString' ? extensions.join(' ') : extensions[args[1]];
        } else {
            const address = name === 'glGetString' ? await gl(args[0]) : await gl(args[0], args[1]);
            if (address)
                value = angle.UTF8ToString(address);
        }
        if (value === undefined || !payload.length)
            return -22;
        const encoded = new TextEncoder().encode(value);
        if (encoded.length >= payload.length)
            return -7; // E2BIG
        payload.fill(0);
        payload.set(encoded);
        return 0;
    }
    if (name === 'glGetIntegerv' && args[0] === GlToken.GL_NUM_EXTENSIONS && payload.length >= 4) {
        const extensions = await getGuestExtensions(angle);
        new DataView(payload.buffer, payload.byteOffset, payload.byteLength).setInt32(0, extensions.length, true);
        return 0;
    }
    if (name === 'glMapBufferRange') {
        const access = args[3];
        const pointer = await gl(...values);
        const discarded = (access & (GlToken.GL_MAP_INVALIDATE_RANGE_BIT | GlToken.GL_MAP_INVALIDATE_BUFFER_BIT)) !== 0; // GL_MAP_INVALIDATE_*_BIT
        if (pointer && !discarded)
            payload.set(angle.HEAPU8.subarray(pointer, pointer + payload.length));
        return pointer;
    }
    if ((name === 'glFlushMappedBufferRange' || name === 'glUnmapBuffer') && payload.length) {
        const offset = name === 'glFlushMappedBufferRange' ? args[1] : 0;
        angle.HEAPU8.set(payload, args[10] + offset);
        return await gl(...values) ?? 0;
    }

    if (!payload.length) {
        const indexedDraw = name.startsWith('glDrawElements') || name === 'glDrawRangeElements';
        if (name === 'glShaderSource' || name === 'glGetUniformBlockIndex')
            return -22;
        // Null/zero-sized staging never forwards a guest address.
        if (name === 'glGetUniformIndices') {
            if (args[1] !== 0) return -22;
            return await gl(args[0], 0, 0, 0) ?? 0;
        }
        if (name === 'glGetActiveUniformsiv') {
            if (args[1] !== 0) return -22;
            return await gl(args[0], 0, 0, args[3], 0) ?? 0;
        }
        if (name === 'glDrawBuffers' || name === 'glInvalidateFramebuffer' ||
            name === 'glInvalidateSubFramebuffer') {
            const pointer = name === 'glDrawBuffers' ? 1 : 2;
            if (args[pointer-1] !== 0) return -22;
            values[pointer] = 0;
            return await gl(...values) ?? 0;
        }
        if (name.startsWith('glCompressedTex')) {
            // The managed ASTC dispatcher zeroed CPU pointers. A nonzero
            // pointer here can only be a range-checked unpack-buffer offset.
            return await gl(...values) ?? 0;
        }
        if (name === 'glTexImage3D' || name === 'glTexSubImage3D') {
            values[values.length - 1] = 0;
            return await gl(...values) ?? 0;
        }
        if (name === 'glGetAttachedShaders' ||
            name === 'glGetActiveUniformBlockiv' || name === 'glGetActiveUniformBlockName' ||
            name === 'glGetSynciv' || name === 'glGetFloatv' || name === 'glGetInteger64v' ||
            name === 'glGetIntegeri_v' || name === 'glGetInteger64i_v' ||
            name === 'glGetBufferParameteri64v' || name.startsWith('glClearBuffer') && name !== 'glClearBufferfi')
            return -22;
        if (name === 'glBufferData')
            values[2] = 0;
        else if (name === 'glBufferSubData')
            values[3] = 0;
        else if (name === 'glGetInternalformativ')
            values[4] = 0;
        else if ((name === 'glTexImage2D' || name === 'glTexSubImage2D') && !args[10])
            values[8] = 0;
        else if (name === 'glReadPixels')
            values[6] = 0;
        else if (name.startsWith('glUniform') && name.endsWith('v'))
            values[values.length - 1] = 0;
        else if (name.startsWith('glGen') || name.startsWith('glDelete'))
            values[1] = 0;
        else if (name === 'glVertexAttribPointer' && args[10] === CLIENT_ARRAY_TAG) {
            const address = angle._malloc(4);
            if (!address) return -12;
            try {
                await angle._GL_GetIntegerv(GlToken.GL_ARRAY_BUFFER_BINDING, address);
                const buffered = new DataView(angle.HEAPU8.buffer).getUint32(address, true) !== 0;
                if (buffered && args[9]) return -22; // offset cannot fit Wasm
                if (!buffered) values[5] = 0; // never forward a guest pointer
                await gl(...values);
                return buffered ? 0 : 1;
            } finally { angle._free(address); }
        }
        else if (name === 'glVertexAttribPointer' || name === 'glVertexAttribIPointer' || indexedDraw) {
            const bufferTarget = indexedDraw ? GlToken.GL_ELEMENT_ARRAY_BUFFER_BINDING : GlToken.GL_ARRAY_BUFFER_BINDING;
            const address = angle._malloc(4);
            if (!address)
                return -12;
            try {
                await angle._GL_GetIntegerv(bufferTarget, address);
                if (!new DataView(angle.HEAPU8.buffer).getUint32(address, true))
                    return -22;
            } finally {
                angle._free(address);
            }
        }
        return await gl(...values) ?? 0;
    }

    if (name === 'glTexImage2D' || name === 'glTexSubImage2D') {
        const external = await tryExternalTextureUpload(angle, name, args, payload);
        if (external !== null)
            return external;
    }

    const shader = name === 'glShaderSource';
    const address = angle._malloc(payload.length + (shader ? 8 : 0));
    if (!address)
        return -12;
    try {
        if (!shader)
            angle.HEAPU8.set(payload, address);
        switch (name) {
            case 'glShaderSource': {
                const input = address + 8;
                angle.HEAPU8.set(payload, input);
                const data = new DataView(angle.HEAPU8.buffer, address, 8);
                data.setUint32(0, input, true);
                data.setInt32(4, payload.length, true);
                await gl(args[0], 1, address, address + 4);
                return 0;
            }
            case 'glGetShaderInfoLog':
            case 'glGetProgramInfoLog':
                await gl(args[0], args[1], address, address + 4);
                break;
            case 'glGetActiveAttrib':
            case 'glGetActiveUniform':
                await gl(args[0], args[1], args[2], address, address + 4, address + 8, address + 12);
                break;
            case 'glGetBufferPointerv':
            case 'glGetProgramiv':
            case 'glGetShaderiv':
                await gl(args[0], args[1], address);
                break;
            case 'glGetVertexAttribiv':
                await gl(args[0], args[1], address);
                break;
            case 'glGetFloatv':
            case 'glGetInteger64v':
                await gl(args[0], address);
                break;
            case 'glGetIntegeri_v':
            case 'glGetInteger64i_v':
            case 'glGetBufferParameteri64v':
                await gl(args[0], args[1], address);
                break;
            case 'glGetUniformIndices': {
                const count = args[1] | 0, bytes = count * 4;
                if (count < 0 || bytes * 2 > payload.length) return -22;
                const offsets = new DataView(payload.buffer, payload.byteOffset, payload.byteLength);
                const memory = new DataView(angle.HEAPU8.buffer);
                for (let i = 0; i < count; ++i) {
                    const offset = offsets.getUint32(bytes + i * 4, true);
                    if (offset < bytes * 2 || offset >= payload.length ||
                        payload.indexOf(0, offset) < 0) return -22;
                    memory.setUint32(address + bytes + i * 4, address + offset, true);
                }
                await gl(args[0], count, address + bytes, address);
                // Only the index results leave the staging allocation.
                payload.set(angle.HEAPU8.subarray(address, address + bytes), 0);
                return 0;
            }
            case 'glGetActiveUniformsiv': {
                const count = args[1] | 0, bytes = count * 4;
                if (count < 0 || bytes * 2 !== payload.length) return -22;
                await gl(args[0], count, address, args[3], address + bytes);
                break;
            }
            case 'glGetActiveUniformBlockiv':
                if (!payload.length || payload.length % 4) return -22;
                await gl(args[0], args[1], args[2], address);
                break;
            case 'glGetAttachedShaders':
                if ((args[1] | 0) < 0 || 4 * args[1] + 4 !== payload.length) return -22;
                await gl(args[0], args[1], address, address + 4);
                break;
            case 'glGetActiveUniformBlockName':
                if ((args[2] | 0) < 0 || args[2] + 4 !== payload.length) return -22;
                await gl(args[0], args[1], args[2], address, address + 4);
                break;
            case 'glGetSynciv':
                if ((args[2] | 0) < 0 || 4 * args[2] + 4 !== payload.length) return -22;
                await gl(values[0], args[1], args[2], address, address + 4);
                if (args[1] === GlToken.GL_SYNC_STATUS && args[2] > 0 && syncGroup.fences.has(args[0])) {
                    const memory = new DataView(angle.HEAPU8.buffer);
                    if (memory.getInt32(address, true) === 1)
                        memory.setInt32(address + 4, syncGroup.status(args[0]), true);
                }
                break;
            case 'glDrawBuffers':
                if ((args[0] | 0) < 0 || args[0] * 4 !== payload.length) return -22;
                await gl(args[0], address);
                return 0;
            case 'glInvalidateFramebuffer':
            case 'glInvalidateSubFramebuffer':
                if ((args[1] | 0) < 0 || args[1] * 4 !== payload.length) return -22;
                values[2] = address;
                await gl(...values);
                return 0;
            case 'glClearBufferiv':
            case 'glClearBufferuiv':
            case 'glClearBufferfv':
                if (payload.length !== (args[0] === GlToken.GL_COLOR ? 16 : 4)) return -22;
                await gl(args[0], args[1], address);
                return 0;
            case 'glGetShaderPrecisionFormat':
                await gl(args[0], args[1], address, address + 8);
                break;
            case 'glGetInternalformativ':
                await gl(args[0], args[1], args[2], args[3], address);
                break;
            case 'glGetUniformBlockIndex':
            case 'glGetAttribLocation':
            case 'glGetUniformLocation':
                return await gl(args[0], address);
            case 'glBindAttribLocation':
                await gl(args[0], args[1], address);
                return 0;
            case 'glBufferData':
                await gl(args[0], args[1], address, args[3]);
                return 0;
            case 'glBufferSubData':
                await gl(args[0], args[1], args[2], address);
                return 0;
            case 'glCompressedTexImage2D':
            case 'glCompressedTexSubImage2D':
            case 'glCompressedTexImage3D':
            case 'glCompressedTexSubImage3D':
            case 'glTexImage3D':
            case 'glTexSubImage3D':
                values[values.length - 1] = address;
                await gl(...values);
                return 0;
            case 'glTexImage2D':
            case 'glTexSubImage2D':
                values[8] = address;
                await gl(...values);
                return 0;
            case 'glReadPixels':
                values[6] = address;
                await gl(...values);
                break;
            default:
                if (name.startsWith('glUniform')) {
                    values[values.length - 1] = address;
                    await gl(...values);
                    return 0;
                }
                await gl(args[0], address);
                break;
        }
        payload.set(angle.HEAPU8.subarray(address, address + payload.length));
        return 0;
    } finally {
        angle._free(address);
    }
}
