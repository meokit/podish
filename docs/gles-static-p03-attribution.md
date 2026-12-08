# Round 19 P03 default Worker attribution

The actual linked Guest wire/lifecycle qualification in Round 19 remains
valid, but is not production admission. The shared resumable marshalling
commit `ce8bdf7d` had two strict default Worker P03 non-PASS trials;
`abe37992` was therefore not merged. This follow-up makes no production
code, fixture, capture gate, input gate or auditor change. It performs
one finite baseline control and observes the original candidate failures.

## Controlled input

The control uses the frozen Round 18 `default-finalsite`, which had the
final host JS of `6fb9d41b` (the last commit itself changes only the
documentation ledger). All 24 common uncompressed non-framework
published files, including the page/bundles and the Worker/display/
GLES modules, are byte-identical to the Round 19 stage-1 refactor
publish. No such file exists in only one of those sites. This is a
closer control than merely quoting the historical Round 18 P03 PASS:
that earlier P03 used the pre-no-rebind-tightening unused static helper.
The new control uses the final source-identical public JS as the two
frozen candidate trials.

| Frozen input | SHA-256 / value |
| --- | --- |
| Signed probe APK | `1ddf3c41446406d0f2875d0fe383b7b01db4aee4a15be43a667ff1415835681e` |
| Fixed base image manifest | `c50eafcdb276bde91d7f933a9757f7a0638514cb95ed95845298aa0c98591d36` |
| Guest runner script | `5a3c79f3fe3e7bebd40895acbb9d7d6c948399765c9108e0cce1e0612e623a75` |
| ANGLE 0045 module | `e2a18cc2bdd0478693dd003337fb64a64f42d3ed7b8728bad6f87fd1f19de7e6` |
| Native Podish Wasm | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |
| Final raw display JS before instrumentation | `fefff4fd8492bc9d843584ade91e5489241011ebd9f666e8d2c727f84c6de312` |
| Baseline managed Browser Wasm | `b73813a849f7228e3db9a7d070a5592e9e8ba70744f0d10a7b8553274ebf956c` |
| Candidate stage-1 managed Browser Wasm | `448c7c70d3eb2ce340a60ef34a504ae527ce00fbd064f4d1585415b95f86ff3a` |
| Original strict auditor | `ba09cd331f3b3da4946ab791b5f755b569076ee0900563a994b20a32ce3bd3e3` |
| Browser/runtime selection | Chrome 158.0.8127.108, `rawwasm=1&angleWebGpu=1` |

The managed source change between baseline and stage-1 candidate is
exclusively `BrowserAngleGles.cs`. The unchanged P03 runner, guest
script and browser launch hook are not patched for this control.
The old APK, image, module, prior publishes and all prior logs,
screenshots, summaries and audit results are read-only.

## Concrete failure attribution from frozen candidate evidence

### Candidate first trial: no actual host click was sent

The strict runner's real-input hook consumes only a complete
`GAME_ADMISSION TOUCH_BEGIN <x> <y>` Guest marker. The original raw
console contains the following **two separate kmsg records**, both at
T+224.931:

```
GAME_ADMISSION TOUCH_BEG
IN 479 280
```

Neither is the required marker. The frozen config has **no** `touch`
record. Thus this is not evidence of a real browser pointer being sent
and then lost by input dispatch; the hook did not send one. The
explicitly labeled Guest input control was subsequently delivered
normally. This does not satisfy the original real-canvas gate.

The phase-1 snapshot also had stale geometry:

| Host time | Actual original evidence |
| --- | --- |
| T+208.412 | Last stage-snapshot TARGET: view (351,206,257,193) |
| T+208.480 | Phase-1 APP_LOG_END |
| T+210.129 | Live tagged TARGET changed to (351,184,257,193) |
| T+212.883 | CAPTURE_REQUEST=phase1 |
| T+214.557 | Actual phase-1 canvas captured |

The original gate samples at the stage-snapshot y=206 and finds the
correct center (255,220,180) but all-black barcode samples. In a
separate **forensic-only** observation of the same frozen screenshot,
sampling the *already logged* later y=184, without searching pixels for
a target, finds the expected center and barcode bits for frame 60
(0,0,255,255,255,255). This explains the image discrepancy; it is not a
replacement capture, geometry qualification or retrospective P03 PASS.

### Candidate bounded retry: real click sent and delivered, stage framing lost

The frozen config records a real canvas click at (479,280), the actual
tagged app reports TOUCH_DOWN/UP at (128,96) and PHASE_READY phase=2,
and the Guest emits TOUCH_CANVAS_DELIVERED. The later touch-stage
snapshot is not parsed because both framing markers are split into
separate kmsg records:

```
# T+237.222
GAME_ADMISSION APP_LOG_B
EGIN=touch
# T+237.514
GAME_ADMISSION APP_LOG_E
ND=touch
```

There is no `touch-app.log` in the frozen evidence directory. An
intact raw TARGET inside those records reports (351,184,257,193) at
T+237.496, but the original stage parser cannot admit it. Thus the
strict touch geometry/pixel audit is correctly unavailable. A
forensic-only sample at that raw recorded geometry in the frozen
touch screenshot finds the expected center (89,100,194) and barcode
(255,0,0,0,0,0). It does not change the missing strict stage framing or
the official non-PASS.

### Why this can happen without a GLES semantic failure

`Inode.WriteVViaHostBuffer` in `Fiberish.Core/VFS/Structs.cs`
divides normal Guest I/O into checked page-bounded chunks and invokes
`WriteFromHost` per chunk. `GuestKmsgInode.WriteFromHost` relays each
nonempty buffer as a distinct log message, stripping terminal newline
characters. That mechanism is present unchanged at baseline and
candidate. The adjacent fragments with the same logger timestamp
are consistent with this chunking mechanism; no Guest address trace
was collected to prove the particular page boundary. The strict
parser intentionally does not infer missing fragments. Separately,
the ordinary Activity emits TARGET on actual layout change, and
its stage snapshot can be earlier than a subsequent layout update
before the held-frame screenshot. None of these findings requires
a fabricated pixel/readback or a failed actual graphics operation.

These facts explain the **immediate causes of the observed gate
failures**. They do not prove that the shared dispatcher has no impact
on timing. Moving stack wire/argument storage to managed arrays and
introducing synchronous-completing ValueTask state machines changes
allocation and execution costs, even when calls do not suspend.
The candidate also changed image-retention and cleanup ordering.
That normally preserves Worker submission ordering, but the extra
managed work could affect when an ordinary layout change, log write,
capture or input occurs. The original two runs both showed multiple
layout changes; the historical Round 18 PASS showed fewer. A small
number of live system trials cannot establish a causal timing
distribution or rule out a regression.

## Same-condition baseline control result

The single new baseline control is **non-PASS** (runner exit 1,
unchanged auditor exit 1). It uses the exact final public JS listed
above and reproduces the very same marker fragmentation as the first
candidate. At T+217.943 the original console records:

```
GAME_ADMISSION TOUCH_BEG
IN 479 280
```

There is again no accepted `config.touch` record. The host never sent
the real click. At T+244.527 the Guest emits
TOUCH_CANVAS_UNDELIVERED; its after-canvas diagnostics show the focused,
responsive probe Activity, a correct current SurfaceView frame
(351,184)-(608,377), and "TouchStates: <no displays touched>". The
unchanged Guest control subsequently refuses to act, emitting
`BLOCKED CONTROL_TARGET_CHANGED` at T+247.645, and DONE at T+247.925.
That guard tests whether the finite logcat's latest TARGET still
matches the earlier target; the actual value returned by that command
is not logged, so this does **not** establish a real layout movement.
The control did not send another touch or proceed to the later stages.

The surviving phase-1 screenshot passes the **original** strict
960×540 geometry, center and all six barcode checks. The phase-1
producer emits 60 consecutive monotonic readbacks and the surface
history has 60/60 desired/actual/ready rows. Whole-display submissions
and completions are 190/190 (not app FPS). The producer counts for
phases 2 and 3 are zero; no touch, HOME or phase-3 screenshot/lifecycle
claim is possible for this baseline run.

| Run | Producer phase 1/2/3 | Phase 1 strict pixels | Real canvas | Touch strict pixels | Phase 3 strict pixels | P03 |
| --- | --- | --- | --- | --- | --- | --- |
| Historical Round 18 (earlier unused helper) | 60/1/60 | PASS | Delivered | PASS | PASS | PASS |
| Stage-1 candidate first, frozen | 60/1/60 | Barcode failed (stale stage geometry) | No host click: split marker | PASS via separately labeled Guest control | PASS | FAIL |
| Stage-1 candidate retry, frozen | 60/1/60 | PASS | Delivered | Geometry unavailable (split stage framing) | PASS | FAIL |
| Same-condition final Round 18 baseline control | 60/0/0 | PASS | No host click: same split marker | Not reached; CONTROL_TARGET_CHANGED | Not reached | FAIL |

This is direct counterevidence to attributing the missing real host
click uniquely to `ce8bdf7d`: the unchanged baseline reproduces the
same failure under the same runner. It does not demonstrate equivalence
of the shared dispatcher; the candidate's repeated layout changes and
timing costs remain unqualified. There is no third candidate trial,
no retry of this new baseline, and no combined or re-scored PASS.

## Minimal production isolation recommendation

Do not merge the shared async dispatcher into the default build on
the strength of these trials. The smallest immediate isolation is to
keep both Round 19 commits and their linked artifacts on the
experimental branch; normal production remains the exact Round 18
Worker source. No further one-copy work is part of this attribution.

If the opt-in experiment is to live on the main branch, use the
existing **build-time** `PodishAngleStaticExports=true` selection,
not merely a runtime boolean inside the common dispatcher:

1. Restore the production synchronous `BrowserAngleGles.cs` from
   baseline verbatim, including stack wire/argument storage and its
   current Worker/0045 path. Move the qualified resumable dispatcher
   into a separate experimental source file. Select exactly one
   implementation at compile time; do not add awaits or heap arrays
   to every normal ioctl. The generated GLES ABI and manifest remain
   shared and unchanged.
2. Restrict the experimental character-device registration, static
   display/fence transport, checked access guards and cooperative
   scheduler configuration/drain to that explicit build property.
   For the ordinary build, compile the original Browser registration,
   display probe/fence completion, GuestMemory and scheduler/run
   selection. Use build-specific object directories or clean builds
   to prevent mixing managed/native artifacts.
3. Keep the original production `podish-worker.mjs` and UI Worker
   selection unchanged. Include the static entry/dispatch and linked
   WebGPU Promise retirement only in the experimental publish. A
   normal publish does not need to load or initialize the linked
   actor. Explicit experimental selection still fails closed if the
   linked exports are unavailable.
4. Qualify this isolation by comparing the ordinary compiled path
   with baseline (source/IL equivalence and same-path deterministic
   build artifacts, not just a matching native Wasm); verify the
   published default JS and native SHA, actual default wire and
   the unchanged P03 gate. In the separate static build, repeat the
   real Guest wire, independent sessions, error/stop/drain and large
   texture/ASTC regressions. Keep probes and artifacts serial and
   separate. No claim of one-copy until its own lifetime qualification.

The alternate dispatcher is an intentionally bounded experimental
duplication, preferable to silently changing the verified production
hot path during the experiment. If a later shared design is desired,
measure and qualify it independently before replacing the synchronous
production implementation. The existing kmsg record-framing and
capture-time geometry observability issues may warrant a separate
maintenance investigation with independent regression fixtures; they
were not modified or used to relax this gate.

## Evidence and limits

The new evidence directory is
`podish-round19-p03-attribution.DMIE9B`, containing the exact
baseline run, original runner/auditor exits and raw logs, input
byte-comparison JSON and separate forensic pixel samples.
Previous evidence directories and the official summaries are
unchanged. No production source, binary, APK/image, test script
or scheduler policy was modified. No Native or static real system
was run in this attribution; the already recorded Round 19
qualification and historical P02 non-PASS remain as reported.
