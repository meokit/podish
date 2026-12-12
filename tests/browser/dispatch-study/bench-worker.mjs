import {bench} from './bench-core.mjs';
self.onmessage=async ({data:opts})=>{
  try {
    const dir=(opts.dir??'shared')+'/';
    const manifest=await (await fetch(dir+'manifest.json')).json();
    const rows=await bench(manifest,async name=>(await fetch(dir+name)).arrayBuffer(),opts);
    self.postMessage({rows,crossOriginIsolated:self.crossOriginIsolated,ua:navigator.userAgent});
  }catch(e){self.postMessage({error:String(e)});}
};
