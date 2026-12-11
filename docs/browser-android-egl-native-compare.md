# Actual stock EGL fence: Native versus Browser worker profile

Baseline `db3968b2`. Follow-up to [the actual unsignaled EGL fixture](browser-android-software-egl-fence.md).
This is a short graphics-path diagnosis, not a new full Android boot
or Launcher/input acceptance attempt.

## Identical guest evidence, different host workloads

Both runtimes used the exact retained seven-layer prepared image,
metadata SHA-256
`6701b668fac9ff37d25a9fffca04886c023889e629e6b60f30e4b724b911a191`.
The six original lean layers remained unchanged. The actual probe
binary SHA-256 was
`514a70fa6724abd2053f3a90aefa549b4ef9ed234e0b48cff4233ddba97895c5`
(the retained previous pre-clang-format binary, not a silently
different source rebuild). Native used a metadata copy and linked
individual layer files. Its metadata hash remained unchanged.
Both used fresh temporary guests, 540×320 / 120 dpi / 30 fps, one
ARM64 vCPU, 1536 MiB budget, 1.5m baking, exact host JIT, 8 MiB
decoded-block cache except where noted, and identical guest boot
args including `androidboot.podish_wasm=1` and
`androidboot.podish_webgpu=0`. No guest driver, framework, property
or service was modified.

The host Native Wayland compositor failed to initialize with the
available host ANGLE library (EGL error 0x3004); no Host GL changes
were made. The Native control was therefore **headless** without
`--wayland-server`, with real Android init and stock pbuffer fixture.
Both actual renderers identify as ANGLE / Vulkan SwiftShader,
not host GL. Native and Browser have different concurrent display
workloads, JIT implementations and ordinary slice limits (10M
versus 1M instructions), so this is a genuine correctness and
latency comparison but not a perfectly load-matched microbenchmark.

## Native passes the real two-second gate and pixels

Native's actual init service exited 0 after all three draws:

| Actual passes | Draw submission | EGL wait | Actual center pixel |
|---|---:|---:|---|
| 1 (cold) | 73.23 ms | **1,007.64 ms** | 255,0,0,255 |
| 4 (warm) | 0.23 ms | **109.37 ms** | 255,0,0,255 |
| 16 (warm) | 0.06 ms | **200.93 ms** | 255,0,0,255 |

Native PID/TID 101 actually waited on private key
`7eb000c000:880`, timeout 2,000 ms, expected generation 0.
The caller first woke submission worker TID 151 from its idle
futex. While the caller waited, TID 151 ran embedded LLVM
optimization code. At 18:17:59.646 it issued a matching wake on
the caller key with **woken=1**; the actual futex returned 0
after 993.2 ms. Warm draws had the same correct wake chain.
The Native emulator was stopped with SIGINT after the milestone,
before 90 seconds; that host exit is distinct from guest exit 0.
The final bounded Native wrapper independently reproduced all
three correct pixels and actual service exit 0.

## Browser: the real producer had not reached signal

The opt-in profile adds 500 ms PC/LR and wait snapshots only for
the probe executable, per-TID slice/ready-queue wall sums,
actual pending futex begin/end, and real ordinary WAKE/WAKE_BITSET
results. The per-thread event log is capped at 256 except
long completed waits. The final snapshot cap is 120 reports
per scheduler (60 seconds); added after the observations without
changing in-window sampling. The same profile is available with
`PodishBootProfile=true` on single-vCPU Native.
No futex registrations, scheduling behavior, CPU execution
or graphics semantics are changed. Normal production builds
do not enable this logging.

Browser PID/TID 89 did not receive a matching successful wake for
its real fence key `7eb0008000:2864` before three deadlines:

| Wait call | Requested futex timeout | Wall elapsed | Result |
|---|---:|---:|---|
| Initial EGL FLUSH wait | 1,978 ms | 1,980.5 ms | -ETIMEDOUT |
| Second EGL wait | 2,000 ms | 2,001.1 ms | -ETIMEDOUT |
| Bounded follow-through | 8,000 ms | 8,003.4 ms | -ETIMEDOUT |

The EGL fence remained UNSIGNALED; the fixture exited 1 without
reading any pixel. Submission worker TID 196 had been woken
from its idle wait and then **continued executing**, not waiting
on a futex. Its sampled PCs varied through stock Vulkan software
driver mappings, with occasional file-page waits. The 25 half-
second samples from T+24.326 to +36.389 account for 1,411.2 ms
of actual owner-thread slices and 8,611.4 ms of summed queue
ready time. Individual queue delays were tens of milliseconds,
not one 12-second scheduling outage. These interval sums are
not retired instruction counts and do not cover every fraction
at the boundaries.

### Actual embedded LLVM symbols, not guesses about host JIT

The exact indexed `/vendor/lib64/hw/vulkan.pastel.so` in the
original layer
`sha256:ea535815ad56e91ee068cebedbeb1d9c5b2d8df5e831f05229083190e717d9da`
is 19,805,584 bytes, SHA-256
`da5910aeabe9ee9c9559dd49f497c741513e856ea34af2626deabc75b7966a90`.
Its existing `.gnu_debugdata` contains mini-debug symbols.
The new symbolizer extracts the indexed file into scratch,
decompresses the debug section and maps measured file offsets
through the actual executable ELF LOAD segment using NDK
llvm-symbolizer. No guest binary modification or binary artifact
commit is involved.

| Browser host elapsed | Actual guest mapped function |
|---|---|
| 24.326 s | sw::VertexProcessor::VertexProcessor |
| 26.335 s | llvm::PMTopLevelManager::schedulePass |
| 27.837 s | llvm::AArch64_ELFTargetObjectFile::Initialize |
| 29.343 s | llvm::SelectionDAGISel::LowerArguments |
| 29.847 s | AArch64DAGToDAGISel::CheckComplexPattern |
| 30.852 s | llvm::createInlineSpiller |
| 31.356 s | MachineBlockPlacement::runOnMachineFunction |
| 32.365 s | llvm::object::ELFObjectFile::getArch |
| 35.380 s | llvm::InstCombiner::visitCallInst |

Native's same worker sampled LLVM GetUnderlyingObjects and
SimplifyAssociativeBinOp, then sent the actual wake. Thus the
failing Browser cold fence is delayed by **actual guest
SwiftShader embedded LLVM compilation/code generation under
emulator CPU and scheduler pressure**. It is not ART Java JIT,
a missing HWC FD, or a lost already-signaled completion.
The host WebAssembly module-construction counters are separate
global measurements, not a profile of embedded guest LLVM.
The 8 MiB worker address-space cache had repeated full flushes
(five worker flush records within the wait, reaching count 6
including an earlier flush). Globally saturated early boot
and slow guest compilation/ready contention are concrete
contributors. This does not prove a particular guest optimization
pass is defective or that every other fence case is correct.

## Two bounded A/B trials: no shipped fix

Each variant used the identical guest bytes and predeclared
90-second Browser observation. Only one host runtime setting
was altered per independent scratch publish; original values
were restored immediately afterward. No global FIFO victim
policy was used, no timeout was changed, and no guest signal
was simulated.

| Actual observation | 8 MiB / 1,024 slots | 64 MiB / 1,024 slots | 8 MiB / 8,192 slots |
|---|---:|---:|---:|
| Cold draw submission | 1,668 ms | 1,853 ms | 1,526 ms |
| Initial EGL wait | 2.007 s timeout | 2.002 s timeout | 2.009 s timeout |
| Second wait | timeout | timeout | timeout |
| Last (8 s) wait | timeout | **signal at 7.960 s** | timeout |
| Pixel checks | Not reached | **All three red pixels correct** | Not reached |
| Warm 4 / 16 wait | Not reached | **160.57 / 546.40 ms** | Not reached |
| Real guest service exit | 1 | 2 (strict deadline miss) | 1 |
| Actual first Wayland frame | 34.409 s | 34.104 s | 35.663 s |
| Chrome renderer RSS at ~40 s | 1,752 MB | 1,854 MB | 1,970 MB |

In the 64 MiB trial there were no probe worker cache flushes.
Crucially, TID 196 actually issued a matching wake at T+36.058
on caller TID 90's key `7eb000d000:3568`, with **woken=1**,
and the caller's futex returned 0 after 7,944.7 ms during its
last wait. The real EGL returned CONDITION_SATISFIED; all
three actual red pixels were correct. Warm draws had real
matching wakes too. This confirms ordinary Browser futex
delivery and eventual correct rendered data once cold
compilation completes. The cold total EGL wait was ~11.97 s,
not a two-second pass. Larger decoded cache alone is insufficient,
and increased host RSS in this sample.

The larger Wasm table trial changed only compile-time slot
capacity, retaining own-arena eviction. It still showed
repeated 8 MiB worker cache flushes and failed the same gate.
Globally synchronous module creation reached 49,489 by T+22.169
vs 18,117 by T+20.841 in the original run, with increased
renderer RSS and no tested benefit. Neither variant should be
shipped. No further long Launcher boot was started because the
cold gate remains failed; no new Launcher or input claim.

A suitable improvement must reduce cold guest LLVM execution
or competing runnable latency while preserving ordinary guest
semantics and bounded memory. Time-fair scheduling or a
reuse-aware bounded JIT/cache policy are separate measurable
next steps; the existing LMKD source build remains blocked.
No production behavior was changed by this slice.

## Reproduce and evidence

Use the retained exact prior probe image, or recreate from the
[fixture build script](browser-android-software-egl-fence.md).
The SHA above distinguishes the retained actual binary.

```sh
dotnet publish Podish.Cli -c Release -p:FiberGuestI386=false \\
  -p:FibercpuBakingPreset=1.5m -p:AArch64Jit=ON \\
  -p:PodishBootProfile=true -o /tmp/egl-native
python3 tests/android/run-software-egl-native-probe.py \\
  --cli /tmp/egl-native/Podish.Cli.dll \\
  --image /path/to/prepared-fixture/image.json --out /tmp/egl-native-result
# Browser: publish/serve as in prior fixture report with the same
# prepared image and 90 s timeout. Use actual observed TID/timestamps.
python3 tests/android/symbolize-software-egl-probe.py \\
  /path/to/prepared-fixture/image.json /tmp/browser-console.log \\
  /path/to/ndk/toolchains/llvm/prebuilt/host/bin \\
  --tid 196 --start 24.326 --end 36.389
```

The Native wrapper checks actual service exit 0, real PASS and
all three red pixels, then stops only its own emulator. To
reproduce the rejected A/B variants, in a disposable independent
checkout change only `spec/android/device-v1.json` CPU option
`BlockCacheSize=8m` to 64m, or
`libfibercpu/src/jit/arm_direct_jit.cpp` constant
`kArmWasmTableCapacity = 1024` to 8192, respectively.
Publish each Browser in a new directory and restore the option
immediately afterward. Do not merge or combine them based on
these results.

* [Native engine](browser-android-egl-native-evidence/native-engine.log.gz),
  [symbolized worker](browser-android-egl-native-evidence/native-symbolized.txt),
  [wrapper retest](browser-android-egl-native-evidence/native-repro-result.txt).
* [Original Browser](browser-android-egl-native-evidence/browser-run.log.gz),
  [symbolized worker](browser-android-egl-native-evidence/browser-symbolized.txt).
* [64 MiB trial](browser-android-egl-native-evidence/browser-cache64-run.log.gz),
  [symbolized worker](browser-android-egl-native-evidence/cache64-symbolized.txt).
* [8,192-slot trial](browser-android-egl-native-evidence/browser-slots8192-run.log.gz),
  [symbolized worker](browser-android-egl-native-evidence/slots8192-symbolized.txt).
* [Selected timeline](browser-android-egl-native-evidence/timeline.txt),
  [Native compositor setup failure](browser-android-egl-native-evidence/native-wayland-failure.txt),
  [normal Native regression](browser-android-egl-native-evidence/native-regression.txt).

Normal Native filtered regression passed 66/66 and Python tests
passed 4/4. The diagnostic Native and Browser builds succeeded.
The committed capped profile was recompiled; the Native wrapper
independently passed and the final Browser build passed [legacy
blocking I/O](browser-android-egl-native-evidence/browser-blocking-io.txt)
(guest exit 0).
