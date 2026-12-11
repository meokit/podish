# Andish AOSP build runner isolation

The public Podish repository must not acquire a workstation's Docker socket,
home directory, SSH keys, private network, or credentials through an Actions
runner. Use a one-job runner in a dedicated KVM VM, then discard its writable
overlay. GitHub's [secure use reference](https://docs.github.com/en/actions/reference/security/secure-use)
warns against persistent self-hosted runners in public repositories.

## Host launcher

These files are for the trusted host operator, not code run by the build job.
The launcher uses a verified Ubuntu 24.04 Base rootfs as its local Docker
image, and installs supported distribution QEMU, iptables and iproute2.

The host container has only the dedicated VM directory mounted and access to
`/dev/kvm`. It is not privileged, has a read-only root filesystem, and drops
all effective/bounding capabilities before executing QEMU as a non-root user.
Its own network namespace denies outbound private IPv4/IPv6 destinations,
including LAN and Tailnet hosts, and permits public HTTP(S). The SSH forward
is published on the host loopback only. A private proxy may be used by the
trusted host operator to fetch pinned public resources, but is not exposed to
the VM or configured as a CI proxy.

A dedicated host directory has this layout:

```
config/
  Dockerfile
  vm-entrypoint.sh
  start-vm.sh
  new-overlay.sh
  launcher-image-id
vm/
  seed.iso
  prepared.qcow2
  disk.qcow2
downloads/
```

Verify the Ubuntu Base archive and the corresponding Ubuntu cloud image
against their signed checksums before import or boot. Build the local QEMU
launcher image, and record its content-addressed Docker ID in
`launcher-image-id`. The NoCloud seed contains an operator **public** SSH key
only. The disk is provisioned, tested, and safely shut down before renaming it
to `prepared.qcow2` and making it read-only. Do not register an Actions runner
in the prepared base.

`new-overlay.sh` creates a new QCOW2 writable disk backed by the read-only
prepared disk. It archives any prior overlay rather than deleting it.
`start-vm.sh` starts the launcher with the prescribed caps and mounts. It
refuses to replace an arbitrary or running container. The operator's SSH
connection is through the host loopback forwarding port 22242; pin the
generated guest SSH host key from the trusted serial console. Never forward
a personal SSH agent into the guest.

## Prepared guest inputs

The guest has a separate Docker daemon (not the host's) with the exact
previously qualified AOSP builder image. The source cache contains public
pinned AOSP and ReDroid Git objects only, not a user's source working tree,
trace logs, credential files, or host remotes containing credentials.
Restore the fresh checkout with `repo sync -l -d` and verify all project
revisions. The prepared VM also includes an official, checksum-verified
API-33-capable Android NDK and an official checksum-verified GitHub Actions
runner distribution, installed but not registered.

The repository variables are:

| Variable | Guest path/value |
|---|---|
| `ANDISH_AOSP_SOURCE` | `/opt/andish/aosp/source` |
| `ANDISH_REDROID_PATCHES` | `/opt/andish/aosp/redroid-patches` |
| `ANDISH_ANDROID_NDK` | `/opt/andish/ndk/android-ndk-r30` |
| `ANDISH_AOSP_BUILDER_IMAGE` | Exact VM-local Docker image ID, `sha256:...` |
| `ANDISH_AOSP_JOBS` | `24` on the reference guest |

The AOSP job runs the pinned builder **inside the VM** with networking disabled.
The raw image export uses the guest's own loop device support, not the host's.
The user inside this disposable VM may use guest sudo and guest Docker, so
the disk must never be reused after executing a potentially untrusted job.
Cloudflare credentials stay in the separate, hosted deployment job.

## One trusted job at a time

The image workflow is manual-only and its job accepts the trusted main
branch, including calls from the manual release orchestration. This is an
additional guard, **not** a sandbox boundary.

1. From a newly prepared overlay, register the verified runner distribution
   in the guest using an ephemeral registration and label `android-aosp`.
   Obtain a short-lived registration token with the authenticated operator
   tooling, pass it over the operator connection without logging it, and
   never copy a personal GitHub credential into the guest.
2. Leave it offline until the operator has deliberately queued the reviewed,
   main-branch image build. Verify the queued run's commit and event before
   starting the guest runner. Do not leave a general-purpose runner or an
   automatic re-registration service listening for arbitrary jobs.
3. Run the ephemeral listener as the dedicated unprivileged guest user.
   When its only job completes, GitHub unregisters it. Collect the
   checksummed GitHub artifact; then shut down the VM.
4. Create a new overlay from the unregistered prepared base for the next
   trusted build. Refresh and verify the runner binary or source inputs in
   a separate preparation session when pinned inputs change.

This is intentional operator-controlled provisioning, not an unattended public
repository runner service.

## Reference preflight

The first prepared VM used 24 vCPUs, 80 GiB configured RAM, and a 400 GiB
sparse disk. The public AOSP object cache was reused, restoring 1,147
verified project revisions without modifying the host's existing checkout.
The pinned guest-local Docker builder checked 48 patches across 20
projects; the NDK built an actual ARM64 software HWC; a disposable ext4
image mounted read-only in the guest. Public HTTPS connected while private
host/proxy connections were denied, and the host QEMU process had zero
effective/bounding capabilities and only the VM directory mounted.

These are provisioning checks, not evidence of a complete source build or
successful CI publication.
