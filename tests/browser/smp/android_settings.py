"""Cold Android 13 boot and Settings drags on a WebGPU Browser publish."""

import hashlib
import json
import sys
import time
from io import BytesIO
from threading import Thread

import drag_trace
from android_boot import ROOT, check_worker_cache, probe_server

sys.path.insert(0, str(ROOT / 'tests/android'))
from browser_boot_milestones import boot_milestones  # noqa: E402
from browser_worker_profiler import WorkerCpuProfiler  # noqa: E402

PAGE = """<!doctype html><meta charset=utf-8><link rel=icon href=data:,>
<style>body {margin:0}</style><canvas width=960 height=540></canvas>
<script type=module>
import {createPodishWorkerClient, setDefaultVcpus} from '/src/worker-client.js';
import {policy} from '/src/android-device-config.js';
setDefaultVcpus(policy.vcpus);
const client=window.client=createPodishWorkerClient();
const now=window.now=()=>performance.now();
const ev=window.ev={logs:[],errors:[],exit:false};
client.onError(e=>ev.errors.push(String(e)));
client.onLog((level,s)=>{if(level>=3 || s.includes('[guest kmsg]') || s.includes('Mounted Browser')) ev.logs.push([now(),s]);});
client.onFrame(()=>ev.first=now());
client.onControl(p=>{
    if(p[0]===2 && p.length>=5) {
        ev.exit=true;
        ev.exitCode=new DataView(p.buffer,p.byteOffset,p.byteLength).getInt32(1,true);
    }
});
window.boot=async config=>{
    await client.ready;
    ev.ready=now();
    client.attachDesktop(document.querySelector('canvas'),true);
    if(!await client.invoke('PrepareAndroidWebGpu',[true])) throw Error('WebGPU unavailable');
    ev.gpu=now();
    const r=JSON.parse(await client.invoke('StartAndroidDeviceWithWebGpu',
        [new URL(config.imagePath,location.origin).href, JSON.stringify(config),24,80]));
    if(!r.ok) throw Error(r.error);
    client.writeResize(24,80);
    client.startRunLoop();
    ev.start=now();
};
window.drag=async ([x,y,z,ms])=>{
    const t=now();
    client.writeTouch(x,y,true);
    let n=0;
    const inputs=window.traceInputs ? [t] : undefined;
    const touches=window.traceInputs ? [[t,x,y,1]] : undefined;
    while(now()-t<ms){
        await new Promise(requestAnimationFrame);
        inputs?.push(now());
        const position=Math.round(y+(z-y)*Math.min(1,(now()-t)/ms));
        touches?.push([now(),x,position,1]);
        client.writeTouch(x,position,true);
        n++;
    }
    touches?.push([now(),x,z,0]);
    client.writeTouch(x,z,false);
    return {x,y,z,start:t,end:now(),moves:n,inputs,touches};
};
</script>"""


def serve(site, image, profile, trace_stalls=False):
    # Measure final compositor submissions in the served copy. Keep the publish untouched.
    name = 'angle-webgpu-display.mjs'
    js = (site / name).read_text()
    submit = 'device.queue.submit([commands.finish()]);'
    if js.count(submit) != 1:
        raise ValueError('Cannot identify exactly one WebGPU compositor submit')
    js = js.replace(
        submit,
        submit
        + """
            const row = [performance.timeOrigin + performance.now()];
            (globalThis.presents ??= []).push(row);
            device.queue.onSubmittedWorkDone().then(() => row.push(performance.timeOrigin + performance.now()));
    """,
    )

    scripts = {'/' + name: js}
    if profile:
        # Time only the synchronous GLES reply. Do not count fence or display commands.
        name = 'angle-webgpu-probe.mjs'
        js = (site / name).read_text()
        call = 'waitForAngleReply(response, payload.length !== 0)'
        if js.count(call) != 1:
            raise ValueError('Cannot identify synchronous GLES wait')
        scripts['/' + name] = (
            js.replace(call, 'measureReply(op, response, payload.length !== 0)')
            + """
function measureReply(op, response, borrowed) {
    if (!self.waits) return waitForAngleReply(response, borrowed);
    const start = performance.now();
    const status = waitForAngleReply(response, borrowed);
    self.waits.push([performance.timeOrigin + start, op, performance.now() - start]);
    return status;
}
"""
        )
        name = 'angle-webgpu-worker.mjs'
        js = (site / name).read_text()
        start = 'new Int32Array(response, 0, 2)[1] = await display.gles('
        end = 'payload, resident, output);'
        if js.count(start) != 1 or js.count(end) != 1:
            raise ValueError('Cannot identify ANGLE GLES dispatch')
        scripts['/' + name] = js.replace(
            start, 'const begin = self.executions && !residentUpload && !readback ? performance.now() : null;\n' + start
        ).replace(
            end, end + """
            if (begin !== null)
                self.executions?.push([performance.timeOrigin + begin, glesOp, performance.now() - begin]);
        """
        )
        # Isolate the native indexed draw from EGL binding, argument decoding
        # and the element array buffer check. Leave that check intact.
        name = 'angle-webgpu-gles.mjs'
        js = (site / name).read_text()
        marker = '        return await gl(...values) ?? 0;\n    }\n\n    if (!resident &&'
        if js.count(marker) != 1:
            raise ValueError('Cannot identify the indexed draw dispatch')
        scripts['/' + name] = js.replace(marker, """
        if (indexedDraw && self.indexedDraws) {
            const t = performance.now();
            const result = await gl(...values);
            self.indexedDraws?.push([performance.timeOrigin + t, op, performance.now() - t]);
            return result ?? 0;
        }
""" + marker)
    if trace_stalls:
        drag_trace.install(site, scripts)
    server = probe_server(site, image, PAGE, scripts)
    Thread(target=server.serve_forever, daemon=True).start()
    return server


def benchmark(pw, args):
    site, image, out, cpus = args.site.resolve(), args.image.resolve(), args.out, args.vcpus
    if not (image / 'image-cache.json').is_file():
        raise FileNotFoundError(
            'Prepare image-cache.json with Podish.Browser/scripts/build_image_cache_manifest.py'
        )
    sidecar = json.loads((image / 'image-cache.json').read_text())
    extra = '&imageCacheProfile=boot' if 'boot' in sidecar.get('prefetchProfiles', {}) else ''
    if args.boot_log and not extra:
        extra = '&imageCacheTrace=1'
    out.mkdir(parents=True)
    if args.adaptive_backoff:
        extra += '&adaptiveBackoff=1'
    server = serve(site, image, args.trace_stalls or args.cpu_profile in ('scroll', 'both'), args.trace_stalls)
    browser = pw.chromium.launch(channel='chrome')
    cdp = browser.new_browser_cdp_session()
    page = browser.new_page(viewport=dict(width=960, height=540))
    config = dict(
        json.loads((ROOT / 'spec/android/device-v1.json').read_text())['defaults'],
        imagePath='/fixture/image.json',
    )
    query = (
        f'vcpus={cpus}&angleWebGpu=1&smpProfile=1&fuseProfile={int(args.boot_log)}&moduleCache=1&workerBlockCache=1'
        '&decodeCache=1&arenaReclaim=1&imageIo=parallel&imageCacheRamMiB=1024&imageCacheCompression=on' + extra
    )
    result = dict(
        vcpus=cpus,
        workerBlockCache=True,
        cpuProfile=args.cpu_profile,
        traceStalls=args.trace_stalls,
        smp=[],
        jitInstallFailures=[],
        milestones={},
        chrome=browser.version,
        config=config,
        query=query,
        workers=[],
        errors=[],
        samples=[],
        image=hashlib.sha256((image / 'image.json').read_bytes()).hexdigest(),
        native=next((site / '_framework').glob('dotnet.native.*.wasm')).name,
    )
    page.on('worker', lambda w: result['workers'].append(w.url.split('/')[-1]))
    page.on('pageerror', lambda e: result['errors'].append(str(e)))
    console = (out / 'console.log').open('w', buffering=1)
    log = (out / 'guest.log').open('w', buffering=1)
    t = time.monotonic()

    def observe(m):
        if '[WasmJIT] SMP install failed' in m.text:
            result['jitInstallFailures'].append([time.monotonic()-t, m.text.splitlines()[0]])
        if '[browser-smp]' in m.text:
            result['smp'].append(m.text)
        if m.type in ('warning', 'error') or 'WebGPU' in m.text or '[browser-smp]' in m.text:
            print(round(time.monotonic() - t, 3), m.type, m.text, file=console)

    page.on('console', observe)

    def usage():
        return {
            p['id']: (p['type'], p['cpuTime']) for p in cdp.send('SystemInfo.getProcessInfo')['processInfo']
        }

    def poll():
        data = page.evaluate("""()=>({ms:now(),logs:ev.logs.splice(0),errors:ev.errors,exit:ev.exit,
             first:ev.first,ready:ev.ready,gpu:ev.gpu,start:ev.start})""")
        for ms, s in data.pop('logs'):
            for event in boot_milestones(s):
                result['milestones'].setdefault(event, ms / 1000)
            print(f'{ms/1000:.4f}', s, file=log)
        if data['errors'] or data['exit'] or result['errors']:
            raise RuntimeError(str((data, result['errors']))[:600])
        if not result['samples'] or data['ms'] - result['samples'][-1]['ms'] >= 5000:
            cpu = usage()
            for kind in ['renderer', 'GPU']:
                data[kind] = round(
                    sum(v - initial.get(pid, ('', 0))[1] for pid, (k, v) in cpu.items() if k == kind), 3
                )
            result['samples'].append(data)
            print(f"{data['ms']/1000:.2f}s, renderer CPU {data['renderer']:.2f}s", flush=True)
        return data

    def save():
        result['cache'] = page.evaluate('client.getImageCacheStats()')
        if not result['cache']:
            raise RuntimeError('Image cache unavailable. Check the sidecar and OPFS.')
        result['copy'] = page.evaluate('client.getHttpRpcCopyStats()')
        gpu = next(w for w in page.workers if 'angle-webgpu-worker' in w.url)
        result['frames'] = gpu.evaluate('o=>(self.presents||[]).map(r=>r.map(t=>t-o))', origin)
        (out / 'result.json').write_text(json.dumps(result, indent=2))

    def shot(name):
        page.screenshot(path=out / (name + '.png'))

    try:
        initial = usage()
        page.goto(f'http://127.0.0.1:{server.server_port}/probe?{query}')
        page.wait_for_function('typeof window.boot==="function"')
        origin = page.evaluate('performance.timeOrigin')
        page.evaluate('c=>boot(c)', config)
        run_cases(args, browser, page, result, poll, save, shot)
        poll()
        save()
        # Force-stop the temporary guest only after saving timings. The main
        # task can still be live during shutdown, so retain the terminal code.
        page.evaluate('client.stopSession()')
        page.wait_for_function('ev.exit', timeout=30000)
        result['forcedStopCode'] = page.evaluate('ev.exitCode')
        page.wait_for_timeout(500)
        if cpus >= 2:
            check_worker_cache(result)
        if args.adaptive_backoff and not any('adaptive_backoff=1 ' in line for line in result['smp']):
            raise RuntimeError('The published runtime did not confirm adaptive backoff')
        if not result['frames']:
            raise RuntimeError('No WebGPU frame evidence')
        if cpus >= 2 and not any('template_lookups=' in line for line in result['smp']):
            raise RuntimeError('No shared decode template counters')
        if args.cpu_profile in ('scroll', 'both') and not (
            result.get('activeGlesWaits') and result.get('activeGlesCalls')
        ):
            raise RuntimeError('No synchronous GLES timing captured')
        if result['jitInstallFailures']:
            print('Warning: SMP JIT installation failures, see console.log', len(result['jitInstallFailures']))
        result['benchmarkCompleted'] = True
        print(result['milestones'])
    finally:
        (out / 'result.json').write_text(json.dumps(result, indent=2))
        browser.close()
        log.close()
        console.close()
        server.shutdown()
        server.server_close()


def frame_stats(frames, drags):
    """Count compositor submits in [down, up). Never bridge two drags."""
    from math import ceil
    from statistics import median

    def distribution(values):
        if not values:
            return None
        return dict(
            median=median(values), p95=sorted(values)[ceil(0.95 * len(values)) - 1], maximum=max(values)
        )

    rows, intervals, gpu_ms, first_ms = [], [], [], []
    for drag in drags:
        start, end = drag['start'], drag['end']
        rows_in_window = [r for r in frames if start <= r[0] < end]
        times = [r[0] for r in rows_in_window]
        gpu_ms.extend(r[1] - r[0] for r in rows_in_window if len(r) == 2)
        intervals.extend(b - a for a, b in zip(times, times[1:]))
        if times:
            first_ms.append(times[0] - start)
        rows.append(dict(**drag, count=len(times), fps=len(times) * 1000 / (end - start)))
    duration = sum(d['end'] - d['start'] for d in rows) / 1000
    count = sum(d['count'] for d in rows)
    return dict(
        drags=rows,
        seconds=duration,
        frames=count,
        fps=count / duration,
        intervalsMs=distribution(intervals),
        queueDoneMs=distribution(gpu_ms),
        firstSubmitMs=distribution(first_ms),
        gapsOver50Ms=sum(x > 50 for x in intervals),
        intervals=len(intervals),
    )


def active_commands(rows, drags):
    by_op = {}
    for t, op, ms in rows:
        if any(d['start'] <= t < d['end'] for d in drags):
            row = by_op.setdefault(op, dict(count=0, ms=0))
            row['count'] += 1
            row['ms'] += ms
    return by_op


def read_commands(worker, origin, key):
    # One JSON string avoids Playwright serializing tens of thousands of
    # individual nested arrays while the guest is still running.
    payload = worker.evaluate(
        """([origin,key])=>{
            const rows=self[key];
            self[key]=null;
            return JSON.stringify(rows.map(([t,op,dt])=>[t-origin,op,dt]));
        }""",
        [origin, key],
    )
    return json.loads(payload)


def stall_stats(frames, drags, waits, calls, threshold=80):
    """Intersect each long submit gap with input and synchronous GLES events."""
    gaps = []
    for i, drag in enumerate(drags):
        rows = [r for r in frames if drag['start'] <= r[0] < drag['end']]
        for first, second in zip(rows, rows[1:]):
            lo, hi = first[0], second[0]
            if hi - lo < threshold:
                continue
            points = [lo, *(t for t in drag['inputs'] if lo < t < hi), hi]
            gap = dict(drag=i, start=lo, ms=hi - lo, moves=len(points) - 2,
                       inputGapMs=max(b - a for a, b in zip(points, points[1:])),
                       queueDoneMs=first[1] - lo if len(first) > 1 else None)
            for name, events in [('waits', waits), ('calls', calls)]:
                # Include commands that straddle either edge of the gap.
                overlaps = [(max(lo, t), min(t + dt, hi), op) for t, op, dt in events
                            if t < hi and t + dt > lo]
                spans = [b - a for a, b, _ in overlaps]
                starts = [a for a, _, _ in overlaps] + [hi]
                ends = [lo] + [b for _, b, _ in overlaps]
                gap[name] = dict(count=len(spans), ms=sum(spans), maxMs=max(spans, default=0),
                                 maxOp=overlaps[spans.index(max(spans))][2] if spans else None,
                                 quietMs=max(a - b for a, b in zip(starts, ends)))
            gaps.append(gap)
    return gaps


def run_cases(args, browser, page, result, poll, save, shot):
    from PIL import Image, ImageChops, ImageStat

    def profile():
        return WorkerCpuProfiler(browser, page, page.url.split('/probe')[0])

    def finish(profiler, name):
        (args.out / (name + '.cpuprofile')).write_text(json.dumps(profiler.stop()))

    def wait_for(name, predicate, deadline):
        while True:
            event = poll()
            if event['ms'] > deadline:
                shot('timeout-' + name)
                raise TimeoutError(name)
            if event['first']:
                png = page.screenshot()
                with Image.open(BytesIO(png)) as image:
                    if predicate(image.convert('RGB')):
                        (args.out / (name + '.png')).write_bytes(png)
                        result['milestones'][name] = page.evaluate('now()') / 1000
                        save()
                        return
            page.wait_for_timeout(500)

    profiler = None
    while True:
        event = poll()
        if event['ms'] > args.timeout * 1000:
            raise TimeoutError('Android init or first WebGPU frame')
        if args.cpu_profile in ('boot', 'both') and not profiler and 10000 <= event['ms'] < 30000:
            profiler = profile()
        if profiler and event['ms'] >= 30000:
            finish(profiler, 'boot')
            profiler = None
        if event['first'] and (not args.boot_log or 'init_boot_completed_action' in result['milestones']):
            break
        page.wait_for_timeout(250)
    result['milestones']['firstFrame'] = event['first'] / 1000
    wait_for('desktop', is_home, args.timeout * 1000)
    result['content'] = result['milestones']['desktop']
    result['bootCache'] = result['cache']
    if 'demandTrace' in result['bootCache']:
        (args.out / 'image-cache-stats.json').write_text(json.dumps(result['bootCache']))
    if not args.settings:
        return
    open_settings(page, wait_for)
    # Launcher3 may show its one-time taskbar tutorial over the list.
    # A gesture that only dismisses it must never count as a scroll.
    page.wait_for_timeout(5000)
    with Image.open(BytesIO(page.screenshot())) as before:
        if has_tutorial(before):
            before.save(args.out / 'taskbar-tutorial.png')
            page.evaluate('drag([655,444,444,90])')
            wait_for(
                'dismissed', lambda im: is_settings(im) and not has_tutorial(im), page.evaluate('now()') + 20000
            )
            page.wait_for_timeout(1000)
    shot('settings-ready')

    def list_area(name):
        with Image.open(args.out / (name + '.png')) as image:
            return image.convert('L').crop((10, 80, 260, 475))

    previous = list_area('settings-ready')
    save()
    for group, count in [
        ('warmup', 2),
        ('scroll', 8),
        ('profile', 6 if args.cpu_profile in ('scroll', 'both') else 0),
    ]:
        if not count:
            continue
        drags = []
        trace = group == 'profile' or (group == 'scroll' and args.trace_stalls)
        if trace:
            owner = next(w for w in page.workers if '/podish-worker.mjs' in w.url)
            gpu = next(w for w in page.workers if 'angle-webgpu-worker' in w.url)
            if args.trace_stalls:
                drag_trace.start(owner, gpu)
            owner.evaluate('self.waits=[]')
            gpu.evaluate('self.executions=[]; self.indexedDraws=[]')
            page.evaluate('window.traceInputs=true')
        if group == 'profile':
            peers = {}
            if args.trace_stalls:
                # CDP timestamps and V8 profiles use the monotonic browser clock.
                session = page.context.new_cdp_session(page)
                session.send('Performance.enable')
                metrics = session.send('Performance.getMetrics')['metrics']
                session.detach()
                result['profileNavigationStart'] = next(m['value'] for m in metrics if m['name'] == 'NavigationStart')
                base = page.url.split('/probe')[0] + '/'
                for name, script in [('gpu', 'angle-webgpu-worker.mjs'), ('peer', 'dotnet.native.')]:
                    target = next((w.url for w in page.workers if w.url.startswith(base) and '/' + script in w.url), None)
                    if target:
                        peers[name] = WorkerCpuProfiler(browser, page, base, target[len(base):])
            profiler = profile()
            result['profileStartedByMs'] = page.evaluate('now()')
        for i in range(count):
            a, b = (436, 170) if i % 2 == 0 else (170, 436)
            drags.append(page.evaluate('a=>drag(a)', [295, a, b, 1500]))
            page.wait_for_timeout(700)
            name = f'{group}-{i}'
            shot(name)
            current = list_area(name)
            delta = ImageStat.Stat(ImageChops.difference(current, previous)).mean[0]
            drags[-1]['listDelta'] = delta
            if delta < 3 and group != 'warmup':
                raise RuntimeError(f'No significant Settings list change during {name}')
            previous = current
            poll()
        if group == 'profile':
            result['profileEndedAfterMs'] = page.evaluate('now()')
            finish(profiler, 'scroll')
            for name, other in peers.items():
                finish(other, f'scroll-{name}')
        if trace:
            traces = {}
            prefix = 'active' if group == 'profile' else 'scroll'
            origin = page.evaluate('performance.timeOrigin')
            for worker, key, field in [
                (owner, 'waits', 'GlesWaits'),
                (gpu, 'executions', 'GlesCalls'),
                (gpu, 'indexedDraws', 'IndexedDraws'),
            ]:
                rows = read_commands(worker, origin, key)
                if not rows and key != 'indexedDraws':
                    raise RuntimeError(f'Missing GLES {key}')
                traces[key] = rows
                result[prefix + field] = active_commands(rows, drags)
            if args.trace_stalls:
                drag_trace.save(args.out / f'{group}-trace.json', owner, gpu, origin, traces)
        save()
        stats = frame_stats(result['frames'], drags)
        if trace:
            stats['stalls'] = stall_stats(result['frames'], drags, traces['waits'], traces['executions'])
        result[group] = stats
        (args.out / 'result.json').write_text(json.dumps(result, indent=2))
        print(
            f"{group}: {stats['frames']} frames in {stats['seconds']:.3f}s, {stats['fps']:.2f} FPS", flush=True
        )
        if not stats['frames'] or not stats['queueDoneMs']:
            raise RuntimeError('No WebGPU submissions during drags')


def is_home(image):
    # Pocket 13 Launcher3 search widget. Exclude status and navigation bars.
    from PIL import ImageStat

    widget = image.crop((98, 36, 448, 76))
    return (
        min(ImageStat.Stat(widget).mean) > 190
        and widget.convert('L').getextrema()[0] < 130
        and max(image.getpixel((480, 55))) < 190
    )


def is_drawer(image):
    # The blue Settings tile on this image is fourth in the first row.
    r, _, b = image.getpixel((517, 116))
    return (
        b - r > 40
        and 60 < r < 110
        and image.getpixel((531, 127))[0] > 200
        and image.getpixel((300, 240))[0] > 210
    )


def has_tutorial(image):
    # The illustrations animate, but the title and DONE button stay still.
    red, _, blue = image.getpixel((630, 444))[:3]
    ink = sum(image.crop((376, 228, 595, 260)).convert('L').histogram()[:130])
    return ink > 100 and 200 < red < 238 and blue - red > 20


def is_settings(image):
    # Light theme, search box and dark text in both the title and the list.
    def ink(rect):
        return sum(image.crop(rect).convert('L').histogram()[:135])

    return (
        image.getpixel((475, 170))[0] > 248 and ink((12, 90, 124, 135)) > 150 and ink((15, 213, 210, 475)) > 900
    )


def open_settings(page, wait_for):
    # Keep the settling delay out of the desktop milestone.
    page.wait_for_timeout(18000)
    for attempt in range(3):
        page.evaluate('drag([496,430,68,550])')
        try:
            wait_for('drawer', is_drawer, page.evaluate('now()') + 30000)
            break
        except TimeoutError:
            # The first swipe can arrive before Launcher3 accepts gestures.
            if attempt == 2:
                raise
            from PIL import Image

            with Image.open(BytesIO(page.screenshot())) as image:
                if not is_home(image):
                    raise
    page.wait_for_timeout(1500)
    page.evaluate('drag([531,128,128,92])')
    wait_for('settings', is_settings, page.evaluate('now()') + 90000)
