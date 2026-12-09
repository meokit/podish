# Shared ANGLE Worker: synchronous scheduler completion and pin cost

> Historical qualification at `05005870`. Mode selectors and build
> commands below describe that archived stage. Current Browser builds
> use [the single Shared Sync transport](gles-browser-sync-only.md).

Baseline 6f305138, [shared resident upload](gles-shared-worker-resident-upload.md).
A second runtime opt-in within the experimental PodishAngleSharedWorker=true
build. The production default and previous cooperative mode remain available.

## Completion mechanism

Select sharedAngleUpload=1&sharedAnglePump=sync (wire runner environment
GLES_SHARED_ANGLE=1 GLES_SHARED_PUMP=sync). The configured browser entry uses
the original synchronous KernelScheduler.Run rather than the periodically
yielding cooperative pump. Ordinary GLES worker calls remain synchronous.
The existing checked transaction dispatcher and scheduler-owned file/cleanup
lifetime are retained.

1. Qualify and pin the source as before; submit bounded descriptors to the
   independent GPU Worker. The optional short atomic wait still applies.
2. If pending, register a scheduler-owned managed reply continuation and
   suspend only the Guest ioctl. No JavaScript Promise wait import is
   created. Other ready Guest tasks can execute.
3. GPU Worker writes the terminal shared reply, notifies the response word,
   and signals the scheduler wake IRQ.
4. Owner consumes the scheduler wake bit in its usual runnable IRQ poll only
   while a synchronous host reply is pending. At a safe boundary it checks the
   terminal reply, removes the registration before delivering the result,
   resumes managed completion and releases the backing lease.

An initial registration check and a recheck after idle waits avoid losing
a coalesced or already consumed wake. An outstanding upload has a 10 ms
watchdog check, not a timeout that authorizes releasing a pin. Legacy GPU
fence retirement lacks a dedicated IRQ, so its existing status polling is
represented by a bounded 1 ms check while pending. No busy wait while idle
or during stopped Guest drain. The first experiment checked a reply each
slice; the final version only checks on wake, first registration, idle
return or watchdog deadline.

The same scheduler-owned ioctl tracking protects the file, transaction gate,
context and backing across cancellation. Forced stop drains actual terminal
replies without executing Guest instructions. A broken drain or missing
acknowledgement cannot authorize release; the entire isolated Worker must
be discarded. The default runnable IRQ poll does not consume the scheduler
wake bit, covered by the additional focused test.

This is not elimination of all C# async state machines: the checked managed
ioctl dispatcher and a managed TaskCompletionSource remain for pending
completion. It removes reliance on the owner JS event loop and periodic
host yields in this opt-in mode. Neither managed nor Guest SMP is enabled.

## Measurement

Fresh shared native/R2R Browser publish, identical 0045/scatter ANGLE
module. Final 37/37 shared memory module declarations. Twelve serialized
actual Guest runs, three per size/pump, interleaved in this order:

    2160 sync 1, 2160 coop 1, 4k coop 1, 4k sync 1,
    4k sync 2, 4k coop 2, 2160 coop 2, 2160 sync 2,
    2160 sync 3, 2160 coop 3, 4k coop 3, 4k sync 3

Both modes use uploadWaitUs=0 so the comparison actually exercises
deferred uploads. The 4K arm includes the existing concurrent Guest
pthread; the 2160 arm has no such competitor. The first subimage and
second image differ in operation and warm/cache state. Every run claims
the real external source, verifies both uploads, and exits zero.

Opt-in RESIDENT_PIN_COST instrumentation measures managed Stopwatch time
around successful range qualification/acquisition and around release.
Includes mapping checks and bookkeeping, not isolated lock time.
Descriptor construction, IPC, GPU copies and awaiting are outside
acquisition. Host submit-to-settlement duration is not GPU completion;
Guest syscall elapsed is integer ms and includes all these components
and scheduling delay.

Median of three independent runs per phase (ms):

| Size / phase | Pump | Pin | Unpin | Host reply | Guest elapsed |
|---|---|---:|---:|---:|---:|
| 2160x2400 subimage | coop | 2.230 | .310 | 2.350 | 17 |
| 2160x2400 subimage | sync | 2.165 | .300 | 2.415 | 7 |
| 2160x2400 image | coop | 1.875 | .215 | 1.750 | 8 |
| 2160x2400 image | sync | 1.780 | .190 | 2.475 | 5 |
| 4096² concurrent subimage | coop | 8.135 | .705 | 8.935 | 27 |
| 4096² concurrent subimage | sync | 8.780 | .805 | 7.570 | 21 |
| 4096² concurrent image | coop | 4.605 | .445 | 2.650 | 20 |
| 4096² concurrent image | sync | 4.295 | .355 | 1.795 | 10 |

Small samples specific to these fixtures; not scheduler throughput or
p99 claims. The 2160 host reply itself is not uniformly faster: the
end-to-end reduction is consistent with avoiding cooperative pump turns,
not a faster GPU copy. Concurrent median progress counts during the
4K syscall interval were 576/1 (coop) and 369/349 (sync), subimage/image.
These show another Task can execute, not normalized instruction throughput.

Pin acquisition is now a major cost, exceeding the mapped-range copy in
the warm 4K arm. 20,736,000 bytes spans about 5,063 guest pages (5 backing
segments), and 64 MiB spans 16,384 pages (17 segments). Observed successful
whole-range acquisition is roughly 0.35–0.45 microseconds per page for
2160 and 0.26–0.54 for 4K, including native safe translation, managed
binding identity, owner/map count and pooled backing checks, individual
pin and coalescing. The data does not identify which operation dominates.
A subsequent qualification can measure native translation and managed
bookkeeping, then evaluate a batched checked API without relaxing
per-page validation.

## Qualification and reproduction

- First simple synchronous poll build: actual 2160 wire PASS; initial
  traces preserved. Final wake-aware version rebuilt, audit 37/37 shared.
- Final strict real wire arms 12/12, including 4K padded unpack and transfer
  limits and concurrent Guest Task.
- Final shared-upload-stop gate: test-only bounded 200 ms consumer delay,
  stop while submitted, real terminal acknowledgement, expected forced exit 1
  and no Guest continuation. Second strict diagnostic replaces the yield and
  both JS Promise wait imports with throwing functions. Actual stop/drain
  passes with these forbidden imports, distinguishing the synchronous path
  from accidentally falling back to cooperative execution.
- Independent EGL session/map/fence/close, GLES3 UBO/sync/high pointers: PASS.
- No-override 256² threshold control: 22/22 direct transfers immediately
  complete at the existing 500 us policy.
- ASTC wire: 28 formats, reference, layered, mutable, large and PBO pass.
- All six .NET test projects: 6113 passed, one existing skipped, zero failed.
  Node frontend 27/27; Python graphics bridge 16/16 and wire 20/20,
  generated manifest check PASS. No full Android HOME/P03, P02 or game regression
  gate is claimed; production default remains unchanged.

Use the preceding shared toolchain, scatter ANGLE module and fresh
Browser publish procedure. Execute the 12 cases above with
GLES_SHARED_PUMP=sync or coop, GLES_SHARED_ANGLE=1 GLES_UPLOAD_WAIT_US=0;
mode large-texture for 2160 and large-texture-concurrent for 4K.
Use tests/gles/summarize-shared-sync-pump.py on the raw logs.
The stop proof uses a private diagnostic site and the original stop
control packet.

Evidence: podish-shared-sync-pump.1lui81/.
Initial/final publish, actual import audits, first and strict stop gates,
all interleaved raw traces/captures and summary are retained.
No binaries are tracked.

| Final artifact | SHA256 |
|---|---|
| Native runtime | edec489d261cfab4199f4b21dd9b3809b6f3093211618c3ea881bca105b3f022 |
| Composite R2R | 2c3374b59f8542882bb0cedfa7e0435e76f6d5768723842e14cd8075faca0fe7 |
| ANGLE Wasm (unchanged) | e2a18cc2bdd0478693dd003337fb64a64f42d3ed7b8728bad6f87fd1f19de7e6 |
| ANGLE JS (unchanged) | ca0c8791d6ef0b795bb67d0988a003a482560287cbcc46d5e6ee27fd0ac03694 |
