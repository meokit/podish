// d8 --wasm-sync-tier-up linked_scalar.js -- guarded.wasm candidate.wasm ...
// AArch64 boot-cache link only. These are 12-byte integer slots and their
// Settings counts. Never feed arbitrary slots to a native handler.
const counts = {
  8310: 3574, 8311: 62, 8731: 302, 8732: 130, 8733: 152, 8734: 567,
  8735: 7959, 8736: 146, 8737: 1684, 8738: 560, 8747: 122, 8749: 173,
  8750: 142, 8751: 841, 8752: 94, 8753: 676, 8754: 380, 8775: 86,
  8789: 706, 8790: 76, 8792: 205, 8793: 633, 8794: 126, 8795: 35,
  8796: 503, 8817: 122, 8818: 2164, 8819: 105, 8820: 45, 8822: 30,
  8825: 122, 8826: 8561, 8827: 206, 8828: 31, 8829: 126, 8832: 73,
  8833: 425, 8835: 2650, 8836: 278, 8837: 181, 8839: 203, 8840: 301,
  8842: 82, 8843: 444, 8844: 316, 8845: 90, 8846: 736, 8863: 42,
  8881: 68, 8887: 187, 8888: 95, 8903: 39, 8910: 417, 8911: 32, 9036: 5712,
};
const weights = Object.entries(counts).map(([k, v]) => [+k, v]).sort((a, b) => b[1] - a[1]);
const total = weights.reduce((a, b) => a + b[1], 0);
const slots = 16384, runs = 64, state = 64 * 1024 * 1024, op = state + 4096;

// Same ABI as the native handlers. Return the final pointer and NZCV.
const hex = '0061736d0100000001090160047f7f7e7f017e03020100070501016600000a0e010c002001ad4220862003ad840b';
const sentinel = new WebAssembly.Module(Uint8Array.from(hex.match(/../g), s => parseInt(s, 16)));

function load(path) {
  const mod = new WebAssembly.Module(readbuffer(path));
  const memory = new WebAssembly.Memory({initial: 8192, maximum: 65536, shared: true});
  const imports = {};
  for (const {module, name, kind} of WebAssembly.Module.imports(mod)) {
    (imports[module] ??= {})[name] = kind === 'memory' ? memory : () => { throw Error(name); };
  }
  const table = new WebAssembly.Instance(mod, imports).exports.__indirect_function_table;
  const dispatch = table.get(8310);
  if (!dispatch || weights.some(([slot]) => table.get(slot) !== dispatch))
    throw Error('Expected the trained AArch64 boot-cache dispatch table');
  table.set(0, new WebAssembly.Instance(sentinel).exports.f);
  return {dispatch, regs: new Uint32Array(memory.buffer, state, 256),
          words: new Uint32Array(memory.buffer, op, slots * 3 + 1)};
}

let seed = 314159265;
function random() {
  seed ^= seed << 13; seed ^= seed >>> 17; seed ^= seed << 5;
  return seed >>> 0;
}

function choose(pattern, i) {
  const r = random();
  switch (pattern) {
    case 'hot8': return weights[r % 8][0];
    case 'cycle': return weights[i % weights.length][0];
    case 'pair': return i % 2 ? 9036 : 8310;
    case 'random': return weights[r % weights.length][0];
    case 'weighted': {
      let t = r % total;
      return weights.find(x => (t -= x[1]) < 0)[0];
    }
  }
}

if (arguments.length < 2) throw Error('Supply two or more guarded builds of the same module');
const modules = arguments.map(load);
for (const pattern of ['hot8', 'weighted', 'cycle', 'pair', 'random']) {
  const input = new Uint32Array(slots * 3 + 1);
  for (let i = 0; i < slots; i++) {
    input[i * 3] = choose(pattern, i);
    input[i * 3 + 1] = random();
    input[i * 3 + 2] = random();
  }
  for (const {words} of modules) words.set(input);
  const samples = modules.map(() => []);
  for (let round = 0; round < 27; round++) {
    let expected;
    for (let j = 0; j < modules.length; j++) {
      const k = (j + round) % modules.length;
      const {regs, dispatch} = modules[k];
      regs.fill(0x12345678);
      let result;
      const start = performance.now();
      for (let i = 0; i < runs; i++) result = dispatch(state, op, 1000000n, 0);
      const elapsed = performance.now() - start;
      const actual = result + ':' + regs.join(',');
      expected ??= actual;
      if (Number(result >> 32n) !== op + slots * 12 || actual !== expected)
        throw Error('State mismatch in ' + pattern);
      if (round >= 6) samples[k].push(elapsed * 1e6 / (runs * slots));
    }
  }
  const medianNs = samples.map(a => [...a].sort((x, y) => x - y)[10]);
  print(JSON.stringify({pattern, medianNs, samples}));
}
