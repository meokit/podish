import { dotnet } from './_framework/dotnet.js';
import { attachInterruptController, createInterruptControllerStorage } from './interrupt-controller.mjs';

try {
    const runtime = await dotnet.create();
    const irq = attachInterruptController(createInterruptControllerStorage());
    let gpuTail = Promise.resolve();
    let activeGpu = 0, gpuCount = 0, heartbeat = 0, syncCount = 0;
    const timer = setInterval(() => ++heartbeat, 5);
    const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
    // Every GPU operation starts on a subsequent host event-loop turn,
    // never while the managed guest CPU/interrupt stack is running.
    async function gpu(id) {
        if (++activeGpu !== 1) throw new Error('Overlapping EGL/GLES calls');
        const angle = runtime.Module;
        const pixels = angle._malloc(8) >>> 0;
        try {
            const version = id === 4 ? 2 : 3;
            const result = await angle._podish_angle_webgpu_draw(version, 0xff0000ff, 0xffff0000, pixels);
            const expected = [255, 0, 0, 255, 0, 0, 255, 255];
            if (result !== 0 || !expected.every((v, i) => angle.HEAPU8[pixels + i] === v))
                throw new Error('GPU pixels incorrect');
            ++gpuCount;
            self.postMessage('GPU ES' + version + ' PASS');
            return id * 11;
        } finally {
            angle._free(pixels);
            --activeGpu;
        }
    }
    runtime.setModuleImports('async-ioctl-probe', {
        wait: (mask, timeout) => irq.wait(mask >>> 0, timeout),
        signal: bits => irq.signal(bits),
        poll: mask => irq.take(mask >>> 0),
        yieldHost: () => delay(0),
        syncGles: () => {
            if (activeGpu !== 0 || gpuCount !== 2 || runtime.Module._podish_static_probe_gl_error() !== 0)
                throw new Error('Synchronous GLES query failed');
            ++syncCount;
            self.postMessage('GPU synchronous glGetError PASS');
            return 55;
        },
        operation: id => {
            if (id === 1) return delay(100).then(() => 11);
            if (id === 2) return new Promise(resolve => setTimeout(() => {
                resolve(22);
                resolve(99); // Duplicate host settlement must not resume twice.
            }, 20));
            if (id === 6) return delay(30).then(() => { throw new Error('Expected host failure'); });
            if (id === 7 || id === 8 || id === 10) return delay(id === 10 ? 250 : id === 7 ? 180 : 50).then(() => id * 11);
            const next = gpuTail.then(() => delay(0)).then(() => gpu(id));
            // Rejections remain visible to this caller but do not leave a
            // permanent unhandled rejected promise in the test queue.
            gpuTail = next.catch(() => {});
            return next;
        }
    });
    void runtime.runMain();
    const { Probe } = await runtime.getAssemblyExports('AsyncIoctlProbe.dll');
    const result = await Probe.Run();
    clearInterval(timer);
    if (gpuCount !== 2 || syncCount !== 1 || activeGpu !== 0 || heartbeat < 2)
        throw new Error('Missing GPU operations or event-loop progress');
    if (await runtime.Module._podish_angle_probe_main() !== 0)
        throw new Error('GPU cleanup failed');
    self.postMessage(result + ', heartbeat=' + heartbeat);
    self.postMessage('EXIT 0');
} catch (error) {
    self.postMessage(String(error?.stack ?? error));
    self.postMessage('EXIT 1');
}
