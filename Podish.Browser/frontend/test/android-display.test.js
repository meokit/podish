import assert from 'node:assert/strict'
import {test} from 'node:test'
import {attachAndroidDisplay} from '../src/android-display.js'

test('Android prefers WebGPU and only falls back on a fresh canvas', async t => {
    for (const [object, name, value] of [[globalThis.navigator, 'gpu', {}], [WebAssembly, 'promising', () => {}]]) {
        const original = Object.getOwnPropertyDescriptor(object, name)
        Object.defineProperty(object, name, {value, configurable: true})
        t.after(() => {
            if (original) Object.defineProperty(object, name, original)
            else delete object[name]
        })
    }
    for (const [options, ready, expected] of [
        [undefined, true, [['gpu', 1], ['prepare', false]]],
        [undefined, false, [['gpu', 1], ['prepare', false], ['software', 2]]],
        [{preferWebGpu: false}, true, [['software', 1]]]
    ]) {
        const events = []
        let id = 0
        const client = {
            attachDesktop(canvas, gpu) { events.push([gpu ? 'gpu' : 'software', canvas.id]) },
            async invoke(method, args) {
                assert.equal(method, 'PrepareAndroidWebGpu')
                events.push(['prepare', args[0]])
                return ready
            }
        }
        const freshCanvas = () => ({id: ++id, transferControlToOffscreen() {}})
        const gpu = await attachAndroidDisplay(client, freshCanvas, options)
        assert.equal(gpu, ready && options?.preferWebGpu !== false)
        assert.deepEqual(events, expected)
    }
})
