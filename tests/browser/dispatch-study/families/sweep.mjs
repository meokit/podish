// Run with node sweep.mjs DIR or import sweep() in an isolated Browser Worker.
const state = 4096, start = 65536, base = 8192, slots = 16384;
const median = a => [...a].sort((a, b) => a - b)[a.length >> 1];

function fill(memory, width, pattern, handlers) {
  const words = new Uint32Array(memory.buffer, start, slots * 3 + 1);
  let seed = 314159265;
  const rand = () => {
    seed ^= seed << 13; seed ^= seed >>> 17; seed ^= seed << 5;
    return seed >>> 0;
  };
  const weights = handlers.slice(0, width).map(h => h[2]);
  const total = weights.reduce((s, w) => s + w, 0);
  for (let i = 0; i < slots; i++) {
    // Consume the same random numbers per slot for every distribution.
    const r = rand();
    let id;
    if (pattern === "cycle") id = i % width;
    else if (pattern === "random") id = r % width;
    else if (pattern === "hot8") id = r % Math.min(8, width);
    else if (pattern === "weighted" && total) {
      let target = r % total;
      id = weights.findIndex(w => (target -= w) < 0);
    } else throw Error("Unknown pattern or missing handler frequencies");
    words[3 * i] = 1 + id;
    words[3 * i + 1] = rand();
    words[3 * i + 2] = rand();
  }
  words[slots * 3] = 0;
}

export async function sweep(read, {repeats = 7, warmups = 4, runs = 32} = {}) {
  const {widths, handlers} = JSON.parse(new TextDecoder().decode(await read("cases.json")));
  const rows = [];
  for (const k of widths) {
    const memory = new WebAssembly.Memory({initial: 8, maximum: 65536, shared: true});
    const table = new WebAssembly.Table({initial: k + 1, element: "anyfunc"});
    const env = {memory, table, base};
    const tags = new Uint8Array(memory.buffer, base, k + 1);
    for (let j = 0; j <= k; j++) tags[j] = j;
    await WebAssembly.instantiate(await read("indirect-" + k + ".wasm"), {env});
    const entries = {indirect: table.get(1)};
    for (const name of k <= 127 ? ["dense", "tag"] : ["dense"]) {
      const {instance} = await WebAssembly.instantiate(await read(name + "-" + k + ".wasm"), {env});
      entries[name] = instance.exports.f;
    }
    const patterns = ["cycle", "random", "hot8"];
    if (handlers[0][2]) patterns.push("weighted");
    const registers = new Uint32Array(memory.buffer, state, 256);
    for (const pattern of patterns) {
      fill(memory, k, pattern, handlers);
      entries.indirect = table.get(new Uint32Array(memory.buffer, start, 1)[0]);
      const names = Object.keys(entries);
      const times = Object.fromEntries(names.map(name => [name, []]));
      let expected;
      for (let round = -warmups; round < repeats; round++) {
        for (const name of names) {
          registers.fill(0x12345678);
          const run = entries[name];
          let result;
          const before = performance.now();
          for (let i = 0; i < runs; i++) result = run(state, start, 1000000n, 0);
          const duration = performance.now() - before;
          if (Number(result >> 32n) !== start + slots * 12) throw Error("Wrong sentinel");
          const actual = result + ":" + registers.join(",");
          expected ??= actual;
          if (actual !== expected) throw Error("State mismatch " + [k, pattern, name]);
          if (round >= 0) times[name].push(duration * 1e6 / (runs * slots));
        }
        names.push(names.shift());
      }
      for (const [variant, samples] of Object.entries(times))
        rows.push({k, pattern, variant, nsPerRetire: median(samples), samples});
    }
  }
  return {slots, repeats, warmups, runs, rows};
}

if (typeof process !== "undefined" && process.versions.node) {
  const fs = await import("node:fs/promises");
  const results = await sweep(name => fs.readFile(process.argv[2] + "/" + name));
  console.log(JSON.stringify({node: process.version, v8: process.versions.v8, ...results}));
}
