# Android software EGL: is Wasm module admission a viable cold-workload optimization?

Independent follow-up from `52581d15`. See the
[previous fixed-capacity experiments](browser-android-egl-hotspots.md)
and [actual Native/Browser fence comparison](browser-android-egl-native-compare.md).
Same retained seven-layer probe image metadata SHA-256
`6701b668fac9ff37d25a9fffca04886c023889e629e6b60f30e4b724b911a191`,
probe binary SHA-256
`514a70fa6724abd2053f3a90aefa549b4ef9ed234e0b48cff4233ddba97895c5`.
One AArch64 vCPU, 1536 MiB, software ANGLE/SwiftShader, 540×320 SHM,
1.5m baking, exact default Wasm JIT, **8 MiB decode cache and 1024 slots**.
No changes to guest binaries, services, fences, timeout, cache size,
slot capacity, fairness reservations, input or Host GL. No Launcher boot.

## Measurements

With both diagnostic build switches enabled, the new counters observe:

* Every 256th dynamic block entry in a profiled engine: first opcode
  kind and bounded 128-record Space-Saving heavy-hitters keyed by
  guest PC and 64-bit hash of actual code words. The estimate minus
  replacement error is a lower bound on sampled observations, not
  exact executions. The 500 ms reporting epochs and cache generations
  distinguish a recurring block from an isolated compiler phase.
* Every 64th generated-handler dispatch across AArch64 engines:
  successful slot entry observations, bucketed at replacement/release
  and on current live slots. Zero sampled visits does **not** mean zero
  real entries; fixed-period sampling can alias repetitive code.
* All successful Wasm installs in the JS runtime: live-byte candidate
  hash buckets are compared byte-for-byte; only currently resident
  raw bytes are retained and all copies are diagnostic-only. A
  same-byte install is not evidence that the corresponding guest
  basic block or imported environment is interchangeable.
  Lifetime from install to replacement/release is host wall time,
  in buckets <1, <10, <100, <1000, >=1000 ms. JS summaries print
  only at a subsequent successful install, at least 10 s apart.
  This covers all successful installs in the common library bridge,
  not just fixture TIDs. No block contents are logged.

Baseline: 90 s bounded observation. Renderer printed at T+21.545;
draw submission took 1632.55 ms; 2 s fence wait 2015.28 ms returned
unsignaled, second wait 2008.88 ms unsignaled, final wait 8020.82 ms
unsignaled. Probe exited 1 at T+36.242. First Wayland frame T+34.544
is not a valid pixel gate.

At T+36.241, 18,238 successful installs, 932 exact live byte matches
(5.11%; all matching a different slot), 16,190 replacements, 1,024
releases, 1,024 live slots, 733,071 raw bytes live, 1,092,869 peak.
10,559 of the replacements (65.2%) occurred within one second of
installation. The constructor-only host cost around T+20.56 was
~283 ms for ~18,136 modules; even a proportional 5% reduction saves
only ~14 ms of constructor work, so a byte-content memoization scheme
is not supported as the primary intervention.

At the latest pre-exit C++ sample (T+36.223): 181,583 generated-entry
samples; the 1,024 live slots belonged to a single arena. Of live slots,
598/192/164/55/15 had zero/one/2–7/8–63/≥64 sampled uses.
Replacement and release histograms (same buckets):
6082/2538/4268/2719/582 and 691/169/133/15/16 respectively.
The strong skew supports rejecting cold installs rather than
transferring already occupied slots between arenas.

Actual SwiftShader worker TID 196: 206,949,947 retired instructions,
27,348,083 entries, **zero generated entries**, 175,753 decode misses,
34,647 compilation attempts all denied for lack of a slot. Of 106,828
first-entry samples, two adjacent stable PCs (0xf4a00aa0 and
0xf4a00aa4) with identical code hashes across five cache generations
were observed in 25 and 24 epochs respectively. Lower-bound sampled
counts 2274 + 2201 = 4.19% of the total. Top 12 lower-bound share
5.11%; the rest of those records were seen in only one or two epochs.
This proves some stable repeated work, but also a broad, changing
LLVM working set. A few persistent compiled handlers alone should not
be expected to eliminate the cold gate.

## One candidate, tested before real guest

No cross-arena replacement, FIFO change, fixed share/reservations,
or larger cache/table. An experimental *admission* policy for default
AArch64 Wasm thresholds only:

1. First 8 actual entries confirm eligibility; require another 256
   entries in the same decoded block before attempting a module.
2. Each arena admits at most 8 attempts per 250 ms wall-clock window,
   including empty builder results, with no catch-up. Existing
   no-owner/full-table checks still happen before building any module.
3. A denied admission rearms after 4096 more actual entries; own-arena
   eviction rearms after 256. Explicit hot thresholds retain existing
   behavior. No slot stealing. This is not guaranteed fair once the
   table is full, and decode-cache invalidation loses confirmation.

Synthetic Wasm test: 1024 short distinct cold blocks each executed
exactly 8 times, followed by a 100,000-iteration hot loop (three runs)
in first arena and then another independent arena. Validate actual
guest arithmetic for every run and retention of first hot block.
Original: 1024 cold installed, first compiled, late not compiled,
first retained; 46.454 ms cold test, 5.403 ms warm test.
Candidate: 0 cold installed, first/late compiled and first retained;
0.696 ms cold test, 5.606 ms warm test. Deterministic token boundary
test passes. Existing Wasm JIT tests pass in both builds. The timings
are one Node process each, not a statistical performance claim.
The same cold/hot stimulus is synthetic, intentionally unlike Android's
large compiler phases; this success only authorizes the short real A/B.

## Real short-gate A/B: reduced churn but no useful speedup

The same original fixture printed the actual stock SwiftShader Vulkan
1.2.0 / LLVM 10.0.0 renderer in both Chrome runs. Both were bounded
90-second observations; the service itself exited at ~36 seconds.
After the observation, neither guest acknowledged Stop in the grace
window; the observer terminated each worker and discarded temporary
guest data. This is not a successful graceful shutdown claim.

| Actual result | Original | Admission candidate |
|---|---:|---:|
| Fixture START T+ seconds | 14.634 | 14.133 |
| Renderer T+ seconds | 21.545 | 21.644 |
| Draw submit ms | 1632.55 | 1940.72 |
| First 2s wait ms/result | 2015.28 / unsignaled | 2013.68 / unsignaled |
| Second 2s wait ms/result | 2008.88 / unsignaled | 2015.12 / unsignaled |
| Follow-through wait ms/result | 8020.82 / unsignaled | 8025.15 / unsignaled |
| First Wayland frame T+ seconds | 34.544 | 35.424 |
| Probe exit status/T+ seconds | 1 / 36.242 | 1 / 36.797 |
| Successful JS installs ~T+20.6 | 18,135 | 4,153 |
| Global live arenas before exit | 1 | 35 |
| Worker retired before exit | 206,949,947 | 178,216,746 |
| Worker entries / generated entries | 27,348,083 / 0 | 23,405,782 / 236,981 |

All waits returned actual EGL timeout-expired (0x30f5) and status
unsignaled (0x30f3). No pixel readback pass. Candidate draw submission
was ~19% slower, worker retired ~14% fewer instructions by the
comparable pre-exit snapshot (T+36.563 vs 36.223), and the first
Wayland frame was 0.880 s later. Global install count fell ~77%
at the matched 20 s timestamp (host module constructor counter
126.84 ms vs 283.26 ms around that stage) and 35 arenas held live slots, but
only 1.01% of worker entries used generated handlers. Worker
attempts 8156, budget denials 7529, no-owner denials 320,
empty 6, installed 301. The two stable code hashes repeated under
ASLR in the candidate too, with a combined lower-bound share
3819/91428 = 4.18%. Their existence does not translate into
meaningful acceleration of the cold compiler. Candidate's final
pre-exit global live-use histogram 189/111/250/219/255, much higher
sampled reuse than baseline, demonstrates changed residency; it
does not imply the worker benefited proportionally. Other arenas
also compete for guest CPU. This experiment cannot attribute all
wall timing variation to JIT policy.

**Rejected.** Even though the synthetic case and residency
metrics improved, the real 2-second gate failed, and the work done
by its critical worker did not improve. No repeat or long boot is
justified for this unsuccessful candidate. All admission code
and synthetic candidate changes are removed. The patch is retained
solely as experimental evidence, not a proposed production fix.
The shipped production route remains exactly the original
threshold, per-arena replacement, table capacity and cache size.
Only opt-in observability is proposed for merge.

## Regression verification after removal

Restored diagnostic-only source rebuilt successfully: all four
Emscripten AArch64 CTests passed (profile enabled), and all twelve
Native AArch64 CTests including hardware differential, MMU, atomics,
exact/region and native JIT pool passed (profile disabled). Original
and candidate synthetic JIT test executables both passed.

## Reproduction and next decision

Use the prepared stock EGL image from
[the EGL follow-through probe](browser-android-software-egl-fence.md).
With the project's installed .NET 12 browser-wasm workload:

```sh
dotnet publish Podish.Browser -c Release \
  -p:FiberGuestI386=false -p:FibercpuBakingPreset=1.5m \
  -p:WasmBlockJit=ON -p:PodishBootProfile=true \
  -p:PodishAArch64HotProfile=true -o /tmp/egl-profile
ln -s /path/to/prepared/probe/image /tmp/egl-profile/wwwroot/android-probe
python3 scripts/serve_browserwasm.py --dir /tmp/egl-profile/wwwroot --port 18983
# separate terminal, fresh browser context:
python3 -u tests/android/browser-android-boot-observe.py \
  --url http://127.0.0.1:18983 --image /android-probe/image.json \
  --out /tmp/egl-profile-run --chrome '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome' \
  --profile-host --timeout 90 --after-frame 90 > /tmp/egl-profile.log 2>&1
python3 tests/android/summarize-wasm-reuse.py /tmp/egl-profile.log --tid 196 --end 36.242
```

Worker TID and exact exit timestamp must be taken from each actual
log. Apply the archived candidate patch only in a temporary
checkout of the diagnostic code, never a product branch. For
synthetic A/B, apply only its tests/native hunk on the baseline
and omit the added budget header, strict candidate assertion
and token-boundary assertions; build and run
`fibercpu_aarch64_wasm_jit_test` in the configured Emscripten
build. Apply the full patch for the candidate. All raw logs,
summary and rejected patch are in
[the evidence directory](browser-android-egl-reuse-evidence/).

There is no evidence here for expanding memory, staging another
eviction-policy experiment, or extending production timeouts.
A later optimization should first measure CPU-time separation
between interpreter memory access/dispatch and actual LLVM
algorithm work, including guest scheduling competition, with
a workload that predicts real t+2-second completion rather than
slot count. Existing profile evidence identifies common scalar
and memory instructions, but no single missing emitter explains
the delay. Stop this bounded experiment here.
