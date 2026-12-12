// Run a published browser with a prepared OCI image and ANGLE WebGPU module.
// Chrome starts with an isolated temporary profile; only localhost is used.
import { spawn } from 'node:child_process';
import { mkdtemp, readFile, writeFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { setTimeout as sleep } from 'node:timers/promises';

const root = resolve(process.argv[2]);
const screenshot = resolve(process.argv[3] ?? 'generated-gles.png');
const guestImage = process.env.GLES_PROBE_IMAGE ?? '/generated-gles-probe/image.json';
const expected = process.env.GLES_PROBE_EXPECTED ?? 'PASS: generated AArch64 GLES3 Bionic/WebGPU draw and presentation';
const scriptDir = fileURLToPath(new URL('../../scripts/', import.meta.url));
const profile = await mkdtemp(join(tmpdir(), 'podish-generated-gles-chrome-'));
const server = spawn(process.env.PYTHON ?? 'python3', ['-u', '-c', `
import functools, socketserver, sys
sys.path.insert(0, sys.argv[1])
from serve_browserwasm import CoopCoepHandler
with socketserver.ThreadingTCPServer(('127.0.0.1', 0), functools.partial(CoopCoepHandler, directory=sys.argv[2])) as server:
    print(server.server_address[1], flush=True)
    server.serve_forever()
`, scriptDir, root], {stdio:['ignore','pipe','ignore']});
let chrome, socket;
let expired = false;
const timeout = setTimeout(() => {
    expired = true;
    chrome?.kill();
    server.kill();
    socket?.close();
}, process.env.GLES_TRANSFER_CAPTURE === '1' ? 150000 : 90000);
try {
    const port = await new Promise((resolvePort, reject) => {
        server.stdout.once('data', data => resolvePort(data.toString().trim()));
        server.once('exit', code => reject(new Error(`server exited ${code}`)));
    });
    const chromePath = process.env.CHROME ?? '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome';
    chrome = spawn(chromePath, ['--headless', '--no-first-run', '--enable-unsafe-webgpu', '--enable-gpu',
        '--disable-background-networking', `--user-data-dir=${profile}`, '--remote-debugging-port=0',
        '--window-size=1280,900', 'about:blank'], {stdio:'ignore'});
    let devtoolsPort;
    while (!devtoolsPort && !expired) {
        try { devtoolsPort = (await readFile(join(profile, 'DevToolsActivePort'), 'utf8')).split('\n')[0]; }
        catch { await sleep(100); }
    }
    if (expired) throw new Error('Chrome startup timed out');
    const targets = await (await fetch(`http://127.0.0.1:${devtoolsPort}/json/list`)).json();
    socket = new WebSocket(targets.find(tab => tab.type === 'page').webSocketDebuggerUrl);
    await new Promise((res, rej) => { socket.addEventListener('open', res, {once:true}); socket.addEventListener('error', rej, {once:true}); });
    let next = 0, guestOutput = '';
    const lifecycleLog = [];
    const pending = new Map();
    const call = (method, params = {}, sessionId) => new Promise((resolveCall, reject) => {
        const id = ++next;
        pending.set(id, {resolveCall, reject});
        socket.send(JSON.stringify({id, method, params, sessionId}));
    });
    socket.addEventListener('close', () => {
        for (const request of pending.values()) request.reject(new Error('Chrome DevTools closed'));
    });
    socket.addEventListener('message', async event => {
        const message = JSON.parse(event.data);
        if (message.id) {
            const request = pending.get(message.id);
            pending.delete(message.id);
            if (message.error) request?.reject(new Error(message.error.message));
            else request?.resolveCall(message.result);
        } else if (message.method === 'Target.attachedToTarget') {
            await call('Runtime.enable', {}, message.params.sessionId).catch(() => {});
            await call('Target.setAutoAttach', {autoAttach:true, waitForDebuggerOnStart:false, flatten:true},
                message.params.sessionId).catch(() => {});
        } else if (message.method === 'Runtime.consoleAPICalled') {
            const text = message.params.args.map(arg => arg.value ?? arg.description).join(' ');
            if (text.startsWith('guest output: ')) guestOutput += text.slice('guest output: '.length);
            if (text.startsWith('LIFECYCLE ')) lifecycleLog.push(text);
            console.log(text);
        } else if (message.method === 'Runtime.exceptionThrown') {
            console.error(message.params.exceptionDetails.exception?.description);
        }
    });
    await call('Runtime.enable');
    await call('Target.setAutoAttach', {autoAttach:true, waitForDebuggerOnStart:false, flatten:true});
    await call('Page.enable');
    const trace = "&uploadTrace=" + (process.env.GLES_SHARED_TRACE === "0" ? "0" : "1");
    const wait = process.env.GLES_UPLOAD_WAIT_US === undefined ? "" :
        "&uploadWaitUs=" + encodeURIComponent(process.env.GLES_UPLOAD_WAIT_US);
    await call('Page.navigate', {url:`http://127.0.0.1:${port}/?android=${encodeURIComponent(guestImage)}&angleWebGpu=1&rawwasm=1${trace}${wait}`});
    let previousTerminal;
    while (!expired) {
        const response = await call('Runtime.evaluate', {expression:'document.querySelector(".xterm-rows")?.innerText ?? ""',returnByValue:true});
        const terminal = response.result.value ?? '';
        if (terminal !== previousTerminal) console.log('terminal:', terminal);
        previousTerminal = terminal;
        if (process.env.GLES_SHARED_LIFECYCLE_TEST === 'readback-stop' && terminal.includes('[process exited: 1]')) {
            const needed = ['LIFECYCLE readback submitted', 'LIFECYCLE readback stop queued',
                'LIFECYCLE readback fallback without output lease'];
            let previous = -1;
            for (const marker of needed) {
                const index = lifecycleLog.indexOf(marker);
                if (index <= previous) throw new Error('Missing/out-of-order readback lifecycle marker: ' + marker);
                previous = index;
            }
            // An older ANGLE module can ask for the initial destination
            // snapshot after Stop. A revoked guest read correctly settles EIO.
            if (!lifecycleLog.slice(previous + 1).some(marker => /^LIFECYCLE readback settled (0|-5)$/.test(marker)))
                throw new Error('Missing readback terminal receipt after Stop');
            if ((guestOutput + terminal).includes(expected)) throw new Error('Guest continued after forced stop');
            console.log('PASS: real shared readback stop/drain without output lease');
            break;
        }
        if (process.env.GLES_SHARED_LIFECYCLE_TEST === 'stop' && terminal.includes('[process exited: 1]')) {
            const needed = ['LIFECYCLE resident upload submitted', 'LIFECYCLE resident stop queued',
                'LIFECYCLE resident upload settled 0'];
            let previous = -1;
            for (const marker of needed) {
                const index = lifecycleLog.indexOf(marker);
                if (index <= previous) throw new Error('Missing/out-of-order resident lifecycle marker: ' + marker);
                previous = index;
            }
            if ((guestOutput + terminal).includes(expected)) throw new Error('Guest continued after forced stop');
            console.log('PASS: real shared resident upload stop/drain');
            break;
        }
        if (terminal.includes('FAIL:') || /process exited: [^0]/.test(terminal)) throw new Error(terminal);
        if (guestOutput.includes('FAIL:')) throw new Error(guestOutput);
        if ((guestOutput + terminal).includes(expected) && terminal.includes('[process exited: 0]')) {
            if (process.env.GLES_SHARED_LIFECYCLE_TEST === 'readback-stop')
                throw new Error('Guest completed instead of forced readback stop');
            await sleep(250);
            if (process.env.GLES_TRANSFER_CAPTURE === '1') {
                const capture = await call('Runtime.evaluate', {
                    expression: `(() => {
                        const chunks = globalThis.__podishTransferChunks ?? [];
                        const decoder = new TextDecoder();
                        return chunks.map(chunk => decoder.decode(chunk, {stream:true})).join('') + decoder.decode();
                    })()`, returnByValue: true
                });
                const raw = capture.result.value ?? '';
                const count = Number(raw.match(/TRANSFER_COUNT (\d+)/)?.[1]);
                const actual = (raw.match(/^TRANSFER phase=/gm) ?? []).length;
                if (!count || count !== actual || !raw.includes(expected))
                    throw new Error(`Incomplete benchmark capture: ${actual}/${count}`);
                console.log('TRANSFER_CAPTURE_BEGIN\n' + raw + '\nTRANSFER_CAPTURE_END');
            }
            const canvas = await call('Runtime.evaluate', {
                expression: `(() => {const r = document.querySelector('canvas[aria-label="Android desktop"]').getBoundingClientRect(); return {x:r.x,y:r.y,width:r.width,height:r.height,scale:1};})()`,
                returnByValue: true
            });
            const clip = canvas.result.value;
            if (!clip || !clip.width || !clip.height) throw new Error('Android display canvas unavailable');
            const image = await call('Page.captureScreenshot', {format:'png', clip});
            await writeFile(screenshot, Buffer.from(image.data, 'base64'));
            console.log('Canvas rectangle:', JSON.stringify(clip));
            break;
        }
        await sleep(250);
    }
    if (expired) throw new Error('Generated GLES browser probe timed out');
} finally {
    clearTimeout(timeout);
    socket?.close();
    chrome?.kill();
    server.kill();
    await sleep(500);
    await rm(profile, {recursive:true, force:true}).catch(() => {});
}
