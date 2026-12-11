# Native Android 13 SystemUI lifecycle (P02)

Status: **Stage 2 full source-image P02 Native lifecycle and SystemUI
health gates passed on both ANGLE and Zink (2026-12-07).** The independent
external-storage check failed with an actual vold bind-mount error; S03
remains open. Browser P03 runtime acceptance is separate and not run here.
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
This is the counterpart of the existing init-side policy. At the time of
the original diagnostic it had not been deployed in a verified
source-built fixture. The provided legacy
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
and the original local inventory found no synced Soong source tree or
trusted framework-overlay.tar. The [previous remote preflight](browser-android-remote-framework-preflight.md)
also found no suitable build host. A new source-built artifact was
required before claiming that the measured LMKD waits and subsequent
SystemUI ANRs had been eliminated; see the Stage 1 acceptance below.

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

**Gate remaining at the end of the baseline diagnosis:** obtain the
pinned real source-built framework artifact, verify its build manifest and digest, boot a fresh disposable
clone without the stale preopt mount, confirm the LMKD retry/OOM wait
stalls disappear, and independently pass the full lifecycle and healthy
SystemUI gate on ANGLE and Zink. These baseline trials are not
source-built fix or full gate passes.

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

The subsequent build was centralized with the owner in an approved external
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

## Stage 1 source-built services acceptance (2026-12-07)

The unchanged Native lifecycle runner from Podish commit
`a8b96e7ad2f61a313d3a508665a51fe5f0cfc625` was run serially on two
independent disposable clones of the stock Native fixture. Both returned
exit 0 and `PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`.

### Provenance and deployment

* Source artifact root: `/private/tmp/podish-aosp-stage1.6sYJYV/`.
  The complete supplied SHA256 manifest verified (13/13 files), and the
  provenance patch hashes matched the current tracked framework and init
  patches. The saved reverse-check log verifies both patches on the build
  source.
* Product: `redroid_arm64_only-userdebug`, module `services`,
  `WITH_DEXPREOPT=false`; AOSP manifest
  `f5d5c1675fabbca4cebc0d1b618ff6f7b6f14025`, ReDroid patches
  `a5c70c0dd89c12b5027c902ab4182f31d38f3bb7`, frameworks/base
  `5c8d1d9774e465bb40d45096b2bc5eba77b261d6`, system/core
  `2af20c4b262bdc46ffb6afe60184319b41829e5e`.
* Overlay SHA256:
  `0077fa50bc76c2f3f618e44a1f033304e3f62fed69cddcef1b40a7dda4323ab6`.
  The six tar members are the dex-containing `system/framework/services.jar`
  plus all five documented whiteouts. Extracted JAR SHA256 matches the
  separate build output:
  `f27c98664eeff4f7f1b7d7435c43c918662670af7e5a4717ff09d25fc206be66`.
  Both cloned image manifests and the actual appended blobs matched the
  trusted overlay digest. Neither actual command mounts the stale
  services.odex or a conflicting JAR.
* The separate newly built init SHA256 is
  `3134606225a7526b3abd22c0398dfca7f0ea57e47c8b071088d1b86e96a26002`.
  **It was not deployed in this Stage 1 trial.** Both clones used the
  legacy fixture init (SHA256
  `f0e869be6dd3fdee9dea1c6fd784c8a5ed9dee79ff4b325095b868d3fb3be060`)
  and its existing disabled LMKD init stanza, read-only.
* Fresh `dotnet publish` of the current worktree, not a previous CLI:
  Release, AArch64-only, `AArch64Jit=ON`, 3m preset, LLVM 21.
  The SDK was copied into the new scratch root and CLI home/tmp isolated.
  Fresh `swiftc` window-finder; CLI DLL SHA256
  `8d66fe2fcfcf29912e366dd8716165e8e451040e31eb68974834df5afacd1f5e`.
  Both actual commands use exact JIT, 1536 MiB, overlay-tmpfs,
  540x320 desktop, the existing compositor and respective native backend.
  No guest policy, test gate or fixture source was modified.

### Independent lifecycle and health results

| Gate | Native ANGLE | Native Zink |
|---|---|---|
| Boot / install / start / resume command | PASS | PASS |
| Verified readbacks phase1 / touch / phase3 | 60 / 1 / 60 | 60 / 1 / 60 |
| Consecutive sequence, correct RGB, strictly monotonic readbacks (each phase) | PASS | PASS |
| Actual input tap (269,168), touch down/up (128,96 in view) | PASS | PASS |
| HOME pause and stop phase2; HOT task reentry, resume phase3 | PASS | PASS |
| phase1 / touch / phase3 host center RGB and six-bit barcode | PASS / PASS / PASS | PASS / PASS / PASS |
| Back / Destroy phase3 / COMPLETE | PASS | PASS |
| SystemUI checkpoint PID (boot / phase1 / touch / background / phase3 / final) | 393 / 393 / 393 / 393 / 393 / 393 | 393 / 393 / 393 / 393 / 393 / 393 |
| SystemUI process starts / failure events | 1 / 0 | 1 / 0 |
| Logcat service running at checkpoints | 6/6 | 6/6 |
| Retained ANR files | 0 | 0 |
| CLI exited prematurely | no | no |
| Runner exit / final verdict | 0 / PASS | 0 / PASS |

PID numbers are guest-local to each independent boot. The logs record
the same one actual SystemUI start per guest
(`am_proc_start`, SystemUI ImageWallpaper service) and no SystemUI ANR,
kill, death, crash, binder death or Keyguard service disconnect. Both
guest logcats have no `am_anr` event. Zink has two unrelated
`AppDeathRecipient.binderDied()` lock-contention log lines (11871–11872),
not a SystemUI death; the SystemUI PID and all health checkpoints remain
intact. Other guest services (e.g. KeyChain/AndroidKeyStore and Bluetooth)
still have unrelated failures. This is not an all-services health claim.

### LMKD and ART evidence

| Raw log / event | ANGLE count | Zink count |
|---|---:|---:|
| logcat records (including final partial line) | 29062 | 25497 |
| runner.log records | 53 | 53 |
| logcat `Failed to connect to lmkd` | 0 | 0 |
| runner.log `Failed to connect to lmkd` | 0 | 0 |
| logcat `SLOW OOM ADJ` | 0 | 0 |
| runner.log `SLOW OOM ADJ` | 0 | 0 |
| SystemUI-specific binderDied / Keyguard disconnect (logcat) | 0 / 0 | 0 / 0 |
| ART ClassLoaderContext classpath checksum mismatch (logcat) | 12 | 12 |

LMKD remains disabled: the identical read-only cloned `lmkd.rc` declares
`service lmkd /system/bin/lmkd` with `disabled`, and the complete debug
engine logs contain only the mount of this rc and init parsing it
(ANGLE lines 28/346, Zink 13/346). No LMKD daemon start, executable load,
or other LMKD mention was observed in either engine log, logcat or
runner.log. This is init/exec-log evidence, not an added live process
census. The old 3-second wait warnings and reconnect storm disappear
while the daemon remains unavailable.

The non-preoptimized JAR boots on the stock image, but ART reports
12 ClassLoaderContext checksum mismatches per guest (ANGLE logcat
768–779, Zink 765–776).
The found checksums 1753578690 and 2411242919 match the new JAR's
`classes.dex` and `classes2.dex` ZIP CRCs; stock preoptimized classloader
contexts expect 3679669420 and 1826157364. Both actual system_server
processes continue through service startup and boot, install the probe
and complete every gate. No VerifyError, NoSuchMethodError,
NoClassDefFoundError or fatal system-process exception was logged.
No workaround or transplant of stock preoptimized binaries was used.
The mismatch is a real warning, not a blocking boot incompatibility in
these tests. Stage 2 matching system/vendor image with the patched init
is **not required to pass this Stage 1 P02 diagnostic gate**, but remains
required for clean full source-image deployment/acceptance and verification
of the deployed init policy. Do not infer Browser P03, game admission,
continuous presented frame counts or performance from these results.

### Retained evidence

External root: `/private/tmp/podish-p02-verify.8pq2fV/`.
`build.sh`, `publish.log`, `build.exit`, `cli-sha256.txt`,
`base-commit.txt`, `run-native-gates.sh`, `run-commands.log`,
`angle.exit`, `zink.exit`, `stage1-hash-verification.log` and
`stage1-source-provenance.txt` record the actual build and commands.
`stage1-acceptance-audit.json` independently checks appended layer
hashes, log counts, screenshot hashes and original health summaries
without changing them. Within each `angle/` and `zink/` directory,
the original `summary.json`, `config.json`, `app-frame-readback.csv`,
`app-extracted.log`, screenshots, `boot.log` and
`trial/android-trial/{engine.log,output/runner.log,output/logcat.txt,output/anr/}`
are retained. Screenshot dimensions are 1080x704 and each of the three
required captures independently passes the runner's pixel and barcode QA.

| Artifact relative to external root | SHA256 |
|---|---|
| `angle/summary.json` | `d8f55f71996402f9e83b3303176592762216ad1d5e71f6860c4a7949cd99de74` |
| `angle/phase1.png` | `66269dce353c9bc143117e5aa2f7d76921a25d07d5507427faea00dfcf081c58` |
| `angle/touch.png` | `28fb2626cf9709dfa3555d3cc9590e8e344b4913754041c4d69380dde8b788dd` |
| `angle/phase3.png` | `91a215486f2a999e9069371aa03e6455219a411c29e3ac78a0a5f59b71f0d8d0` |
| `zink/summary.json` | `67f21be60fe74fe47473b2076d516a78174a709429244d30f8e3f35114a16e89` |
| `zink/phase1.png` | `407e70c38eb2e6b80123205d86aecef57ca53c28846183b42a77585e8e3072a9` |
| `zink/touch.png` | `4e9e248dddad73850ad7e0caad754a1d02b0c92001bc6f0aa23173d56c9f94cd` |
| `zink/phase3.png` | `63b35a03c123d57c2b2bafe42d3fb9a8520459452816397b5d4a97d6578ab89b` |
| `stage1-acceptance-audit.json` | `5e2600eb53aef55caa03e920cd6cf1189799a8df8fa201f6bceda8c1b6f8cb94` |

## Stage 2 complete source-image acceptance (2026-12-07)

### Source, build and static export

The full `redroid_arm64_only-userdebug` product was built from the clean
pinned AOSP `android-13.0.0_r83` tree with `m -j24 systemimage vendorimage`,
`WITH_DEXPREOPT=true` and no Stage 1 framework overlay. The build finished
successfully in **34:25**, with all 94,954 Ninja actions completed.

| Provenance | Value |
|---|---|
| Podish build commit | `8349e956d45f3197e24873bfc42d207a039039fe` |
| AOSP manifest | `f5d5c1675fabbca4cebc0d1b618ff6f7b6f14025` |
| ReDroid patches | `a5c70c0dd89c12b5027c902ab4182f31d38f3bb7` |
| Builder image | `sha256:923afc38bd89f742ac7dd9e76ff8fa43c2ce8ea66df58ff706526c77223a121d` |
| Builder source | `eba9a489990f3f558b7115f25fdc782d610ee8ad` |
| Project revisions | 1,147, all pinned and checked |
| Patch check/apply | 42 across 16 projects, including 22 Podish patches |
| Patch SHA-256 list SHA-256 | `a87de4d7d7abbefa10a174d8458e2e94c314f956e7bcd2f7cb5f7a27e3a7320f` |

The previous patched checkout was backed up before clearing it. All 22
Podish patch hashes match both the archived build commit and the final
tracked patch series. The original build hash listing omitted 19 upstream
symlinked patch entries because its `find` did not follow symlinks; the
full 42-entry list was regenerated from the exact same committed archive
and unchanged pinned ReDroid checkout. Both listings are retained. The
full series check/apply and critical reverse-check logs independently
record the actual application, including eager Zygote, framework/init
LMKD bypass, vold, device product exclusions and Perfetto changes.

AOSP `base_system.mk` installs `traced_probes` and defaults
`persist.traced.enable=1`; `external/perfetto/perfetto.rc` explicitly
started the already-disabled service twice. The new Podish patch removes
only those starts, while leaving `traced` available. No second-round
library or platform feature removal was applied.

Artifact root: `/private/tmp/podish-aosp-stage2.LgzOBo/received/`.
The nested `artifacts/` directory contains the actual ext4 partitions and
their complete exported rootfs. `sha256.txt` verified 20/20 files on both
ends (including the initial export failure log, complete build/provenance
and all images). Its SHA-256 is
`7e13bef6cef33a8f7fb794390b984d11afb429a5261fba7943a1b7c8f5108feb`.
`artifacts/sha256.txt` independently verified 5/5. The first export attempt
failed to allocate a second loop device; serial read-only mounts fixed it.
A transfer permission correction to the Browser archive changed its
host file mode only, not its contents. No build was replaced or overlaid.

| Artifact under `received/artifacts/` | SHA-256 |
|---|---|
| `system.img` | `187325737c2e62b3ce1e4c468e15d963f467a594f30ba8abeeedb0390a2a5251` |
| `vendor.img` | `388b7e0af75cbb3b7c41ae71b50e723e60658e67277a90bafefb2aedf7bc3ff0` |
| `native-rootfs.tar` | `359acc83e6913313e98d332c467f230c59b20a35403ce0d2c74d5cc52797d0fe` |
| `browser-rootfs.tar` | `1ffd418463afe10887b84424d8be76e6a69debd4e2978064d55d5b7844546579` |
| `rootfs-verification.json` | `7fb12ceb0750a5aaf30408d66c9524a9a23b1d856e11b95261e3d625b1d43d89` |

Native contains full WebView, dexpreopt, SystemUI, QuickstepLauncher,
fonts and flattened core APEX. Browser is the existing physical trim
profile (including whole WebView removal only in Browser), with 95 source
entries removed and two profile files added. It removed 231,545,401 file
payload bytes (220.819 MiB), shrinking the tar from 1,340,098,560 bytes
(1,278.018 MiB) to 1,108,398,080 bytes (1,057.051 MiB), a 220.967 MiB
tar reduction. The older 293.365 MiB whiteout measurement belonged to a
different stock-derived image; this smaller source-built image contains
**zero whiteouts** and no physical `REMOVED_PATHS` payload. Numeric IDs,
modes, symlinks, SELinux file-context files and both capability extended
attributes were retained in the tars. All 4,129 Native regular/directory/link
entries and the complete Browser indexed tree were checked against their
physical tars for paths, mode, ownership, file offsets, sizes and links;
there were no discrepancies. The runtime index itself does not represent
Linux xattrs. Both rootfs contain identical eager-Zygote rc and real
patched init; neither contains `rild` or the Bluetooth simulator binary
or rc, and the source vendor rc retains pre-created input devices.

| Identical file in both tars | SHA-256 |
|---|---|
| `system/bin/init` | `1660ff81a1528768b1b8f17143cf602d372108a40d040b370e0c3a4d5215bd65` |
| `system/bin/vold` | `2a3eb9fcaa6bbd729efb1f35b60143356d60555daac30f1e32fa1b2482b725ca` |
| `system/framework/services.jar` | `ee5917c1d7ac388a20d47dc7f06f260ddd57b8229363578e37b0fc5ae0cbbb0b` |
| `system/framework/oat/arm64/services.art` | `a96aba76abb22a5dd4e35f3dd6fa2ce4ca0156125467e30500fa59ef55892f3a` |
| `system/framework/oat/arm64/services.odex` | `b21298e1a62afcd4fa15c9b3e0e207520e2d958b69eb1f9416e9e8e79bd67f90` |
| `system/framework/oat/arm64/services.vdex` | `c5bcee775283d17dd02c7083e28a167d5e6862730c19c20afa5f395148fe6486` |
| `system/etc/init/perfetto.rc` | `9e9028600007ee05d17177fea533cdc1aa9d62af51fa84dd7ebdc7b7cfbf3f0a` |

The local Browser image directories are under
`/private/tmp/podish-aosp-stage2.LgzOBo/`, never based on a stock image
layer. The main one-layer `browser-rootfs-image/image.json` is the exact
physically trimmed tar, with ARM64 metadata. For later P03 use, the separate
`browser-hardware-image` adds only the three independently hashed existing
WebGPU/HWC graphics adapters; `browser-lifecycle-image` adds a diagnostic
probe/logcat rc, without replacing the source init/configuration/framework.
All stores are portable (local hard links, no symlink dependency on the
older fixture), and all layers are whiteout-free. The existing graphics
adapters are not claimed to be products of the Stage 2 AOSP build. Use the
lifecycle image only with the later repaired runner; **no Browser lifecycle
was run on this branch**. The SHA manifest `browser-sha256.txt` verified
19/19 files and has SHA-256
`590698f6ced587b21fad342b1f9ac8853efc87d0c88e3f01e3aee5cde96b64fc`.

| Browser image manifest (relative to the above root) | SHA-256 |
|---|---|
| `browser-rootfs-image/image.json` | `0cf780f76e192b99bbbd07f174a9fe57235ea122cd2a2fdb6a69ea81bb835063` |
| `browser-hardware-image/image.json` | `4be4d55402a624c435cee603fa9000b1d5fdce51b8955b6eeb3460abb5269264` |
| `browser-lifecycle-image/image.json` | `22e24e355de1934e9bb84778dfa4b35fbfb55d2131781992491ca826722672c2` |

### Native lifecycle (unmodified runner, full image)

External root: `/private/tmp/podish-stage2-verify.nueA0D/`.
The current worktree CLI was freshly published Release/AArch64-only with
`AArch64Jit=ON`, `3m`, LLVM 21; CLI DLL SHA-256
`e3927b90669c73b0a3bab2243e4dcd3668602eb5da8a032f64c858c5e2b0fc76`.
The actual matching source rootfs is imported directly as a one-layer
Native store at `stage2-fixture/android-state/.fiberpod/oci/images/arm64@localhost_podish-redroid13_stock/image.json`
(manifest SHA-256
`4d11811160182e4b03d99162651aea8d12d62e274c63fd4fcbb89aee6183249f`).
The reference name is required by the unchanged runner, not a stock
image identity. The fixture mounts the actual source init bytes, its
boringssl rc and source init rc plus the existing diagnostic service
stanzas; it uses the known HWC and Host GL graphics adapters while
retaining all source EGL driver bytes in the directory mount. No stock
framework JAR, ODEX, vold, init executable, gralloc or vendor policy was
used. The initial attempt to mount the placeholder thunks file separately
conflicted with the runtime's generated library mount (`rc=-16`); both
failed trials remain in `mount-attempt/`. The fixture-only directory
mount correction fixed that error without altering the source image or
runner. The accepted runs were strictly serial on fresh guests.

| Gate | native-angle | native-zink |
|---|---|---|
| Original runner exit/status | 0 / PASS | 0 / PASS |
| Verified readbacks phase 1 / touch / phase 3 | 60 / 1 / 60 | 60 / 1 / 60 |
| Consecutive RGB and strictly monotonic readbacks | PASS | PASS |
| Real touch (269,168), DOWN/UP | PASS | PASS |
| HOME pause/stop, QuickstepLauncher focused/resumed | PASS | PASS |
| Phase 3 resumed, Back/Destroy/COMPLETE | PASS | PASS |
| Host center-pixel/barcode QA | 3/3 | 3/3 |
| SystemUI PID at all six checkpoints | 363 | 361 |
| SystemUI process starts / failure events | 1 / 0 | 1 / 0 |
| `Failed to connect to lmkd` / `SLOW OOM ADJ` | 0 / 0 | 0 / 0 |
| ART `ClassLoaderContext checksum mismatch` | 0 | 0 |
| `traced_probes` / `rild` service log occurrences | 0 / 0 | 0 / 0 |

Both exact statuses were `PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`.
The zero counts were independently scanned in each full `logcat.txt`,
`engine.log`, `boot.log` and `runner.log`, not inferred from the final
summary or from a truncated excerpt. There were no checksum mismatch
lines at all. All five screenshots per trial were checked against the
runner hashes, 1080x704. Direct visual inspection of both `background.png`
and `phase3.png` confirmed the launcher and the returned active probe
respectively; Zink still shows the three white navigation tiles already
visible in Stage 1, which is not a new regression or an assertion of
perfect system-wide graphics. The background window and activity dumps
identify `com.android.launcher3/.uioverrides.QuickstepLauncher` in both runs.

| Artifact relative to Native verification root | SHA-256 |
|---|---|
| `angle/summary.json` | `9fa82814277c00997b8f69aedf88c93ae00b78537717be7b317e5d8846283bfe` |
| `angle/phase1.png` | `2266b1ca0aeac271745faf33e1fdbedb37b7501cc5c79e59b0b90ad40c8eaf4b` |
| `angle/touch.png` | `804dfbb8be01162828246ae4e359996342be5da1a6a54c88ff842109f995dc59` |
| `angle/background.png` | `3d72e4017185f847b23c92788e2beab73905283b871397f89ba81a87f8d107b5` |
| `angle/phase3.png` | `b304c408a25f631b9a709877b67663c4eb7114308bad5786cfae12ce5e4f368f` |
| `zink/summary.json` | `190009cc8ac7565fb43c3f697b84828bec4ecc7365ed24fc2a1d2baf55b02b3f` |
| `zink/phase1.png` | `b507a6cc26b1c3cb4cbb9d05d0d2707c4d2e4940364e529b1cf757c3c0ad4b43` |
| `zink/touch.png` | `a5069dbbf1be083325db148d0865c2cd87b0761fbe4385e8c8c439171001149c` |
| `zink/background.png` | `a950ca1c184711c5564c061da76f13f5327f04793ad70539b0a8faecbcb99e9c` |
| `zink/phase3.png` | `aeb438bda9e7d27410e1cb770d6af560f76211cd9c79b0f55bf052cdd7b3f28e` |
| `stage2-native-acceptance-audit.json` | `eb38961fbd21d3194c4c8fcb828e8ae6e9e6c67270046fca52e8b811b7ec2c79` |
| `native-index-verification.json` | `9bfdecedff587aa9f6bfcfd71409a166d7d6e3ecbc6d82144846e171e4f037fa` |

### Independent platform and S03 observation (not a lifecycle gate mutation)

A third disposable ANGLE guest, started only after both runner exits,
used the same Stage 2 image and a separate synthetic storage APK and
read-only guest platform checks. Its actual `/system/bin/init` and
`/system/bin/vold` SHA-256 exactly matched the exported source binaries
above. `ro.boot.podish=1`, `sys.boot_completed=1`, user 0 CE available,
`ro.hardware.egl=podish_host`, `ro.hardware.gralloc=podish`, and
`ro.hardware.hwcomposer=podish` were read from the guest. The queried
`ro.vendor.redroid.*` properties were absent (the source product uses
other vendor build property names). The actual process list had `traced`
and `vold`, but no `lmkd`, `traced_probes`, or `rild`; the corresponding
init service properties were empty and `/dev/socket/lmkd` did not exist.
`persist.traced.enable=1` and `init.svc.traced=running` confirm that the
userspace tracing service is not disabled. No socket or PSI was faked.

**S03 external storage is not accepted.** `init.svc.vold=running`, vold
PID 22, and `service check mount` found the real service, but
`sm list-volumes all` and `dumpsys mount` report `emulated;0` as
`UNMOUNTABLE` despite PRIMARY/VISIBLE_FOR_WRITE, mount user 0. All three
guest logcats contain the real error:

```
Failed to bind mount /data/media/0 to /mnt/user/0/emulated/0: Device or resource busy
```

The source patch already attempts a conditional second bind mount for
the alias. The evidence establishes the EBUSY failure at that second
mount, not the precise mount/identity implementation root cause.
`/mnt/user/0` is already bind-mounted at `/storage`; the storage specialist
should investigate whether the existing identity check and mount alias
semantics disagree. The unmodified application-facing API test installed
and launched a synthetic test APK, then failed because the actual
`getExternalFilesDir(null)` returned null; vold reported no mounted
volume and ContextImpl error -22. The probe exit is **1**. No manual
bind, chmod, fake mount or fallback was used. This is not a source
provenance failure or P02 producer lifecycle failure, and S03 must not
be closed. The existing 0002 patch remains unchanged for the storage
specialist's investigation.

Evidence: `platform-health/trial/android-trial/output/platform-health.log`
SHA-256 `5e5c64fc9ed71f7c23c22b83048bff3ff7ac83b0631077f6e2d21b5537325dae`,
full `logcat.txt` SHA-256
`834b48819227b9675fade6c2ab110661722c5a078483767fb8149d41c7fcc058`,
`stage2-platform-audit.json` SHA-256
`a713eca376d8c59873245da47ef594d80dc2547e9e1b2482ada351177ffe8c9b`.
The exact synthetic APK, source, host and guest scripts are retained in
the Native verification root. The frozen Godot direct-Vulkan path and
real signed game APKs were not touched.

The complete Native verification checksum manifest `native-sha256.txt`
verified 382/382 files including both initial mount-failure trials,
accepted lifecycle logs and screenshots, independent health probe,
fixture/store files, and freshly built CLI. Manifest SHA-256:
`30199a077a2e2a40c5b7da97493af0ae7ad427c07fadb01a7ceb91fc637ca8e3`.
