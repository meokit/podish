# Release and Cloudflare Pages

This document covers the two publishing paths: the NativeAOT `Podish.Cli`
releases and the Browser app on Cloudflare Pages. Build inputs are pinned the
same way CI installs them; nothing here changes product behaviour.

## 1. CLI releases (three platforms)

Workflow: `.github/workflows/release.yml` (trigger: a `v*` tag or a manual
`workflow_dispatch` with a tag input). Three jobs publish the same commit:

| Job | Runner | Runtime | Upload |
|---|---|---|---|
| `publish-linux` | `ubuntu-latest` | `linux-x64` | `Podish.Cli/bin/Release/net12.0/linux-x64/publish/**` |
| `publish-macos` | `macos-latest` (arm64) | `osx-arm64` | `Podish.Cli/bin/Release/net12.0/osx-arm64/publish/**` |
| `publish-windows` | `windows-latest` | `win-x64` | `Podish.Cli/bin/Release/net12.0/win-x64/publish/**` |

The `publish-release` job packages them as

```
podishcli-<version>-linux-x64-nativeaot-publish.tar.gz(+.sha256)
podishcli-<version>-osx-arm64-nativeaot-publish.tar.gz(+.sha256)
podishcli-<version>-win-x64-nativeaot-publish.zip(+.sha256)
```

and uploads them to the GitHub Release for the tag (`--clobber` on rerun).

**`-m:1` is deliberate.** The project graph references the same native CMake
trees (`Fiberish.X86/build_native`, the Rust netstack target) from several
projects. On a clean runner two project instances would configure/replace the
same CMake cache concurrently; building one project at a time is slower but
deterministic.

Local check (macOS arm64, also covered by the CI macOS job):

```sh
dotnet publish Podish.Cli/Podish.Cli.csproj -c Release -r osx-arm64 \
  -p:PublishAot=true -m:1
# -> Podish.Cli/bin/Release/net12.0/osx-arm64/publish/Podish.Cli
```

The output is a single Mach-O arm64 executable (97 MB in the measured run)
and `--version` prints `1.0.0+<commit>`.

## 2. Toolchain pins in CI

`global.json` pins `12.0.100-alpha.1.26604.107` with `rollForward: disable`;
that build comes from ci.dot.net, not nuget.org, so `actions/setup-dotnet`
cannot resolve it. Every workflow installs it with
`scripts/ci/install-dotnet.py`:

1. `Podish.Browser/scripts/shared-toolchain.lock.json` (`inputs`, `role: sdk`)
   is the source of truth for the host archive (URL + sha256 + size). On macOS
   this is exactly the archive the Browser toolchain uses.
2. `scripts/ci/sdk-archives.json` carries the Linux and Windows archives for
   the same version (hashes computed from ci.dot.net and integrity-tested).
3. The script verifies sha256, extracts to
   `$PODISH_TOOLCHAIN/dotnet-<version>` (or `--dest`), appends the directory to
   `GITHUB_PATH`, and reuses an existing install unless `--force` is passed.

Rust is pinned to **1.99.1** in every workflow
(`dtolnay/rust-toolchain@master` + `toolchain: "1.99.1"`); do not use
`@stable`, which drifts per runner image.

Linux native dependencies are probed by `scripts/ci/install-clang.sh`:
`clang-20` when the image has it, otherwise `clang-19`, `clang-18` or `clang`,
with the matching `libc++`/`libc++abi` packages. The selected compiler
directory and `clang++ --version` are printed instead of assuming llvm-20
exists.

## 3. Cloudflare Pages

Workflow: `.github/workflows/deploy-pages.yml`, **manual `workflow_dispatch`
only** (no push trigger), environment `cloudflare-pages`, concurrency group
`cloudflare-pages-<ref>` with `cancel-in-progress: false`.

Inputs:

| Input | Meaning |
|---|---|
| `ref` | Git ref to build (default `main`) |
| `project_name` | Cloudflare Pages project |
| `r2_bucket` | R2 bucket for rootfs objects |
| `branch` | Optional Pages preview branch (empty = production) |
| `skip_upload` | Skip the R2 rootfs upload (default `true`: a checkout has no rootfs assets) |
| `rootfs_dir` | Directory with `image.json`/`indexes`/`blobs` to upload when `skip_upload=false` |
| `skip_deploy` | Build + validate only, no `wrangler pages deploy` |

Secrets (repository or environment): `CLOUDFLARE_API_TOKEN` (Pages:Edit +
Workers R2 Storage:Edit) and `CLOUDFLARE_ACCOUNT_ID`. The first step fails
explicitly and prints where to set them; it never skips silently.

The runner is `macos-14` because the pinned Browser toolchain lock is
`darwin-arm64`: the workflow bootstraps and verifies it with
`shared_toolchain.py`, then publishes **without** `--qualification`.

### Why Release only

Qualification builds export the tailnet relay data plane
(`PrepareTailnet…`, `PollTailnetRelay`), the tunnel/DERP/WireGuard probes and
the self-tests. Those are debugging tools, not a product surface: current
snapshots stop control updates and have no packet-filter/ACL, so they must
never be reachable from a public deployment. The workflow runs
`check_release_exports.py` explicitly after the publish, and
`deploy_pages.py` refuses to stage/deploy a tree that:

- contains any qualification export, or
- contains a development-only file from its forbidden list
  (`Podish.ControlProbe*`, `release-dns-gate.py`, `netstack-dns-self-test.py`).

Wrangler is pinned (`wrangler@4.42.0`) because the deploy script depends on
the `pages deploy` / `r2 object put` option shapes; bump it together with the
script.

The default publish directory of `deploy_pages.py` is
`artifacts/browser-publish/wwwroot`, matching `shared_toolchain.py publish
--out artifacts/browser-publish`.
