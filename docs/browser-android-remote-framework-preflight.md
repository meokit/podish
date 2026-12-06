# Pinned Android framework build: panther-x2 preflight

Baseline `e186f4fb`, 2026-12-06 CST. This is a read-only inventory
of the explicitly authorized Paseo host `panther-x2`, not a build
or an attempt to provision it.

Paseo `list_hosts` confirmed the registered destination was online
(`srv_h73l2cycBlX8`); remote workspaces and agents were empty. A
new terminal in `/tmp` was opened using Paseo's registered SSH endpoint.
Terminal commands were acknowledged but capture returned only the shell
prompt. The same endpoint's existing SSH configuration, authentication
and verified known-host entry allowed a direct read-only shell command.
The new terminal was closed. No remote agent, source checkout, image,
installation, download, mount, or configuration change was created.

The [captured read-only preflight](browser-android-egl-fence-evidence/panther-x2-preflight.txt)
establishes:

| Requirement | Actually observed |
|---|---|
| Host | Ubuntu 22.04, Linux **aarch64** |
| CPU | 4 logical CPUs |
| Memory | 3.8 GiB RAM, 2.5 GiB available at sample; 1.9 GiB swap |
| Scratch | Root filesystem 29 GiB total, **19 GiB free**; no separate candidate scratch mount |
| Build tools | Git/Make/Python available; repo, Git LFS, Java/Javac, Clang/Ninja, Docker/Podman and QEMU x86-64 absent |
| Sources/artifacts | No candidate pinned AOSP/ReDroid source, Soong entrypoint or services.jar found in bounded search |

The search used six configured/common host build roots (`/root`,
`/home`, `/opt`, `/srv`, `/mnt`, `/tmp`), each at depth ≤6
on its own filesystem and each subject to a 20-second limit. All
returned exit 0 with no matches. This is evidence of no discovered
reusable build tree, not an exhaustive claim about every conceivable
path.

There is no safe build plan on this host: the repository's pinned
AOSP/ReDroid procedure and source-only services helper require Linux
x86-64. The Android project's [current host sizing guidance](https://source.android.com/docs/setup/start/requirements)
for its latest source branch recommends 400 GB of disk and 64 GB RAM.
This is a sizing reference rather than a measured requirement for a
particular incremental Android 13 services build. Even compared with
the reference checkout alone (250 GB), the available 19 GiB is an
order of magnitude too small. A cold module-only build still requires
the pinned checkout, host tools and its dependencies; no measured
smaller preexisting source/output was present. Emulating x86 also
does not solve the storage/memory blocker.

**No large sync, build or artifact transfer was attempted.** The
actual source-built LMKD framework overlay and its same-image A/B
validation remain blocked until an appropriate already synced Linux
x86-64 build host is available (or provisioning is explicitly approved
with sufficient scratch and RAM). Do not use the prior modified ODEX
binary in place of the verified source artifact.
