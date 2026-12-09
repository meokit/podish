# Experimental shared Worker resident upload and cross-syscall page pin

> Historical qualification at `6f305138`. Mode selectors and build
> commands below describe that archived stage. Current Browser builds
> use [the single Shared Sync transport](gles-browser-sync-only.md).

Baseline: `22084ba4` ([shared CoreCLR toolchain qualification](gles-shared-coreclr-native-feasibility.md)).
The new path is a separate build/runtime experiment. It does not enable
managed threads, Guest SMP, a new guest ABI, or static-link ANGLE.

## Architecture

- Build `PodishAngleSharedWorker=true` against the previously qualified
  private pthread-compatible CoreCLR, shared WebCIL/R2R and AArch64 JIT
  toolchain. The existing async checked ioctl transaction dispatcher and
  scheduler-owned drain are reused, while ordinary GLES commands still call
  the separate ANGLE Worker synchronously; they do not use the linked
  ANGLE module or JSPI from the managed runtime.
- Runtime opt-in `sharedAngleUpload=1` is accepted only with actual
  shared linear memory, an IRQ controller and Atomics.waitAsync.
  Normal builds retain the original synchronous managed dispatcher.
- The compound GLES validation/size checks happen before borrowing input.
  Initial scope is ordinary bounded CPU RGBA/UNSIGNED_BYTE 2D
  image/subimage input, at least one page and at most the existing 64 MiB
  cap. PBO/ASTC/readback, cold pages, non-private/nonresident input and
  parallel guest builds keep the original checked route.
- A small SAB contains command/reply words only. The trusted emulator
  Worker sends the actual shared heap and a copied bounded list of
  host-derived offsets/lengths to its trusted child. It does not stage the
  image into another SAB. Both sides validate the descriptor span/sum.
  ANGLE keeps its single current-context operation and checks the same
  native texture validators/state before the private mapped-range import
  consumes the scatter source once. The import validates the typed source
  views and actual mapped buffer/range/layout, then copies each source
  byte once into the mapped staging buffer. Row padding is zeroed.
  A preflight refusal before touching GL state can stage a bounded
  snapshot from the *retained* source into the old checked path; an
  executed/claimed command is never retried.
- If the command is already settled after a bounded synchronous wait,
  return immediately without creating an asynchronous wait. Otherwise
  the actual Guest ioctl suspends and the cooperative scheduler can
  dispatch other tasks. The child writes a terminal reply, atomically
  notifies its response word and signals the existing scheduler wake IRQ.
  The managed owner awaits the confirmed settlement, releases pins, and
  publishes the checked guest result only if its task/address space is
  still live. Other GLES transactions are kept ordered by the existing
  whole-ioctl gate, plus a child-worker command queue for overlap.
  This still uses the existing cooperative scheduler/async marshalling
  implementation; it is not yet a synchronous Run-loop IRQ-only completion
  implementation or a claim to eliminate its periodic yield cost.

## Cross-syscall pin contract

Previously `GuestMemory.ResidentInput` was scoped to a synchronous call.
The new `PinnedResidentInput` explicitly distinguishes prepared, submitted,
and released input. It uses the existing checked mapping/binding/owner
qualification and `HostPageRef.TryPin`, which keeps actual pooled backing
alive independently of the Guest virtual mapping. An unsubmitted operation
can dispose; a submitted one cannot be disposed simply because the task
was cancelled. Only a trusted terminal consumption acknowledgement can
complete it; completion is idempotent.

The backing pool is runtime-owned, not inode-owned. A single independent
external-read reservation per memory runtime bounds this experiment:
runtime disposal refuses to free the entire pool until that reservation
is released. Process unmap/exit is still legal and does not have to wait
for the GPU; it releases normal guest mapping/owner references while the
external pin holds the original page. The final pin is released before
the outer runtime reservation. This does not map host memory into the
Guest or change Guest page permissions.

Pinning is lifetime retention, not a promise that concurrent writes from
the same Guest process cannot change source bytes. A caller that mutates
the same GL client input concurrently before the upload returns has no
snapshot guarantee; the first phase does not introduce write-protection
or mapping freezes. Other backing types and SMP remain conservative.

A terminal error reply proves the child finished the handler and no
longer reads the source; a timeout, rejected/missing receipt, or lost
child is NOT that proof. On ambiguous failure keep the operation and
backing reserved and require the whole isolated emulator Worker to be
discarded; do not reuse memory after merely terminating a child or abandon
the lease on cancellation. The existing scheduler-owned host operation
lifetime retains the file/context and drains before runtime teardown.
This fail-closed behavior is a deliberate experiment limitation.

## Actual wire and pixel results

Fresh Browser composite R2R publish against the private shared toolchain:
37/37 actual Wasm modules have shared memory declarations. ANGLE was
relinked with the new JS scatter writer using the previously qualified
0045 C/C++ objects and the exact pinned Emscripten toolchain in a new
external directory. No additional native ANGLE validation patch or
Guest ABI changes.

Chrome 158, actual WebGPU. Initial no-wait opt-in runs:

| Fixture | Result | External segments | observed submit-to-settlement ms |
|---|---|---:|---:|
| 2160x2400 GLES2 subimage/image | PASS 4/4 each | 5 | 2.130 / 1.635 |
| 4096x4096 GLES3 subimage/image | PASS 4/4 each | 17 | 11.635 / 2.345 |
| 4096x4096 concurrent Guest thread subimage/image | PASS 4/4 each | 17 | 9.080 / 2.195 |

Both 4K runs retain full padded ES3 unpack control, exact 64 MiB limit,
over-cap errors and unchanged texture, and 16 MiB other-transfer cap.
All six full uploads show `RESIDENT_UPLOAD_EXTERNAL` with claimed=true
and `RESIDENT_UPLOAD_SETTLED` with deferred=true. The separate concurrent
Guest fixture keeps another real pthread runnable during the two upload
calls; its progress counter advanced 527 and 189 times respectively.
The counter covers the syscall interval, not a calibrated exact duration
of the suspended portion; the separate actual deferred traces establish
that the asynchronous route was exercised.

## Synchronous wait-budget measurement

Nine serialized real-GLES wire runs, sizes 64², 256², 1024², and
wait budgets 0 / 500 / 2000 microseconds, interleaved order:
64/0, 256/500, 1024/2000, 64/500, 256/2000, 1024/0, 64/2000, 256/0, 1024/500.
Each fresh run has two initial image/subimage checks, then 20 same-context
warm subimages of a resident allocation, each checking GL result, and final
pixel readback. All 9/9 runs pass; all 198 actual uploads select and claim
the direct external source. Cold two samples per case are preserved in
the raw log and summary but excluded from this warm table.

| Source size | Wait budget (us) | Immediate/20 | p50 ms | p95 ms | p99 ms |
|---|---:|---:|---:|---:|---:|
| 16 KiB | 0 | 0 | .190 | .390 | .400 |
| 16 KiB | 500 | 20 | .158 | .510 | .560 |
| 16 KiB | 2000 | 20 | .155 | .410 | .505 |
| 256 KiB | 0 | 0 | .188 | .460 | .600 |
| 256 KiB | 500 | 20 | .160 | .380 | .430 |
| 256 KiB | 2000 | 20 | .203 | .365 | .440 |
| 4 MiB | 0 | 0 | .620 | 1.105 | 1.190 |
| 4 MiB | 500 | 16 | .605 | 1.185 | 1.340 |
| 4 MiB | 2000 | 20 | .553 | 1.060 | 1.160 |

This is host-side time from submission to observed reply, not GPU
completion, total syscall wall time, or a scheduler throughput benchmark.
P95/P99 use nearest rank; with 20 samples p99 is the maximum.
A nominal wait budget bounds Atomics.wait, not OS scheduling jitter.
The sample is one warm run per size/budget, not a statistically strong
cross-device threshold study. Large guest wall times additionally include
pinning/validation (for the initial 2160 run 17 / 9 ms).

Conservative experimental default: for at most 256 KiB wait at most
500 us on the response word, otherwise yield immediately. Override with
`uploadWaitUs=0`, 500 or 2000; clamp explicit input to 0..2000.
The small 500us path avoided all warm async continuations without a 2ms
budget; larger calls can occupy the owner longer for little measured
latency benefit. This is not a production threshold; re-evaluate with
concurrent workloads and different hardware.

## Validation and artifacts

External evidence: `podish-shared-pinned-upload.osoXhj/`.
Original failed Node overlay assertion retained (the new query
propagation initially split the old overlay's exact context; moved the
new options after the existing rawwasm context). Final Node checks and
native focused tests, original and final publish, relink, module hashes,
wire captures, wait-budget-summary.json and individual cold/warm logs are
stored there. Production runtime and frozen historical modules/images
were not overwritten.

Final rebuild (policy + allocation failure/receipt handling) passes the
same actual 37/37 shared import audit. Final no-override 256² run selects
500 us and completes all 22/22 synchronously. Final no-override 4096²
concurrent run selects 0 us, both actual direct transfers defer and
verify all pixels; the other Guest thread progresses 409 and 1 loop
iterations respectively. The real stop diagnostic inserts a bounded
200 ms delay **in the isolated test child only**, submits actual upload,
queues original stop control while pending, then observes the real
external source claim/settlement (213.455 ms total, result 0), followed
by the expected forced-stop exit 1 and no guest continuation. It retains
the original runtime diagnostic about the main task not exiting naturally;
the strict stop marker gate passes, not a normal Guest completion.

Final standard ES3 UBO/sync/high-pointer wire and external texture
validation wire pass. The latter exercises claimed direct reads,
untouched refusal with bounded fallback, and non-claim validation
errors. ASTC actual wire passes all 28 formats/reference/layered/mutable/
large/PBO checks; no resident upload selected. The frozen prior default
Worker runtime with the freshly relinked ANGLE module also passes the
original 4096²/padded/limits wire.

All six .NET test projects: 6112 passed, one existing skipped, zero failed.
Native focused lifetime tests: 14/14, including exact original bytes
after legal unmap, process memory release, duplicate completion,
refused/cold input, runtime disposal guard and no reservation leak.
Frontend Node 27/27. Python bridge 16/16 and graphics wire 20/20.
Generated manifest scalar/float/pointer test passes when invoked with
the actual new module's command manifest; initial incorrect no-argument
invocation is retained. No full Android HOME/P03 or historical P02
gate is claimed; the experimental runtime is not switched on for
production.

Exact final artifacts:

| Artifact | SHA256 |
|---|---|
| Native runtime | `cd6b7b495dae4c8ac3739bc1670e5933c7def708244c15cd6a9d020b0877bc35` |
| Browser composite R2R | `7f12f093d229e54481a78a2645abd6bc0420355aaaa59d2bc33c9ed352a973d4` |
| ANGLE Wasm (unchanged from 0045) | `e2a18cc2bdd0478693dd003337fb64a64f42d3ed7b8728bad6f87fd1f19de7e6` |
| ANGLE JS (scatter-capable relink) | `ca0c8791d6ef0b795bb67d0988a003a482560287cbcc46d5e6ee27fd0ac03694` |
| GLES manifest | `be09ae6848337cc7c35553a8ab91e8e318ea5755e62c2ee7d6fdddc248e07a6c` |
| Owner worker JS | `0bef0b02b2369a3a657d6b514779768a23e9e36d7b2239517a7c3f107f413004` |
| Host probe JS | `dcde5bb6a4ee747c706d327dc28776da409ccce0ecb7134c59308e1d308b95aa` |
| GPU worker JS | `f997588a3ce0334c03616499e9e509cd33356b985a2e331d1d59e31ca3f8b0f8` |
| GLES dispatch JS | `9bcb9b08467e3d0bbb3aee96f21dfbefa933927eef5c9b955fc8030bcba540cd` |
| Resident source JS | `392b874555d8feac122a2a02dfd8d4dbdcb5b5d9c9039fce4411a89d78660c63` |

## Reproduction and remaining qualification

Use the previous shared CoreCLR toolchain recipe and verified matching
CPU/SQLite archives; stage a private Browser source copy, select the
private Crossgen2 pack/task, then publish with:

```sh
dotnet publish Podish.Browser -c Release -o "$E/publish" \
  -p:PodishAngleSharedWorker=true -p:FiberGuestI386=false \
  -p:FibercpuBakingPreset=1.5m -p:WasmBlockJit=ON \
  -p:FiberishSkipNativeBuild=true -p:PublishReadyToRun=true \
  -p:PublishReadyToRunComposite=true -p:WasmEnableWebcil=true \
  -p:InvariantTimezone=true -p:EmccFlags=-pthread \
  -p:WasmCachePath="$PRIVATE_CACHE" \
  -p:SharedCrossgen2Pack="$PRIVATE_CROSSGEN_PACK" \
  -p:Crossgen2Path="$PRIVATE_CROSSGEN" \
  -p:_WebAssemblySdkTasksAssembly="$PRIVATE_PACK_TASK"
```

Include the private Crossgen2 selection target from the previous
qualification in the disposable app project. Use freshly rebuilt
ANGLE with `external-upload-library.js`, verify the actual native
memory imports, then run the existing strict wire runner with
`GLES_SHARED_ANGLE=1`, and optional `GLES_UPLOAD_WAIT_US=0/500/2000`.
The new modes are `large-texture-concurrent`, `shared-upload-stop`,
and `upload-bench-64/256/1024`. Reproduce the nine-case order above
and use `tests/gles/summarize-resident-upload.py` on the retained logs.

Remaining work before production: full Android/extended game gates and
a broader interleaved workload comparison of shared runtime scheduler
throughput, per-page pin acquisition cost and IRQ latency. The current
opt-in scheduler is cooperative, with only the retained upload command
potentially deferred; future synchronous Run-loop completion should be
evaluated separately. Forced stop with a real acknowledgement passes;
unacknowledged GPU worker loss deliberately requires discarding the
entire isolated runtime and still needs UI recovery qualification.
