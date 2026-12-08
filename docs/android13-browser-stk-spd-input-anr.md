# Android 13 Browser STK / SPD input ANR (I03 / P0)

Round 8; baseline `c9b5cb9c`, branch `fix/browser-stk-spd-input-anr`.
This report is limited to Browser game input/lifecycle, not graphics,
guest security or physical presentation timing. See the I03 entry in
[the compatibility ledger](android13-game-compatibility-followup.md) and
[Round 7 joint 0035 evidence](android13-browser-luanti-godot-stk.md#joint-mainline-integration-0035).

## Controlled reproduction

New, external evidence root:
`/private/tmp/podish-browser-round8-input.9yl3Ub/`.
The Round 7 root `/private/tmp/podish-browser-round7.GsPqQK/` is read-only.
The initial trials copy the exact already-published joint 0035 runtime
into per-trial serving roots. Both run at real guest/framebuffer 960×540,
not a CSS enlargement; fresh install and ordinary resumed/focused
Activity, in isolated disposable data, with the established explicitly
opt-in CTS immersive-tutorial preconfirmation. One Chrome / Android
guest at a time, each closed before the next. No APK changes,
re-signing, guest image changes, played-back input, or blind repeated
taps. Each real touch is gated by an independently reviewed actual
screenshot and an unchanged 8×8 target region; action timeline and PNG
SHA are in `scene-actions.json`, `config.json`.

Pinned input hashes (SHA-256, `inputs.sha256`):

| Input | SHA-256 |
|---|---|
| STK 1.5 APK | `e1f2f49152abfb8f3ed0ced47981e84096758bff9758563aa3b917111a2a3cbd` |
| Shattered Pixel Dungeon 3.3.8 APK | `f4d0323def2790a6709cea2405b0f492ccb23a853232846bbd70b339ac56bcf9` |
| Fixed Browser lifecycle image manifest | `c50eafcdb276bde91d7f933a9757f7a0638514cb95ed95845298aa0c98591d36` |
| ANGLE WebGPU 0035 Wasm | `163cafa59756325b91e67b227c8685f00d6b0ec8aac1fd4abb6e44d413459471` |
| Joint managed runtime native Wasm | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |

The runner verifies the original APK signatures (`signature.txt`).
References to T+ are host monotonic seconds relative to that trial,
not guest clock or physical display timestamps.

### STK: joint 0035 reproduces Apply ANR

Directory `stk/`, unmodified normal scene runner. BOOT_READY T+156.640,
INSTALL_RC=0 T+213.359, START_RC=0 T+218.136.
The reviewed `scene-00/01.png` show actual loading/asset progress.
`scene-02.png` (T+272.822) shows first-run control selection,
steering wheel selected, Apply visible, no low-resolution warning.
Exactly one real canvas Apply at (480,414) T+287.041. The guarded
before-action PNG is retained. `scene-03.png` (291.170) is still
the same dialog. Android ActivityManager begins the ANR dump at
T+388.726 and reports at T+403.852 that DOWN (480.5,414.5) waited
**100018 ms**. PID/TID 1265 was in mapped epoll_pwait 319 at T+281.241,
in mapped futex_time64 422 at T+301.247 through T+361.297
(libc+0x4df60), Ready at T+381.352, epoll again at T+401.302.
The actual dimmed `scene-04.png` (413.548) shows the subsequent
network/privacy question with No/Yes, so Apply was eventually acted
upon; **not responsive**. No further click or networking choice.
Runner exit 1, summary `FAIL_APP_ANR`. No race/gameplay gate.

### SPD: joint 0035 reproduces post-HOT ANR

Directory `spd/`, exact joint runtime. BOOT_READY T+158.977,
INSTALL_RC=0 T+200.348, START_RC=0 T+211.584.
Reviewed actual `scene-00/01/02/03.png`: Enter the Dungeon,
Choose Your Hero, Warrior selection and dungeon introduction.
`scene-04.png` is real first floor. T+313.700 touch (512,270)
moves one adjacent dry tile right (`scene-05.png`: stairs shift
left 32 px). T+327.948 touch (480,302) moves one adjacent dry
tile down (`scene-06.png`: stairs shift up 32 px).

The predeclared existing guest-shell lifecycle diagnostic (not a
canvas action) uses heartbeat 55, actual HOME T+560.717, hold
30 guest seconds (566.199–597.870), HOT am start -W T+602.337,
WaitTime **1469 ms**, RC0 T+604.142. Raw guest event rows confirm
the same Activity/PID 1224 performed pause at 00:31:50.322, stop
00:31:51.076 and a new resume 00:32:30.859 in guest log time.
`q03-scheduled-pre-home.png`, `q03-scheduled-home.png` and
`scene-07.png` were independently reviewed: actual HOME display
and same room/hero position restored. Scheduled script reports COMPLETE.
Some guest kmsg prefixes for BACKGROUND were truncated, so the strict
host lifecycle parser does **not** certify pause/stop; callback evidence
above is from the original multi-line console chunks.

This trial deliberately shortens timing collection to 1 s warmup +
1×1 s sample after HOT to test input immediately rather than waiting
for the three old 60 s windows. No physical FPS claim. The strict
per-app parser reports UNAVAILABLE (non-strictly increasing
SurfaceFlinger actual history, 22 unique in-window values, no
valid metrics).

Exactly one guarded real post-HOT left move (448,270) at T+651.305.
`scene-08.png` (655.393) shows no movement; Android reports
target DOWN (448.5,270.5) waited **100027 ms**, ANR report at
T+765.850. Process leader was already futex_time64 422 at
T+621.073 (prior epoll 319 at T+601.068), remained 422 at
all 20 s samples through T+741.111, returned to epoll at
T+761.115. Dimmed `scene-09.png` (789.789) shows room/guidebook
shifted right another 32 px: late third movement was real, not
timely. Summary `FAIL_APP_ANR`, compatibility_pass=false.
The external watch wrapper accidentally called main without
propagating its return code, hence its outer process exit 0 is
**not** the runner acceptance result. Original main's status
and raw ANR are authoritative; subsequent wrapper propagates
the return code. The selected-app-only post-ANR watcher observed
the am_anr event and finished but emitted no readable target trace
rows; no stack/owner claim follows from this missing trace.

The two leaders' shared mapped wait signature is therefore
confirmed on the joint runtime. It does not yet show whether
they wait on the same logical lock/dependency, whether a legitimate
wake was sent, or whether the virtual kernel delayed completion.

## Targeted wait/wake diagnosis, separate from production

The one-off managed diagnostic source copy is under `diag-src/`
in the new evidence root; `prepare-diagnostic.py` records its
complete instrumentation. It is compiled with the existing
`PODISH_BOOT_PROFILE` option and only observes the fresh fixture
app's guest UID 10064 (verified by ActivityManager). It logs
main wait/wake events and bounded 2 s snapshots of that process's
threads while main has a long wait. Best-effort main AArch64 frame
records are restricted to the mapped stack and only code locations
are retained. This is not a production app-name/UID special case.
The exact same joint native archive (SHA-256
`61556427ca986f4ba091e203b9a7212106deac1bf59295d17753ce210cb6cbca`)
is reused; the diagnostic publication exits 0, and its
frontend index, native Wasm and ANGLE 0035 Wasm hashes are
identical to the baseline. Only managed diagnostic code changes.
No scheduling, wait semantics, input routing, or guest permissions
are changed by the diagnostics.

### STK: repeated successful waits, not a single long blocked syscall

`stk-diag/` reproduces normal Apply at T+290.896 and 100027 ms
DOWN ANR. Reviewed PNG sequence again shows control selection →
unchanged dialog → dimmed subsequent network/privacy prompt.
Runner exit 1. PID/TID 1267 waits on private word
`0x7da0039250`, WAIT_BITSET, expected 0x4002, full mask,
**infinite** timeout. The frame-chain code locations resolve
against the exact pinned Bionic and original APK SDL2 binaries:

- libc+0x52668: `__futex_wait_ex`
- libc+0xb7728: `NonPI::MutexLockWithTimeout`
- libc+0xb7348: `pthread_mutex_lock`
- libSDL2+0x10589c: `SDL_LockMutex`
- libSDL2+0x9d65c: `Java_org_libsdl_app_SDLActivity_onNativeTouch`

These are real ordinary non-PI mutex waits on the input path.
From the click to `am_anr` event T+391.989, **2170** matching
wake events were recorded from SDLThread TID 1290 on the exact
same key/mask, all requested 1 and returned 1, actual waiter
completed successfully. All 383 bounded detailed wait-end
logs in that interval return 0 (29.6–303.3 ms, median 36.1 ms),
followed by another wait on that same word. The detailed
begin/end cap is intentional; the matching-wake count continues
beyond it. No long requested deadline or missing wake explains
these results. The waiter repeatedly loses its user-space lock
acquisition opportunity.

### SPD: different main-thread dependency; repeated RenderThread contention

`spd-diag/` uses predeclared heartbeat 30 instead of 55,
30-second HOME hold and the same short one-window Q03 protocol,
to shorten diagnosis, not change the game input path.
Reviewed first-floor left/up moves and actual HOME/reentry return
to the same state; strict lifecycle parser passes all four
pause/stop/resume/state gates this time. Post-HOT third left
tap T+507.096, ANR event T+607.748, 100003 ms DOWN, actual
late move in dimmed `scene-09.png`. Runner exit 1.

Main 1242 waits on a **different** private word
`0x7e5001d230`, WAIT_BITSET, expected 0x26, full mask, infinite
timeout starting T+461.613 (before the input). Earlier waits
on the same condition word with changing sequence values
were genuinely woken by RenderThread 1261. The final main
stack contains `libc+0xb56d0` (`pthread_cond_wait`),
`libhwui+0x27fc90` and `boot-framework.oat+0x1a91bc`;
the instruction at 0x27fc8c in the original pinned libhwui ELF
is actually a call to pthread_cond_wait. This is a framework
condition dependency, **not** STK's SDL input mutex. The
specific stripped HWUI caller symbol and actual downstream
mutex owner have not been established.

While main stays queued/pending on the one word, RenderThread
1261 is repeatedly waiting on another private word
`0xa723bb78` (expected 2, infinite timeout, WAIT_BITSET).
63 snapshots of this wait over the stuck period show ages
5.3–123.4 ms, median 25.7 ms; 21 already show
queued=false/completed=true/success=true/reason=Event, then
later samples again show a freshly queued wait on the same
word. Some samples also show Ready/RunningGuest. This is
evidence of repeated real completion/competition on the
dependency thread rather than one missed wake or stuck timer.
Main's condition wait itself ends at T+608.610 after
146997.3 ms with result -512 (`ERESTARTSYS`), success=false,
immediately after the ANR event. It was interrupted, not
normally signaled before the ANR. Do not infer that the
waiting futex keys or direct callers are the same between games.

## Cooperative scheduling repair

Independent of graphics and these games, an ordinary unlocker
can perform a real positive FUTEX_WAKE while running inside
a guest instruction slice; synchronous syscall dispatch returns
to the same guest instructions, while its woken peer's async
syscall completion waits for scheduler ingress. Even a later
round-robin yield admits the unlocker before the deferred
completion. A continuously unlock/relock thread can therefore
deterministically barge in front of the woken waiter in a
single-CPU cooperative scheduler.

The new real AArch64 two-thread `Elf64LoaderTests` test
`CooperativeFutexWakeYieldsForActualWaiterOnly` uses actual
private futex syscalls, shared memory and guest instructions.
The waiter parks on a value 1; its peer stores 0, successfully
wakes exactly one, and attempts to restore 1 without yielding.
The waiter reads the value on its first guest instruction path
after the syscall. Both positive WAIT/WAKE and
WAIT_BITSET/WAKE_BITSET cases are RED on the unmodified
baseline (actual 1, expected 0). Two empty-wake controls
check the unlocker's uninterrupted execution and return 0
when no waiter is parked; both pass on baseline. The candidate
turns all four GREEN (`futex-red.log`, `futex-green.log`).

The correction is a **scheduling opportunity, not ownership
handoff**. For positive actual syscall wakes, the cooperative
single-CPU guest unlocker ends its current instruction slice.
The scheduler defers admitting that particular ready task
until after the normal bounded ingress callback drain, so
completed waiters enter the existing FIFO queues normally
ahead of it. No task is given artificial ownership, no FIFO
priority override, no new timer or timeout, no synthetic wake.
A zero wake or pure requeue with no actual wake does not yield.
SMP guests are unchanged. The deferred admission is singular;
other events for that same task cannot create an early queue
token, and stopped/retired tasks are not resurrected. A run-loop
exit also releases the pending admission. This is bounded by
the existing ingress budget, not a strict mutex fairness
guarantee across arbitrary backlog/priority classes.
The futex word, real wake counts, matching, masks, signals,
wait registration, timeout conversion, and all permission checks
are unchanged. No graphics or guest security source is touched.

## Candidate build and actual STK acceptance

The clean (non-I03-instrumented) candidate is built from the
three production files plus the new test in an independent
`candidate-src/` source copy based on c9b5cb9c.
`candidate-source.diff` pins the scoped source. Publish
`candidate-publish/`, exit 0; same boot-profile and JIT options
as the joint build; same pinned native archive and ANGLE module.
Frontend index and native Wasm SHA are byte-identical to joint
0035. The changed managed Fiberish.Core Wasm hash is
`2aebae7eea71c89dc06cbb3466d4680ff2bba04187b33eeb2e63b198be2a7c97`
(baseline `237ca92ed5fcacf30f4b8b70767ae09b5113399796360a436ef9016c8b8bdce2`).
This is not a diagnostic timing intervention.

`stk-fixed/`: genuine fresh install, BOOT_READY T+163.586,
INSTALL_RC0 T+230.204, START_RC0 T+235.759.
Same single Apply (480,414) at T+316.460; actual bright
network/privacy dialog in `scene-03.png` T+320.576
(**≤4.116 s screenshot observation bound**, not input latency
instrumentation). Compare both baseline and diagnostic
100 s input ANRs. Repeated ordinary real UI actions then
promptly reach No (offline), tutorial No, main menu, Singleplayer,
Tux, Novice Normal Race, Oliver's Math Class and Start Race.
No ANR observed through T+849.583 (533 s after Apply);
26 genuinely sent, reviewed canvas touches. In the live race,
a single real right steering-wheel tap was issued; then
visible Pause produced the Paused menu, Options/Graphics and
Back returned to running race, second Pause and Exit Race
returned to main. Screens `scene-11/12/13/14/15/16/17/18.png`
show a ticking race HUD, paused menu, options, and restored
main menu. Actual UI response is established; steering
effect in a correctly rendered world is not established.

**Separate graphics blocker / no visual race pass.** The
newly reachable Tux selection and actual race expose 0035
WebGPU validation failures; first T+361.812 reports a 4×2048
RGBA32Float texture's supported UnfilterableFloat sample type
does not match expected Float. Also observed Depth24PlusStencil8
Float sample mismatches, downstream invalid bind groups,
render pipelines and command buffers; two WGSL switch-without-default
errors. The actual default-race world is black except HUD
and racer indicators. A bounded normal in-game level-1
graphics preset attempt (dynamic lights/animated characters
disabled in visible tooltip, `scene-23.png`) reloads and
enters the same race; actual `scene-31.png` and
`end-admission.png` show uniform purple/gray background
with a live HUD (timer 11.583 → 14.783), no track geometry
or karts. This does not establish visually controllable
racing. No graphics patch was changed; baseline did not
reach this stage, so this is a separately observed barrier,
not a claimed independently bisected graphics regression.

The long exploratory scene exhausts the fixed 72-guest-heartbeat
review window before an operator-finish approval can be issued
(`SCENE_WINDOW_EXPIRED` T+847.694, DONE, actual final PNG).
Outer runner exit 1, summary ADMISSION_ONLY, operator_finished=false,
compatibility_pass=false. Not an ANR. The evidence supports
the I03 Apply/input recovery and multiple responsive menu/race
UI transitions; **not** complete game compatibility.

## Candidate SPD first-floor and hot reentry acceptance

`spd-fixed/`, exact same non-I03-instrumented candidate
and original signed APK. Real 960×540 floor after the
normal title/Hero/Warrior/Continue path. One attempted target
at (480,302) is correctly rejected by screenshot region
comparison (no touch); it is not counted as gameplay.
Actual pre-HOME moves:
- (512,270) T+346.522 → `scene-06.png` T+350.616, stairs/room
  shift left 32 px.
- (480,238) T+362.772 → `scene-07.png` T+366.882, stairs/room
  shift down 32 px.

Same PID 1193, predeclared HOME heartbeat 30 T+408.788,
RC0, hold 30 guest seconds, raw wm_on_paused_called at
01:21:47.575 and wm_on_stop_called at 01:21:48.655.
HOT start T+450.137, **WaitTime 1891 ms**, RC0 T+452.332;
new wm_on_resume_called at 01:22:27.863, scheduled COMPLETE
T+466.574. Strict lifecycle parser: all four gates true.
Reviewed pre-HOME, actual launcher HOME and `scene-08.png`
show the same first-floor position immediately back in game.

Crucial post-HOT real canvas actions:

| Actual touch | T+ sent | Next reviewed PNG / T+ | Map evidence |
|---|---:|---|---|
| (448,270) | 501.733 | scene-09 / 505.825 | stairs/guidebook right 32 px |
| (512,270) | 517.984 | scene-10 / 522.075 | stairs/guidebook left 32 px |
| (480,302) | 532.426 | scene-11 / 536.524 | stairs/guidebook up 32 px |

These observations bound the response by the next screenshots
(4.092/4.091/4.098 s), not an exact measured input latency.
No delayed touch is counted. No additional input for >100 s
after the last move: reviewed undimmed same floor
`scene-12.png` T+658.970, end T+675.102, clean operator finish.
App leader samples after HOT through end are epoll 319 or
Ready, not the persistent earlier 422 signature. No matching
ANR, Input dispatch timeout, fatal exception, SIGILL, or
WebGPU validation error in the console. Runner exit 0,
ADMISSION_ONLY, operator_finished=true; external visual
and lifecycle gate **PASS**. No claim that all SPD gameplay
or all devices are certified.

The shortened one-second SurfaceFlinger window has 20 unique
in-window actual timestamps, no strict-parser fault, and
`MEASURED_PARTIAL_PROTOCOL` (not standard Q03). This is a
software presentation timeline diagnostic. Actual physical
per-app presentation timestamps/FPS remain **UNAVAILABLE / N/A**,
as in the project Q03 boundary; neither those numbers nor
poll frequency/canvas submissions are substituted for FPS.

The controlled replacement of cooperative scheduling alone
resolves both previously repeated I03 failures. STK is the
direct unlocker-barging case, independently reproduced in
the real AArch64 test; SPD has a distinct direct HWUI condition
dependency and repeatedly completing RenderThread contention.
The same scheduling change restores the latter's progress;
the exact downstream owner of its mutex-like word is still
unidentified. No claim that the two games use the same lock.

## P03 regression

Both serial trials use the established original signed frame
producer APK, fixed lifecycle image, exact clean candidate and
unmodified producer runner. First `p03-fixed/`: guest complete,
strictly consecutive/monotonic 60+1+60, actual canvas touch
with no guest-control fallback, HOME/HOT all pass. The phase1
PNG actually has the correct beige rectangle and six-square
barcode, but its rendered view is at (351,206) while the latest
APP TOUCH_TARGET and input diagnostics reported (351,184).
The raw guest layout events alternate between those positions;
the 22 px transient inset change invalidates the captured
barcode sample location. Independent visual review does not
override the mechanical gate: 2/3 pixel QA, exit 1
BLOCKED_OR_FAILED. Touch and phase3 are exact PASS.
Keep all first-attempt evidence, no change to QA thresholds,
capture code or fixture.

Fresh `p03-fixed-retry/`: original runner exit 0,
`PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`.
Exactly 60+1+60 strictly monotonic consecutive producer
frames, guest complete, actual HOME and HOT, real canvas
touch delivered, guest fallback false. All three actual
960×540 PNGs were opened and reviewed: upright beige, violet,
dark green and appropriate barcodes. All **3/3** exact center
and barcode gates pass (RGB 255/220/180, 89/100/194, 21/38/30).
Independent `check-p03-evidence.py` audit returns
PASS_EVIDENCE_GATES, including fixed APK SHA, exact geometry,
PNG digests, lifecycle and touch. The 488/488 whole-display
queue submitted/completed count is explicitly **not FPS**.

## Regression suites and artifact discipline

The host regression runs use an isolated SDK clone matching
the pinned SDK and fresh external source/build directories.
Managed baseline and candidate test builds reuse the previously
verified joint unchanged CPU archive/library, not a stale Core
assembly. A separate fresh native CMake build tests the
unchanged AArch64/JIT sources. The candidate source diff used
for publish has SHA-256
`e2b856ea767270616c70ad0c6751ca3825b19dd62b5d4aca0ebcdee0be5e2b1d`.
The independent diagnostic sources, Wasm, build logs, APK
overlays, guest state and raw evidence stay external.

| Suite | Candidate / same unchanged test sources |
|---|---:|
| Fiberish.SilkFS.Tests | 14 PASS |
| Fiberish.Tests | 2669 PASS, 1 existing native image restart skip |
| Fiberish.X86.Tests | 3277 PASS |
| Podish.PerfTools.Tests | 32 PASS |
| Podish.Pulse.Tests | 53 PASS |
| Podish.Wayland.Tests | 53 PASS |
| Browser ES3 wire runner | 19 checks, exit 0 |
| Python GLES | 19 PASS |
| Python Android | 26 PASS |
| Python Android games | 77 PASS |
| Python Vulkan | 2 PASS |
| Python graphics/bridge | 15 PASS |
| Python scripts/tests | 61 PASS |
| Python LTP host unit | 28 PASS (existing platform cache initialization) |
| Node frontend | 9 PASS |
| Node Browser touch queue | exit 0 |
| Swift generated device contract | exit 0 |
| Fresh Native AArch64/JIT CTest | 12/12 PASS |
| Clean candidate Browser publish | exit 0 |

Total managed test count 6098 PASS / 1 existing skip.
The initial baseline count was 6094 plus that skip; the four
new focused scheduler/futex cases give exactly the increment.
Existing timeout/signal, first-wakeup, old-timer/reentry,
thread retirement, ptrace, scheduler invariants, device and
graphics tests are included. The LTP runner preinitializes
stdlib platform.platform() before discovery, as in the prior
joint verification; no LTP assertion or source is modified.
Standalone CPU CTest uses AArch64 guest, JIT on, 3m preset,
host clang, clean CMake/Ninja external build, including
native instruction, MMU, atomics, JIT and hardware differential
tests. Candidate .NET logs/exit markers: `candidate-dotnet/`;
baseline `final-dotnet/`, Python/Node suites
`final-unit/` and final repeat `candidate-unit/`, native `native-{config,build,ctest}.{log,exit}`.
All external source and log directories are new; old evidence
was not used as a writable work area. Fixed image manifest
and all three rootfs layer sizes/digests were checked
(`image-layer-verify.log`). No additional Godot/Unciv run is
claimed in this scoped input repair; P03 and both real games
are the direct runtime regression gates.

### Final bounded STK repeat

To distinguish the successful input gate from the long trial's
review-window expiry, a further fresh isolated serial
`stk-fixed-short/` run uses the exact same candidate and
unmodified original runner. Same normal controls screen,
one Apply at T+302.949; actual bright next privacy question
T+307.094 (≤4.145 s screenshot observation bound).
Actual No at T+319.280 yields the tutorial question; No at
T+333.596 yields the actual main menu T+337.735.
Three reviewed actual touches, no ANR, fatal exception,
SIGILL or WebGPU validation error up to the bounded
operator finish (T+355.902), **runner exit 0**,
ADMISSION_ONLY/operator_finished=true. This short independent
repeat does not retest the separate 3D race barrier; the
long preceding trial is the >100 s input-stability and
race-UI evidence.

## Disposition and remaining limits

- **Core I03 reproduced and repaired for both tested 960×540
  games.** The cooperative positive-wake scheduling defect
  has independent RED/GREEN real guest tests; the clean
  runtime restores repeated real STK menu input and SPD
  lifecycle/movement where the original joint runtime
  twice ANRed for each game. No game-specific production
  path or fake input completion is involved.
- **STK actual race 3D visual/sustained steering gate remains
  BLOCKED.** Running race HUD, responsive pause/options/
  resume/exit and repeated menu actions are verified, but
  the newly reached 3D rendering path exposes WebGPU sample
  type/shader validation failures; no graphics, ISA, WebView,
  security policy or capability change is made here.
- **SPD tested gameplay/reentry PASS**, P03 strict 3/3 PASS
  on unchanged runner retry (first mechanical failure retained).
- **Q03 physical per-app display timing / FPS N/A**. A short
  software timeline is not the standard full timing protocol
  nor physical presentation evidence.

All operator evidence JSON files retain actual 960×540 PNG
digests, times, reviewed observations and action order.
The final input digest verification again matches the pinned
originals (`input-final-verify.log`). Raw host/build logs are
external; only the scoped source/test and this report are
committed. Guest-facing logs, diagnostic chunks and staged
diff are checked for host identity/path leakage separately.

Final staged diff and 48 guest-facing evidence files/chunk
streams: `CLEAN_NO_HOST_INFO` (`final-host-info.log`, exit 0).
`git diff --cached --check` passes. No compiled artifact,
guest data, or binary is staged.
