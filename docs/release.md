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

The runner is `macos-latest` because the pinned Browser toolchain lock is
`darwin-arm64`: the workflow bootstraps and verifies it with
`shared_toolchain.py`, then publishes **without** `--qualification` and with
`--guest-arch dual`. The default Linux image is i386; excluding it results
in an immediate ELF loader failure (process exit 1). The workflow stages the
actual Pages assets and smoke-tests the default console in real Chrome with
an embedded i386 executable before allowing deployment. Andish uses its own
AArch64-only workflow. Both releases use synchronous RunSlice scheduling,
and Android uses grouped JIT with an independent compiler Worker.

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

## 4. Andish Android release pipeline

Andish is independent of the Podish Linux Pages/CLI release. To produce both
runtimes from a fresh source image in one run, dispatch **Build Andish Android
release** (`android-release.yml`): the image job finishes before the macOS and
Browser builds run in parallel. Once an image artifact is available, the two
consumer workflows can also be dispatched individually. Its source image
producer is `.github/workflows/android-images.yml` (**manual only**, on the
trusted `self-hosted, linux, x64, android-aosp` runner). Provision a fresh
pinned clean AOSP checkout, matching ReDroid patch checkout, API 33 NDK, and
read-only ext4 loop-mount permission for the export step. Set repository
variables `ANDISH_AOSP_SOURCE`, `ANDISH_REDROID_PATCHES`, `ANDISH_ANDROID_NDK`
and optionally `ANDISH_AOSP_JOBS` (default 24) and
`ANDISH_AOSP_BUILDER_IMAGE` (a pinned image ID in a **guest-local** Docker
daemon). The image job only accepts a manual main-branch run. Provision a
fresh isolated one-job VM rather than a persistent public-repository
runner with access to host Docker or private networks; see the
[isolated runner runbook](../scripts/ci/isolated-runner/README.md).
A successful build exports the
matching Stage 2 images with preserved guest metadata, physically integrates
software Wayland HWC, preserves WebView in the Browser image, and uploads the
`andish-android-images` artifact. See
[image pipeline](android-image-pipeline-plan.md) for exact format and local
qualification fixtures. The release artifact is content-addressed, includes
both indexed stores and checksums, and is reverified by each consumer.

### macOS build and installer

**Build Andish macOS** (`android-macos.yml`) consumes the same verified image
artifact and produces `andish-macos-arm64` containing the standalone
`Andish-arm64.dmg`, package manifest and checksums. The runtime is built with
the AArch64 JIT and bundled with the software display dependencies and Native
image. See [macOS build and release contract](android-macos-release.md) for
local qualification, packaging, and signing/notarization requirements.

### Web build and deployment

Run **Build Andish Browser** (`android-browser.yml`) with the successful image
workflow run ID. By default it does **not** contact Cloudflare. It publishes
using the pinned shared Browser toolchain, audits the Release exports, verifies
the selected image bundle (historical fixture bundles are rejected), and
uploads two artifacts:

* `andish-browser`: the complete runtime, indexed Browser image, Android-only
  entry, checksums and a loopback server. Extract it and run
  `python3 serve.py --dir wwwroot`, then visit `http://127.0.0.1:8081`.
* `andish-browser-publish`: original audited Wasm publish for the deployment
  step (before compressing/staging for Pages).

To deploy, explicitly set `deploy=true`. The Browser build invokes the
independent **Deploy Andish Browser** workflow (`android-deploy.yml`) on
an Ubuntu runner; it does not need another Apple-silicon build runner.
For a deploy-only retry, dispatch that workflow with `image_run_id` and
`browser_run_id` identifying the previous successful artifact-producing
jobs. It restricts these inputs to manually dispatched main-branch
Andish release workflows and checks out the Browser producer commit.
The job uses the existing
`cloudflare-pages` environment by default (set repository variable
`ANDISH_DEPLOY_ENV` to use a separate environment). It needs the Cloudflare
account ID and Pages:Edit API token, plus a pre-created R2 bucket
(default `andish`) and bucket-scoped, read/write S3-compatible R2 credentials:

- `CLOUDFLARE_ACCOUNT_ID`
- `CLOUDFLARE_API_TOKEN`
- `CLOUDFLARE_R2_ACCESS_KEY_ID`
- `CLOUDFLARE_R2_SECRET_ACCESS_KEY`

The deploy job verifies the original publish and selected images again, creates
the dedicated Pages project if absent, deploys to its `main` production
branch, and attaches `andish.meokit.com`. If external DNS serves
`meokit.com`, provision the custom domain's CNAME to `andish.pages.dev`.
It does not replace existing unrelated DNS records. The final HTTPS smoke
check verifies the exact staged manifest and cache sidecar, COOP/COEP,
canonical R2 HEAD and Range reads, and first-block and index checksums from
`https://andish.meokit.com`. This is deployment evidence, not proof of Android
boot or successful guest Internet access.

For Browser producers with gzip pack support, the workflow passes
`--android-gzip-pack` to the deployment script. The verified Browser TAR
is encoded in independent 1 MiB blocks in temporary storage. The R2 S3
multipart upload path verifies the immutable `packs/<sha>.gzpack`, raw
TAR, and index objects before the Pages deploy publishes the manifests.
The raw TAR provides the Browser fallback and retains its original
file offsets. The HTTPS gate verifies the first and last gzip members
via exact Range responses and checks their decoded block hashes.
Deploy-only retries from older Browser producers retain their raw image
format. Use `--android-gzip-pack` with `--skip-upload --skip-deploy` to
exercise generation and staging in a local build.

`/android/image.json` and `/android/image-cache.json` live in the Pages
deployment. The content-addressed TAR, index, and pack URLs in R2 stay
usable by running clients across website upgrades.

The [planned Browser startup snapshot stage](browser-snapshots.md#预构建启动快照与发布管线)
exports from a booted Release Browser runtime. It pairs the snapshot with
its image and runtime artifacts, verifies a fresh-worker restore, and
publishes the immutable package to R2 before Pages exposes its startup
manifest.

**Release gating:** the workflow retains the existing prohibition on
qualification builds and debug probes. An image verification or deployment
smoke pass does not authorize exposing the experimental Tailnet data plane;
public user login/routing requires its own control-plane, authorization and
route-revocation tests.

### Local qualification status

Fresh ordinary and qualification Browser publishes, including the later
MSG_PEEK follow-up builds, passed the shared-memory ABI audit (37/37 modules). The release export checker accepted
the ordinary publish and rejected the qualification publish including the strict
live Tailnet entry point. A real Chromium check of the staged Andish root
confirmed the Android library, cross-origin isolation, and that asking for the
qualification login on a Release runtime does not initiate an external request.
The actual-size historical fixture projection used a 1,169,766,400-byte TAR
and a 1,397,220-byte index; both are R2 objects, not Pages assets. The local
bundle served an exact matching first 1 MiB range and the hashed index/manifest
contract. The release verifier still rejects that historical fixture. An
approved, clean source image build and the actual Pages/R2 production deploy
are separate gates.

The local real-image Browser smoke run used the fixture's physical WebView/HWC
store with the new ordinary Release runtime (before the later independent
MSG_PEEK follow-up). It accepted the image in 100.1 ms, rendered its first
Wayland frame in 158.3 s and showed Launcher wallpaper/search at 283.6 s.
The stop test received one terminal without firing the page timer. The
terminal code was 1, and the guest logged a scheduler/main-task failure on
stop; this does not establish graceful guest exit. See the
[actual frame](andish-release-evidence/browser-fixture-first-content.png)
and [result](andish-release-evidence/browser-fixture-result.json).

The post-MSG_PEEK ordinary Release output was also assembled into a local
historical-fixture Browser bundle with all runtime and image bytes, local
server, and checksum manifest; its full checksum listing verified. This
does not make the old source fixture eligible for publishing.
