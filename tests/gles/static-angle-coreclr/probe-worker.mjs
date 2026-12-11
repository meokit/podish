import { dotnet } from './_framework/dotnet.js';

try {
    if (!navigator.gpu || typeof WebAssembly.promising !== 'function')
        throw new Error('WebGPU and JSPI required');
    const runtime = await dotnet.create();
    void runtime.runMain();
    const angle = runtime.Module;
    const options = new URLSearchParams(location.search);
    const podish = options.get('podish') === '1';
    let ptr, verifyPixels, releasePixels, label, checkRuntime;
    if (podish) {
        const exports = await runtime.getAssemblyExports('Podish.Browser.dll');
        checkRuntime = () => {
            const info = exports.Podish.Browser.BrowserExports.GetRuntimeInfo();
            if (info !== 'Podish.Core loaded: Podish.Core') throw new Error(info);
        };
        checkRuntime();
        ptr = angle._malloc(8) >>> 0;
        if (!ptr) throw new Error('Probe allocation failed');
        verifyPixels = pattern => {
            const expected = pattern === 0 ? [255, 0, 0, 255, 0, 0, 255, 255]
                : [12, 168, 64, 255, 219, 32, 112, 255];
            return expected.every((v, i) => angle.HEAPU8[ptr + i] === v);
        };
        releasePixels = () => angle._free(ptr);
        label = 'Podish runtime allocation';
    } else {
        const { Probe } = await runtime.getAssemblyExports('StaticAngleProbe.dll');
        ptr = Probe.AllocatePixels() >>> 0;
        verifyPixels = pattern => Probe.VerifyPixels(pattern);
        releasePixels = () => Probe.ReleasePixels();
        label = 'managed allocation';
    }
    try {
        // Optional controlled growth check: reserve one initial-heap-sized
        // native allocation, touch only its own first/last byte, then free it.
        // Never retain a JS view of linear memory across growth.
        if (options.get('grow') === '1') {
            const before = angle.HEAPU8.byteLength;
            const reservation = angle._malloc(before) >>> 0;
            if (!reservation) throw new Error('Memory growth allocation failed');
            try {
                const heap = angle.HEAPU8;
                if (heap.byteLength <= before || reservation + before > heap.byteLength)
                    throw new Error('Memory growth did not establish the entire allocation');
                heap[reservation] = 17;
                heap[reservation + before - 1] = 29;
                self.postMessage(`Memory growth: ${before} -> ${heap.byteLength} bytes`);
            } finally {
                angle._free(reservation);
            }
        }
        for (const version of [2, 3]) {
            for (const [pattern, fg, bg] of [[0, 0xff0000ff, 0xffff0000], [1, 0xff40a80c, 0xff7020db]]) {
                // Invoke as an asynchronous host export. Do not block this
                // worker or suspend a live managed/guest CPU stack.
                const result = await angle._podish_angle_webgpu_draw(version, fg, bg, ptr);
                if (result !== 0 || !verifyPixels(pattern))
                    throw new Error(`ES${version} pattern ${pattern} failed: ${result}`);
                self.postMessage(`ES${version} pattern ${pattern}: PASS (${label})`);
            }
        }
        if (await angle._podish_angle_probe_main() !== 0)
            throw new Error('Native draw/cleanup probe failed');
        if (checkRuntime) {
            checkRuntime();
            self.postMessage('Podish.Core managed export: PASS before and after GPU calls');
        }
    } finally {
        releasePixels();
    }
    self.postMessage('EXIT 0');
} catch (error) {
    self.postMessage(String(error?.stack ?? error));
    self.postMessage('EXIT 1');
}
