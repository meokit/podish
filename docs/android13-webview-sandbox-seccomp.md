# Android 13 WebView: seccomp enforcement and the remaining isolation gate

## Original immutable-image disposition

This section and the original validation below describe the Round 6
immutable-image experiment, not the subsequent authorized source build.

**Independent seccomp infrastructure implemented; isolated WebView acceptance
blocked.** Round 6 Track 2 starts from `97de645e`. This change does not grant
WebView or any other non-root process new identity-switching authority. It does
not alter the Android image, APK, isolated-process declaration, guest policy,
or graphics implementation.

Two distinct defects were previously conflated: the absence of a syscall
filter implementation and the Android userspace decision not to request a
filter. Correcting the former cannot change the latter on the unchanged image.

## Immutable-image gate (confirmed in the actual binary)

The Android product uses ReDroid's adaptations for a runtime without kernel
SELinux. The pinned ReDroid patch
`android-13.0.0_r82/external/selinux/0001-ignore-selinux.patch` adds an
unconditional early zero return to `security_getenforce()`. This is not a
conditional check of a missing `/sys/fs/selinux/enforce` file.
The actual `system/lib64/libselinux.so` was extracted read-only from the
SHA-256-verified Round 2 Native tar and inspected with LLVM objdump; its
exported `security_getenforce` begins by returning zero immediately
(`mov w0, wzr; ret`). The on-disk binary therefore confirms the source finding.

In AOSP [android-13.0.0_r83 Zygote JNI](https://android.googlesource.com/platform/frameworks/base/+/refs/tags/android-13.0.0_r83/core/jni/com_android_internal_os_Zygote.cpp),
security initialization caches that result in `gIsSecurityEnforced`.
Both `SetUpSeccompFilter` and
`com_android_internal_os_Zygote_nativeInstallSeccompUidGidFilter` exit before
installing any filter when it is false. The recorded Round 5 log and the
Round 6 guest log show the corresponding message
`seccomp disabled by setenforce 0`.

An honest SELinux implementation would require a guest policy enforcement
engine and a userspace build that actually invokes it. Neither treating the
missing filesystem as enforcing nor changing the returned status in the
existing image would establish that isolation. The existing ReDroid binary
will still return zero regardless of a newly mounted selinuxfs. There is no
permitted kernel-only change that can make these Zygote call sites install
their intended filters while retaining the immutable image and the security
boundary. SELinux and the ReDroid adaptation that bypasses it must be addressed
as a separate authorized product/image change.

## Credential path

Round 5's observation-only instrumentation established the failing lineage:
primary Zygote (PID 112, effective UID 0), WebView child Zygote (PID 454,
UID/GID 1053), and its child (PID 1773, still UID/GID 1053 before the denied
identity change). See [the Round 5 report](android13-webview-isolated-sandbox.md);
these are historical observation PIDs, not Round 6 success evidence.

AOSP's `CalculateCapabilities` requests `CAP_SETUID`, `CAP_SETGID`, and
`CAP_SETPCAP` for a child Zygote, then intersects this request with the
primary Zygote's actual effective capability mask. In specialization, AOSP
sets KEEPCAPS if needed, sets inheritable bits, drops bounding bits, changes
GID, installs the seccomp policy before changing UID, and finally sets its
permitted/effective/inheritable sets. In the existing runtime, Android init's
limited capability seed does not supply SETUID or SETGID, so they cannot
appear in that intersection. `CredentialService` also still bases the identity
syscalls on root EUID rather than effective SETUID/SETGID.

A permission grant without the intended Zygote restrictions would expand
authority across the isolated-process boundary. This change deliberately
does **not** introduce those grants. It instead fixes an independent
credential-state issue: ordinary identity/group commits no longer normalize
and recreate a discarded CAP_SYS_ADMIN. Trusted initial credential creation
retains its original minimal seed. Leaving root clears effective authority,
and a legitimate saved-ID transition back to root restores only previously
permitted bits, rather than reconstructing the set. The original shell-denial
and permitted-only tests are unchanged.

The full Linux capability implementation (including the effective identity
authority checks, ambient capabilities, and comprehensive exec/file-capability
transitions) is not complete. It must not be considered accepted merely
because the filter engine is independently functional.

## Filter implementation

Per-task immutable verified classic BPF programs consume the actual Linux
`seccomp_data` fields (guest ABI syscall number, audit architecture, PC and
all six 64-bit arguments), before translating or invoking a syscall. Install
via AArch64 syscall 277, i386 syscall 354, or `PR_SET_SECCOMP` mode FILTER;
`PR_GET_SECCOMP` reports actual state. A program is copied from guest memory,
verified for bounded forward-only control flow and scratch/data accesses,
and stacked without removing previous restrictions. Installation requires
NO_NEW_PRIVS or effective CAP_SYS_ADMIN. The interpreter applies action
precedence across the whole stack.

The gate precedes identity shortcuts, frame dispatch, translated calls and
FUSE paths, including ptrace-deferred dispatch. A filtered task cannot enter
the parallel syscall shortcut. Fork and thread clone copy the current filter
chain; exec retains the surviving task. ERRNO skips dispatch, TRAP queues
SIGSYS with SYS_SECCOMP payload, and the kill actions terminate without
running the target call. An unsupported/unknown action cannot silently
permit a syscall. Status generation reports real effective, permitted,
inheritable, bounding, no-new-privs, and per-task filter state; the unsupported
ambient capability field is not invented.

Scope limits at the original Round 6 snapshot: mode FILTER and flags zero are supported. Strict mode, TSYNC,
filter notification listeners and ptrace-mediated TRACE are not implemented.
Unsupported installation flags fail rather than indicating success; TRACE
and USER_NOTIF action returns fail with ENOSYS. The LOG action records an
actual guest syscall event. The pre-existing no-new-privs state is process
scoped. Native Linux core-dump and full SELinux/namespace parity are not
claimed. As [the Linux kernel seccomp documentation](https://www.kernel.org/doc/html/latest/userspace-api/seccomp_filter.html)
explains, syscall filtering is only one component of a sandbox.

## Input provenance

- Round 2 Native rootfs:
  `694d26a93aaccb8fa9713a92f180d9bdc5f9524797f7b18f55889106697af3be`.
- Unchanged `round2-health.apk`:
  `0e0b07fadcab52988d8393d2150880c1e03e385e233e93f9844fa667cb760fe4`.
- The disposable fixture is cloned from the verified NFC-only fixture.
  Its sole adapter replacement is the Round 5 Native reentry
  `libGLES_podish_host.so` (SHA-256
  `81069704ca137ec62cae097568a048b7f151f768acc305fb5321d2bd08b91786`).
  Its recorded source blob matches `97de645e:graphics/guest/egl.c`,
  `20d5954d89e8ecbba5eb6055e809a4c05f754c2e`; the graphics sources in
  that commit have no diff from the reentry repair commit.
  Stage 2 HWC and Native ANGLE inputs are retained.

## Validation

### Native WebView — blocked on both backends

Both unchanged APK runs completed boot, confirmed multiprocess WebView
109.0.5414.123 and 1/1 RELRO, installed the health APK and passed StorageProbe
(UID 10077, 19-byte marker). Both failed the actual WebView activity launch,
with a broken activity-service pipe and exit 1. Logcat identifies the
isolated descendant's fatal `setresgid(99000)` denial (ANGLE PID 2224,
Zink PID 1991). Neither run produced a successful HTML/JS callback. Both
still report Zygote's skipped seccomp installation.

The Zink pre-launch observation captured the live WebView child Zygote
(PID 453 / PPID 110, correlated to two filter-skip messages from PID 453).
Its guest `/proc/453/status` readout was:

| Field | Actual value |
|---|---|
| Uid / Gid | 1053/1053/1053/1053 each |
| CapInh | 0000000000000100 |
| CapPrm | 0000000000000100 |
| CapEff | 0000000000000100 |
| CapBnd | 0000000000000000 |
| NoNewPrivs | 1 |
| Seccomp | 0 |

The only retained capability bit is CAP_SETPCAP (8), not SETUID (7) or
SETGID (6). NO_NEW_PRIVS is already set, yet the intended filter is not
installed. The procfs UID/GID fields are authoritative here, rather than
the inconsistent guest `ps` display. After the fatal errors the original
Zygote group was gone; no successful isolated renderer in the target
UID/GID range was observed.

### Regression results

| Backend | Provider / RELRO | StorageProbe | Isolated HTML/JS | P02 |
|---|---|---|---|---|
| Native ANGLE | PASS / 1 of 1 | PASS | BLOCKED (identity EPERM, exit 1) | PASS on fresh-fixture retry |
| Native Zink | PASS / 1 of 1 | PASS | BLOCKED (identity EPERM, exit 1) | PASS |

P02 ANGLE's first trial stopped at the 240-second host boot gate without
`BOOT_READY`, producer frames or SystemUI checkpoints. Its final capture was
black and its summary reported `BLOCKED_OR_FAILED`. The unchanged runner
was retried against a fresh clone and passed. Zink passed its first trial.
Both passing trials reported contiguous, monotonic 60 + 1 + 60 producer
frames, all lifecycle markers, SystemUI health, and 3/3 pixel QA. The three
phase/touch/phase screenshots on each backend and the failed first ANGLE
capture were opened and visually inspected. The passing images showed the
expected light warm, blue and dark green probe surfaces and matching barcode
patterns. No physical-present FPS or WebView HTML/JS pass is inferred from
these synthetic producer checkpoints.

TDD evidence: the initial seccomp integration tests had four failures on
the unmodified implementation, then passed with the real filter gate.
The discarded-capability regression separately failed before the credential
commit correction and passed afterward. The final seccomp tests cover both
guest ABIs, raw architecture and argument width, invalid instruction programs,
installation authorization, immutable stacking, fork and thread clone,
native syscall-frame dispatch, errno, SIGSYS metadata and both kill actions.
The unchanged capability shell-denial cases remain green.

Final sequential .NET suite results (Release, 3m bake, AArch64 JIT enabled;
local SDK clone, isolated TMPDIR, build servers disabled):

| Suite | Passed | Failed | Skipped |
|---|---:|---:|---:|
| Fiberish.Tests | 2635 | 0 | 1 |
| Fiberish.X86.Tests | 3277 | 0 | 0 |
| Fiberish.SilkFS.Tests | 14 | 0 | 0 |
| Podish.Wayland.Tests | 49 | 0 | 0 |
| Podish.Pulse.Tests | 53 | 0 | 0 |
| Podish.PerfTools.Tests | 32 | 0 | 0 |

The pre-existing image-backed container restart test remains skipped.
Python `tests/android`: 26 passed; `tests/android/games`: 72 passed.
Focused final capability/credential/seccomp run: 41 passed.

The rootfs and health APK hashes matched before and after all trials.
Fixture artifact provenance was verified against its manifest and the
explicit replacement adapter hash. Guest logs, guest scripts, lifecycle
summaries, report and tracked diff were screened for host identity/path
leakage (`CLEAN_NO_HOST_INFO`). Raw host build/launch logs and the evidence
manifest remain external; no build products or guest binaries are committed.
`git diff --check 97de645e` is clean.

**Security acceptance remains blocked:** an image that actually requests
and enforces the intended Zygote seccomp filters, with real mandatory
isolation semantics, is required before admitting the new identity
capability authority and retesting renderer privilege reduction.


## Follow-up after sync to upstream 96c76fec

The branch was fast-forwarded to the integrated Android feature branch.
Thread-group seccomp filter synchronization (TSYNC and TSYNC_ESRCH) now
validates the entire group before publishing an immutable extended chain.
A divergent sibling prevents installation without changing any thread's
existing filters; all compatible threads receive the same new chain. The
owner-thread syscall path is required for installation, with filter references
safely published to guest workers. No identity capability grants were
introduced. Other unsupported filter flags remain errors.

Four new TSYNC cases were RED on the synced baseline and GREEN on the
implementation. The focused credential/seccomp suite now passes 45 cases.
A separately built static ARM64 guest program executed through the published
CLI with UID/GID 2000, set NO_NEW_PRIVS, installed a TSYNC filter, observed
mode FILTER and the requested syscall denial, verified a permitted syscall,
and exited 0 with `GUEST_SECCOMP_TSYNC_PASS`. The original Android image and
APK were not changed for that probe.

Sequential regression on this snapshot: Fiberish.Tests 2698 passed / 1
pre-existing skip; Fiberish.X86.Tests 3277, Fiberish.SilkFS.Tests 14,
Podish.Wayland.Tests 53, Podish.Pulse.Tests 53, Podish.PerfTools.Tests 32
passed, with zero failures. Python Android 26 and game runner 77 passed.
This does not establish that the Android Zygote requests the filter on
the original immutable image.

## Authorized source-built mandatory-filter profile

After the upstream sync, a separate source image was authorized, preserving
both the health APK and the WebView provider APK. The old Round 2 tar was
not changed. The pinned Android 13 source now includes three additional
patches, checked by the Stage 2 build script:

- Zygote installs its existing app/system cBPF policies for the Podish
  guest independently of ReDroid's disabled SELinux status. Failure to
  install the base policy aborts specialization.
- Child Zygote installs the existing Bionic identity range policy after
  leaving root and setting NO_NEW_PRIVS, before activating its delegated
  capability bits. The trusted parent passes the validated isolated range
  into native specialization. The subsequent Java policy installation
  remains in place.
- Read-only network accounting getters use fallible BPF-map initialization.
  The missing accounting map is reported to the existing TrafficStats
  UNKNOWN path rather than aborting system_server. No network policy or
  fabricated accounting value is introduced.

The trusted runtime opt-in `PODISH_ANDROID_STRICT_IDENTITY_CAPS=1` is
for the matching source-built image; it is not a guest property or an APK
exception. Legacy images do not acquire this authority. In the strict profile,
root's initial SETUID/SETGID bits are explicit, and effective capability
checks govern privileged identity changes. The root-to-nonroot transition
retains these permitted bits only with KEEPCAPS and an installed,
consistent inherited base filter. Effective activation requires
NO_NEW_PRIVS and a complete recognized Bionic range filter in every task's
immutable chain, not merely a second filter or an ALLOW result. Delegated
changes are confined to the intersection of those ranges and Android's
per-user isolated-ID allocation classes. Supplementary groups can only be
dropped under delegated authority. Other identity APIs do not acquire
delegated authority. This deliberately bounded profile is not a claim of
general Linux ambient/file-capability, SELinux, or namespace equivalence.

The first source-built image reached a live renderer with actual isolated
UID/GID and four enforced filters. The observed renderer had zero
inheritable, permitted, effective and bounding capability sets. The
child Zygote had UID/GID 1053, only SETPCAP/SETUID/SETGID effective and
permitted, no bounding bits, NO_NEW_PRIVS and three installed filters.
Two subsequent compatibility failures were kept as failed trials:
Chromium rejected the runtime's success return for unsupported eventfd2
flags (now correctly rejected with EINVAL), and system_server aborted
inside the read-only network-stats map constructor when Chromium queried
TrafficStats. The latter was resolved in source, not by changing permissions.

The complete subsequent system/vendor build and Native export produced:

| Artifact | SHA-256 |
|---|---|
| system.img | `a37040a3af7d2a1503f1e8c5bd61a9f84eda3c75d25c06b66ae7ab44fcc99d2c` |
| vendor.img | `7c5115f6401280f3023523824b9f627bc622f1938bee5c2d1d6da86612c76670` |
| Native rootfs | `5e58e5a42c1fa471eb8d71a71387ecaf97186285d61faab8350d9f61a90b0765` |

The original Round 2 Native tar and health APK remain the baseline
identities listed above. Secure-profile trials use a fresh Native fixture
with the synced upstream graphics adapter and HWC, not an edited APK.
Neither the build products nor host-specific logs are committed.

Sequential final .NET regressions (same isolated build procedure):
Fiberish.Tests 2703 passed / 1 pre-existing skip; Fiberish.X86.Tests 3277,
Fiberish.SilkFS.Tests 14, Podish.Wayland.Tests 53, Podish.Pulse.Tests 53,
Podish.PerfTools.Tests 32, all without failures. Python Android 26 and
game runner 77 passed. Added tests cover denial without the real range
policy, denial with a merely permissive extra filter, range-constrained
activation, irreversible capability drop, and invalid eventfd flags.

The exported WebView provider APK was byte-identical to the original
(`3492ff46bf0ae11af29f979da36c4bf7438c700e4933fa9598bd8179cfd0c2ab`).
The fresh fixture adapter and HWC had SHA-256
`85658da166949545911ef7967ad9b1e1d1369ce339938a78b6732adf745bd7ed` and
`5e9cd89d335f0c01adbb9f38db43d936d0f53b67d7e0087cc942257e676e95a4`.
The focused strict-profile test preparation initially failed one explicit
root-capability case and all four constrained-capability cases. After the
implementation these passed; the invalid eventfd case independently went
RED then GREEN. Final focused credential/seccomp/eventfd run: 50 passed.

### Native ANGLE mandatory-filter health trial

The full source-built image booted, installed the immutable APK, passed
StorageProbe with its 19-byte marker read through all three aliases, and
returned `PASS local HTML and JavaScript loaded` from the actual APK
callback. The runner recorded `WEBVIEW_CALLBACK_PASS`,
`ROUND2_HEALTH_PASS` and exit 0.

The activity-manager isolated process event identifies renderer PID 2184
(UID 99000, `com.android.webview:sandboxed_process0`), and the independent
live status observation identifies parent PID 438. Both were observed
while this application ran:

| Field | Parent child Zygote (438) | Renderer (2184) |
|---|---|---|
| Uid and Gid (all four fields each) | 1053 | 99000 |
| CapInh / CapPrm / CapEff | 00000000000001c0 each | 0000000000000000 each |
| CapBnd | 0000000000000000 | 0000000000000000 |
| NoNewPrivs | 1 | 1 |
| Seccomp | 2 | 2 |
| Seccomp_filters | 3 | 4, subsequently 5 |

The primary Zygote logged that Podish requires seccomp independently of
SELinux status. The child logged installation of its identity policy
before capability activation. No Zygote seccomp-disabled message was
observed. The additional fifth renderer filter was observed during the
actual WebView lifecycle, with the capability sets remaining zero. The
captured 1080x640 guest surface was opened for visual inspection: the
activity title and rendered `podish-round2` HTML were visible rather
than a splash screen or empty view. The JS callback is independently
established by the APK log, not inferred from the screenshot.

This validates genuine seccomp and scoped credential isolation, not a
full Android security platform. The source guest continues to lack kernel
SELinux, and ancillary Bluetooth scanner failures are present in the logs.

### Native Zink mandatory-filter WebView result

The first launch attempt failed before guest boot due to an unavailable
host driver path. With the existing synced upstream KosmicKrisp framework
selected, the guest booted, installed the same immutable APK, rendered
`podish-round2` (screenshot opened and visually inspected), and returned
the identical real HTML/JavaScript PASS callback. ActivityManager recorded
renderer PID 2749, parent 442. Its UID/GID, all four capability sets,
NO_NEW_PRIVS and filter mode/count matched the ANGLE table: 99000, zero,
1, FILTER and 4 growing to 5, respectively. Parent 442 had precisely
the same credential/drop/filter state as parent 438 in ANGLE. The child
Zygote logged early policy installation; no seccomp-disabled message was
observed.

The broader health runner recorded exit 1 in that trial, because the
StorageProbe PASS log was not collected, despite all three exact marker
readbacks succeeding. This is a WebView PASS but not a whole-health PASS.
The subsequent attempt with continuous StorageProbe log collection
failed earlier during package lookup/install after system_server aborted
on an unexpected Binder error. Neither failed attempt is reclassified.

### P02 Native lifecycle regression on the new image

The initial unmodified log-capture procedure on both backends lost early
messages from the circular guest log (including TOUCH_TARGET). Actual
phase-one screenshots displayed the expected final warm-colored probe,
and engine logs recorded 60 unique-size transfers, but the runner
correctly failed with NO_TOUCH_TARGET and incomplete evidence. The
external retry script started a continuous, tag-filtered guest logcat
before activity launch, retaining real probe messages for the same
checks. No APK source, test verdict logic, expected frames, touch target,
runtime security settings, or repository graphics files were changed.

| Backend | Guest result | Producer phases | Lifecycle / SystemUI | Pixel QA |
|---|---|---|---|---|
| Native ANGLE | PASS, exit 0 | 60 + 1 + 60, consecutive and strictly monotonic | PASS / PASS | 3/3 PASS |
| Native Zink | PASS, exit 0 | 60 + 1 + 60, consecutive and strictly monotonic | PASS / PASS | 3/3 PASS |

Both report `PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`, with no blockers.
All six phase-one, touch and resumed-phase screenshots were opened and
visually inspected. Both showed the expected warm, blue, and dark green
probe surfaces with matching barcode patterns. SystemUI retained the
same PID at all checkpoints. This procedure does not assert continuous
physical presentation or real-game FPS.

### Final Native Zink whole-health retry

A fresh fixture with the same image, CLI and immutable APK, with continuous
tag-filtered StorageProbe callback collection started before the activity,
returned the actual StorageProbe PASS (UID 10077, 19 bytes) and read back
the marker through all three mount aliases. The WebView activity again
returned the real HTML/JS PASS. The final runner recorded
`ROUND2_HEALTH_PASS` and exit 0. Parent PID 439 and renderer PID 2295 were
observed during this run; the renderer had all four UID/GID fields 99000,
all four supported capability sets zero, NO_NEW_PRIVS 1 and Seccomp 2,
with four filters growing to five. The parent had UID/GID 1053,
CapInh/Prm/Eff 00000000000001c0, CapBnd zero, NO_NEW_PRIVS 1 and three
filters. The activity-manager process-start event, early child-Zygote
policy log and displayed HTML were independently confirmed. The screenshot
was opened and visually inspected. The previous failures remain in the
external record.

### Scoped final disposition

| Acceptance | Native ANGLE | Native Zink |
|---|---|---|
| Unmodified Round 2 health APK (storage and HTML/JS) | PASS | PASS on fresh retry |
| Live isolated renderer identity and zero capability sets | PASS | PASS |
| Real, inherited and subsequently stacked seccomp filters | PASS | PASS |
| P02 producer, lifecycle, SystemUI and pixel checkpoints | PASS | PASS on continuous-capture retry |

The new source-image profile therefore passes the targeted WebView
seccomp/identity-isolation and P02 gates without bypassing isolatedProcess.
The old image remains incompatible with this gate. Do not claim that this
profile implements SELinux, every Linux capability transition, or all
Android sandbox protections. Intermittent guest Binder/platform failures
remain separate reliability issues.

The original rootfs and health APK hashes were rechecked and unchanged;
the exported new Native tar and unchanged provider hashes were verified.
Guest outputs, scripts, lifecycle summaries, report and tracked diff
pass the host-identity/path screening (`CLEAN_NO_HOST_INFO`).
Diff whitespace checks against the synced upstream baseline are clean.
The source image, runtime binaries, raw logs and screenshots remain
external artifacts and are not tracked.
