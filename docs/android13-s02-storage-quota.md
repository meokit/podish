# Android 13 S02 — real storage quota and memory accounting

Scope: S02 / P1, based on Stage 2 and the S03 mount-identity fix (`b44e29e6`).
This is a storage gate, not a graphics, gameplay, frame-rate, or sound gate.
No PackageInstaller bypass, artificial `statfs` free space, graphics changes,
or Native Godot Vulkan experiments are part of this work.

## Root cause

* Native `overlay-tmpfs` constructed the writable upper without passing the
  runtime memory context. Its default 2 GiB context was independent of the
  configured 1536 MiB guest. Overlay capacity comes from its upper superblock;
  thus the upper also advertised an independent memory budget.
* Browser temporary Android uses a memory-backed overlay. The archived TPS
  admission (`tps-browser-capacity/guest-markers.log`) showed 1,572,864 KiB
  total, 472,500 KiB used, and 1,100,364 KiB available on the data filesystem
  before `Failure [INSTALL_FAILED_INSUFFICIENT_STORAGE]`. The runner ended
  `BLOCKED_AT_INSTALL` (install RC 124). That was a genuine space constraint,
  not a reason to change PackageInstaller or spoof capacity. APK compressed
  size alone does not determine staging, extraction, or dexopt space.

## Storage contract

| Mode | Root / writable boot paths | `/data` | Capacity |
|---|---|---|---|
| Temporary Android | overlay lower, tmpfs upper | root overlay | shared configured guest memory |
| Persistent Android (Native) | immutable layerfs; runtime boot tmpfs mounts | independent native SilkFS store (software page cache) | 4 GiB logical quota by default |
| Persistent Android (Browser) | immutable streamed layerfs; runtime boot tmpfs mounts | independent leased OPFS SilkFS store | same 4 GiB logical quota by default |

The Native upper, overlay, lower, and materialized image filesystem use
`runtime.MemoryContext`, as do managed tmpfs and the SilkFS page cache.
For a 1536 MiB guest, root tmpfs capacity is bounded by that memory quota;
its available bytes reflect tracked runtime memory (not total host RSS).
Separate `/data` file sizes are not a second allocation of guest RAM;
only their resident pages/cache participate in the memory budget.

Persistent Android uses 4,294,967,296 bytes by default when no quota is
specified. Existing explicit byte quotas continue to apply, including legacy
zero (unlimited; no synchronous known OPFS capacity). The default temporary
profile and generic non-Android volumes retain their existing semantics.
For persistent storage, Native `android-run` requires an explicit absolute
`--data-volume HOST_DIRECTORY:/data`; direct `run --android-binder --fs-backend layerfs`
with such a volume uses the same default. Browser persistent device configuration
requires a per-device volume ID; choosing it initializes the finite quota.
Both profile parsers validate nonnegative safe integer quotas and reject
positive quota without a volume. The configured memory budget and data
quota are independent settings.

For an explicitly limited SilkFS volume, `statfs` derives total and available
from the logical file-size limit and actual accounted file lengths (including
sparse and inline files), with free clamped to zero if current usage exceeds
the quota. Writes/truncate enforce the same quota; reopening reconstructs
usage, and changes in quota apply on next launch. This is not a physical disk
reservation. Native host filesystem and OPFS origin space can impose further
limits; the logical quota must not be understood as a guarantee of backing
space. The underlying S01 SilkFS accounting remains intact.

## Automated regression

Using the repository-pinned .NET 12 preview SDK and Release builds:

| Command | Result |
|---|---|
| `dotnet test Fiberish.SilkFS.Tests -c Release` | 14 passed, 0 failed |
| `dotnet test Fiberish.Tests -c Release` | 2613 passed, 1 existing skip, 0 failed |
| `dotnet test Podish.Wayland.Tests -c Release` | 49 passed, 0 failed |
| `node --test Podish.Browser/frontend/test/android-device-config.test.js` | 7 passed, 0 failed |

Eight managed test cases cover the real native overlay memory-context identities
and its total/free capacity before and after anonymous page allocation, write
and truncate; a tar-backed tmpfs import; independent Android boot tmpfs and
SilkFS `/data`; logical usage across reopen and quota reduction; and portable
profile/native argument validation. The final additional case verifies that
Software selection is restricted to native Android `/data`, leaving generic
volume configuration untouched. The Browser tests cover default quota,
explicit overrides, memory independence, selecting/clearing a persistent
volume, explicit legacy-zero vs omitted quota in saved profiles, and invalid
configurations. The pre-existing restart test is skipped
by the same condition as in the S03 baseline.

The current CLI also ran the existing ARM64 guest `statfs-capacity-probe.c`
with `--memory 1536M --fs-backend overlay-tmpfs`. The guest reported 393,216
4 KiB blocks (exactly 1536 MiB), 393,204 free initially, 393,200 free through
`fstatfs`, and 393,199 free after writing a further page. This tests guest
syscall output, not only the managed capacity helper.

## Stage 2 APK evidence

The input was the cached signed GLES TPS APK, package
`org.podish.tests.tps.gles`, activity `com.godot.game.GodotApp`:

* APK size: 488,771,816 bytes (466.13 MiB).
* SHA-256: `600ccc7b9b73fa21a515d4f463bc945a45b7ddd2e2a17669e5017a792427ba42`.
* Verified v1, v2 and v3 APK signatures; signer SHA-256:
  `13af192e7ab3e409445ab94a3f13a12ac248fda115d3bfcf8d2ae5c8289467ed`.
* Stage 2 Native rootfs tar SHA-256:
  `359acc83e6913313e98d332c467f230c59b20a35403ce0d2c74d5cc52797d0fe`.
* Stage 2 Browser lifecycle image metadata SHA-256:
  `22e24e355de1934e9bb84778dfa4b35fbfb55d2131781992491ca826722672c2`.

The test APK was supplied to the guest read-only, outside `/data`; it was
not preinstalled or copied into the package database. Install uses normal
`pm install --user 0 /system/etc/podish-game.apk`, then `pm path` and
`am start -W --user 0 -n org.podish.tests.tps.gles/com.godot.game.GodotApp`.
The diagnostics add only a probe script and the read-only input/adapters
necessary for the existing Stage 2 launch path. Reference inputs are not
modified. Cold restart uses a new guest session and the same independent data
volume. Separate fresh stores are used for the reduced-quota case.

### Native admission

The Release CLI was rebuilt for ARM64 with AArch64 JIT. The Stage 2 immutable
root was used with the established ANGLE/GLES lifecycle adapter and a fresh
SilkFS `/data`; the command omitted `--data-quota-bytes` to exercise the
runtime default. Guest `MemTotal` was 1,572,864 KiB, `/data` was mounted as
SilkFS, and `emulated;0` was mounted. `df -k /data` reported:

| Checkpoint | Total (KiB) | Used (KiB) | Available (KiB) |
|---|---:|---:|---:|
| Before install | 4,194,304 | 7,892 | 4,186,412 |
| After install | 4,194,304 | 557,244 | 3,637,060 |

Normal PackageInstaller returned `Success`, exit 0, in 42 s. The installed
`base.apk` size and guest SHA-256 matched the source exactly, user 0 package
was installed with UID 10077, and its data directory had that UID/mode 0700.
`am start -W` returned `Status: ok`, COLD, exit 0, TotalTime 8,321 ms,
WaitTime 8,548 ms. The guest renderer log identified OpenGL ES 3.0 ANGLE;
this does not establish a correct gameplay frame. A subsequent `pidof`
probe reported no process, so process continuity is not passed by this run.

The initial host-mapped-cache run's shutdown exposed a durability failure:
guest sync and final teardown reported `Failed to flush SilkFS inode 1909`. The
metadata snapshot passed SQLite quick_check and identified inode 1909 as
Launcher3's `databases/app_icons.db`; the guest also logged SQLite fsync
errors. This must not be reported as a clean shutdown. The failure occurs
in `SilkInode.FlushForShutdown`/dirty page flushing, not due to exhausting
logical quota (over 3 GiB remained). The existing VFS implementation and
S03 mount files are outside the S02 source scope. A second boot with
that same default-mode store exited before the probe with a host exception
in `SilkInode.WriteFromHost`, so that backend failed the cold restart gate.

The existing Software page-cache mode avoids host-mapped windows and uses
ordinary guest pages with SilkFS payload read/write/flush operations. Browser
OPFS already uses this mode. A fresh Native diagnostic run selected it
with `SILKFS_PAGE_CACHE_MODE=Software`: ordinary install succeeded, the
installed APK hash matched, `am start -W` returned 0 and Godot reached its
main loop. The app-owned sentinel and all three emulated-storage aliases
were verified; guest sync and shutdown completed with natural exit 0,
without the previous flush error. Quota after install was 4,194,304 total,
557,300 used, 3,637,004 available KiB; after marker writes it was 4,194,304 /
557,592 / 3,636,712 KiB.

The product now selects Software for the independent Native Android `/data`
only, matching the already existing Browser mode. This is a real supported
cache-backend choice, not a suppression of flush errors or a capacity trick.
Generic non-Android and other native volumes keep existing options. The
policy applies even if the global diagnostic cache-mode variable requests
HostMapped; guest cache pressure and I/O performance may differ. The
logical quota, payload persistence and ordinary PackageInstaller checks are
unchanged. Diagnostic cold reopen also verified the original installed APK
path, full hash, app-owned marker, and all emulated aliases before relaunch;
`df -k /data` before launch was 4,194,304 / 557,804 / 3,636,500 KiB.

### Final Native product policy (no global cache-mode override)

The CLI was rebuilt again after the per-volume selection change. With
`SILKFS_PAGE_CACHE_MODE` unset, a new 4 GiB default-volume install reported:

| Checkpoint | Total (KiB) | Used (KiB) | Available (KiB) |
|---|---:|---:|---:|
| Boot ready | 4,194,304 | 7,900 | 4,186,404 |
| Normal install complete | 4,194,304 | 557,296 | 3,637,008 |
| App and emulated markers committed | 4,194,304 | 557,588 | 3,636,716 |

`pm install` returned `Success`/0; guest SHA-256 and length of `base.apk`
matched the signed input. The package UID was 10077, the internal marker was
owned by that UID with mode 0600, and `/storage/emulated/0`,
`/mnt/user/0/emulated/0` and `/data/media/0` resolved to the same marker
inode and content. `am start -W` returned `Status: ok`/0, COLD, TotalTime
7,462 ms and WaitTime 7,777 ms. The guest probe returned 0, completed sync,
requested shutdown and the CLI exited naturally with status 0.

With the same independent store and a new CLI process, cold boot reached
user 0 unlocked. Before any relaunch (no reinstall), the APK path, length
and SHA-256 matched; UID/mode and both internal and shared external
markers matched (internal inode 2154, external alias inode 2156). The
probe also hashed the Godot-created GLES3 shader cache files before
relaunch. `am start -W` again returned `Status: ok`/0, COLD, TotalTime
7,567 ms and WaitTime 7,940 ms. The exact quota snapshots were
4,194,304 / 557,796 / 3,636,508 KiB before relaunch and
4,194,304 / 557,464 / 3,636,840 KiB before the second sync/shutdown.
The probe and CLI both exited 0. `df` and `stat -f` are the exact capacity
measurements; the Android `dumpsys mount` primary-size summary reports a
rounded value (8,000,000,000), not a filesystem quota measurement.

### Browser admission

The current Browser WASM was published successfully, with the 1536 MiB
profile and actual leased OPFS volume. This run uses the normal product
`StartAndroidDevice` entry and an omitted quota field; a separate device
explicitly sets 512 MiB. The supplied Stage 2 lifecycle image is read-only
with a test overlay for the APK and guest probe. No storage implementation
or graphics bridge is replaced in the test harness.

Initial browser origin storage estimate was 10 GiB, zero usage (the
estimate is advisory, not the guest quota). At guest boot readiness,
`df -k /data` reported the following, confirmed independently by `stat -f`
with 4096-byte blocks:

| Device | Total (KiB) | Used (KiB) | Available (KiB) | statfs total / available blocks |
|---|---:|---:|---:|---:|
| Default persistent | 4,194,304 | 2,220 | 4,192,084 | 1,048,576 / 1,048,021 |
| Explicit small | 524,288 | 2,208 | 522,080 | 131,072 / 130,520 |

The 4 GiB Browser profile installed the APK normally (`Success`, exit 0).
After install, actual `df -k /data` was 4,194,304 total, 553,824 used and
3,640,480 available KiB; `stat -f` returned 1,048,576 total and 910,120
free/available 4 KiB blocks. The installed APK length was 488,771,816 bytes.
`am start -W` completed COLD, exit 0, TotalTime 18,570 ms, WaitTime 18,958 ms;
GodotApp was the top resumed activity, but the focused window was immersive
mode confirmation. No gameplay-frame gate is claimed.

Before first close, the app-owned (10064:10064, mode 0600) marker and an
external marker were written and read via all three emulated-storage paths.
`emulated;0` was mounted; sync was run. The final first-session `df -k`
sample was 4,194,304 / 561,336 / 3,632,968 KiB. The actual allocated OPFS
APK payload hash matched the input (and was checked again after cold boot).
A fresh Chromium process using the same profile and origin reopened the
OPFS volume, booted user 0, verified the same package path and full length,
marker content/ownership/mode, mounted `emulated;0`, and all external
aliases. The target app process had `u0a64` on both runs; no reinstall was
performed. The probe emitted `COLD_PERSISTENCE_PASS`, and `am start -W`
returned 0, COLD, TotalTime 22,265 ms and WaitTime 22,598 ms. Cold `df -k`
was 4,194,304 / 562,664 / 3,631,640 KiB before launch and
4,194,304 / 563,096 / 3,631,208 KiB afterwards; corresponding statfs
available counts were 907,910 and 907,802 4 KiB blocks. The cold OPFS
base APK SHA-256 matched exactly. The product profile was unchanged
between sessions; final complete-source WASM also published successfully
in a separate output directory without replacing the artifact under test.

### Negative quota tests

On fresh, separate devices, the same unmodified signed APK was rejected by
ordinary PackageInstaller session creation with the exception
`java.io.IOException: Requested internal only, but not enough space`, from
`InstallLocationUtils.resolveInstallVolume`. Both `pm install` commands
returned 255 and did not produce an installed package. The Browser runner's
initial negative classifier matched only `INSTALL_FAILED_INSUFFICIENT_STORAGE`
and therefore recorded `passed:false`; the raw exception and exit code
establish the expected failure without changing that raw result.

| Platform | Configured quota | Before install (total / used / available KiB) | After failed install |
|---|---:|---:|---:|
| Native (final product) | 256 MiB | 262,144 / 7,924 / 254,220 | 262,144 / 7,940 / 254,204 |
| Browser | 512 MiB | 524,288 / 2,208 / 522,080 | 524,288 / 2,716 / 521,572 |

Both Native negative runs (initial and final product) also exited naturally
with status 0 after the probe's successful error-path checks and guest shutdown; the stopped store's SQLite
quick_check passed, with no foreign-key violations, empty WAL and no TPS
package data. The Browser post-failure statfs sample reported 130,374 free 4 KiB
blocks (taken separately while the guest was active). The Browser stop
control returned session exit 1; its raw console is retained for inspection. Neither test enlarges the quota or
changes Android install policy to get a result.

## Gate decision and evidence

**S02 storage gate passed** for the final independent 4 GiB Android data
configuration on both Native and Browser, including ordinary signed large
APK admission, launch, cold persistence, and true inadequate-space denial.
Native first/cold stopped-store audits show SQLite quick_check `ok`, no
foreign-key violations, empty WAL, unchanged app marker and Godot shader
cache bytes, and no SilkFS flush errors. Browser's raw first/cold harness
reports both passed and exits 0 overall; both guest probes exited 0 and
explicit stop yielded session exit 1. The full payload hash and actual
cold-reopen integrity, rather than that stop code alone, are the persistence
evidence.

This is not a gameplay or overall platform compatibility pass. Screenshots
show the Godot splash behind Android's full-screen confirmation; Native
logs show missing imported textures/menu resources, and Browser software
rendering reports RenderEngine fence/flush warnings. No visual gameplay
frame is established. This work does not claim to fix the generic Native
host-mapped SilkFS failure, change the S03 VFS implementation, or address the
frozen Native direct-Vulkan path.

Local verification directory: `podish-s02-verify.Oc9e8f` (under the temporary
storage root). Key evidence relative to that directory:

* `tests/*.log` and `tests/*.exit`: final managed regressions; Browser
  `frontend-test.log` contains the frontend result.
* `native/overlay-capacity/probe-final.log`,
  `native/final-acceptance.json` and `native/final-acceptance.exit`: final
  Native gate, including the three exact product trials.
* `native/product-{first,cold,negative}/trial/android-trial/output/`:
  guest capacity, install, start, and marker probes; `native/product-*-audit.json`
  includes stopped-store integrity checks.
* `native/first/` and `native/mark/`: initial host-mapped failure evidence;
  `native/software-{first,cold}/` preserve the explicit Software diagnostic
  control run. None were discarded or reclassified.
* `browser/browser-audit.json`, `browser/product/results.json`,
  `browser/product/{first,reopen}-guest.log`,
  `browser/installed-payload-hashes.txt` and `browser/small-adjudication.json`:
  real OPFS install/cold/negative admission results, with raw negative runner
  evidence retained.
* `browser/tested-runtime-sha256.txt`,
  `browser/complete-source-runtime-sha256.txt`, `native/cli-final-sha256.txt`:
  tested and final runtime build identity.
* `reference-input-check.log`, `scope-and-privacy-scan.txt`, `sha256.txt`
  and `sha256-check.log`: reference integrity, source scope/privacy check,
  and evidence self-verification. The manifest excludes tooling/cache
  intermediates as described in `manifest-scope.txt`.
