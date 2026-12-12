// node image-cache-compression-bench.mjs /path/to/alpine-gcc-layer.tar
// HTTP transport microbenchmark, not a guest or a network RTT emulator.
import {createHash, webcrypto} from 'node:crypto'
import {open} from 'node:fs/promises'
import http from 'node:http'
import {performance} from 'node:perf_hooks'
import {gzipSync} from 'node:zlib'
import {fetchGzipPackBlock, validateGzipPack} from '../src/image-cache-compression.js'

globalThis.crypto ??= webcrypto
const blockSize = 1024 * 1024, count = 8, rate = 8 * 1024 * 1024
const sha = b => createHash('sha256').update(b).digest('hex')
const file = await open(process.argv[2], 'r')
const raw = Buffer.alloc(blockSize * count)
const {bytesRead} = await file.read(raw, 0, raw.length, 0)
await file.close()
if (bytesRead !== raw.length) throw new Error('input must contain at least 8 MiB')
const chunks = [], frames = []
let offset = 0
for (let i = 0; i < count; i++) {
    const frame = gzipSync(raw.subarray(i * blockSize, (i + 1) * blockSize), {level: 6})
    chunks.push({offset, length: frame.length}); frames.push(frame); offset += frame.length
}
const pack = Buffer.concat(frames), packHash = sha(pack)
const blob = {size: raw.length, blocks: Array.from({length: count}, (_, i) =>
    sha(raw.subarray(i * blockSize, (i + 1) * blockSize))), pack: {encoding: 'gzip',
    path: `packs/${packHash}.gzpack`, sha256: packHash, size: pack.length, chunks}}
let wire = 0
const server = http.createServer(async (req, res) => {
    const data = req.url.startsWith('/packs/') ? pack : raw
    const match = /^bytes=(\d+)-(\d+)$/.exec(req.headers.range ?? '')
    if (!match) { res.writeHead(400).end(); return }
    const start = Number(match[1]), end = Number(match[2])
    res.writeHead(206, {'Content-Range': `bytes ${start}-${end}/${data.length}`,
        'Content-Length': end - start + 1})
    // 100 ms per request added response latency; fixed 8 MiB/s pacing per
    // response. Test is sequential, so per-response equals aggregate rate.
    await new Promise(resolve => setTimeout(resolve, 100))
    const quantum = 64 * 1024
    const begun = performance.now()
    for (let pos = start; pos <= end; pos += quantum) {
        const part = data.subarray(pos, Math.min(pos + quantum, end + 1))
        res.write(part); wire += part.length
        const target = (pos - start + part.length) / rate * 1000
        await new Promise(resolve => setTimeout(resolve, Math.max(0, target - (performance.now() - begun))))
    }
    res.end()
})
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
const base = `http://127.0.0.1:${server.address().port}/`, packUrl = validateGzipPack(blob, base)
try {
    for (const mode of ['raw', 'pack']) {
        wire = 0
        const cpuStart = process.cpuUsage(), start = performance.now()
        for (let i = 0; i < count; i++) {
            if (mode === 'pack') await fetchGzipPackBlock(blob, base, i, {packUrl})
            else {
                const response = await fetch(`${base}raw`, {cache: 'no-store', headers: {
                    Range: `bytes=${i * blockSize}-${(i + 1) * blockSize - 1}`}})
                if (response.status !== 206 || response.headers.get('content-range') !==
                    `bytes ${i * blockSize}-${(i + 1) * blockSize - 1}/${raw.length}`) throw Error('invalid range')
                if (sha(Buffer.from(await response.arrayBuffer())) !== blob.blocks[i]) throw Error('invalid hash')
            }
        }
        const seconds = (performance.now() - start) / 1000
        const cpu = process.cpuUsage(cpuStart)
        console.log(JSON.stringify({mode, blocks: count, logicalBytes: raw.length, wireBytes: wire,
            seconds, logicalMiBPerSecond: count / seconds, wireMiBPerSecond: wire / 1048576 / seconds,
            processCpuSeconds: (cpu.user + cpu.system) / 1e6}))
    }
} finally { server.closeAllConnections(); server.close() }
