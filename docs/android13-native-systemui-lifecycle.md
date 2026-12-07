# Native Android 13 SystemUI lifecycle (P02)

Status: **open — diagnosed framework/fixture mismatch; source-built
framework deployment and passing end-to-end gates not yet established.**
This is the ordinary GLES Activity lifecycle, not direct Vulkan game
admission. See [P02](android13-game-compatibility-followup.md) and the
[previous LMKD analysis](browser-android-final-boot.md).

## Original Native evidence

Read-only analysis of the existing
`/private/tmp/podish-game-hwui-debug.qswy0C/frame-lifecycle-*/` trials.
The following line numbers are in each trial's
`trial/android-trial/output/logcat.txt`.

| Trial | First SystemUI ANR | Explicit kill | Zygote exit | Binder death / keyguard | Probe readbacks |
|---|---|---|---|---|---|
| ANGLE | 20173: PID 388, executing KeyguardService | 22337: user request after error | 22375: signal 9 | 22407–22411 binder death, 22607 keyguard shown, 22619 sleep pause | 4+0+0 |
| Zink awake | 21803: PID 390, executing SystemUIService | 24017: user request after error | 24053: signal 9 | 24063–24067 binder death, 24094 sleep pause | 3+0+0 |
| Zink | 32288: PID 390, executing SystemUIAuxiliaryDumpService | 51199: user request after error | 51284: signal 9 | 51289–51293 binder death, 51519 keyguard shown, 51526 sleep pause | 60+1+0 |

The reported kill reason is the framework's own label; it is not evidence
that an operator personally pressed a dialog. The immediate reason for
binder death is a framework-requested SIGKILL following service ANR,
not an LMKD kill, GPU host crash, or first-frame failure. The disconnection
then causes the normal keyguard/sleep behavior. Zink's earlier successful
60+1 frame run also suffered the same ANR before failing reentry.

All three Native trials have the same effective disabled LMKD init stanza
and an uncorrected framework path. The stock AOSP r83
`ProcessList.writeLmkd` waits for three 1000 ms reconnect intervals when
the absent daemon cannot connect. The measured warnings match:

| Trial | Failed reconnect messages | SLOW OOM ADJ samples | Range (ms) | Sum (ms, not exclusive elapsed time) |
|---|---:|---:|---:|---:|
| ANGLE | 8274 | 65 | 3000–3034 | 195193 |
| Zink awake | 9162 | 66 | 3001–3012 | 198172 |
| Zink | 23148 | 108 | 3000–3051 | 324385 |

System server records actual AMS lock contention from
`OomAdjuster.updateOomAdjLocked` (ANGLE e.g. 5291, 5377, 8476)
and, at the SystemUI ANR, multiple binder calls blocked for 6–12 s
(20173–20184: registerReceiverWithFeature, getContentProviderImpl,
publishService, broadcastIntentWithFeature). This is concrete evidence
of the LMKD / framework contract mismatch starving ordinary framework
service progress. The exact blocked SystemUI main-thread stack was not
retained by the old runners; debuggerd logs missing procfs wchan entries.
Therefore this establishes the kill mechanism and a measured common
ANR contributor, not exclusive attribution of every ANR to LMKD.

The old trials use 1536 MiB guest memory with a separate overlay-tmpfs
context, not Browser's storage model. Allocation errors for unrelated
stock gralloc usages, unrelated fatal guest events and retry noise are
present; none is evidence of an OOM kill of the identified SystemUI PIDs.
Browser logs also contain the LMKD retry / slow-OOM-adjustment pattern,
but its separate focus and lifecycle gates must be evaluated independently.

## Correct deployment boundary

The existing [pinned framework source patch](../android/patches/frameworks/base/0003-skip-unavailable-lmkd-on-podish.patch)
returns failure without waiting when the daemon is intentionally absent
in Podish. It preserves stock behavior and does not fabricate LMKD replies.
This is the counterpart of the existing init-side policy. It has not
been deployed in a verified source-built fixture. The provided legacy
Native fixture additionally mounts a separate `services.odex` on top
of the stock preopt path; its SHA256
`49fc6cd04a42df88160ac1fe9ed8cdc7104335f6a73ee008967b76f25a9e865e`
differs from the OCI base's
`12f7dc6cb8c30f2dc424b7a073da6c03ae6c28201dd0b64042bf6eca0760e2d4`.
Neither the unverified ODEX nor a fake LMKD endpoint is an acceptable
remedy. No global power/security settings or frozen Vulkan paths change.

Once a trusted pinned x86-64 Linux Android builder is available, use
[the framework build helper](../android/README.md#smaller-framework-only-diagnostic-build).
The Native lifecycle runner now accepts the resulting
`framework-overlay.tar` plus its trusted manifest SHA256:

```sh
python3 tests/gles/run-android-frame-lifecycle.py --backend native-angle \
    --framework-overlay "$built/framework-overlay.tar" \
    --framework-overlay-sha256 "$trusted_sha256" \
    --out "$fresh_artifacts/angle" ... # ordinary required fixture/CLI/backend arguments
```

Use the same options for a separate Native Zink trial. The helper checks
the explicit digest, dex-containing JAR, and five preopt/profile
whiteouts, appends the layer only to the cloned image, and does not
mount the stale services.odex. Digest integrity alone is not source
provenance; the operator must obtain the hash and artifact from the
reviewed source build. Matching boot classpath and dependencies still
requires a real boot test.

The runner also now requires positive continuity of the actual SystemUI
PID at boot, all four stage checkpoints and final, live logcat service
observations, a single matching process start, and no observed actual
SystemUI ANR, death, kill, crash or binder-death event. Bounded copies of
up to five guest ANR files are attempted at normal exit or guest failure.
Missing evidence is not health PASS. This instrumentation does not
change the guest's policy, application or renderer.

The local host is Darwin ARM64. The existing AOSP helper rejects it,
and the local inventory found no synced Soong source tree or trusted
framework-overlay.tar. The [previous remote preflight](browser-android-remote-framework-preflight.md)
also found no suitable build host. A new source-built artifact is
required before claiming that the measured LMKD waits and subsequent
SystemUI ANRs have been eliminated.

## New diagnostic evidence

A fresh CLI publish from this worktree's tracked source snapshot used
the 3m AArch64 preset and native exact JIT; no old CLI binaries were
reused. In the first fresh ANGLE diagnostic, the probe completed the
initial 60 frames, actual touch frame, phase1/touch host pixel and
barcode checks, HOME pause/stop, then the Activity was destroyed and
created again (a second sequence 1–60, **not** phase3). Resume wake
failed. This trial additionally established a real Java lock snapshot.

Artifact:
`/private/tmp/podish-p0-native.uBOjOb/angle/trial/android-trial/output/anr/anr_2026-12-06-17-13-56-130`.
The corresponding logcat at line 34006 identifies PID 392's
SystemUIAuxiliaryDumpService ANR; 38186 is its explicit framework kill.

* At trace lines 284–310, SystemUI's main thread is in synchronous
  `BinderProxy.transactNative` for
  `IContentService.registerContentObserver`, during QS tile startup.
* At 2107–2126, the system_server main thread is blocked in
  `ActivityManagerService.getUidState`, attempting the process lock
  held by Java thread 10.
* At 2230–2255, the actual lock owner `binder:201_1` is timed-waiting
  in `LmkdConnection.waitForConnection -> ProcessList.writeLmkd ->
  setOomAdj -> OomAdjuster.applyOomAdjLSP`, on the
  `ActiveServices.serviceDoneExecuting` path. It holds both
  `ActivityManagerProcLock` and `ActivityManagerService` monitors.
  Numerous other threads in this same trace wait for these monitors.

This is direct evidence, not just a timing correlation, of framework
service execution being serialized behind the unavailable LMKD
connection. It identifies the concrete lock-stall defect to fix with
the existing pinned source patch. Without an actual corrected framework
build, we cannot establish that no additional independent stalls remain.
The diagnostic uses the existing stock-derived image and is not a
post-fix pass. Its initial pidof-only checkpoint could not discover
SystemUI; the final runner uses exact ps and real ActivityManager
ProcessRecord evidence instead.

The independent fresh Zink trial on the same publish confirms the same
specific lock-stall mechanism, not merely the same event sequence.
Its first SystemUI ANR (logcat 18929, PID 389) and explicit kill
(21525) occurred during service startup. The trace
`/private/tmp/podish-p0-native.uBOjOb/zink/trial/android-trial/output/anr/anr_2026-12-06-17-17-03-187`
records:

* Lines 311–343: SystemUI main is synchronously calling
  `IActivityManager.registerReceiverWithFeature` from
  `SystemUIService.onCreate`.
* Lines 2798–2802, 4586–4590 and 4627–4631: actual server handler
  threads in `ActivityManagerService.registerReceiverWithFeature`
  are blocked on the AMS monitor owned by thread 112.
* Lines 4503–4530: that owner, `binder:201_4`, is waiting on LMKD in
  the same `writeLmkd -> setOomAdj -> OomAdjuster` path, within
  `publishService -> serviceDoneExecutingLocked`, with both AMS and
  process monitors held.
* A second SystemUI process, PID 1458, suffers another service ANR
  (logcat 55403), with explicit kill (57254); its retained trace
  `anr_2026-12-06-17-19-37-989` also has a lock owner waiting on LMKD.

Zink reported 60+1+0 actual readbacks, real touch delivery, PASS for
the phase1 and touch screenshots (both center and barcode), and
`BLOCKED PAUSE` / `SYSTEMUI_HEALTH`, no COMPLETE. Both SystemUI
checkpoint evidence and the raw process death events fail the new
health gate. No CLI host runtime exit was observed before cleanup.
The two Native GPU backends thus have direct independent evidence
of one common unavailable-LMKD framework lock stall, rather than two
distinct rendering failures.

## Validation archive

External root: `/private/tmp/podish-p0-native.uBOjOb/`.
The CLI/native build is under `cli/`, with `publish.log`,
`cli-sha256.txt` and `base-commit.txt`. All new runs use that publish,
not the old `cli-statfs-capacity`. The actual commands are retained in
`run-native-gates.sh` and `run-angle-final.sh` with shell execution logs.
No framework overlay was supplied to these trials (config.json records
null), so they are diagnostic baseline runs, **not** patched framework
acceptance.

| Run | Summary | Verified frames phase1/2/3 | Stage1 + touch screenshots | HOME / reentry | Complete / SystemUI |
|---|---|---|---|---|---|
| angle | exit 1, RESUME_WAKE | 120/1/0 (two separate phase1 sequences) | both PASS | pause/stop, Activity re-created, not phase3 | false / fail |
| zink | exit 1, PAUSE | 60/1/0 | both PASS | expected pause/stop not observed | false / fail |
| angle-final | exit 1, RESUME_FRAMES | 60/1/0 | both PASS | phase2 pause/stop and phase3 resume, then sleep pause without phase3 frames | false / fail |

No third-stage screenshot pixel/barcode PASS, Back/Destroy phase3 or
COMPLETE was obtained; the successful screenshots are real window
captures, not fabricated pixels. All three CLI processes were alive
until normal runner cleanup. The final ANGLE rerun observed another
SystemUIAuxiliaryDumpService ANR (logcat 35236) and explicit kill
(43271); the subsequent sleep pause (48141) again blocked phase3. The
latest observer additionally recognizes the pinned AOSP persistent
`*PERS*` ProcessRecord format (along with `*APP*`), retains the actual
fallback dump and rejects ambiguous multiple PIDs; that last
observer-only refinement is unit-tested, not a further Android trial.
All prior raw failure events remain independent of PID discovery.

Local regression results (separate from the Android trials):

* `tests/android/test_framework_overlay.py`: 2/2 PASS, synthetic
  packaging and stale ODEX mount exclusion; not a real framework build.
* `tests/gles` Python discovery: 11/11 PASS; `tests/android/games`:
  28/28 PASS.
* `Podish.Wayland.Tests`: 49/49 PASS.
* Native CTest: `aarch64_builder_semantics`, `aarch64_instructions`,
  `aarch64_mmu`: 3/3 PASS.
* Filtered `Fiberish.Tests` covering binder, procfs, timer and task/signal
  classes: 13 tests reported passed before the test host unexpectedly
  crashed (host SIGSEGV, test run aborted, exit 1). This is a failed/incomplete
  test gate, not a pass. No crash reproduction was attempted. This
  ordinary unit test invocation did not run the frozen Godot Vulkan path.

The actual test command scripts and raw test logs are retained in the
same external artifact root. Offline reanalysis with the final health
parser preserves all three real negative health results
(`final-parser-health-reanalysis.json`).

**Remaining gate:** obtain the pinned real source-built framework
artifact, verify its build manifest and digest, boot a fresh disposable
clone without the stale preopt mount, confirm the LMKD retry/OOM wait
stalls disappear, and independently pass the full lifecycle and healthy
SystemUI gate on ANGLE and Zink. No source-built fix or full gate pass
is claimed here.

## Architecture decision and build handoff

The product decision is **LMKD disabled on Podish guests**. Do not start
`/system/bin/lmkd`, implement PSI/memcg/cgroup pressure interfaces for it,
create a synthetic LMKD socket, or patch an existing ODEX binary. The
normal Android process lifecycle, explicit process killing and keyguard
behavior are not disabled by this decision. This is not a claim of full
Android low-memory reclamation behavior; the existing emulator memory
budget remains a separate contract.

The two existing source patches are consistent:

* `system/core/0006-skip-lmkd-on-podish.patch` rejects the LMKD
  service in `Service::Start` when `ro.boot.podish` is set, before
  invoking service startup or its reboot-on-failure scope. It omits
  Podish-side LMKD registration and unregistration while keeping the
  actual POSIX service process-group kill path. The non-Podish branch
  retains its original registration and unregistration behavior.
* `frameworks/base/0003-skip-unavailable-lmkd-on-podish.patch`
  rejects `writeLmkd` before any connection, wait, exchange or send
  of a reconnect message; the reconnect handler also short-circuits.
  The relevant OOM-target, priority, removal and kill-count paths
  all use `writeLmkd`. In particular, the existing kill-count
  fallback is null (unavailable), not a fabricated count, and
  `KILL_PROCESS_GROUP_MSG` still executes independently.
  Non-Podish keeps the original 3000 ms wait and 1000 ms retry policy.

Fresh static validation used only a new scratch directory:
`/private/tmp/podish-p02-lmkd-contract.YhWfm9/`. The framework patch
applied forward and reverse-checked against the previously retrieved
pinned framework source (`5c8d1d9774e465bb40d45096b2bc5eba77b261d6`);
the init patch reverse-checked and re-applied against the previous
patched core-series source snapshot. No external checkout was changed.
An isolated Java 17 harness verified that its two tested method bodies
and profile constants exactly matched the freshly patched
`ProcessList.java`: in the Podish profile, no reconnect, wait, exchange
or message scheduling occurs, and actual process-group control remains
reachable; the non-Podish profile retains its normal branches. Both
profiles passed. These are mocked method-level checks, not a guest
daemon, an AOSP build, or runtime proof. The scratch source and output
hashes are in `source-sha256.txt` and results in `jvm-unit-check.log`.

The next build is centralized with the owner in an approved external
Linux x86-64 Docker AOSP build environment; this worktree does not
launch it. Use the pinned ReDroid/AOSP source and entire Podish patch
series described in [android/README.md](../android/README.md). Before
building, reverse-check both LMKD patches on the patched source; the
module helper now enforces both checks and writes
`source-provenance.txt`.

| Required output | Purpose / deployment |
|---|---|
| `system/framework/services.jar` from `m WITH_DEXPREOPT=false services` | Required for P02/P01 on the existing disposable fixture; real executable DEX must be present. |
| `framework-overlay.tar` from the same helper | Contains the JAR and all five stale preopt/profile whiteouts. Native removes the separate legacy services.odex mount; Browser appends to a fresh image. |
| `build.log`, `source-provenance.txt`, `sha256.txt` | Required artifact/source provenance. Retain with the exact pinned build outputs and build container identity. |
| Patched init second-stage binary (`/system/bin/init`) and matching source-built system/vendor image | For native/product-image consistency and a full source-image acceptance run. Existing diagnostic fixtures already intentionally disable LMKD; separately verify the actual deployed init if claiming the full source-image policy. |

If using the module-only artifact fails due to stock boot classpath,
dexpreopt or dependencies, build and test the full matching source image
rather than transplanting individual preoptimized binaries. After real
deployment, verify the daemon remains absent, no LMKD reconnect/wait
storm recurs, SystemUI remains healthy and both independent Native
60+1+60 lifecycle gates pass. Do not credit these future tests until
performed.
