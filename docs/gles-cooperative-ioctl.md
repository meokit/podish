# Cooperative browser ioctl qualification (Round 17)

Baseline: `d9a90890` (Round 16's opt-in static ANGLE qualification).
This round establishes an **opt-in host scheduling boundary** and a real
Guest fixture, not a production static ANGLE GLES driver. The normal
Podish Worker transport and the 0045 external-upload path remain selected
by default. No Guest ABI, ANGLE patch, MMU page layout or GLES validation
is changed.

## Implementation

The experimental single-owner browser pump
`KernelScheduler.RunBrowserCooperativeAsync` reuses the existing task
selection, timer, event, completion and futex wake logic. At idle it
awaits the existing interrupt controller's asynchronous wait instead of
blocking the Worker. While runnable it gives the host a real event-loop
turn at a bounded time check between complete guest CPU slices (8 ms
target, not a hard real-time guarantee). The host context is restored
while awaiting; the scheduler context and owner are restored before
dispatching interrupts or another task. It never suspends an arbitrary
managed or native CPU stack using JSPI. Reentrant runs and disposal of
an active cooperative scheduler are refused.

The synchronous `Run` path never awaits a host operation. Its established
nested synchronous runs on the owner remain allowed. The cooperative
entry rejects Native/SMP and requires an already-configured browser
interrupt bridge; the default container runtime does not use it.

A separate opt-in `ICooperativeHostIoctl` capability addresses host
operation lifetime. The default pump rejects it with `EOPNOTSUPP`; the
existing `IAsyncIoctl` and Binder dispatch are unchanged. An implementing
inode is invoked under scheduler-wide synchronization context, because
task-specific continuation posts may be discarded on retirement. The
dispatcher retains a file reference through actual host completion and
tracks outstanding operations. Already-completed results use the existing
synchronous return path; pending results use the existing generation-
checked syscall completion machinery. Host implementations must validate
and capture arguments before yielding, must not access a retired task's
CPU/user addresses afterwards, and must provide bounded completion or
confirmed cancellation. No new production inode implements this interface.

A cooperative stop does not dispatch new guest instructions, but drains
existing scheduler work needed to retire the opted-in host operations
before returning. The last guest can disappear before the last such
operation completes. This does not turn an uninterruptible GPU wait into
an interruptible wait, nor does it make a never-settling host Promise
safe. A future transport must define its device-loss and timeout policy;
the experimental fixture uses finite timers and a watchdog in the browser
runner. Resource destruction must wait for confirmed host completion
rather than treating a timeout or signal as proof that GPU work has stopped.

## Real AArch64 Browser fixture

`tests/gles/async-ioctl-browser` links the Round 16 ANGLE archive and the
qualified AArch64 CPU archive into a small CoreCLR qualification site.
The test executes actual guest AArch64 instructions (`svc #0`, real
ioctl and exit syscalls) in separate guest tasks using a test-only
character inode and ordinary file descriptors. It does not synthesize
managed syscall results from the host. No Android image is required.

The cases:

| Request | Operation | Required result |
| --- | --- | --- |
| 1 | Host Promise delayed 100 ms | Guest exits 11 |
| 2 | Host Promise delayed 20 ms, duplicate resolve attempt | Exits 22 exactly once, before 1 |
| 3 | Synchronous complete | Exits 33 before 1 and 2 |
| 4 | Real static ANGLE ES2 EGL draw/readback | Exact pixels; exits 44 |
| 5 | Real static ANGLE ES3 EGL draw/readback | Exact pixels, then executes another ioctl |
| 9 | Real synchronous ANGLE `glGetError` from request 5's guest | No active GPU invocation; query returns no GL error, exits 55 |
| 6 | Host Promise rejection | Guest exits `-EFAULT` |
| 7 | SIGKILL posted while host operation is outstanding | Final exit 137, no guest instruction resumes to return 77 |
| 10 | Explicit existing scheduler task detach while pending | Late operation observes retirement; file survives until real completion, releases once |
| 8 | Separate scheduler stop while host operation is outstanding | Host operation drains, pending syscall clears, guest does not execute its exit instruction |

Requests 4 and 5 are serialized by the test host even though issued by
different guest tasks. The GPU invocation starts on a later host event-loop
turn, not from within the active native guest CPU/managed interrupt stack.
The awaited native export can suspend via JSPI. The subsequent synchronous
query is called without Promise/JSPI suspension. The real GPU renderer
reports `ANGLE (WebGPU, WebGPU, )`, Apple Metal adapter, GL error zero,
center RGBA 255,0,0,255 and corner RGBA 0,0,255,255.
The original standalone ES2/3 cleanup/draw test also passes.

The final fixture verifies all dispatches/completions exactly once,
task state while waiting/retired, file ownership, error and stop semantics,
both cooperative and synchronous reentry refusal, and refusal of premature
scheduler disposal. Browser event-loop heartbeat runs while guest calls
are pending. All three final serial invocations pass:

```
GPU ES2 PASS
GPU ES3 PASS
GPU synchronous glGetError PASS
PASS completion order 3,2,6,4,5,9,1,7,10; sync GLES, error, retirement, reentry, stop PASS
EXIT 0
```

Heartbeat counts: 59, 60, 59. This is responsiveness evidence, not a
latency benchmark. Request 3 finishes while requests 1/2 are suspended;
request 9 runs after its preceding GPU call has completed.

## Preserved failures and fixes

- Initial publish failed due to the test attempting to call an internal
  address-space helper. The fixture instead uses the ordinary public
  VMA mapping and RX protection API.
- First browser v2 verified delayed, immediate and real GPU operations;
  v3 added host ownership/stop coverage.
- Browser v4 failed the synchronous GL query: exporting raw
  `_glGetError` from the merged Emscripten module selected an Emscripten
  WebGL JS alias, not native ANGLE. The final test exports a namespaced
  C wrapper that invokes the linked native ANGLE function. Production
  must not assume raw GLES names on `Module` resolve to ANGLE.
- v5 correctly exposed that SIGKILL alone did not necessarily retire an
  already uninterruptible pending host ioctl before its completion.
  The previous assertion could have been swallowed on retirement.
  The fixture now records invariant failures independently, checks real
  signal exit, and uses an independent explicit task-detach case to
  verify late host completion after actual retirement. The normal
  signal-delivery contract is not changed.
- The initial Native suite exposed that a global reentry guard broke
  existing nested synchronous runs. The failure and interrupted test
  log are preserved. The guard is restricted to the cooperative pump;
  focused 60/60 then passed, including the positive-only Round 8
  futex wake regression, and the full Fiberish suite subsequently
  passed 2679 with one existing skip.

## Regression results

The final candidate was also published from a fresh source archive as
the ordinary Podish Browser runtime **without** the static-link probe
flag. Using the unchanged 0045 module and the existing standalone
AArch64 Browser GLES3 wire fixture, the real guest passed all attached
shader, nullable/high-pointer, UBO reflection/range/64-bit and sync
checks, with exact pixel 64,128,191,255 and process exit 0. The native
runtime Wasm is byte-identical to Round 15; the changed scheduler is in
the managed assembly. No default transport was switched.

| Test | Result |
| --- | --- |
| Final cooperative Guest/real GPU probe | 3/3 |
| Fresh default Podish Browser publish and existing ES3 wire | PASS |
| Focused Native wait/async/IRQ/futex tests | 60/60 |
| Round 8 positive-only futex wake (separate rerun) | 4/4 |
| Full six .NET test projects | 6108 passed, 1 existing skip |
| Browser ES3 .NET harness | PASS |
| Frontend Node tests | 17/17 |
| Python GLES ABI tests / generated GLES contract | 16/16 / PASS |
| Browser touch queue | PASS |
| Native SMP actual guest, Android P03/P02, complete texture/ASTC suite | Not rerun |

The initial Native test failure is retained separately. The final full
suite ran after restoring the legacy nested synchronous run behavior.

## Reproduction

Use the same pinned SDK, ANGLE and Emdawn artifacts from Round 16; this
round does not rebuild ANGLE or the CPU archive. For example:

```sh
dotnet publish tests/gles/async-ioctl-browser/AsyncIoctlProbe.csproj \
    -c Release -o "$fresh_publish" \
    -p:FiberGuestI386=false -p:FibercpuBakingPreset=1.5m \
    -p:WasmBlockJit=ON -p:FiberishSkipNativeBuild=true \
    -p:ProbeCpuArchive="$cpu_archive" \
    -p:AngleArchive="$static_archive" \
    -p:EmdawnGeneratedDir="$emdawn_build/gen/src/emdawnwebgpu" \
    -p:EmdawnLibrary="$emdawn_js"
python3 tests/gles/async-ioctl-browser/run-probe.py \
    --wwwroot "$fresh_publish/wwwroot" --chrome "$chrome"
```

The runner starts one fresh Chrome at a time. It checks the exact
assertions and rejects GPU validation diagnostics; the test-only page
terminates its Worker on final success/failure. The default production
browser still uses the original synchronous scheduler entry and
independent ANGLE Worker.

## Evidence and artifact identity

The fresh `podish-async-ioctl-round17.*` evidence directory contains
`publish.log`, all subsequent `publish-v*.log`, `probe-v*.log`,
`probe-v7-1/2/3` logs and exit codes, and `tests/` Native results.
Round 16 artifacts are read-only.

| Artifact | SHA-256 |
| --- | --- |
| Round 16 static ANGLE archive | `eb2e873f0b6db1691a0b6591a6a43d5a01414b7f824f93c40c6918d43cf54244` |
| Reused FiberCPU archive | `61556427ca986f4ba091e203b9a7212106deac1bf59295d17753ce210cb6cbca` |
| Final linked probe native Wasm | `fb4c16ab799fd2ca03f37bff58fe5f02deae33dadb701656c6af52838a9bdd7d` |
| Final linked probe R2R Wasm | `c74e6ae714af0f98a4cd44ce6a823a8fd666c5bc83a8e36a3c38ec825d9b1d87` |
| Final linked probe native JS | `7cbe7538acb8ad16c58a26cefba22962be4910b04fcbd89fa7d03482063e4460` |
| Default Podish native Wasm (unchanged from Round 15) | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |
| Default Podish Fiberish.Core Wasm | `2312fa9a1c96d4061f9a3000f30d48accbbb9b7a2c45b4c0b337ddc231b45a9e` |
| Default standalone ANGLE module (0045) | `e2a18cc2bdd0478693dd003337fb64a64f42d3ed7b8728bad6f87fd1f19de7e6` |

## Next gate

This proves the explicit opt-in scheduling mechanism and a restricted
real GLES operation boundary. It is not a complete context ownership
or production transport implementation. The next step is an opt-in
actual BrowserAngleGles transport: use namespaced native dispatch,
identify synchronously completable calls versus potentially suspending
ANGLE calls, serialize context ownership and deferred continuations,
define timeout/device-loss handling and preserve all existing validation.
Only after that is qualified should the existing MMU resident input
lease supply the bounded texture source directly to the mapped WebGPU
range. No actual one-copy guest texture upload or full Android P03/P02
acceptance is claimed in this round.
