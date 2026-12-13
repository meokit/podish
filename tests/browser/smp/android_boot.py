"""Compare published Browser builds with a cold, temporary Android device."""
import argparse
import base64
from collections import Counter
import functools
import hashlib
import json
from pathlib import Path
import re
import runpy
import time
from threading import Thread
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright

HERE = Path(__file__).resolve().parent
display = runpy.run_path(str(HERE.parent / 'android-software-display.py'))
ROOT = display['ROOT']


def probe_server(site, image, page, scripts=None):
    resources = {'/probe': ('text/html; charset=utf-8', page)}
    for path, source in (scripts or {}).items():
        resources[path] = ('text/javascript', source)
    routes = display['StaticRoutes']([('/fixture/', image), ('/spec/android/', ROOT / 'spec/android'),
                                     ('/src/', ROOT / 'Podish.Browser/frontend/src'), ('/public/', site)])

    class Handler(display['CoopCoepHandler']):
        def translate_path(self, path):
            return routes.translate(self, path)

        def do_GET(self):
            path = urlsplit(self.path).path
            if path not in resources:
                try:
                    return super().do_GET()
                except (ConnectionResetError, BrokenPipeError):
                    return
            content_type, text = resources[path]
            body = text.encode()
            self.send_response(200)
            self.send_header('Content-Type', content_type)
            self.send_header('Content-Length', str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def log_message(self, *_):
            pass

    class Server(display['ThreadingHTTPServer']):
        request_queue_size = 128

    return Server(('127.0.0.1', 0), functools.partial(Handler, directory=str(site)))


def run(pw, site, image, out, cpus, timeout, cache_trace=False, module_cache=True, decode_cache=False,
        arena_reclaim=False, worker_block_cache=True):
    out.mkdir(parents=True)
    config = dict(json.loads((ROOT / 'spec/android/device-v1.json').read_text())['defaults'],
                  imagePath='/fixture/image.json')
    native = next((site / '_framework').glob('dotnet.native.*.wasm'))
    result = dict(vcpus=cpus, workerBlockCache=worker_block_cache, moduleCache=module_cache, decodeCache=decode_cache,
                  arenaReclaim=arena_reclaim, native=native.name, config=config, workers=[], smp=[], errors=[],
                  image=hashlib.sha256((image / 'image.json').read_bytes()).hexdigest(), samples=[])
    with probe_server(site, image, display['PAGE']) as server:
        Thread(target=server.serve_forever, daemon=True).start()
        host = f'http://127.0.0.1:{server.server_port}'
        browser = pw.chromium.launch(channel='chrome')
        result['chrome'] = browser.version
        cdp = browser.new_browser_cdp_session()
        page = browser.new_page(viewport={'width': 1000, 'height': 640})
        page.on('worker', lambda w: result['workers'].append(w.url.split('/')[-1]))
        def console(msg):
            if cache_trace and msg.text.startswith('[cache-trace] '):
                with (out / 'cache.bin').open('ab') as stream:
                    stream.write(base64.b64decode(msg.text.split(' ', 1)[1], validate=True))
            elif '[browser-smp]' in msg.text:
                result['smp'].append(msg.text)
        page.on('console', console)
        page.on('pageerror', lambda e: result['errors'].append(str(e)))
        network = Counter()
        net = page.context.new_cdp_session(page)
        net.send('Network.enable')
        def received(event):
            network['bytes'] += event['encodedDataLength']
            network['requests'] += 1
        net.on('Network.loadingFinished', received)

        def cpu():
            return {p['id']: p['cpuTime'] for p in cdp.send('SystemInfo.getProcessInfo')['processInfo']
                    if p['type'] == 'renderer'}
        try:
            page.goto(f'{host}/probe?vcpus={cpus}&smpProfile=1&cacheTrace={int(cache_trace)}&moduleCache={int(module_cache)}&decodeCache={int(decode_cache)}&arenaReclaim={int(arena_reclaim)}'
                      f'&workerBlockCache={int(worker_block_cache)}')
            page.wait_for_function("typeof window.start==='function'")
            initial = cpu()
            started = time.monotonic()
            page.evaluate("([url,c])=>{void window.start(url,c,false,0)}",
                          [host + '/fixture/image.json', json.dumps(config)])
            next_sample = 0
            while time.monotonic() - started < timeout:
                ev = page.evaluate("""()=>{const e=window.evidence;return {frames:e.frames,result:e.result,
                    errors:e.errors,terminals:e.terminals,logs:e.logs.splice(0),startMs:e.startMs}}""")
                elapsed = round(time.monotonic() - started, 2)
                with (out / 'guest.log').open('a') as log:
                    for msg in ev['logs']:
                        print(elapsed, msg, file=log)
                if ev['errors'] or ev['terminals'] or (ev['result'] and not ev['result']['ok']):
                    raise RuntimeError(str(ev)[:500])
                milestone = None
                if ev['frames']:
                    if 'firstFrame' not in result:
                        result['firstFrame'] = elapsed
                        milestone = 'firstFrame'
                    stats = page.evaluate('window.canvasStats()')
                    if stats and stats['uniqueColors'] > 4 and sum(stats['mean']) > 3:
                        result.update(content=elapsed, canvas=stats)
                        milestone = 'content'
                if milestone or elapsed >= next_sample:
                    usage = sum(t - initial.get(pid, 0) for pid, t in cpu().items())
                    row = dict(sec=elapsed, rendererCpu=round(usage, 2), frames=ev['frames'],
                               event=milestone, **network)
                    result['samples'].append(row)
                    print(out.name, row, flush=True)
                    next_sample = elapsed + 15
                    (out / 'profile.json').write_text(json.dumps(result, indent=2))
                if 'content' in result:
                    break
                page.wait_for_timeout(500)
            result['startMs'] = ev['startMs']
            page.locator('canvas').screenshot(path=out / 'canvas.png')
            page.evaluate('window.stopAndBlock(0,0)')
            try:
                page.wait_for_function('window.evidence.terminals.length>0', timeout=15000)
            except Exception as error:
                result['stopError'] = str(error)
            page.wait_for_timeout(300)
        finally:
            (out / 'profile.json').write_text(json.dumps(result, indent=2) + '\n')
            browser.close()
            server.shutdown()
    return result


def check_worker_cache(result):
    if not result.get('content') or result['errors'] or result.get('stopError'):
        raise RuntimeError('Android boot or shutdown failed, see profile.json')
    hits = Counter()
    for line in result['smp']:
        match = re.search(r'lane=(\d+) linked_lookups=(\d+) linked_installs=(\d+)', line)
        if match:
            lane, lookups, installs = map(int, match.groups())
            if installs > lookups or (not result['workerBlockCache'] and lookups):
                raise RuntimeError(f'Unexpected worker cache counters in {line}')
            hits[lane] += installs
    for lane in range(result['vcpus']):
        if lane not in hits or (result['workerBlockCache'] and not hits[lane]):
            raise RuntimeError(f'Missing worker cache evidence for lane {lane}')
    print('Worker block installs', dict(hits))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('site', type=Path)
    parser.add_argument('image', type=Path)
    parser.add_argument('out', type=Path)
    default_cpus = json.loads((ROOT / 'spec/android/device-v1.json').read_text())['browser']['vcpus']
    parser.add_argument('--vcpus', type=int, choices=range(1, 5), default=default_cpus)
    parser.add_argument('--optimized', action='store_true',
                        help='Require WebGPU and enable SMP caches, arena reclaim and parallel image I/O')
    parser.add_argument('--settings', action='store_true',
                        help='Include Settings scrolls after optimized boot (Pocket 13 landscape)')
    parser.add_argument('--boot-log', action='store_true',
                        help='Enable verbose guest logging for the init sys.boot_completed event (diagnostic)')
    parser.add_argument('--adaptive-backoff', action='store_true',
                        help='Recheck continuing short service bursts after two SMP rounds')
    parser.add_argument('--trace-stalls', action='store_true',
                        help='Trace input, display ticks, GLES and fences during the eight Settings drags')
    parser.add_argument('--cpu-profile', choices=('boot', 'scroll', 'both'),
                        help='Sample the owner at 10–30s or during extra drags. With --trace-stalls, '
                             'also sample graphics and a secondary vCPU during extra drags')
    parser.add_argument('--cache-trace', action='store_true', help='Capture cache.bin from a --boot-profile publish')
    parser.add_argument('--no-module-cache', action='store_true', help='Disable local module reuse for comparison')
    parser.add_argument('--decode-cache', action='store_true', help='Enable shared decode templates')
    parser.add_argument('--arena-reclaim', action='store_true', help='Reclaim individual AArch64 cache arenas')
    parser.add_argument('--no-worker-block-cache', action='store_true', help='Disable linked blocks in SMP workers')
    parser.add_argument('--check-worker-cache', action='store_true', help='Check every lane in a linked SMP build')
    parser.add_argument('--timeout', type=int, default=660)
    args = parser.parse_args()
    if args.check_worker_cache and args.vcpus < 2:
        parser.error('--check-worker-cache requires at least two vCPUs')
    if args.adaptive_backoff and (args.vcpus < 2 or not (args.settings or args.optimized)):
        parser.error('--adaptive-backoff requires --optimized or --settings and at least two vCPUs')
    if args.trace_stalls and not args.settings:
        parser.error('--trace-stalls requires --settings')
    if args.cpu_profile in ('scroll', 'both') and not args.settings:
        parser.error('Scroll profiling requires --settings')
    if args.settings or args.optimized:
        if args.cache_trace or args.no_module_cache or args.no_worker_block_cache:
            parser.error('Optimized mode requires release caches and is incompatible with cache tracing')
        from android_settings import benchmark
        with sync_playwright() as pw:
            benchmark(pw, args)
        return
    if args.cpu_profile or args.boot_log:
        parser.error('--cpu-profile and --boot-log require --optimized or --settings')
    with sync_playwright() as pw:
        result = run(pw, args.site.resolve(), args.image.resolve(), args.out, args.vcpus, args.timeout, args.cache_trace,
                     not args.no_module_cache, args.decode_cache, args.arena_reclaim, not args.no_worker_block_cache)
    if args.check_worker_cache:
        check_worker_cache(result)


if __name__ == '__main__':
    main()
