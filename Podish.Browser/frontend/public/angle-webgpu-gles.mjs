const GL_EXTENSIONS = 0x1f03;
const GL_NUM_EXTENSIONS = 0x821d;
export const CLIENT_INDEX_RANGE = 1000;
const CLIENT_ARRAY_TAG = 0x504f4443; // internal host transport only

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
        await angle._GL_GetIntegerv(0x8894, query);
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
            await angle._GL_BindBuffer(0x8892, 0);
            bound = true;
            for (const l of layouts)
                await angle._GL_VertexAttribPointer(l.index,l.size,l.type,l.normalized,l.stride,l.address);
            await angle._GL_BindBuffer(0x8892, previous);
        }
        return await gl(...values) ?? 0;
    } finally {
        if (bound) {
            // The logical client pointer remains in the guest transport.
            // Never leave a native attribute pointing at freed Wasm memory.
            await angle._GL_BindBuffer(0x8892, 0);
            for (const l of layouts)
                await angle._GL_VertexAttribPointer(l.index,l.size,l.type,l.normalized,l.stride,0);
            await angle._GL_BindBuffer(0x8892, previous);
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
]);

async function getGuestExtensions(angle) {
    const address = await angle._GL_GetString(GL_EXTENSIONS);
    return address ? angle.UTF8ToString(address).split(' ').filter(name => guestExtensions.has(name)) : [];
}

// The guest transport keeps addresses in the emulator. Only the staged payload
// has an address in the ANGLE Wasm module.
export async function invokeGles(angle, commands, op, args, payload) {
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
    const values = Array.from(signature, (type, i) => type === 'f' ? floats[i] : args[i]);
    if ((name === 'glDrawArrays' || name === 'glDrawElements') && args[10] === CLIENT_ARRAY_TAG)
        return await clientDraw(angle, gl, values, payload);


    if (name === 'glGetString' || name === 'glGetStringi') {
        let value;
        if (args[0] === GL_EXTENSIONS) {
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
    if (name === 'glGetIntegerv' && args[0] === GL_NUM_EXTENSIONS && payload.length >= 4) {
        const extensions = await getGuestExtensions(angle);
        new DataView(payload.buffer, payload.byteOffset, payload.byteLength).setInt32(0, extensions.length, true);
        return 0;
    }
    if (name === 'glMapBufferRange') {
        const access = args[3];
        const pointer = await gl(...values);
        const discarded = (access & (4 | 8)) !== 0; // GL_MAP_INVALIDATE_*_BIT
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
        if (name === 'glShaderSource')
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
                await angle._GL_GetIntegerv(0x8894, address);
                const buffered = new DataView(angle.HEAPU8.buffer).getUint32(address, true) !== 0;
                if (buffered && args[9]) return -22; // offset cannot fit Wasm
                if (!buffered) values[5] = 0; // never forward a guest pointer
                await gl(...values);
                return buffered ? 0 : 1;
            } finally { angle._free(address); }
        }
        else if (name === 'glVertexAttribPointer' || name === 'glVertexAttribIPointer' || indexedDraw) {
            const bufferTarget = indexedDraw ? 0x8895 : 0x8894;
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
            case 'glGetShaderPrecisionFormat':
                await gl(args[0], args[1], address, address + 8);
                break;
            case 'glGetInternalformativ':
                await gl(args[0], args[1], args[2], args[3], address);
                break;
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
