self.onmessage=({data:{port}})=>{
    port.onmessage=({data})=>{
        const control=new Int32Array(data.control);
        try {
            const {backing,offset,length,seed}=data;
            if(!(backing instanceof SharedArrayBuffer)||length!==65536||!Number.isInteger(offset)||offset<0||
                offset>backing.byteLength||length>backing.byteLength-offset||Atomics.load(control,0)!==0)
                throw Error("invalid fixture");
            const v=new Uint8Array(backing,offset,length);
            for(let i=0;i<v.length;i++) if(v[i]!==((i*17+seed)&255)) throw Error("bad word");
            Atomics.store(control,0,length);
        } catch(e) {Atomics.store(control,0,-1);}
        finally {Atomics.notify(control,0);}
    };
};
