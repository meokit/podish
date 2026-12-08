// Host-only qualification of the existing native ANGLE upload path in the
// unified runtime. Allocations are owned by this test, not guest addresses.
// This does not qualify a guest MMU lease or a segmented resident upload.
import { dotnet } from './_framework/dotnet.js';

const check = (ok, message) => { if (!ok) throw new Error(message); };
self.onmessage = async () => {
    try {
        const runtime = await dotnet.create();
        void runtime.runMain();
        const angle = runtime.Module;
        const gl = (name, ...args) => angle['_GL_' + name](...args);
        check(await angle._podish_angle_webgpu_device(), 'Device failed');
        const context = angle._podish_angle_webgpu_create_context(3,0);
        check(context && angle._podish_angle_webgpu_current(context,0,0) === 0, 'Context failed');
        let control = 0;
        try {
            control = angle._malloc(8) >>> 0;
            check(control, 'Control allocation failed');
            const view = () => new DataView(angle.HEAPU8.buffer, control, 8);
            for (const [width,height] of [[2160,2400],[4096,4096]]) {
                const size = width*height*4;
                const source = angle._malloc(size) >>> 0;
                check(source && source + size <= angle.HEAPU8.length, 'Source allocation failed');
                let tex = 0, fbo = 0;
                try {
                    await gl('GenTextures', 1, control);
                    tex = view().getUint32(0,true);
                    await gl('BindTexture', 0x0de1, tex);
                    await gl('TexParameteri', 0x0de1, 0x2801, 0x2600);
                    await gl('TexParameteri', 0x0de1, 0x2800, 0x2600);
                    await gl('GenFramebuffers', 1, control);
                    fbo = view().getUint32(0,true);
                    await gl('BindFramebuffer', 0x8d40, fbo);
                    const samples = [[0,0],[width-1,0],[0,height-1],[width-1,height-1]];
                    for (const sub of [false,true]) {
                        // Refresh the heap on each upload and after native
                        // reads/allocations that could grow linear memory.
                        const pixels = angle.HEAPU8.subarray(source, source+size);
                        pixels.fill(0);
                        const colors = samples.map(([x,y],i) => {
                            const color = [20+i*40+(sub?7:0), 64, 127, 255];
                            pixels.set(color, (y*width+x)*4);
                            return color;
                        });
                        if (sub)
                            await gl('TexSubImage2D', 0x0de1,0,0,0,width,height,0x1908,0x1401,source);
                        else
                            await gl('TexImage2D', 0x0de1,0,0x8058,width,height,0,0x1908,0x1401,source);
                        check(await gl('GetError') === 0, 'Texture upload error');
                        await gl('FramebufferTexture2D',0x8d40,0x8ce0,0x0de1,tex,0);
                        check(await gl('CheckFramebufferStatus',0x8d40) === 0x8cd5, 'Framebuffer incomplete');
                        for (let i=0;i<samples.length;++i) {
                            await gl('ReadPixels',...samples[i],1,1,0x1908,0x1401,control);
                            check(colors[i].every((c,j) => angle.HEAPU8[control+j] === c),
                                'Texture pixel mismatch');
                        }
                        self.postMessage(`Host same-memory ${width}x${height} ${sub?'subimage':'image'}: PASS`);
                    }
                } finally {
                    if (fbo) {
                        view().setUint32(0,fbo,true);
                        await gl('DeleteFramebuffers',1,control);
                    }
                    if (tex) {
                        view().setUint32(0,tex,true);
                        await gl('DeleteTextures',1,control);
                    }
                    angle._free(source);
                }
            }
        } finally {
            if (control) angle._free(control);
            angle._podish_angle_webgpu_current(0,0,0);
            angle._podish_angle_webgpu_destroy_context(context);
        }
        self.postMessage('EXIT 0');
    } catch (error) {
        self.postMessage(String(error?.stack ?? error));
        self.postMessage('EXIT 1');
    }
};
