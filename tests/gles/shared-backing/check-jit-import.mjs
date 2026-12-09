import assert from "node:assert/strict";
import fs from "node:fs";
const [privateFile,sharedFile] = process.argv.slice(2);
if (!privateFile || !sharedFile) throw Error("expected private and shared fixture files");
const modules = [privateFile,sharedFile].map(f=>new WebAssembly.Module(fs.readFileSync(f)));
const results = [];
for (const [mi,module] of modules.entries()) {
    for (const shared of [false,true]) {
        const memory = new WebAssembly.Memory({initial:1,maximum:2,shared});
        const view=new DataView(memory.buffer);
        view.setUint32(64,0x12345678,true);
        try {
            const instance = new WebAssembly.Instance(module,{env:{memory,
                __indirect_function_table:new WebAssembly.Table({initial:0,element:"anyfunc"})}});
            assert.equal(instance.exports.f(64,0,0n,0),0x12345678n);
            assert.equal(mi===1,shared,"unexpected success across memory types");
            results.push({module:mi===1?"shared":"current-jit",shared,ok:true});
        } catch (e) {
            if (!(e instanceof WebAssembly.LinkError) || (mi===1)===shared) throw e;
            results.push({module:mi===1?"shared":"current-jit",shared,ok:false,error:String(e)});
        }
    }
}
assert.equal(results.length,4);
console.log(JSON.stringify(results,null,2));
