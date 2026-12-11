import contract from '../../../spec/android/device-v1.json' with {type: 'json'}

export const policy = contract.browser
export const defaultBrowserHwTimeoutMultiplier = contract.optional.browserHwTimeoutMultiplier
export const defaultDevice = () => ({...contract.defaults})
export const storageKey = 'podish.android.devices.v1'
// Matches AndroidDeviceConfig.DefaultPersistentDataQuotaBytes. This is a
// logical SilkFS byte limit, not a memory allocation or a host reservation.
export const defaultPersistentDataQuotaBytes = 4 * 1024 ** 3

export function effectiveDataQuotaBytes(device) {
    return device.dataQuotaBytes ?? (device.dataVolumeId ? defaultPersistentDataQuotaBytes : 0)
}

export function withDataVolumeId(device, id) {
    const dataVolumeId = id || null
    return {...device, dataVolumeId, dataQuotaBytes: dataVolumeId
        ? (device.dataVolumeId ? effectiveDataQuotaBytes(device) : defaultPersistentDataQuotaBytes)
        : 0}
}

export function validateDevice(device) {
    if (!device || typeof device !== 'object' || Array.isArray(device)
        || !Object.keys(device).every(key => Object.hasOwn(contract.defaults, key) || Object.hasOwn(contract.optional, key))
        || !Object.keys(contract.defaults).every(key => Object.hasOwn(device, key))
        || device.version !== contract.version)
        return 'Unsupported device configuration. Expected a complete version 1 profile.'
    if (typeof device.name !== 'string' || device.name.length < 1 || device.name.length > 60
        || device.name.trim() !== device.name || [...device.name].some(c => { const code = c.charCodeAt(0); return code < 32 || (code >= 127 && code <= 159) }))
        return 'Enter a device name (1–60 printable characters, no leading or trailing spaces).'
    if (typeof device.imagePath !== 'string' || device.imagePath.length > 512
        || !/^\/(?:[A-Za-z0-9_-][A-Za-z0-9_.-]*\/)*image\.json$/u.test(device.imagePath)
        || /[\r\n]/u.test(device.imagePath))
        return 'Enter a same-origin image.json path, for example /android/image.json.'
    if (!policy.memoryMiB.includes(device.memoryMiB)) return 'Choose a supported memory budget.'
    if (typeof device.orientation !== 'string' || !Object.hasOwn(policy.orientations, device.orientation))
        return 'Choose landscape or portrait.'
    if (!policy.fps.includes(device.fps)) return 'Choose a supported frame rate.'
    if (device.dataVolumeId != null && (typeof device.dataVolumeId !== 'string'
        || !/^[a-zA-Z0-9_-]{1,80}$/u.test(device.dataVolumeId) || /[\r\n]/u.test(device.dataVolumeId)))
        return 'Use a volume ID of 1–80 letters, digits, hyphens or underscores.'
    const quota = Object.hasOwn(device, 'dataQuotaBytes') ? device.dataQuotaBytes : effectiveDataQuotaBytes(device)
    if (!Number.isSafeInteger(quota) || quota < 0 || (quota !== 0 && !device.dataVolumeId))
        return 'A nonnegative integer quota requires a persistent volume ID.'
    if (Object.hasOwn(device, 'externalStorage') && !['guest', 'bind', 'fuse'].includes(device.externalStorage))
        return 'Choose a supported external storage mode.'
    if (Object.hasOwn(device, 'browserHostNavigation') && typeof device.browserHostNavigation !== 'boolean')
        return 'Browser host navigation must be enabled or disabled.'
    if (Object.hasOwn(device, 'browserHwTimeoutMultiplier') && !policy.hwTimeoutMultipliers.includes(device.browserHwTimeoutMultiplier))
        return 'Choose a supported Browser framework timeout multiplier.'
    return ''
}

export function readLibrary(storage) {
    const raw = storage.getItem(storageKey)
    if (raw === null) return []
    const parsed = JSON.parse(raw)
    if (!Array.isArray(parsed) || parsed.length > 40) throw new Error('Invalid saved device library.')
    const seen = new Set()
    for (const item of parsed) {
        if (!item || typeof item.id !== 'string' || !/^[a-zA-Z0-9-]{1,80}$/u.test(item.id)
            || seen.has(item.id) || validateDevice(item.device))
            throw new Error('Invalid saved device library.')
        seen.add(item.id)
    }
    return parsed
}

export function saveLibrary(storage, devices) {
    storage.setItem(storageKey, JSON.stringify(devices))
}

export function runtimeBlocker() {
    if (!globalThis.crossOriginIsolated || typeof SharedArrayBuffer === 'undefined')
        return 'This browser needs a cross-origin isolated Podish deployment (COOP/COEP).'
    if (typeof Worker === 'undefined' || typeof WebAssembly === 'undefined' || typeof Atomics === 'undefined')
        return 'This browser does not provide the required worker, WebAssembly and Atomics APIs.'
    return ''
}

// Single-device product preferences. Keep the old library intact so updating
// Andish never deletes or renames an existing persistent volume.
export const preferencesKey = 'podish.android.preferences.v1'

export function readPreferences(storage, makeId = () => globalThis.crypto.randomUUID(), orientation = contract.defaults.orientation) {
    const value = storage.getItem(preferencesKey)
    if (value !== null) {
        const device = JSON.parse(value)
        const error = validateDevice(device)
        if (error) throw new Error(error)
        return device
    }
    const previous = readLibrary(storage)[0]?.device
    return previous ?? withDataVolumeId({...defaultDevice(), orientation}, 'andish-' + makeId())
}

export function savePreferences(storage, device) {
    const error = validateDevice(device)
    if (error) throw new Error(error)
    storage.setItem(preferencesKey, JSON.stringify(device))
}
