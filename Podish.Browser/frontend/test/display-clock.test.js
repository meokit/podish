import test from 'node:test'
import assert from 'node:assert/strict'
import {startDisplayClock, takeDisplayAge} from '../public/display-clock.mjs'
import {sharedTransportFixture} from './shared-transport-fixture.mjs'

test('display clock coalesces while the worker is busy and survives timestamp wrap', () => {
    const {transport: {frame}, memory} = sharedTransportFixture()
    const origin = (2 ** 32 - 250) / 1000
    let next, signals = 0
    const stop = startDisplayClock(frame, () => signals++, {
        performance: {timeOrigin: origin},
        requestAnimationFrame(callback) { next = callback; return 12 },
        cancelAnimationFrame(id) { assert.equal(id, 12); next = null },
    })
    frame[0] = 960
    frame[1] = 540
    next(0)
    assert.equal(takeDisplayAge(frame, origin + 1), 1000)
    memory.grow(1)
    next(16)
    next(33)
    assert.equal(signals, 2)
    assert.equal(takeDisplayAge(frame, origin + 35), 2000)
    assert.equal(takeDisplayAge(frame, origin + 35), -1)
    next(50)
    assert.equal(takeDisplayAge(frame, origin + 1000), -1)
    next(1017)
    stop()
    assert.equal(next, null)
    assert.equal(takeDisplayAge(frame, origin + 1018), -1)
    assert.deepEqual([...frame.slice(0, 2)], [960, 540])
})
