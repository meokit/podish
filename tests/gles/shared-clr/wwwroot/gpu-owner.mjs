import {dotnet} from "./_framework/dotnet.js";
self.onmessage = async ({data:{port}}) => {
    try {
        const runtime = await dotnet.create();
        const initial = runtime.Module.HEAPU8.buffer;
        if (!(initial instanceof SharedArrayBuffer)) throw Error("shared runtime required");
        function response(expected) {
            return new Promise((resolve,reject) => {
                port.onmessage = ({data}) => data.type === expected ? resolve(data) : reject(Error(data.error || "response"));
            });
        }
        const ready = response("ready");port.postMessage({type:"init"});
        const gpu = await ready;
        let last;
        runtime.setModuleImports("shared-gpu-probe", {
            consumeTexture(pointer,length,width,height,seed) {
                // Reacquire the heap for each call (including after growth).
                const heap = runtime.Module.HEAPU8;
                const offset = pointer>>>0;
                if (!(heap.buffer instanceof SharedArrayBuffer) || ![[2160,2400],[4096,4096]].some(([w,h])=>w===width&&h===height) ||
                    length!==width*height*4 || offset%4 || offset>heap.length || length>heap.length-offset)
                    throw Error("fixture bounds");
                const control = new Int32Array(new SharedArrayBuffer(4));
                Atomics.store(control,0,1);
                const start=performance.now();
                port.postMessage({type:"upload",backing:heap.buffer,offset,length,width,height,seed,control:control.buffer});
                const deadline=start+30000;
                while(Atomics.load(control,0)===1) {
                    const remain=deadline-performance.now();
                    if(remain<=0||Atomics.wait(control,0,1,remain)==="timed-out") throw Error("ack timeout");
                }
                if(Atomics.load(control,0)!==length) throw Error("ack failure");
                last={waitMs:performance.now()-start,heapBytes:heap.byteLength,initialViewBytes:initial.byteLength};
                return length;
            }
        });
        const exports=await runtime.getAssemblyExports("Probe");
        const results=[];
        for (const [w,h,seed,grow] of [[2160,2400,37,false],[4096,4096,129,true],[2160,2400,257,false]]) {
            const done=response("done");
            if (exports.GpuProbe.Run(w,h,seed,grow)!==w*h*4) throw Error("managed result");
            const result=await done;
            results.push({...result,...last});
        }
        if (results[1].heapBytes<=results[0].heapBytes || results[2].heapBytes!==results[1].heapBytes)
            throw Error("actual growth not established");
        self.postMessage({ok:true,shared:true,consumed:3,gpu,results});
    } catch(e) {self.postMessage({ok:false,error:String(e),stack:e.stack});}
};
