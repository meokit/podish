# Android 13 Native WebView isolated sandbox: investigation and security gate

## Disposition

**Blocked — no production credential change is admitted.** The unchanged
Round 2 NFC-only Native image reproduces the WebView isolated-renderer failure.
A compatibility result obtained by broadening identity authority without verified
sandbox enforcement would not meet this track's acceptance criteria.

The branch retains only a negative credential regression test and this report.
There is no APK, AOSP framework, graphics, or sandbox configuration change.
The original `Fiberish.Core` implementation is unchanged.

## Inputs and reproducibility

- Baseline: `ec74c08da8f18109c884f9b75cf0a750ddccb028`.
- Native CLI: Release, 3m bake, AArch64 JIT ON, AArch64 guest only,
  .NET SDK `12.0.100-alpha.1.26604.107`, Clang 21.
- Round 2 Native rootfs SHA-256:
  `694d26a93aaccb8fa9713a92f180d9bdc5f9524797f7b18f55889106697af3be`.
- Unmodified `round2-health.apk` SHA-256:
  `0e0b07fadcab52988d8393d2150880c1e03e385e233e93f9844fa667cb760fe4`.
- A separate disposable evidence directory contains the original input hashes,
  build logs, probe and lifecycle outputs, and checksums. All fixture runs clone
  the previously verified Round 2 fixture into trial-local state.

## Reproduction and credential diagnosis

The ANGLE baseline boot completed, the provider reported WebView
109.0.5414.123 with one completed RELRO, and StorageProbe passed. Native library
load is not an HTML/JavaScript PASS: the actual WebViewProbe failed with
`setresgid(99000) failed: Operation not permitted`, system_server subsequently
aborted, and the activity command reported a broken pipe (exit 1).

The CLI's full syscall trace changed scheduling sufficiently that its attempted
boot did not reach the zygote in the observation window. A separate copy of the
baseline was then built with observation-only credential logging; neither the
branch nor the original input directories were modified for that experiment.
The diagnostic probe reproduced the same failure. It established that:

- The failed call was issued by the isolated renderer's descendant process,
  not by the health APK's ordinary application process.
- Before the failed call the child had a nonzero real, effective, saved and
  filesystem UID/GID (1053), inherited from its zygote parent. The failure
  did not change those identities. It did not possess the effective authority
  required for the requested identity transition.
- The baseline's `CredentialService.SetResGid` and `SetResUid` use an effective
  UID-based privileged check, rather than expressing the corresponding Linux
  effective-capability checks. The minimal Android capability model also does
  not fully represent identity authority in its bootstrap credentials.
- The runtime does not model an ambient capability set; an actual CapAmb
  value cannot be inferred from the absence of this field in `/proc`.

The observed guest process lineage in the diagnostic trial was as follows
(all IDs are guest-local, and the credential tuple is real/effective/saved/fs):

| Process | PID / PPID | UID tuple | GID tuple |
|---|---:|---|---|
| Primary zygote | 112 / 1 | 0/0/9999/0 | 0/0/9999/0 |
| WebView child zygote | 454 / 112 | 1053/1053/1053/1053 | 1053/1053/1053/1053 |
| Failed isolated process | 1773 / 454 | 1053/1053/1053/1053 | 1053/1053/1053/1053 |

The primary zygote identity is the snapshot at the observed fork of the child
zygote. The isolated process identity is the snapshot at the denied syscall.
The process lineage and permission-denial result are recorded in the private
raw observation logs; these are not a successful sandbox acceptance result.

Linux specifies the required per-operation authorization independently of an
application's identity. See [Linux v6.1 kernel credential syscalls](https://github.com/torvalds/linux/blob/v6.1/kernel/sys.c) and
[setresuid(2)/setresgid(2)](https://man7.org/linux/man-pages/man2/setresuid.2.html).
The rejected call is consistent with the absence of required authority at that
point, so the numeric GID is not a valid reason to make an exception.

## Sandbox acceptance blocker

The unmodified guest logs include `seccomp disabled by setenforce 0`. Review of
the runtime confirms that complete seccomp enforcement is not implemented.
Consequently, a capability-model correction alone does not establish that the
WebView child-zygote's intended identity restrictions remain enforced. The
negative ordinary-shell test is necessary but not sufficient to prove that
isolation holds across this privileged process boundary.

A local experimental candidate was tested in isolation at the unit-test level
and discarded before any end-to-end execution with the candidate. Targeted
capability tests produced RED (4 failed, 11 passed) on the baseline and GREEN
(15 passed) on that experimental candidate. These are diagnostic results, not
security acceptance: no experimental production change remains in the branch.

The admitted regression cases check that an ordinary UID/GID 2000 process,
including a synthetic permitted-only capability fixture, cannot change to an
unrelated identity: both setresgid and setresuid return EPERM and real/effective
IDs remain unchanged. The original capability bounding checks remain intact.

Before a functional change can be admitted, the intended mandatory isolation
controls must be demonstrated to enforce restrictions, including across process
derivation and identity transitions. A successful HTML callback alone is not a
substitute for that assurance. No WebView-specific GID whitelist, disabled
isolated process checks, or relaxed sandbox configuration is acceptable.

## Validation results

The following results are baseline/test-only validation, not acceptance of a
WebView repair. There is no final production change to validate.

| Backend | WebView provider / RELRO | StorageProbe | HTML/JS callback | P02 baseline |
|---|---|---|---|---|
| Native ANGLE | PASS / 1 of 1 | PASS | FAIL (EPERM, activity exit 1) | PASS, 60+1+60, 3/3 pixel QA |
| Native Zink | PASS / 1 of 1 | PASS | FAIL (EPERM, activity exit 1) | PASS, 60+1+60, 3/3 pixel QA |

Neither failing health trial provides a successful isolated-renderer UID/GID
snapshot in the target range. The report does not claim a WebView PASS or a
post-fix sandbox validation.

| .NET suite | Passed | Failed | Skipped |
|---|---:|---:|---:|
| Fiberish.Tests (final rerun) | 2617 | 0 | 1 |
| Fiberish.X86.Tests | 3277 | 0 | 0 |
| Fiberish.SilkFS.Tests | 14 | 0 | 0 |
| Podish.Wayland.Tests | 49 | 0 | 0 |
| Podish.Pulse.Tests | 53 | 0 | 0 |
| Podish.PerfTools.Tests | 32 | 0 | 0 |

Two full `Fiberish.Tests` attempts had one intermittent failure each:
`ProcessEntry_Uses64BitVectorsAndRunsTheInterpreter` on the first and
`RegisterWaitHandle_ConnectedRead_NoData_DoesNotSpuriouslyFire` (1 s timeout)
on the second. Both passed on the final full rerun. The existing image-backed
container restart test remains skipped; the two new shell-denial cases passed
both in the full rerun and in an independent focused run.

Python `tests/android`: 26 passed; `tests/android/games`: 72 passed.

The two primary read-only inputs were SHA-256 verified before and after the
trials; the fixture provenance artifacts also matched their recorded hashes.
The evidence manifest (`sha256.txt`) covers the retained primary logs and
checkpoints. Guest logs, probe scripts, lifecycle summaries, the report and
source diff were screened for host identity/path leakage (`CLEAN_NO_HOST_INFO`).
Raw local host build and launch logs remain private external evidence and are
not committed. The branch diff contains only the negative tests and this report.
