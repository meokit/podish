import assert from 'node:assert/strict';
import {createTouchQueue, desktopTouchHandlers} from '../../Podish.Browser/frontend/src/desktop-touch.js';

const writes = [];
let blocked = true, callback = null;
const queue = createTouchQueue(value => {
    if (blocked) return false;
    writes.push(value);
    return true;
}, fn => (callback = fn, 1), () => { callback = null; });
queue.push(1, 2, true);
queue.push(3, 4, true);
queue.push(5, 6, false);
assert.deepEqual(writes, []);
blocked = false;
callback();
assert.deepEqual(writes, [{x: 3, y: 4, pressed: true}, {x: 5, y: 6, pressed: false}]);
blocked = true;
for (let i = 0; i < 130; i++) queue.push(i, i, i % 2 === 0);
blocked = false;
callback();
assert.equal(writes.at(-1).pressed, false);
queue.dispose();
const count = writes.length;
queue.push(0, 0, true);
assert.equal(writes.length, count);

const events = [];
const pointer = {current: null};
const handlers = desktopTouchHandlers(pointer, (...args) => events.push(args));
const canvas = {width: 540, height: 320, getBoundingClientRect: () => ({left: 10, top: 20, width: 270, height: 160}), setPointerCapture: () => {}};
const event = {currentTarget: canvas, pointerId: 1, isPrimary: true, button: 0, clientX: 145, clientY: 100, preventDefault() {}};
handlers.onPointerDown(event);
handlers.onPointerMove({...event, clientX: 300, clientY: 220});
handlers.onPointerCancel({...event, clientX: undefined, clientY: undefined});
handlers.onLostPointerCapture(event);
assert.deepEqual(events, [[270, 160, true], [539, 319, true], [539, 319, false]]);
assert.equal(pointer.current, null);
console.log('PASS: Browser touch coordinate, cancellation, backpressure and final release');
