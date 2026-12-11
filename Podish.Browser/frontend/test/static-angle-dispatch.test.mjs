import { test } from 'node:test';
import assert from 'node:assert/strict';
import { StaticAngleCallQueue } from '../../../tests/gles/static-angle-transport/static-angle-dispatch.mjs';

const deferred = () => {
    let resolve, reject;
    const promise = new Promise((ok, fail) => { resolve = ok; reject = fail; });
    return {promise, resolve, reject};
};

test('static ANGLE queue serializes even different contexts and drains on close', async () => {
    const q = new StaticAngleCallQueue(), a = deferred(), entered = [];
    const first = q.enqueue(async () => { entered.push(1); return await a.promise; });
    const second = q.enqueue(() => { entered.push(2); return 20; });
    assert.deepEqual(q.trySync(() => assert.fail('reentered native call')), {completed:false});
    await Promise.resolve();
    assert.deepEqual(entered, [1]);
    const closing = q.close();
    assert.throws(() => q.enqueue(() => 0), /closing/);
    a.resolve(10);
    assert.equal(await first, 10);
    assert.equal(await second, 20);
    await closing;
    assert.deepEqual(entered, [1,2]);
});

test('only idle synchronous call completes immediately; recursive entry stays busy', () => {
    const q = new StaticAngleCallQueue();
    assert.deepEqual(q.trySync(() => {
        assert.deepEqual(q.trySync(() => assert.fail('recursive call')), {completed:false});
        return 3;
    }), {completed:true,result:3});
});

test('fatal ANGLE error fails queued operations without replay', async () => {
    const q = new StaticAngleCallQueue(), a = deferred();
    const first = q.enqueue(() => a.promise);
    const second = q.enqueue(() => assert.fail('called after fatal failure'));
    a.reject(new Error('native trap'));
    await assert.rejects(first, /native trap/);
    await assert.rejects(second, /native trap/);
    assert.throws(() => q.trySync(() => 0), /native trap/);
    await assert.rejects(q.close(), /native trap/);
});

test('device loss waits for the actual active operation', async () => {
    const q = new StaticAngleCallQueue(), a = deferred();
    const active = q.enqueue(() => a.promise);
    await Promise.resolve();
    q.fail('device lost');
    let closed = false;
    const close = q.close().finally(() => { closed = true; });
    await Promise.resolve();
    assert.equal(closed, false);
    a.resolve(0);
    await assert.rejects(active, /device lost/);
    await assert.rejects(close, /device lost/);
});

test('unexpected suspension of claimed sync export is tracked until settlement', async () => {
    const q = new StaticAngleCallQueue(), a = deferred();
    assert.throws(() => q.trySync(() => a.promise), /suspended/);
    let closed = false;
    const close = q.close().finally(() => { closed = true; });
    await Promise.resolve();
    assert.equal(closed, false);
    a.resolve(0);
    await assert.rejects(close, /suspended/);
});
