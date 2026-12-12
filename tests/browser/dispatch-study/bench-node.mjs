import fs from 'node:fs/promises';
import {bench} from './bench-core.mjs';
const arg=Object.fromEntries(process.argv.slice(2).map(s=>{const [k,v]=s.replace(/^--/,'').split('=');return[k,v??'1'];}));
const dir=new URL((arg.dir??'shared')+'/',import.meta.url);
const rows=await bench(JSON.parse(await fs.readFile(new URL('manifest.json',dir),'utf8')),
  name=>fs.readFile(new URL(name,dir)),
  {n:Number(arg.n??262144),repeats:Number(arg.repeats??3),warmups:Number(arg.warmups??2),
   variants:arg.variants?.split(','),handlers:arg.handlers?.split(',').map(Number),patterns:arg.patterns?.split(',')});
console.log(JSON.stringify({node:process.version,v8:process.versions.v8,flags:process.execArgv,rows},null,2));
if(rows.some(x=>x.error))process.exitCode=1;
