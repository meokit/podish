"""Differential test of slot IDs, cold exits and re-entry using real integer bodies."""

import argparse
import re
import subprocess
import tempfile
from pathlib import Path

from compiler import Compiler
from extract import reference


def check_branches(c, slots):
    # Relocate the conditional handlers into a test table. Replace only
    # ResolveBranchTargetSlow with a sentinel capturing its arguments.
    assert slots
    # In this release the linker dropped the unused op argument from
    # the slow resolver. Recover it from RunFrame.exit_link for the stub.
    stub = bytes.fromhex("21 03 21 02 20 00 28 02 cc 06 28 02 28 41 14 6b 20 02 20 03 41 00 13 00 00")
    cases = {}
    for i, slot in enumerate(sorted(slots), 1):
        scratch, body = c.cases[slot]
        cases[i] = (
            scratch,
            [stub if isinstance(b, bytes) and b[0] == 0x12 else b for b in body],
        )
    test = Compiler.__new__(Compiler)
    test.cases = cases
    test.terminals = {}
    with tempfile.TemporaryDirectory() as d:
        root = Path(d)
        (root / "reference.wasm").write_bytes(reference(list(cases.values())))
        (root / "loop.wasm").write_bytes(test.compile(list(cases), dense=True, window=(1, len(cases))))
        subprocess.run(["node", "-e", BRANCH_CHECK, str(len(cases))], cwd=root, check=True)


BRANCH_CHECK = """
const fs = require('node:fs'), assert = require('node:assert/strict');
const n = +process.argv[1];
const memory = new WebAssembly.Memory({initial:8,maximum:65536,shared:true});
const table = new WebAssembly.Table({initial:n+1,element:"anyfunc"});
function load(name) {
  return new WebAssembly.Instance(new WebAssembly.Module(fs.readFileSync(name)),
    {env:{memory,table,base:0}}).exports;
}
load('reference.wasm');
const loop=load('loop.wasm').f, words = new Uint32Array(memory.buffer);
const state=4096, frame=8192, target=16384, op=32768;
function run(fn,id,flags,reg,limit,valid) {
  words.fill(0,0,10000);
  words[state/4]=reg;
  words[(state+844)/4]=frame;
  words[op/4]=id;
  words[(op+20)/4]=target;
  // Valid target has table entry 0 but its first slot is deliberately
  // invalid. A taken edge must use the header entry, never redispatch it.
  if(valid) words[target/4+1]=1<<13;
  words[target/4+8]=0xffff;
  const result=fn(state,op,limit,flags);
  return [result, ...words.slice(state/4,state/4+224),
          ...words.slice(frame/4,frame/4+16), ...words.slice(target/4,target/4+8)];
}
for(let i=1;i<=n;i++){
  const exits=new Set();
  for(let f=0;f<16;f++)for(const reg of [0,1])for(const limit of [12n,-1n])
    for(const valid of [true,false]){
      const args=[i,f<<28,reg,limit,valid];
      const expected=run(table.get(i),...args);
      exits.add(Number(expected[0]>>32n));
      assert.deepEqual(run(loop,...args),expected);
    }
  assert.deepEqual(exits,new Set([op,op+24,target+32]));
}
console.log("Validated conditional fallthrough, taken and slow exits for",n,"cases");
"""


def check(wasm, symbols):
    c = Compiler(wasm, symbols, native=True, branches=True)
    branches = {i for i in c.cases if re.search(r"IntegerLogic<\(Kind\)(18|19|20),", c.names[i])}
    check_branches(c, branches)
    c.terminals = {}
    cases = {
        i: case
        for i, case in c.cases.items()
        if i not in branches
        and "IntegerLogic<" in c.names[i]
        and case[1][-2:] == [bytes.fromhex("28 02 0c"), 0]
        and all(isinstance(b, bytes) for b in case[1][:-1])
    }
    # Keep one below-range slot, one above and regular holes. Include a
    # positive signed LEB base needing an extra byte and multi-byte depths.
    bodies = list(cases.values())
    if len(bodies) < 150:
        raise ValueError("Expected the Browser AArch64 release handler set")
    # Redirect cold MemoryOpGeneric exits to the sentinel. With an empty
    # TLB it must receive the *current* slot, even after a hot integer op.
    memory_cases = []
    for i, (scratch, body) in c.cases.items():
        if "LoadStoreLogic<" not in c.names[i]:
            continue
        if not any(isinstance(b, bytes) and b[0] == 0x12 for b in body):
            continue
        cold = [bytes.fromhex("41 00 13 00 00") if isinstance(b, bytes) and b[0] == 0x12 else b for b in body]
        memory_cases.append((scratch, cold))
    assert memory_cases
    c.cases = {i: body for i, body in enumerate(bodies, 64)}
    members = [i for i in c.cases if i % 7]
    all_cases = [bodies[0]] * 63 + bodies + [bodies[-1]]
    first_memory = len(all_cases) + 1
    all_cases.extend(memory_cases)
    c.cases.update(enumerate(memory_cases, first_memory))
    last_memory = len(all_cases)
    module_memory = c.compile(
        members + list(range(first_memory, last_memory + 1)), dense=True, window=(64, last_memory - 63)
    )
    original = reference(all_cases)
    # Reuse the real memory and table. All cold cases stay in the reference.
    module = c.compile(members, dense=True, window=(64, len(bodies)))
    predicted = c.compile(
        members,
        dense=True,
        window=(64, len(bodies)),
        predictions={members[0]: members[-1], members[2]: members[3]},
    )
    # A synthetic continuation advances the pointer but explicitly selects
    # sentinel 0. Reloading the next slot would instead call the trap below.
    advance = bytes.fromhex("20 00 20 01 41 0c 6a 20 02 20 03 41 00")
    c.cases = {1: ([], [advance, 0]), 2: ([], [b"\x00"]), 3: ([], [advance, 0])}
    carried = c.compile([1, 2, 3], dense=True, window=(1, 3), predictions={1: 2})
    with tempfile.TemporaryDirectory() as d:
        root = Path(d)
        (root / "carried.wasm").write_bytes(carried)
        (root / "reference.wasm").write_bytes(original)
        (root / "loop.wasm").write_bytes(module)
        (root / "memory.wasm").write_bytes(module_memory)
        (root / "predicted.wasm").write_bytes(predicted)
        subprocess.run(
            ["node", "-e", CHECK, str(first_memory - 1), str(last_memory), ",".join(map(str, members))],
            cwd=root,
            check=True,
        )


CHECK = """
const fs = require('node:fs'), assert = require('node:assert/strict');
const n = +process.argv[1], last = +process.argv[2], hot = process.argv[3].split(',').map(Number);
const memory = new WebAssembly.Memory({initial:8,maximum:65536,shared:true});
const table = new WebAssembly.Table({initial:last+1,element:"anyfunc"});
function load(name) {
  return new WebAssembly.Instance(new WebAssembly.Module(fs.readFileSync(name)),
    {env:{memory,table,base:0}}).exports;
}
load("reference.wasm");
const original = hot.map(i => table.get(i)), loops=[load("loop.wasm").f, load("predicted.wasm").f];
const words = new Uint32Array(memory.buffer,65536);
const registers = new Uint32Array(memory.buffer,4096,256);
const carried = load("carried.wasm").f;
words[3]=2;
for(const id of [1,3]) {
  words[0]=id;
  assert.equal(carried(4096,65536,99999n,123),(65548n<<32n)|123n);
}
let seed=98765;
function rand() { seed ^= seed<<13; seed ^= seed>>>17; seed ^= seed<<5; return seed>>>0; }
function execute(count) {
  registers.fill(0x11223344);
  const result=table.get(words[0])(4096,65536,99999n,123);
  assert.equal(Number(result>>32n),65536+count*12);
  return [result,...registers];
}
for (const count of [1,2,3,8,32,1024,16384]) {
  for (let i=0;i<count;i++) {
    words[3*i]=i===0 ? hot[0] : i===1 ? 63 : i===2 ? n : 64+rand()%(n-64);
    words[3*i+1]=rand(); words[3*i+2]=rand();
  }
  if (count>=8) {
    words[9]=hot[0]; words[12]=hot.at(-1);
    words[15]=hot[2]; words[18]=hot[3];
  }
  words[3*count]=0;
  const expected=execute(count);
  for(const loop of loops){
    hot.forEach(i=>table.set(i,loop));
    assert.deepEqual(execute(count),expected);
  }
  hot.forEach((i,j)=>table.set(i,original[j]));
}
const memLoop = load("memory.wasm").f;
new Uint8Array(memory.buffer,131072,65536).fill(255);
for (let i=n+1;i<=last;i++) {
  words.fill(0,0,10);
  words[0]=hot[0]; words[3]=i;
  registers.fill(0x11223344);
  registers[852/4]=131072;
  const expected=table.get(hot[0])(4096,65536,99999n,123);
  assert.equal(Number(expected>>32n),65548);
  const state=[...registers];
  registers.fill(0x11223344);
  registers[852/4]=131072;
  assert.equal(memLoop(4096,65536,99999n,123),expected);
  assert.deepEqual([...registers],state);
}
console.log("Passed cold memory exits for",last-n,"cases");
console.log("Passed mixed hot/cold traces for",hot.length,"loop cases");
"""

if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wasm", type=Path)
    parser.add_argument("symbols", type=Path)
    args = parser.parse_args()
    check(args.wasm, args.symbols)
