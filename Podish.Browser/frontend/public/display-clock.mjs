// Window and Worker performance.now() have different origins. Store the low
// 32 bits of absolute microseconds; subtraction is valid across wraparound.
const edge = 2;
const micros = time => Math.round(time * 1000) | 0;

export function takeDisplayAge(frame, now = performance.timeOrigin + performance.now()) {
    if (!frame) return -1;
    const timestamp = Atomics.exchange(frame, edge, 0);
    if (!timestamp) return -1;
    const age = (micros(now) - timestamp) | 0;
    return age > 250000 || age < -2000 ? -1 : Math.max(0, age);
}

export function startDisplayClock(frame, signal, host = globalThis) {
    if (!frame || !host.requestAnimationFrame) return () => {};
    function tick(time) {
        const timestamp = micros(host.performance.timeOrigin + time) || 1;
        if (!Atomics.exchange(frame, edge, timestamp)) signal();
        id = host.requestAnimationFrame(tick);
    }
    let id = host.requestAnimationFrame(tick);
    return () => {
        host.cancelAnimationFrame(id);
        Atomics.store(frame, edge, 0);
    };
}
