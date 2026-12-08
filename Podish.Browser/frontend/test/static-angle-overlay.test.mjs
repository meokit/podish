import {test} from 'node:test'
import assert from 'node:assert/strict'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import {fileURLToPath} from 'node:url'
import {applyStaticAngleOverlay, cleanPreviousStaticAngleAssets, staticPublicFiles} from '../static-angle/overlay.mjs'

const frontend = path.dirname(path.dirname(fileURLToPath(import.meta.url)))
test('static overlays add host entries without mutating the normal files', () => {
    for (const name of staticPublicFiles) {
        const file = path.join(frontend, 'public', name)
        const original = fs.readFileSync(file, 'utf8')
        const linked = applyStaticAngleOverlay(name, original)
        assert.notEqual(original, linked)
        assert.equal(fs.readFileSync(file, 'utf8'), original)
        assert.throws(() => applyStaticAngleOverlay(name, linked), /overlay context changed/)
    }
    const original = fs.readFileSync(path.join(frontend, 'src', 'worker-client.js'), 'utf8')
    assert(!original.includes("search.get('angleStatic')"))
    assert(applyStaticAngleOverlay('worker-client.js', original).includes("search.get('angleStatic')"))
})

test('mode switching deletes only recorded generated bundle assets', () => {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'podish-static-overlay-'))
    try {
        const dir = path.join(root, 'frontend'), out = path.join(root, 'wwwroot')
        fs.mkdirSync(path.join(dir, '.cache'), {recursive: true})
        fs.mkdirSync(path.join(out, 'assets'), {recursive: true})
        const marker = path.join(dir, '.cache', 'static-angle-vite-assets.json')
        const linked = path.join(out, 'assets', 'linked.js')
        const original = path.join(out, 'assets', 'normal.js')
        const rootfs = path.join(out, 'image.json')
        for (const file of [linked, original, rootfs]) fs.writeFileSync(file, 'test')
        fs.writeFileSync(marker, JSON.stringify(['assets/linked.js']))
        cleanPreviousStaticAngleAssets(dir)
        assert(!fs.existsSync(linked))
        assert(!fs.existsSync(marker))
        assert(fs.existsSync(original) && fs.existsSync(rootfs))
        fs.writeFileSync(marker, JSON.stringify(['assets/../image.json']))
        assert.throws(() => cleanPreviousStaticAngleAssets(dir), /Invalid static ANGLE build asset ledger/)
        assert(fs.existsSync(rootfs))
    } finally {
        fs.rmSync(root,{recursive:true,force:true})
    }
})
