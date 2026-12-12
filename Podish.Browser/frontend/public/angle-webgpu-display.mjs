import { BrowserGlesContract, PgOp, GlToken } from './gles-contract.mjs';
import { invokeGles, CLIENT_INDEX_RANGE, GlesSyncGroup } from './angle-webgpu-gles.mjs';

const shader = `
struct VertexOutput {
    @builtin(position) position: vec4f,
    @location(0) uv: vec2f,
}

@vertex fn vertex(@builtin(vertex_index) index: u32) -> VertexOutput {
    let xy = array(vec2f(-1, -1), vec2f(3, -1), vec2f(-1, 3))[index];
    return VertexOutput(vec4f(xy, 0, 1), vec2f(0.5 + 0.5 * xy.x, 0.5 - 0.5 * xy.y));
}

@group(0) @binding(0) var image: texture_2d<f32>;
@group(0) @binding(1) var linearSampler: sampler;

@fragment fn fragment(input: VertexOutput) -> @location(0) vec4f {
    return vec4f(textureSample(image, linearSampler, input.uv).rgb, 1);
}
`;

export async function createGpuDisplay(angle, canvas, onFirstFrame) {
    const deviceHandle = await angle._podish_angle_webgpu_device();
    const device = angle.WebGPU.getJsObject(deviceHandle);
    const context = canvas.getContext('webgpu');
    if (!device || !context)
        throw new Error('ANGLE WebGPU device or canvas context unavailable');

    const format = navigator.gpu.getPreferredCanvasFormat();
    const module = device.createShaderModule({ code: shader, label: 'Android display composition' });
    const pipeline = await device.createRenderPipelineAsync({
        layout: 'auto',
        vertex: { module, entryPoint: 'vertex' },
        fragment: { module, entryPoint: 'fragment', targets: [{ format }] },
    });
    const sampler = device.createSampler({ magFilter: 'linear', minFilter: 'linear' });
    const { default: commands } = await import('./angle-webgpu/gles-commands.mjs');
    context.configure({ device, format, alphaMode: 'opaque' });
    const buffers = new Map();
    const unsupported = new Set();
    const contextSyncs = new Map();
    let nextId = 1;
    let hasPresented = false;

    function observeCompletion(completion) {
        device.queue.onSubmittedWorkDone().then(
            () => Atomics.store(new Int32Array(completion), 0, 1),
            error => {
                console.warn('ANGLE WebGPU queue completion failed', error);
                Atomics.store(new Int32Array(completion), 0, -1);
            });
    }

    return {
        // Used only by the separately qualified static host dispatcher.
        // The caller holds the global ANGLE invocation gate and has
        // already verified this exact context/surface binding is current.
        getErrorSync(current, draw, read) {
            if (!current || !contextSyncs.has(current) ||
                (draw && !buffers.has(draw)) || (read && !buffers.has(read)))
                return -6;
            // No EGL rebind on this fast path, even if there is no other
            // pending call. Rebinding may perform additional native work.
            return angle._GL_GetError();
        },

        deviceLost: device.lost,

        create(width, height) {
            const limit = device.limits.maxTextureDimension2D;
            if (width < 1 || height < 1 || width > limit || height > limit)
                return 0;
            const texture = device.createTexture({
                label: 'Android GPU client target',
                size: [width, height],
                format: 'rgba8unorm',
                usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.TEXTURE_BINDING |
                       GPUTextureUsage.COPY_SRC | GPUTextureUsage.COPY_DST,
            });
            const handle = angle.WebGPU.importJsTexture(texture, deviceHandle);
            const surface = angle._podish_angle_webgpu_surface(handle);
            if (!surface) {
                angle._wgpuTextureRelease(handle);
                texture.destroy();
                return 0;
            }
            const source = device.createBindGroup({
                layout: pipeline.getBindGroupLayout(0),
                entries: [{ binding: 0, resource: texture.createView() }, { binding: 1, resource: sampler }],
            });
            const id = nextId++;
            buffers.set(id, { width, height, handle, surface, source });
            return id;
        },

        async renderTest(id, foreground, background) {
            const buffer = buffers.get(id);
            if (!buffer)
                return false;
            return await angle._podish_angle_webgpu_render_surface(
                buffer.surface, buffer.width, buffer.height, foreground, background) === 0;
        },

        async present(id, completion = null) {
            const buffer = buffers.get(id);
            if (!buffer)
                return false;
            const commands = device.createCommandEncoder();
            const pass = commands.beginRenderPass({
                colorAttachments: [{
                    view: context.getCurrentTexture().createView(),
                    loadOp: 'clear',
                    clearValue: { r: 0, g: 0, b: 0, a: 1 },
                    storeOp: 'store',
                }],
            });
            pass.setPipeline(pipeline);
            pass.setBindGroup(0, buffer.source);
            pass.draw(3);
            pass.end();
            device.queue.submit([commands.finish()]);
            // Retire the guest buffer only after the compositor has finished sampling it.
            if (completion)
                observeCompletion(completion);
            else
                await device.queue.onSubmittedWorkDone();
            if (!hasPresented) {
                hasPresented = true;
                const firstFrame = () => {
                    console.info('Android displayed its first WebGPU client target');
                    onFirstFrame?.(buffer.width, buffer.height);
                };
                if (completion)
                    void device.queue.onSubmittedWorkDone().then(firstFrame, () => { hasPresented = false; });
                else
                    firstFrame();
            }
            return true;
        },

        async submitFence(op, current, draw, read, id, completion) {
            if (op === BrowserGlesContract.DisplayPresentAsync)
                return await this.present(id, completion) ? 0 : -2;
            if (!current || angle._podish_angle_webgpu_current(
                current, buffers.get(draw)?.surface ?? 0, buffers.get(read)?.surface ?? 0) !== 0)
                return -GlToken.EGL_BAD_MATCH;
            await angle._GL_Flush();
            if (op === PgOp.PG_FINISH_ANDROID_BUFFER)
                angle._podish_angle_webgpu_current(current, 0, 0);
            else if (op !== PgOp.PG_CREATE_GPU_FENCE)
                return -2;
            observeCompletion(completion);
            return 0;
        },

        async destroy(id) {
            const buffer = buffers.get(id);
            if (!buffer)
                return false;
            buffers.delete(id);
            const released = angle._podish_angle_webgpu_release_surface(buffer.surface) === 0;
            angle._wgpuTextureRelease(buffer.handle);
            // An EGLImage sibling may still refer to this texture after the
            // guest closes its gralloc FD. Let ANGLE's references own it now.
            return released;
        },

        async gles(op, current, draw, read, args, payload, resident = null, output = null) {
            const makeCurrent = () => angle._podish_angle_webgpu_current(
                current, buffers.get(draw)?.surface ?? 0, buffers.get(read)?.surface ?? 0) === 0;
            switch (op) {
                case PgOp.PG_CREATE_CONTEXT: {
                    const created = angle._podish_angle_webgpu_create_context(args[2] || 2, args[0]);
                    if (created)
                        contextSyncs.set(created, contextSyncs.get(args[0]) ?? new GlesSyncGroup(device.queue));
                    return created;
                }
                case PgOp.PG_DESTROY_CONTEXT:
                    if (angle._podish_angle_webgpu_destroy_context(args[0]) !== 0)
                        return -GlToken.EGL_BAD_CONTEXT;
                    contextSyncs.delete(args[0]); // last reference drops the group's sync records
                    return 0;
                case PgOp.PG_MAKE_CURRENT:
                    return makeCurrent() ? 0 : -GlToken.EGL_BAD_MATCH;
                case PgOp.PG_DESTROY_IMAGE:
                    return angle._podish_angle_webgpu_destroy_image(args[0]) === 0 ? 0 : -GlToken.EGL_BAD_PARAMETER;
                case PgOp.PG_IMPORT_ANDROID_BUFFER:
                    return angle._podish_angle_webgpu_image(buffers.get(args[0]).handle);
                case PgOp.PG_FINISH_ANDROID_BUFFER:
                    if (!makeCurrent())
                        return -GlToken.EGL_BAD_MATCH;
                    await angle._GL_Flush();
                    angle._podish_angle_webgpu_current(current, 0, 0);
                    await device.queue.onSubmittedWorkDone();
                    return 0;
                default:
                    if (!current || !makeCurrent())
                        return -6; // ENXIO
                    if (op === PgOp.PG_IMAGE_RENDERBUFFER || op === PgOp.PG_IMAGE_TEXTURE) {
                        angle._podish_angle_webgpu_target_image(op === PgOp.PG_IMAGE_RENDERBUFFER, args[0], args[1]);
                        return 0;
                    }
                    if (op !== CLIENT_INDEX_RANGE && !commands[op] && !unsupported.has(op)) {
                        unsupported.add(op);
                        console.warn(`Browser ANGLE GLES opcode ${op} is unavailable`);
                    }
                    return await invokeGles(angle, commands, op, args, payload, contextSyncs.get(current), resident, output);
            }
        },
    };
}
