// The guest transport keeps addresses in the emulator. Only the staged payload
// has an address in the ANGLE Wasm module.
export async function invokeGles(angle, commands, op, args, payload) {
    const command = commands[op];
    if (!command)
        return -38; // ENOSYS
    const [name, signature] = command;
    const gl = angle[`_GL_${name.slice(2)}`];
    const floats = new Float32Array(args.buffer, args.byteOffset, args.length);
    const values = Array.from(signature, (type, i) => type === 'f' ? floats[i] : args[i]);

    if (name === 'glGetString') {
        const address = await gl(args[0]);
        if (!address || !payload.length)
            return -22;
        payload.fill(0);
        const encoded = new TextEncoder().encode(angle.UTF8ToString(address));
        payload.set(encoded.subarray(0, payload.length - 1));
        return 0;
    }
    if (!payload.length) {
        if (name === 'glShaderSource')
            return -22;
        if (name === 'glBufferData')
            values[2] = 0;
        else if (name === 'glBufferSubData')
            values[3] = 0;
        else if (name.startsWith('glGen') || name.startsWith('glDelete'))
            values[1] = 0;
        else if (name === 'glVertexAttribPointer') {
            const address = angle._malloc(4);
            if (!address)
                return -12;
            try {
                await angle._GL_GetIntegerv(0x8894, address); // GL_ARRAY_BUFFER_BINDING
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
            case 'glGetProgramiv':
            case 'glGetShaderiv':
                await gl(args[0], args[1], address);
                break;
            case 'glGetAttribLocation':
            case 'glGetUniformLocation':
                return await gl(args[0], address);
            case 'glBufferData':
                await gl(args[0], args[1], address, args[3]);
                return 0;
            case 'glBufferSubData':
                await gl(args[0], args[1], args[2], address);
                return 0;
            default:
                await gl(args[0], address);
                break;
        }
        payload.set(angle.HEAPU8.subarray(address, address + payload.length));
        return 0;
    } finally {
        angle._free(address);
    }
}
