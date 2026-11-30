'use strict';

const fs = require('node:fs');
const zlib = require('node:zlib');
const {Worker, isMainThread, parentPort, threadId, workerData} = require('node:worker_threads');
const bytesPerRound = 65536;
const seeds = [1, 23, 71, 199];
const rounds = Number(process.argv[2]);

function smpHot(buffer, start, next, seed) {
  for (let i = start; i < start + 512; i++) {
    next = (Math.imul(next, 1664525) + 1013904223) >>> 0;
    buffer[i] = (i & 15) < 5 ? (next >>> 24) : ((i >>> 4) ^ seed) & 31;
  }
  return next;
}

function marker(text) {
  fs.writeSync(1, text + '\n');
}

if (!isMainThread) {
  const gate = new Int32Array(workerData.buffer);
  const input = Buffer.allocUnsafe(bytesPerRound);
  parentPort.postMessage({ready: true, pid: process.pid, threadId});
  if (Atomics.wait(gate, 0, 0, 120000) === 'timed-out') throw new Error('start barrier timed out');
  let hash = 2166136261;
  let compressedBytes = 0;
  for (let round = 0; round < workerData.rounds; round++) {
    const seed = workerData.seed * 100003 + round;
    let next = seed;
    for (let start = 0; start < input.length; start += 512) next = smpHot(input, start, next, seed);
    const compressed = zlib.deflateRawSync(input, {level: 6});
    const output = zlib.inflateRawSync(compressed);
    if (!output.equals(input)) throw new Error('zlib round trip differs');
    compressedBytes += compressed.length;
    for (const byte of output) hash = Math.imul(hash ^ byte, 16777619) >>> 0;
  }
  parentPort.postMessage({threadId, hash, compressedBytes});
} else {
  if (!Number.isInteger(rounds) || rounds < 1) throw new Error('expected a positive round count');
  const shared = new SharedArrayBuffer(4);
  const gate = new Int32Array(shared);
  const ready = new Set();
  const results = new Array(seeds.length);
  let completed = 0;
  marker(`smp-node version=${process.version} arch=${process.arch}`);
  const workers = seeds.map((seed, index) => new Promise((resolve, reject) => {
    const worker = new Worker(__filename, {workerData: {seed, rounds, buffer: shared}});
    worker.on('error', reject);
    worker.on('message', report => {
      if (report.ready) {
        if (report.pid !== process.pid || ready.has(report.threadId)) throw new Error('worker identity mismatch');
        ready.add(report.threadId);
        if (ready.size === seeds.length) {
          marker(`smp-work-start pid=${process.pid} workers=${seeds.length}`);
          Atomics.store(gate, 0, 1);
          Atomics.notify(gate, 0, seeds.length);
        }
      } else {
        if (results[index]) throw new Error('duplicate worker result');
        results[index] = [report.hash, report.compressedBytes];
        if (++completed === seeds.length) marker(`smp-work-end rounds=${rounds}`);
      }
    });
    worker.on('exit', code => {
      if (code || !results[index]) reject(new Error(`worker ${index} exit ${code}`));
      else resolve();
    });
  }));
  Promise.all(workers).then(() => marker('smp-node-check=' + JSON.stringify(results)), error => {
    console.error(error);
    process.exitCode = 1;
  });
}
