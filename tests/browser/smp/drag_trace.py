"""Cross-worker timing hooks for the locally served Settings probe only."""

import json


def install(site, scripts):
    def replace(name, old, new):
        path = '/' + name
        js = scripts[path] if path in scripts else (site / name).read_text()
        if js.count(old) != 1:
            raise ValueError(f'Expected one {old!r} in {name}')
        scripts[path] = js.replace(old, new)

    # Timestamps use each worker's timeOrigin + now(), translated on export.
    # Touch tuples include coordinates and button state to detect coalescing.
    owner = 'podish-worker.mjs'
    replace(
        owner,
        'return writePacketIntoMemory(sidecarQueues.input.tryReadPacket(), ptr, maxBytes | 0);',
        """
    const packet = sidecarQueues.input.tryReadPacket();
    if (self.dragTrace && packet?.eventType === 7 && packet.payload.length === 5) {
        const b = packet.payload;
        self.dragTrace.touch.push([performance.now(), b[0]+256*b[1], b[2]+256*b[3], b[4]]);
    }
    return writePacketIntoMemory(packet, ptr, maxBytes | 0);""",
    )
    replace(
        owner,
        'takeDisplayAge: () => takeDisplayAge(frameState),',
        """takeDisplayAge: () => {
                const age = takeDisplayAge(frameState);
                if (age >= 0) self.dragTrace?.ticks.push([performance.now(), age / 1000]);
                return age;
            },""",
    )
    replace(
        owner,
        'export function waitForInterruptSync(mask = 0xFFFFFFFF, timeoutMs = -1) {',
        """
export function waitForInterruptSync(mask = 0xFFFFFFFF, timeoutMs = -1) {
    if (!self.dragTrace) return originalWait(mask, timeoutMs);
    const start = performance.now();
    const result = originalWait(mask, timeoutMs);
    self.dragTrace.sleep.push([start, performance.now()-start, mask, timeoutMs]);
    return result;
}
function originalWait(mask, timeoutMs) {""",
    )
    probe = 'angle-webgpu-probe.mjs'
    replace(
        probe,
        'worker.postMessage({ fenceOp: op, context, draw, read, id, response, completion });',
        """
    const trace = self.dragTrace;
    const sent = trace && performance.now();
    worker.postMessage({ fenceOp: op, context, draw, read, id, response, completion });""",
    )
    replace(
        probe,
        'completions.set(token, { status: new Int32Array(completion), deadline: performance.now() + 10000 });',
        """
    const row = trace && [sent, performance.now()-sent, op, context, draw, id, token];
    trace?.fences.push(row);
    completions.set(token, { status: new Int32Array(completion), deadline: performance.now() + 10000, row });""",
    )
    replace(
        probe,
        'completions.delete(token);',
        """
        if (entry.row) entry.row.push(performance.now()-entry.row[0], status);
        completions.delete(token);""",
    )
    worker = 'angle-webgpu-worker.mjs'
    replace(
        worker,
        'new Int32Array(response, 0, 2)[1] = await display.submitFence(',
        """
            const trace = self.dragTrace;
            const row = trace && [performance.now(), fenceOp, context, draw, id, null, null];
            if (trace) {
                trace.fences.push(row);
                self.fenceRows.set(completion, row);
            }
            new Int32Array(response, 0, 2)[1] = await display.submitFence(""",
    )
    replace(
        worker,
        'fenceOp, context, draw, read, id, completion);',
        """fenceOp, context, draw, read, id, completion);
            if (row) row[5] = performance.now()-row[0];""",
    )
    replace(
        'angle-webgpu-display.mjs',
        '() => Atomics.store(new Int32Array(completion), 0, 1),',
        """() => {
                Atomics.store(new Int32Array(completion), 0, 1);
                const row = self.fenceRows?.get(completion);
                if (row) row[6] = performance.now()-row[0];
            },""",
    )
    replace(
        worker,
        'const begin = self.executions &&',
        """if (self.dragTrace && (glesOp === 105 || glesOp === 275))
                self.dragTrace.draws.push([performance.now(), glesOp, context, draw]);
            const begin = self.executions &&""",
    )


def start(owner, gpu):
    gpu.evaluate('self.fenceRows = new WeakMap(); self.dragTrace = {fences:[], draws:[]}; void 0')
    owner.evaluate('self.dragTrace = {touch:[], ticks:[], sleep:[], fences:[]}; void 0')


def save(path, owner, gpu, origin, commands):
    data = {}
    for name, worker in [('owner', owner), ('gpu', gpu)]:
        payload = worker.evaluate(
            """origin => {
            const data = self.dragTrace;
            self.dragTrace = null;
            for (const rows of Object.values(data))
                for (const row of rows) row[0] += performance.timeOrigin-origin;
            return JSON.stringify(data);
        }""",
            origin,
        )
        data[name] = json.loads(payload)
    if not all(data['owner'][key] for key in ('touch', 'ticks', 'fences')) or not data['gpu']['fences']:
        raise RuntimeError('Incomplete touch/display/fence trace')
    path.write_text(json.dumps(dict(**data, **commands), separators=(',', ':')))
