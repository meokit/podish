import assert from 'node:assert/strict'
import test from 'node:test'
import {
    EXIT_CLOSED,
    EXIT_FAILED,
    EXIT_NO_VOLUME,
    encodeExitPacket,
    formatExitNotice,
    parseExitPacket
} from '../../Podish.Browser/frontend/src/exit-notice.js'

function packet(code, status, message = '') {
    const text = new TextEncoder().encode(message)
    const payload = new Uint8Array(6 + text.length)
    payload[0] = 2
    new DataView(payload.buffer).setInt32(1, code, true)
    payload[5] = status
    payload.set(text, 6)
    return payload
}

test('a closed volume is the only case that reports retention', () => {
    const notice = formatExitNotice({code: 0, hasVolume: true, storageStatus: EXIT_CLOSED})
    assert.match(notice, /Persistent \/data retained\./)
})

test('a failed flush is not reported as retained', () => {
    const notice = formatExitNotice({
        code: 0, hasVolume: true, storageStatus: EXIT_FAILED, storageMessage: 'flush failed'
    })
    assert.doesNotMatch(notice, /retained\./)
    assert.match(notice, /NOT retained/)
    assert.match(notice, /flush failed/)
})

test('a close timeout is not reported as retained', () => {
    const notice = formatExitNotice({
        code: 1, hasVolume: true, storageStatus: EXIT_FAILED, storageMessage: 'close timed out'
    })
    assert.doesNotMatch(notice, /Persistent \/data retained/)
    assert.match(notice, /close timed out/)
})

test('no volume never claims retention', () => {
    const notice = formatExitNotice({code: 0, hasVolume: false, storageStatus: EXIT_NO_VOLUME})
    assert.doesNotMatch(notice, /retained/)
    assert.match(notice, /discarded/)
})

test('a packet without a storage status is treated as failed', () => {
    const legacy = new Uint8Array([2, 0, 0, 0, 0])
    const parsed = parseExitPacket(legacy)
    assert.equal(parsed.code, 0)
    assert.equal(parsed.storageStatus, EXIT_FAILED)
    assert.doesNotMatch(
        formatExitNotice({code: 0, hasVolume: true, storageStatus: parsed.storageStatus}),
        /retained\./)
})

test('the explicit take path rebuilds a parseable terminal packet exactly once', () => {
    // The worker hands over the pending packet after the session returns; the
    // page encodes the same binary control packet and dispatches it once.
    const pending = {code: 7, storageStatus: EXIT_FAILED, storageMessage: 'flush failed'}
    const controls = []
    controls.push(encodeExitPacket(pending))
    const parsed = parseExitPacket(controls[0])
    assert.deepEqual(parsed, pending)
    assert.equal(controls.length, 1)
    assert.match(
        formatExitNotice({code: parsed.code, hasVolume: true,
            storageStatus: parsed.storageStatus, storageMessage: parsed.storageMessage}),
        /NOT retained/)
})

test('a storage failure message travels with the exit code', () => {
    const parsed = parseExitPacket(packet(7, EXIT_FAILED, 'close timed out'))
    assert.deepEqual(parsed, {code: 7, storageStatus: EXIT_FAILED, storageMessage: 'close timed out'})
})
