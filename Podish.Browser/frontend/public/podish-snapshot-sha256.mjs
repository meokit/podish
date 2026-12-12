// Incremental SHA-256 for snapshot streams; SubtleCrypto.digest buffers its input.
const K = new Uint32Array(64);
const initial = new Uint32Array(8);
let found = 0;
for (let n = 2; found < 64; n++) {
    let prime = true;
    for (let d = 2; d * d <= n; d++) if (n % d === 0) { prime = false; break; }
    if (!prime) continue;
    if (found < 8) initial[found] = (Math.sqrt(n) % 1 * 0x100000000) >>> 0;
    K[found++] = (Math.cbrt(n) % 1 * 0x100000000) >>> 0;
}
const rotr = (x, n) => (x >>> n) | (x << (32 - n));
export class SnapshotSha256 {
    constructor() { this.h = initial.slice(); this.buffer = new Uint8Array(64); this.used = 0; this.length = 0; }
    update(bytes) {
        this.length += bytes.length;
        for (let p = 0; p < bytes.length;) {
            const n = Math.min(64 - this.used, bytes.length - p);
            this.buffer.set(bytes.subarray(p, p + n), this.used); this.used += n; p += n;
            if (this.used === 64) { this.block(this.buffer); this.used = 0; }
        }
        return this;
    }
    block(bytes) {
        const w = new Uint32Array(64), view = new DataView(bytes.buffer, bytes.byteOffset, 64);
        for (let i = 0; i < 16; i++) w[i] = view.getUint32(i * 4);
        for (let i = 16; i < 64; i++) {
            const a = w[i - 15], b = w[i - 2];
            w[i] = (w[i - 16] + (rotr(a, 7) ^ rotr(a, 18) ^ (a >>> 3)) + w[i - 7] + (rotr(b, 17) ^ rotr(b, 19) ^ (b >>> 10))) >>> 0;
        }
        let [a,b,c,d,e,f,g,h] = this.h;
        for (let i = 0; i < 64; i++) {
            const t1 = (h + (rotr(e,6)^rotr(e,11)^rotr(e,25)) + ((e&f)^(~e&g)) + K[i] + w[i]) >>> 0;
            const t2 = ((rotr(a,2)^rotr(a,13)^rotr(a,22)) + ((a&b)^(a&c)^(b&c))) >>> 0;
            h=g; g=f; f=e; e=(d+t1)>>>0; d=c; c=b; b=a; a=(t1+t2)>>>0;
        }
        for (const [i,v] of [a,b,c,d,e,f,g,h].entries()) this.h[i] = (this.h[i] + v) >>> 0;
    }
    hex() {
        const bitLength = this.length * 8;
        const padding = new Uint8Array(this.used < 56 ? 64 - this.used : 128 - this.used);
        padding[0] = 0x80;
        const view = new DataView(padding.buffer);
        view.setUint32(padding.length - 8, Math.floor(bitLength / 0x100000000));
        view.setUint32(padding.length - 4, bitLength >>> 0);
        this.update(padding);
        return Array.from(this.h, x => x.toString(16).padStart(8, '0')).join('');
    }
}
