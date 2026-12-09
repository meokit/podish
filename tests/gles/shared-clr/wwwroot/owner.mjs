import {dotnet} from "./_framework/dotnet.js";
self.onmessage=async ({data:{port,expectShared}})=>{
    try {
        const runtime=await dotnet.create();
        let consumed=0, shared;
        runtime.setModuleImports("shared-probe", {
            consumeOwned(pointer,length,seed) {
                const heap=runtime.Module.HEAPU8;
                const offset=pointer>>>0;
                shared=heap.buffer instanceof SharedArrayBuffer;
                if(shared!==expectShared || length!==65536 || offset>heap.length || length>heap.length-offset)
                    throw Error("probe bounds/shared mode");
                if(!shared){
                    const v=heap.subarray(offset,offset+length);
                    for(let i=0;i<v.length;i++) if(v[i]!==((i*17+seed)&255)) throw Error("owned control mismatch");
                    consumed++; return length;
                }
                const control=new Int32Array(new SharedArrayBuffer(4));
                port.postMessage({backing:heap.buffer,offset,length,seed,control:control.buffer});
                const until=performance.now()+10000;
                while(Atomics.load(control,0)===0) {
                    const remain=until-performance.now();
                    if(remain<=0||Atomics.wait(control,0,0,remain)==="timed-out") throw Error("consumer timeout");
                }
                if(Atomics.load(control,0)!==length) throw Error("consumer mismatch");
                consumed++;return length;
            }
        });
        const e=await runtime.getAssemblyExports("Probe");
        if(e.Probe.Run(37)!==65536 || e.Probe.Run(129)!==65536 || consumed!==2) throw Error("checkout");
        self.postMessage({ok:true,shared,consumed});
    } catch(e) {self.postMessage({ok:false,error:String(e),stack:e.stack});}
};
