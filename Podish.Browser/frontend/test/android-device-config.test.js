import test from 'node:test'
import assert from 'node:assert/strict'
import {defaultDevice, policy, validateDevice, readLibrary, saveLibrary} from '../src/android-device-config.js'

const mutation = patch => ({...defaultDevice(), ...patch})
test('default, alternative budgets and orientations', () => {
    assert.equal(validateDevice(defaultDevice()), '')
    for (const memoryMiB of policy.memoryMiB)
        for (const orientation of Object.keys(policy.orientations))
            for (const fps of policy.fps)
                assert.equal(validateDevice(mutation({memoryMiB, orientation, fps})), '')
})
test('rejects unknown fields/version, bad types, traversal and non-local URLs', () => {
    for (const patch of [
        {version: 2}, {unexpected: true}, {name: ' '}, {name: 'x\n'}, {name: 'x'.repeat(61)},
        {memoryMiB: '1536'}, {memoryMiB: 256}, {fps: 60}, {orientation: '__proto__'},
        {imagePath: 'https://example.com/image.json'}, {imagePath: '//example.com/image.json'},
        {imagePath: '/a/../image.json'}, {imagePath: '/%2e%2e/image.json'},
        {imagePath: '/image.json?key=sensitive'}, {imagePath: '/image.json\n'}
    ]) assert.notEqual(validateDevice(mutation(patch)), '', JSON.stringify(patch))
})
test('configuration-only library persistence and invalid saved data', () => {
    let value = null
    const storage = {getItem: () => value, setItem: (key, data) => { value = data }}
    assert.deepEqual(readLibrary(storage), [])
    const items = [{id: 'test-1', device: defaultDevice()}]
    saveLibrary(storage, items)
    assert.deepEqual(readLibrary(storage), items)
    value = '[{"id":"test-1","device":{}}]'
    assert.throws(() => readLibrary(storage))
})
