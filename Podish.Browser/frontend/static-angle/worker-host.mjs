// Host-only opt-in: never mix IDs from the standalone and linked ANGLE
// instances. Explicit request fails closed if full static exports are absent.
let staticAngleHost = null;
let staticAngleUnavailable = false;
let staticFenceSequence = 1;
const staticFences = new Map();
const staticRequested = new URL(self.location.href).searchParams.get('angleStatic') === '1';

async function prepareHardwareAngle(canvas) {
    if (!staticRequested) return prepareAngleWebGpuProbe(canvas);
    if (staticAngleHost || staticAngleUnavailable) return false;
    const angle = runtimeInstance?.Module;
    if (!angle || typeof angle._GL_GetError !== 'function' || !angle.WebGPU)
        throw new Error('Static ANGLE requires a full-export Podish build');
    const { default: commands } = await import('./angle-webgpu/gles-commands.mjs');
    if (Object.values(commands).some(([name]) => typeof angle['_GL_' + name.slice(2)] !== 'function'))
        throw new Error('Incomplete static ANGLE export manifest');
    staticAngleHost = await createStaticAngleDispatch(angle, canvas);
    console.info('Static ANGLE host selected (same Wasm memory)');
    return true;
}

function staticRange(heap, pointer, length) {
    const offset = pointer >>> 0;
    if (!Number.isInteger(length) || length < 0 || (length && !offset) ||
        offset > heap.length || length > heap.length - offset)
        throw new RangeError('Invalid static ANGLE host staging span');
    return offset;
}

async function commandStaticGles(op, context, draw, read, args, payload, length) {
    if (!staticAngleHost) return -1;
    const heap = runtimeInstance.Module.HEAPU8;
    const limit = [GlesOp.GlTexImage2D, GlesOp.GlTexSubImage2D, GlesOp.GlCompressedTexImage2D,
        GlesOp.GlCompressedTexSubImage2D, GlesOp.GlCompressedTexImage3D, GlesOp.GlCompressedTexSubImage3D].includes(op)
        ? 64*1024*1024 : 16*1024*1024;
    if (!Number.isInteger(length) || length < 0 || length > limit) return -22;
    const words = staticRange(heap, args, GlesWords*4);
    if (words % 4) return -22;
    const offset = staticRange(heap, payload, length);
    // JS-owned copies survive Wasm memory growth; the C# owner pins the
    // staging arrays until confirmed completion. No Guest address enters JS.
    const ownedArgs = new Uint32Array(new Uint32Array(heap.buffer, words, GlesWords));
    const ownedPayload = heap.slice(offset, offset + length);
    const result = await staticAngleHost.gles(op, context, draw, read, ownedArgs, ownedPayload);
    if (length && !isInputOnlyGlesPayload(op)) {
        const fresh = runtimeInstance.Module.HEAPU8;
        staticRange(fresh, payload, length);
        fresh.set(ownedPayload, offset);
    }
    return result;
}

function commandStaticGetError(context, draw, read) {
    if (!staticAngleHost) return -2147483648;
    const result = staticAngleHost.tryGetError(context, draw, read);
    return result.completed ? result.result : -2147483648;
}

async function commandStaticDisplay(op, id, first, second) {
    if (!staticAngleHost) return -1;
    if (op === 1) return await staticAngleHost.create(first, second);
    if (op === 2) return await staticAngleHost.renderTest(id, first, second) ? 0 : -2;
    if (op === 3) return await staticAngleHost.present(id) ? 0 : -2;
    if (op === 4) return await staticAngleHost.destroy(id) ? 0 : -2;
    return -22;
}

async function submitStaticFence(op, context, draw, read, id) {
    if (!staticAngleHost || staticFences.size >= 256 || staticFenceSequence >= 0x7fffffff) return -1;
    const token = staticFenceSequence++;
    let complete;
    const retirement = new Promise(resolve => { complete = resolve; });
    if (await staticAngleHost.submitFence(op, context, draw, read, id, complete) !== 0) return -1;
    staticFences.set(token, retirement);
    return token;
}

async function waitStaticFence(token) {
    const retirement = staticFences.get(token);
    if (!retirement) return -1;
    try {
        // Do not confuse a timeout or stop with confirmed GPU retirement.
        return await retirement;
    } finally {
        staticFences.delete(token);
    }
}

async function closeStaticAngleHost(failed) {
    if (!staticAngleHost) return;
    staticAngleUnavailable ||= failed;
    try { await staticAngleHost.close(); }
    catch (error) { staticAngleUnavailable = true; throw error; }
    finally {
        // A poisoned linked module is not reusable. Only the Worker owner
        // can discard it after the actual native stack has settled.
        staticAngleHost = null;
        staticFences.clear();
    }
}
