// Trusted isolated test worker. Only fixture-owned allocation is consumed.
let device, busy = false;
self.onmessage = ({data: {port}}) => {
    port.onmessage = async ({data: q}) => {
        let staging, texture, readback, control, scoped = false, acknowledged = false;
        try {
            if (q.type === "init") {
                if (device) throw Error("duplicate init");
                const adapter = await navigator.gpu.requestAdapter();
                if (!adapter) throw Error("no WebGPU adapter");
                device = await adapter.requestDevice({requiredLimits: {maxBufferSize: 128*1024*1024}});
                port.postMessage({type: "ready", info: {vendor: adapter.info.vendor,
                    architecture: adapter.info.architecture}});
                return;
            }
            if (q.type !== "upload" || !device || busy) throw Error("invalid request");
            busy = true;
            const {backing, offset, length, width, height, seed} = q;
            control = new Int32Array(q.control);
            if (!(backing instanceof SharedArrayBuffer) || control.length !== 1 ||
                Atomics.load(control, 0) !== 1 ||
                ![[2160,2400],[4096,4096]].some(([w,h]) => w === width && h === height) ||
                length !== width*height*4 || !Number.isInteger(offset) || offset < 0 ||
                offset % 4 || offset > backing.byteLength || length > backing.byteLength-offset)
                throw Error("fixture span");
            const row = width*4, pitch = Math.ceil(row/256)*256, size = pitch*height;
            device.pushErrorScope("validation"); scoped = true;
            staging = device.createBuffer({size, usage: GPUBufferUsage.COPY_SRC, mappedAtCreation: true});
            const dest = new Uint8Array(staging.getMappedRange());
            const source = new Uint8Array(backing, offset, length);
            const before = performance.now();
            if (row === pitch) dest.set(source);
            else for (let y=0; y<height; y++) dest.set(source.subarray(y*row, (y+1)*row), y*pitch);
            const cpuMs = performance.now()-before;
            staging.unmap();
            texture = device.createTexture({size: [width,height], format: "rgba8unorm",
                usage: GPUTextureUsage.COPY_DST | GPUTextureUsage.COPY_SRC});
            readback = device.createBuffer({size, usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ});
            const encoder = device.createCommandEncoder();
            encoder.copyBufferToTexture({buffer: staging, bytesPerRow: pitch}, {texture}, [width,height]);
            encoder.copyTextureToBuffer({texture}, {buffer: readback, bytesPerRow: pitch}, [width,height]);
            device.queue.submit([encoder.finish()]);
            // Last use of source is complete. Readback is independent of it.
            Atomics.store(control,0,length); acknowledged = true; Atomics.notify(control,0);
            await readback.mapAsync(GPUMapMode.READ);
            const result = new Uint32Array(readback.getMappedRange());
            for (let y=0; y<height; y++) for(let x=0;x<width;x++) {
                const i=y*width+x;
                const expected=(0xff000000 | ((Math.imul(i,0x9e3779b9)^seed)&0xffffff))>>>0;
                if (result[y*(pitch/4)+x]!==expected) throw Error("pixel mismatch at "+i);
            }
            readback.unmap();
            const error = await device.popErrorScope(); scoped = false;
            if (error) throw Error(error.message);
            port.postMessage({type:"done",width,height,pitch,sourceBytes:length,mappedBytes:size,
                copyCalls:row===pitch?1:height,cpuMs,pixels:width*height});
        } catch(e) {
            if (control && !acknowledged) {Atomics.store(control,0,-1); Atomics.notify(control,0);}
            port.postMessage({type:"error",error:String(e)});
        } finally {
            if (scoped) await device.popErrorScope().catch(()=>{});
            staging?.destroy();texture?.destroy();readback?.destroy();busy=false;
        }
    };
};
