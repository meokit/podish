// Build-time source overlays for the explicitly linked experiment.
// The ordinary input files and their bundle remain byte-for-byte baseline.
import fs from 'node:fs'
import path from 'node:path'

const workerHost = new URL('./worker-host.mjs', import.meta.url)

function replaceExactly(text, before, after, expected = 1) {
    const parts = text.split(before)
    if (parts.length - 1 !== expected)
        throw new Error('Static ANGLE overlay context changed: ' + before.slice(0, 100))
    return parts.join(after)
}

export const staticPublicFiles = [
    'podish-worker.mjs', 'angle-webgpu-display.mjs',
    'angle-webgpu-probe.mjs', 'static-angle-dispatch.mjs',
]

export function applyStaticAngleOverlay(name, source) {
    const edit = (before, after, expected) => {
        source = replaceExactly(source, before, after, expected)
    }
    switch (name) {
        case 'podish-worker.mjs':
            edit("import {attachQueue,} from './sab-ring.mjs';",
                "import { createStaticAngleDispatch } from './static-angle-dispatch.mjs';\n" +
                "import { GlesOp } from './gles-contract.mjs';\n" +
                "import {attachQueue,} from './sab-ring.mjs';")
            edit('import {commandAngleGles,', 'import {isInputOnlyGlesPayload, commandAngleGles,')
            edit('async function getBrowserExports() {',
                fs.readFileSync(workerHost, 'utf8') + '\nasync function getBrowserExports() {')
            edit('            drawDesktop,\n            drawAngleWebGpuProbe:',
                '            drawDesktop,\n' +
                '            isStaticAngleTransport: () => staticAngleHost !== null,\n' +
                '            commandStaticGles,\n' +
                '            commandStaticGetError,\n' +
                '            commandStaticDisplay,\n' +
                '            submitStaticFence,\n' +
                '            waitStaticFence,\n' +
                '            closeStaticAngleHost,\n' +
                '            yieldHost: () => new Promise(resolve => setTimeout(resolve, 0)),\n' +
                '            drawAngleWebGpuProbe:')
            edit('!await prepareAngleWebGpuProbe(desktopGpuCanvas)',
                '!await prepareHardwareAngle(desktopGpuCanvas)', 2)
            break
        case 'angle-webgpu-display.mjs':
            edit(`    function observeCompletion(completion) {
        device.queue.onSubmittedWorkDone().then(
            () => Atomics.store(new Int32Array(completion), 0, 1),`,
            `    function observeCompletion(completion) {
        // The linked transport is in this worker and can consume the actual
        // Promise. The legacy worker retains its SAB retirement word.
        const report = typeof completion === 'function' ? completion
            : status => Atomics.store(new Int32Array(completion), 0, status);
        device.queue.onSubmittedWorkDone().then(
            () => report(1),`)
            edit('                Atomics.store(new Int32Array(completion), 0, -1);', '                report(-1);')
            edit('        deviceLost: device.lost,', '        deviceLost: device.lost,\n        waitForQueue: () => device.queue.onSubmittedWorkDone(),')
            break
        case 'angle-webgpu-probe.mjs':
            edit(']);\n\nexport function commandAngleGles(op,',
                ']);\n\nexport const isInputOnlyGlesPayload = op => inputOnlyGlesPayloads.has(op);\n\nexport function commandAngleGles(op,')
            break
        case 'static-angle-dispatch.mjs':
            edit('// Opt-in static host dispatch primitives. Not wired into the production\n// Worker transport until the managed ioctl marshalling/ownership is async.',
                '// Opt-in static host dispatch. The default Worker transport is unchanged.')
            edit('        present: id => invalidate(() => display.present(id)),',
                '        present: id => invalidate(() => display.present(id)),\n' +
                '        renderTest: (id, first, second) => invalidate(() => display.renderTest(id, first, second)),')
            edit('        close: () => queue.close(),', `        async close() {
            try { await queue.close(); }
            finally { await display.waitForQueue(); }
        },`)
            break
        case 'worker-client.js':
            edit("            workerUrl.searchParams.set('fuseProfile', '1')\n        if (rawWasm === '1' || rawWasm === 'true')",
                "            workerUrl.searchParams.set('fuseProfile', '1')\n" +
                "        if (search.get('angleStatic') === '1')\n" +
                "            workerUrl.searchParams.set('angleStatic', '1')\n" +
                "        if (rawWasm === '1' || rawWasm === 'true')")
            break
        default:
            throw new Error('Unknown static ANGLE overlay: ' + name)
    }
    return source
}

// Vite's ordinary emptyOutDir=false preserves user/rootfs assets. When
// switching from the experiment, remove only asset names emitted by the
// previous static bundle. Raw public files are recopied by Vite.
const ledger = dir => path.resolve(dir, '.cache/static-angle-vite-assets.json')
const out = dir => path.resolve(dir, '../wwwroot')
const validAsset = name => typeof name === 'string' && /^assets\/[A-Za-z0-9_.-]+$/.test(name) &&
    name !== 'assets/.' && name !== 'assets/..'

export function cleanPreviousStaticAngleAssets(dir) {
    const marker = ledger(dir)
    if (!fs.existsSync(marker)) return
    const names = JSON.parse(fs.readFileSync(marker, 'utf8'))
    if (!Array.isArray(names) || !names.every(validAsset))
        throw new Error('Invalid static ANGLE build asset ledger')
    for (const name of names) fs.rmSync(path.join(out(dir), name), {force: true})
    fs.unlinkSync(marker)
}

export function staticAngleOverlayPlugin(dir) {
    const client = path.join(dir, 'src', 'worker-client.js')
    return {
        name: 'podish-static-angle-overlay',
        enforce: 'pre',
        transform(code, id) {
            if (id === client) return {code: applyStaticAngleOverlay('worker-client.js', code), map: null}
        },
        writeBundle(options, bundle) {
            if (path.resolve(options.dir) !== out(dir))
                throw new Error('Unexpected static ANGLE frontend output directory')
            const names = Object.keys(bundle).filter(name => name.startsWith('assets/'))
            if (!names.every(validAsset)) throw new Error('Invalid static ANGLE asset name')
            fs.mkdirSync(path.dirname(ledger(dir)), {recursive: true})
            fs.writeFileSync(ledger(dir), JSON.stringify(names))
            for (const name of staticPublicFiles) {
                const source = fs.readFileSync(path.join(dir, 'public', name), 'utf8')
                fs.writeFileSync(path.join(out(dir), name), applyStaticAngleOverlay(name, source))
            }
        },
    }
}
