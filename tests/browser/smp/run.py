#!/usr/bin/env python3
"""Standalone Chrome/Shared CoreCLR qualification. No production build flags change."""
import argparse
import csv
import functools
import http.server
import json
import shutil
import statistics
import sys
import tempfile
import threading
from pathlib import Path

from playwright.sync_api import sync_playwright

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
sys.path.insert(0, str(REPO / "Podish.Browser/scripts"))
from shared_toolchain import Toolchain, prepare_android_boot_block_cache, require, run


def build(work, tc, jobs, android_boot_cache=False):
    tc.verify()
    cache = work / "cache"
    shutil.copytree(tc.cache, cache, symlinks=True)
    env = dict(tc.env, EM_CACHE=str(cache))
    cpu = REPO / "libfibercpu"
    out = work / "build"
    toolchain = tc.emsdk / "emscripten/cmake/Modules/Platform/Emscripten.cmake"
    cxx_flags = "-pthread"
    extra = []
    if android_boot_cache:
        linked = prepare_android_boot_block_cache(jobs)
        extra.append(f"-DFIBERCPU_LINKED_BLOCK_CACHE_FILE={linked}")
        cxx_flags += " -DTEST_ANDROID_BOOT_CACHE"
    run("cmake", "-S", cpu, "-B", out, "-G", "Ninja", f"-DCMAKE_TOOLCHAIN_FILE={toolchain}",
        "-DCMAKE_BUILD_TYPE=Release", "-DCMAKE_C_FLAGS=-pthread", f"-DCMAKE_CXX_FLAGS={cxx_flags}",
        "-DCMAKE_TRY_COMPILE_TARGET_TYPE=STATIC_LIBRARY", "-DFIBERCPU_BUILD_STATIC=ON",
        "-DFIBERCPU_GUEST_I386=OFF", "-DFIBERCPU_AARCH64_SMP=ON", "-DFIBERCPU_BAKING_PRESET=1.5m",
        "-DFIBERCPU_ENABLE_AARCH64_WASM_JIT=ON", "-DFIBERCPU_TEST_BROWSER_SMP=ON", *extra, cwd=work, env=env)
    run("cmake", "--build", out, "--parallel", jobs, "--target", "smp_probe", cwd=work, env=env)
    run(sys.executable, REPO / "Podish.Browser/scripts/build_netstack_wasm.py",
        "--manifest", REPO / "Fiberish.Netstack/Cargo.toml", "--target-dir", work / "rust",
        "--emscripten-sdk", tc.emsdk, "--node", tc.node, "--cache", cache, "--browser-tailnet",
        "--smp-probe", cwd=work, env=env)

    app = work / "app"
    app.mkdir()
    for src in (HERE / "Probe.csproj", HERE / "Program.cs", REPO / "Podish.Browser/native/browser-smp.targets",
                REPO / "Podish.Browser/native/smp-worker.js", REPO / "global.json", REPO / "NuGet.Config"):
        shutil.copy(src, app)
    scripts = app / "scripts"
    scripts.mkdir()
    for name in ("guarded_dispatch.py", "dispatch_compiler.py", "dispatch_profile.json"):
        shutil.copy(REPO / "Podish.Browser/scripts" / name, scripts)
    run(tc.dotnet, "publish", "-c", "Release", "-o", work / "publish",
        f"-p:SharedCrossgen2Pack={tc.crossgen.parent}", f"-p:Crossgen2Path={tc.crossgen / 'crossgen2'}",
        f"-p:MicrosoftNetCoreAppRuntimePackDir={tc.pack}", f"-p:WasmCachePath={cache}",
        f"-p:_WebAssemblySdkTasksAssembly={tc.pack_tasks / 'Microsoft.NET.Sdk.WebAssembly.Pack.Tasks.dll'}",
        cwd=app, env=env)


class Handler(http.server.SimpleHTTPRequestHandler):
    def end_headers(self):
        self.send_header("Cross-Origin-Opener-Policy", "same-origin")
        self.send_header("Cross-Origin-Embedder-Policy", "require-corp")
        super().end_headers()

    def log_message(self, *args):
        pass


def check(site, decode_cache=False):
    (site / "index.html").write_text("""<link rel="icon" href="data:,"><script>
const worker = new Worker('./driver.js?vcpus=4' + location.search.replace('?', '&'), {type:'module'});
worker.onmessage = event => window.result = event.data;
worker.onerror = event => window.result = {error: event.message || 'worker failed'};
</script>""")
    (site / "driver.js").write_text("""
import {dotnet} from './_framework/dotnet.js';
try {
    const runtime = await dotnet.create();
    if (!crossOriginIsolated || !(runtime.Module.HEAPU8.buffer instanceof SharedArrayBuffer))
        throw new Error('Missing shared Wasm heap');
    postMessage({exit: await runtime.runMain()});
} catch (error) {
    postMessage({error: String(error)});
}
""")
    samples = {"register": [], "memory": []}

    template_peers = []
    rust_thread_marks = []

    def log(msg):
        if " template_peer=" in msg.text:
            template_peers.append(int(msg.text.split(" template_peer=")[1]))
        if msg.text.startswith(("[b23a] ", "[b25b] ", "[b28] ", "[b29] ", "[b30] ", "[b31] ", "[b32] ", "[b33] ", "[b34] ", "[b36] ")):
            rust_thread_marks.append(msg.text)
        print(msg.text, flush=True)
        if msg.text.startswith("sample "):
            _, name, solo, two, four = msg.text.split()
            samples[name].append([float(solo), float(two), float(four)])

    handler = functools.partial(Handler, directory=str(site))
    with http.server.ThreadingHTTPServer(("127.0.0.1", 0), handler) as server, sync_playwright() as p:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            browser = p.chromium.launch(channel="chrome", headless=True)
            page = browser.new_page()
            page.on("console", log)
            page.on("pageerror", lambda err: print(err, file=sys.stderr))
            page.goto(f"http://127.0.0.1:{server.server_port}/?decodeCache={int(decode_cache)}")
            page.wait_for_function("window.result !== undefined", timeout=60000)
            result = page.evaluate("window.result")
            require(result == {"exit": 0}, f"Probe failed: {result}")
            version = browser.version
            browser.close()
        finally:
            server.shutdown()
    if decode_cache:
        require(any(template_peers), "No cross-worker decode template hits")
    b30_marker = (
        "[b30] browser rust dispatch ok lanes=2,4 workers=distinct held_lane=highest "
        "free_callbacks=2 generations=unique pre_park_wake=rejected park_wake=once "
        "exit_wake=rejected pool_completions=exact"
    )
    require(sum(mark == b30_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust dispatch probe evidence: {b30_marker}; log={rust_thread_marks}")
    b31_marker = "[b31] browser directed interrupt ok lanes=2,4 target=held reasons=debug+preempt receipts=ascending retired=after_exit own_sets=empty"
    require(sum(mark == b31_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust directed interrupt evidence: {b31_marker}; log={rust_thread_marks}")
    b31_idle_marker = (
        "[b31] browser idle ok lanes=0,1 unrelated=unnotified park=wake_once "
        "exit=wake_rejected calls=2 recheck=release"
    )
    require(sum(mark == b31_idle_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust idle marker evidence: {b31_idle_marker}; log={rust_thread_marks}")
    b32_marker = "[b32] browser rust mm pause ok lanes=2,4 target=held second_pause=rejected sentinel=blocked_then_once held=invalidate+debug+preempt peer_clean=yes drained=after_exit single=no_invalidate"
    require(sum(mark == b32_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust memory pause evidence: {b32_marker}; log={rust_thread_marks}")
    b32_tlb_marker = "[b32] tlb api v1 ok"
    require(sum(mark == b32_tlb_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust TLB API evidence: {b32_tlb_marker}; log={rust_thread_marks}")
    b32_tlb_bootstrap_marker = "[b32] tlb installed before engines"
    require(sum(mark == b32_tlb_bootstrap_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust TLB bootstrap evidence: {b32_tlb_bootstrap_marker}; log={rust_thread_marks}")
    b33_marker = "[b33] browser rust service ok lanes=2,4 workers=distinct pinned=all a=withheld secondary=reverse duplicates=rejected results=unique_once a=blocked_until_reply lane0=stable"
    require(sum(mark == b33_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust service probe evidence: {b33_marker}; log={rust_thread_marks}")
    b33_credit_marker = "[b33] browser rust service credit ok lanes=2,4 prefill=15 detached=15 waiting=blocked independent=exit promoted=matched replies=reverse results=unique_once a=withheld_last drained=exact duplicates=rejected"
    require(sum(mark == b33_credit_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust service credit evidence: {b33_credit_marker}; log={rust_thread_marks}")
    b33_page_marker = "[b33] browser rust page ok workers=distinct a=withheld b=early_published take=migrated short=untouched suffix=intact invalid=rejected scratch=overwritten a=full4096 a_after_b=yes duplicates=rejected close=rejected"
    require(sum(mark == b33_page_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust page probe evidence: {b33_page_marker}; log={rust_thread_marks}")
    b36_marker = (
        "[b36] browser rust binder ok workers=distinct server=armed caller=parked "
        "same_lane=independent reply=matched hints=unique_once owner_pump=none"
    )
    require(sum(mark == b36_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust binder probe evidence: {b36_marker}; log={rust_thread_marks}")
    b34_marker = (
        "[b34] browser rust priority ok workers=distinct donors=parked "
        "order=medium,low,medium,low ranks=10,120,20,10 owner_pump=none"
    )
    require(sum(mark == b34_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust priority probe evidence: {b34_marker}; log={rust_thread_marks}")
    binder_priority_marker = (
        "[b34] browser rust binder priority ok queued=10 delivered=300 "
        "replied=10 order=server,medium,server owner_pump=none"
    )
    require(sum(mark == binder_priority_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust binder priority probe evidence: {binder_priority_marker}; log={rust_thread_marks}")
    pi_futex_marker = (
        "[b34] browser rust PI futex ok workers=distinct ranks=10,120,10 "
        "order=low,medium,low grant=high owner_died=waiter owner_pump=none"
    )
    require(sum(mark == pi_futex_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust PI futex probe evidence: {pi_futex_marker}; log={rust_thread_marks}")
    deadline_marker = (
        "[b34] browser rust deadlines ok workers=distinct min=90,30,90,none "
        "expired=once cancelled=once unrelated=quiet owner_pump=none"
    )
    require(sum(mark == deadline_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust deadline probe evidence: {deadline_marker}; log={rust_thread_marks}")
    private_futex_marker = (
        "[b34] browser rust private futex ok workers=distinct retry=once "
        "masked=quiet wake=once timeout=once owner_pump=none"
    )
    require(sum(mark == private_futex_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust private futex probe evidence: {private_futex_marker}; log={rust_thread_marks}")
    private_requeue_marker = (
        "[b34] browser rust private requeue ok compare=mismatch,match "
        "source=quiet target=once timeout=original owner_pump=none"
    )
    require(sum(mark == private_requeue_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust private requeue probe evidence: {private_requeue_marker}; log={rust_thread_marks}")
    private_wake_op_marker = (
        "[b34] browser rust private wake op ok old=-1,0 word=1 wakes=0,2 "
        "timers=clear owner_pump=none"
    )
    require(sum(mark == private_wake_op_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust private wake op probe evidence: {private_wake_op_marker}; log={rust_thread_marks}")
    worker_owned_switch_marker = (
        "[b34] browser worker owned ready switch ok cases=normal,close,service,stop,reject,drain "
        "claims=1,0,0,0,1,1 owner_pump=none"
    )
    require(sum(mark == worker_owned_switch_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust worker owned ready switch evidence: {worker_owned_switch_marker}; "
            f"log={rust_thread_marks}")
    worker_owned_async_marker = (
        "[b34] browser worker owned ready switch async ok cases=resolved,pending resolved_pumps=1 "
        "owner_followup=3,1 owner_pump=none"
    )
    require(sum(mark == worker_owned_async_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust worker owned async switch evidence: {worker_owned_async_marker}; "
            f"log={rust_thread_marks}")
    guest_owned_switch_marker = (
        "[b34] browser guest owned ready switch ok claims=1 lane=0 cpu=1 primary_x0=50000 "
        "primary_work=100000 candidate_tid=201 candidate_x0=7 candidate_pc=+8 candidate_service=1 "
        "trace_lane=0 trace_tid=201 owner_pump=none"
    )
    require(sum(mark == guest_owned_switch_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust guest owned ready switch evidence: {guest_owned_switch_marker}; "
            f"log={rust_thread_marks}")
    guest_wait_park_switch_marker = (
        "[b34] browser guest wait park ready switch ok claims=1 waiter=1 lane=0 cpu=1 "
        "primary_work=200003 primary_pc=+20 primary_service=3 candidate_tid=201 "
        "candidate_work=2 candidate_pc=+8 candidate_service=1 candidate_flag=0x5a5a1234 "
        "trace=wait,0,101 stop=service owner_pump=none"
    )
    require(sum(mark == guest_wait_park_switch_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust guest wait park ready switch evidence: {guest_wait_park_switch_marker}; "
            f"log={rust_thread_marks}")
    guest_wait_park_wake_marker = (
        "[b34] browser guest wait park wake ok claims=1 waiter=0 lane=0 cpu=1 "
        "primary_work=200003 primary_pc=+20 primary_service=3 candidate_tid=201 "
        "candidate_work=1 candidate_pc=+4 candidate_service=3 candidate_woken=1 "
        "candidate_ticket=0 epoch=+1 drain=primary_once trace=wait,0,101 stop=service owner_pump=none"
    )
    require(sum(mark == guest_wait_park_wake_marker for mark in rust_thread_marks) == 1,
            f"Missing exact Rust guest wait park wake evidence: {guest_wait_park_wake_marker}; "
            f"log={rust_thread_marks}")
    for marker in (
        "[b23a] rust-tls-capability ",
        "[b23a] rust-thread-lifecycle ok",
        "[b23a] rust-thread-rollback ok",
        "[b23a] rust-thread-blocking-live ok",
        "[b23a] rust-resume-boundary ok",
        "[b25b] browser lane-zero pthread ok",
        "[b25b] browser pool partial startup ok",
        "[b25b] browser strict pool capacity ok",
        "[b25b] browser pool idle stop ok",
        "[b25b] browser lane-zero module reuse ok",
        "[b28] browser independent lane jobs ok",
        "[b28] browser sparse mask ok",
        "[b28] browser independent mismatch ok",
        "[b28] browser pending dispatch ok lanes=2,4",
        "[b28] browser cpp mode3 zero-active ok lanes=2,4",
        "[b28] browser renewal pending ok",
        "[b28] browser renewal waiter mask ok",
        "[b28] browser mode3 renewal ok lanes=2,4",
        "[b28] browser mode3 drain reuse ok lanes=2,4",
        "[b28] browser mode3 stop negative ok lanes=2,4",
        "[b28] browser mode3 retire closure ok lanes=2",
        "[b28] browser active destroy ok lanes=2,4",
        "[b28] browser prelaunch cpu rejection ok",
        "[b28] browser raw reentrant rejection ok",
        "[b29] browser stop trace ok",
    ):
        require(any(mark.startswith(marker) for mark in rust_thread_marks),
                f"Missing Rust thread probe evidence: {marker}; log={rust_thread_marks}")
    require(all(len(rows) == 7 for rows in samples.values()), "Missing benchmark results")
    medians = {key: [statistics.median(col) for col in zip(*rows)] for key, rows in samples.items()}
    print(json.dumps(dict(chrome=version, modes=[1, 2, 4], medianMs=medians)))
    return samples


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, required=True, help="Verified shared browser toolchain")
    parser.add_argument("--decode-cache", action="store_true", help="Exercise shared decode templates")
    parser.add_argument("--android-boot-block-cache", action="store_true", help="Test linked Android boot recipes")
    parser.add_argument("--jobs", type=int, default=4)
    parser.add_argument("--repeat", type=int, default=1, help="Independent Chrome launches using the same build")
    parser.add_argument("--out", type=Path, help="CSV with raw probe times in milliseconds")
    args = parser.parse_args()
    if args.repeat < 1:
        parser.error("--repeat must be positive")
    with tempfile.TemporaryDirectory(prefix="podish-smp-") as tmp:
        work = Path(tmp).resolve()
        build(work, Toolchain(args.root), args.jobs, args.android_boot_block_cache)
        launches = [check(work / "publish/wwwroot", args.decode_cache) for _ in range(args.repeat)]
    if args.out:
        with args.out.open("w", newline="") as output:
            writer = csv.writer(output, lineterminator="\n")
            writer.writerow(("launch", "kernel", "trial", "one_ms", "two_ms", "four_ms"))
            for launch, samples in enumerate(launches, 1):
                for name, rows in samples.items():
                    for trial, row in enumerate(rows):
                        writer.writerow((launch, name, trial, *row))
