import test from 'node:test'
import assert from 'node:assert/strict'
import {defaultDevice, defaultPersistentDataQuotaBytes, effectiveDataQuotaBytes, policy, validateDevice, readLibrary, saveLibrary, withDataVolumeId} from '../src/android-device-config.js'

const mutation = patch => ({...defaultDevice(), ...patch})
test('default, alternative budgets and orientations', () => {
    assert.equal(policy.vcpus, 2)
    assert.equal(validateDevice(defaultDevice()), '')
    assert.deepEqual(policy.orientations.landscape, {width: 960, height: 540})
    assert.deepEqual(policy.orientations.portrait, {width: 540, height: 960})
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
test('persistent quota defaults to 4 GiB, independent of memory; explicit quota is retained', () => {
    assert.equal(defaultPersistentDataQuotaBytes, 4294967296)
    assert.equal(effectiveDataQuotaBytes(defaultDevice()), 0)
    for (const memoryMiB of policy.memoryMiB) {
        const device = mutation({memoryMiB, dataVolumeId: 'test-data'})
        assert.equal(validateDevice(device), '')
        assert.equal(effectiveDataQuotaBytes(device), defaultPersistentDataQuotaBytes)
        for (const quota of [0, 8192, Number.MAX_SAFE_INTEGER]) {
            const explicit = {...device, dataQuotaBytes: quota}
            assert.equal(validateDevice(explicit), '')
            assert.equal(effectiveDataQuotaBytes(explicit), quota)
        }
    }
})
test('volume selection and clearing do not silently reuse unlimited or reset custom quotas', () => {
    const selected = withDataVolumeId(defaultDevice(), 'device')
    assert.equal(selected.dataQuotaBytes, defaultPersistentDataQuotaBytes)
    assert.equal(withDataVolumeId({...selected, dataQuotaBytes: 8192}, 'device2').dataQuotaBytes, 8192)
    assert.equal(withDataVolumeId({...selected, dataQuotaBytes: 0}, 'device2').dataQuotaBytes, 0)
    const cleared = withDataVolumeId(selected, '')
    assert.equal(cleared.dataVolumeId, null)
    assert.equal(cleared.dataQuotaBytes, 0)
    assert.equal(withDataVolumeId(cleared, 'device').dataQuotaBytes, defaultPersistentDataQuotaBytes)
})
test('saved profiles preserve omitted and explicitly unlimited quotas', () => {
    let value = null
    const storage = {getItem: () => value, setItem: (key, data) => { value = data }}
    const items = [
        {id: 'implicit', device: mutation({dataVolumeId: 'implicit'})},
        {id: 'legacy', device: mutation({dataVolumeId: 'legacy', dataQuotaBytes: 0})},
    ]
    saveLibrary(storage, items)
    const reopened = readLibrary(storage)
    assert.deepEqual(reopened, items)
    assert.equal(effectiveDataQuotaBytes(reopened[0].device), defaultPersistentDataQuotaBytes)
    assert.equal(effectiveDataQuotaBytes(reopened[1].device), 0)
})
test('persistent data quota validation rejects invalid fields and quota without a volume', () => {
    for (const quota of [null, undefined, -1, 1.5, Infinity, NaN, '4294967296', Number.MAX_SAFE_INTEGER + 1]) {
        assert.notEqual(validateDevice(mutation({dataVolumeId: 'device', dataQuotaBytes: quota})), '')
    }
    assert.notEqual(validateDevice(mutation({dataQuotaBytes: 1})), '')
    assert.notEqual(validateDevice(mutation({dataVolumeId: '../escape'})), '')
    assert.equal(validateDevice(mutation({dataVolumeId: null, dataQuotaBytes: 0})), '')
})
test('Browser timeout multiplier remains optional and is a bounded integer', () => {
    assert.equal(validateDevice(defaultDevice()), '')
    for (const value of policy.hwTimeoutMultipliers)
        assert.equal(validateDevice(mutation({browserHwTimeoutMultiplier: value})), '')
    for (const value of [0, -1, 11, 1.5, '5', null])
        assert.notEqual(validateDevice(mutation({browserHwTimeoutMultiplier: value})), '')
})

test('single-device preferences migrate without overwriting legacy profiles, default to persistent data', async () => {
    const {preferencesKey, readPreferences, savePreferences, storageKey} = await import('../src/android-device-config.js')
    const values = new Map()
    const storage = {getItem: key => values.get(key) ?? null, setItem: (key, value) => values.set(key, value)}
    const fresh = readPreferences(storage, () => 'example')
    assert.equal(fresh.dataVolumeId, 'andish-example')
    assert.equal(effectiveDataQuotaBytes(fresh), defaultPersistentDataQuotaBytes)
    const old = [ {id: 'first', device: withDataVolumeId(defaultDevice(), 'old-volume')}, {id: 'second', device: defaultDevice()} ]
    saveLibrary(storage, old)
    const migrated = readPreferences(storage)
    assert.equal(migrated.dataVolumeId, 'old-volume')
    savePreferences(storage, {...migrated, orientation: 'portrait'})
    assert.equal(readPreferences(storage).orientation, 'portrait')
    assert.equal(readPreferences(storage).dataVolumeId, 'old-volume')
    assert.deepEqual(JSON.parse(values.get(storageKey)), old)
    values.set(preferencesKey, '{}')
    assert.throws(() => readPreferences(storage))
})

test('browser mainkeys preference is optional and boolean', () => {
    for (const value of [false, true]) assert.equal(validateDevice(mutation({browserHostNavigation: value})), '')
    for (const value of [null, 1, 'true']) assert.notEqual(validateDevice(mutation({browserHostNavigation: value})), '')
})
