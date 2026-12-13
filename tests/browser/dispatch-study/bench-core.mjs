export const SLOTS = 4096, BASE = 4096, STRIDE = 16;
export function streamFor(k, pattern) {
  const a = new Uint32Array(SLOTS);
  let x = 0x12345678;
  function r() { x ^= x << 13; x ^= x >>> 17; x ^= x << 5; return x >>> 0; }
  for (let i=0;i<a.length;i++) {
    // Hold the active set constant while increasing the compiled table.
    const active = pattern === "hot8" ? Math.min(k, 8) : k;
    a[i] = pattern === "cycle" ? i % k : pattern === "skew" && r()%10!==0 ? 0 : r()%active;
  }
  return a;
}
function entropy(a,k) {
  const m = new Uint32Array(k*k), prev = new Uint32Array(k);
  for (let i=0;i<a.length;i++) {
    const p=a[i], q=a[(i+1)%a.length];
    m[p*k+q]++; prev[p]++;
  }
  let h=0, pairs=0;
  for(let p=0;p<k;p++)for(let q=0;q<k;q++){
    const c=m[p*k+q];if(c){h-=c/a.length*Math.log2(c/prev[p]);pairs++;}
  }
  return {entropyBits:h, distinctPairs:pairs};
}
function expected(a,n) {
  const sum = a.reduce((s,x)=>s+x+1,0);
  let v = Math.floor(n/a.length)*sum;
  for(let i=0;i<n%a.length;i++)v+=a[i]+1;
  return BigInt(v);
}
export async function bench(manifest, readBytes, opts={}) {
  const rows=[], n=opts.n??262144, repeats=opts.repeats??3, warmups=opts.warmups??2;
  const variants=opts.variants??[], handlers=opts.handlers??[], patterns=opts.patterns??["cycle","random","skew"];
  for (const item of manifest) {
    const {variant,handlers:k,name,other,shared}=item;
    if(variants.length&&!variants.includes(variant)||handlers.length&&!handlers.includes(k))continue;
    try{
      // Do not measure module validation/compilation, JS marshalling, or table setup.
      const mod=await WebAssembly.compile(await readBytes(name+".wasm"));
      const m=new WebAssembly.Memory({initial:2,maximum:2,shared});
      const inst=await WebAssembly.instantiate(mod,{env:{memory:m}});
      let helper;
      if(other){
        helper=await WebAssembly.instantiate(await WebAssembly.compile(await readBytes(name+"-other.wasm")),
          {env:{memory:m,table:inst.exports.table}});
      }
      const entry=inst.exports.run;
      const dv=new DataView(m.buffer);
      for(const pattern of patterns){
        if(k===1&&pattern!=="cycle" || variant==="direct-tail"&&pattern!=="cycle")continue;
        const stream=streamFor(k,pattern);
        stream.forEach((id,i)=>dv.setUint32(BASE+i*STRIDE,id,true));
        function once(it,timed){
          const expect=expected(stream,it);
          const t0=performance.now();
          const r=entry(BigInt(it));
          const dt=performance.now()-t0;
          const retired=dv.getBigUint64(264,true);
          if(r!==expect||retired!==BigInt(it)) throw Error(`checksum or retired mismatch ${variant}/${k}/${pattern}: ${r}/${retired} expected ${expect}/${it}`);
          return timed?dt*1e6/it:0;
        }
        // partial-budget path checks fused4 (and all others) at non-multiple-of-four n.
        once(31,false);
        for(let i=0;i<warmups;i++)once(n,false);
        const ns=[];for(let i=0;i<repeats;i++)ns.push(once(n,true));
        const sorted=[...ns].sort((a,b)=>a-b);
        rows.push({variant,k,pattern,...entropy(stream,k),n,repeats,nsPerRetire:sorted[Math.floor(ns.length/2)],samples:ns,checksum:expected(stream,n).toString(),retired:n});
      }
    }catch(e){rows.push({variant,k,error:String(e)});}
  }
  return rows;
}
