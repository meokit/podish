# AArch64 linked block cache for Browser

## Training and build

Build a native AArch64-capable Podish CLI with `-p:AArch64Jit=ON`. On a workload
that returns through the normal Podish run exit, pass
`-XX:WeightedProfilePath=/absolute/path/blocks.profile` and optionally
`-XX:WeightedProfileSamePage=on`. The profile samples each eligible block
once per `JitHotThreshold` entries, defaulting to 64. It records the raw
AArch64 words and decoded slot layout. Same-page records use page-relative
offsets to describe candidate links. Guest addresses and decoded pointers
bind at runtime, and the Wasm linker assigns static function indices.

Use the same [generator and options as the IA-32 block cache](instruction-specialization.txt).

```sh
cmake --build build/native/3m --target fibercpu_block_cache
build/native/3m/fibercpu_block_cache blocks.profile blocks.inc --top 2000

python3 Podish.Browser/scripts/shared_toolchain.py \
    --root "$HOME/.podish/toolchain/browser-shared" publish \
    --guest-arch aarch64 --linked-block-cache-file "$PWD/blocks.inc" \
    --out artifacts/browser-linked
```

The Browser switch passes `LinkedBlockCacheFile` to MSBuild and
`FIBERCPU_LINKED_BLOCK_CACHE_FILE` to CMake. Clang compiles the generated C++
with libfibercpu, and the Browser link resolves its function and table
references. The cache is opt-in at build time. The generated source is
trusted build input.

## Browser release profile

Andish (`aarch64`) and Podish Pages (`dual`) select the same 8,000-recipe
Android boot profile with `--android-boot-block-cache`. Use the same flag
with `shared_toolchain.py publish` to reproduce either release build locally.

[`android/profiles/browser`](../android/profiles/browser) contains the
899,675-byte compressed profile and its provenance and checksum manifest.
The publish command builds the host generator, verifies the compressed and
uncompressed profile, and checks the generated C++ against the manifest
before linking it into Wasm. It writes the manifest alongside `wwwroot`
as `android-boot-block-cache-manifest.json`. The profile and generated source
stay outside the served site.

## Guest relocation and control flow

- The runtime installs a handler on a new decoded RX block after matching
  the first instruction, instruction count and XXH3-128 digest of the
  canonical recipe. The digest covers the instruction words, sentinel and
  slot layout. The build generator rejects duplicate keys among selected
  recipes. The runtime keeps the digests and handler table. Guest PC, ADR
  and ADRP results,
  literal-load addresses and branch targets come from the live block or
  the operands bound by the existing decoder. BL and BLR use the live
  return PC.
- A statically known branch to another covered instruction in the block
  becomes a local C++ jump with guest instruction-budget accounting. The
  compiler lowers the jump to Wasm control flow. An unsupported suffix is
  replayed from its live decoded slot.
- When training identifies a same-page successor, the generated handler
  validates the existing live branch link and checks the destination
  handler. A match is a direct Wasm `return_call`. A valid link to another
  handler keeps the normal threaded dispatch. An unresolved link takes
  the existing slow path and can be reused on later visits.
- A cache miss can use the interpreter and online JIT. Static handlers
  follow the decoded block's mapping lifetime. The online Wasm table clear
  manages its dynamic range independently.

`X86_GetLinkedBlockHitCount` counts AArch64 handler installs.
`X86_GetLinkedPageRegionHitCount` counts AArch64 direct linked edges in
builds with `FIBERCPU_AARCH64_HOT_PROFILE`.
`FIBERCPU_LINKED_BLOCK_CACHE=0` disables installs and
`FIBERCPU_LINKED_PAGE_REGIONS=0` disables the direct same-page edges.

## Validation

The Emscripten `FIBERCPU_TEST_BLOCK_CACHE` fixture trains four recipes and
compares the linked handlers with the interpreter at two guest VAs above
4 GiB. It checks PC-relative operands, forward and backward branches,
budget handling, literal loads, suffix replay and a remap with changed
code. Wasm disassembly confirms direct `return_call` for the two generated
same-page edges.

A native run of the Android r83 bootstrap linker produced 50 block recipes.
The generated C++ had 23 local branch sites and 11 direct same-page edges.
The AArch64 Browser publish with that cache passed its shared-memory ABI
and release export audits. A Chrome smoke run with a warm OPFS image cache
produced the first WebGPU frame at 81.273 s, observed the init action for
`sys.boot_completed=1` at 96.462 s, and captured the Launcher desktop.

Use separate Android training and holdout boots for performance testing.
Compare verified cache hits, online JIT submissions, Wasm size and
instantiation, and time to the first usable Launcher frame. The
[persistent cache traces](browser-android-jit-worker.md#persistent-cache-across-android-boots)
cover dynamic tickets. Measure recurrence for these recipes in the holdout run.

## 1,000-recipe Android boot experiment with the original raw key

A 95-second Browser run in interpreter profiling mode at `JitHotThreshold=256`
recorded 29,512 distinct recipes. `--top 1000` emitted 870 full-block handlers and 130
prefix handlers, with 208 local branch sites and 526 same-page direct edges.
The native Wasm grew by 942 KiB raw and 144.5 KiB Brotli-compressed compared
with the unlinked training build.

In a separate diagnostics run, the cache installed 150,719 blocks in
2,440,915 lookups, using 996 distinct handlers. It executed 202,764,125
direct same-page tail calls. Lookup stages sample about 1 in 128 attempts.
After subtracting the paired clock-read baseline, the estimated time over
the run was 0.31 seconds, or 125 ns per attempt across all stages. The lookup
occurs when installing a newly decoded block.

| Lookup stage | Visits | Passed | Estimated total |
| --- | ---: | ---: | ---: |
| First-word filter | 2,440,915 | 742,807 | 68 ms |
| RX page check | 742,807 | 742,807 | Within clock noise |
| Recipe encoding | 742,807 | 742,807 | 91 ms |
| Exact recipe search | 742,807 | 150,719 | 147 ms |

The sampled diagnostics are enabled in a Browser publish with `--boot-profile`
and `--hot-profile`. The `[linked block cache]` lines appear when terminating
the run. The release build excludes the timing and distinct-recipe counters.
Set `FIBERCPU_LINKED_BLOCK_CACHE_REPORT=1` in a release run to log the linked
recipe and install counts on exit.

The first release A/B was invalidated after detecting `LINKED_BLOCK_TRAIN`
records in all four logs. The managed build had reused the training-mode
assembly after the temporary training source was restored. `JitMode=profile`
bypassed the cache in both arms. The lookup profile above came from a
separate diagnostics build that recorded live cache installs and direct
edges. Training logs, build inputs and lookup results are in the local
`artifacts/aarch64-linked-block-cache-1k/` directory.

## JIT-enabled boot follow-up

The rebuilt release contained none of the temporary training markers. The
first repeat used the same native Wasm, warm OPFS image blocks and cloned
Android data for both arms. The owner Worker sampled online Wasm JIT code
in both runs and multiple distinct cached handlers in the enabled arm.

| Milestone (s, guest clock for progress and host clock for frame and init) | Off | 1,000 recipes |
| --- | ---: | ---: |
| Zygote preload starts | 23.204 | 19.565 |
| Zygote preload ends | 31.025 | 26.007 |
| PackageManager ready | 45.481 | 38.077 |
| ActivityManager ready | 58.094 | 49.199 |
| First WebGPU frame (host) | 85.613 | 73.863 |
| Init boot-completed action (host) | 99.100 | 87.448 |

Interpreter handlers accounted for 45.4–48.3% of the sampled owner Worker
wall time across three windows in the off run. Integer handlers accounted
for 24.6% across those windows, and fast load/store handlers accounted for
12.7%. In the 20–42 s window the enabled run spent 17.9% in linked handlers
and 10.5% in online Wasm JIT bodies and dispatchers. The off run spent
24.8% in online Wasm JIT in that window. The off profiles identify one
shared unconditional branch body as `CachedBlock11`. The enabled profiles
include multiple distinct compiled blocks. The A/B profile windows use
host time, and guest phases advance at different rates in the two runs.

The reverse-order repeat observed successful compiler Worker results and
online JIT samples in both arms. The enabled arm sampled 654 distinct
linked bodies after excluding the shared branch symbol. Both pairs used
zero image network bytes.

| Pair | First WebGPU frame off / on | Init boot-completed action off / on |
| --- | ---: | ---: |
| Off then on | 85.613 / 73.863 s | 99.100 / 87.448 s |
| On then off | 90.465 / 72.257 s | 105.144 / 85.359 s |
| Mean | 88.039 / 73.060 s | 102.122 / 86.404 s |

The init milestone improved by 15.4% across the two profiled pairs. The
matched Wasm package controls the download size within each pair.

Both runs hit the 64 MiB per-address-space budget once and flushed about
303,000 live decoded blocks. The first event was at T+75.968 s in the off
run and T+67.639 s in the enabled run. The separate
[cache budget experiment](android-code-cache-budget.md#warm-webgpu-boot-64-versus-128-mib-per-address-space)
removed this local flush in both 128 MiB runs and gave inconsistent boot
timings. The follow-up profiles and runtime logs are in
`artifacts/aarch64-linked-boot-investigation/`.

## XXH3-128 capacity sweep

The compact table uses the first instruction, instruction count and the
XXH3-128 digest as its key. The training profile format still stores the
canonical recipe and can regenerate the version 2 C++ source. The 1,000
recipe release comparison reduced the main Wasm by 29.2 KiB raw and
11.9 KiB Brotli-compressed. The hash implementation is pinned to
[xxHash v0.8.3](https://github.com/Cyan4973/xxHash/releases/tag/v0.8.3).

The capacity trial used Chrome 158 on an Apple M5 Max. Every run started
from a clone of the same Chrome profile and used warm OPFS image blocks
with zero image network bytes. The compiler Worker log confirmed online
JIT in each run. The linked cache log confirmed the intended recipe count
and active installs.

| Recipes | Runs | First WebGPU frame median (s) | Init action median (s) | Native Wasm Brotli (MiB) |
| ---: | ---: | ---: | ---: | ---: |
| 1,000 | 2 | 72.424 | 84.963 | 1.580 |
| 2,000 | 2 | 69.556 | 81.625 | 1.685 |
| 4,000 | 2 | 68.522 | 79.363 | 1.864 |
| 8,000 | 2 | 67.576 | 77.829 | 2.249 |
| 16,000 | 2 | 67.555 | 79.000 | 2.947 |
| 29,512 | 2 | 67.999 | 78.409 | 4.016 |

The first four capacities ran in ascending order and then descending order.
The two larger capacities ran in the order 16,000, 29,512, 29,512, 16,000.
Measurements begin at navigation, including local delivery and Wasm startup.
The init timings plateaued around 8,000 recipes. The range at 8,000 was
76.469–79.189 seconds, compared with 78.841–79.160 at 16,000 and
76.082–80.737 at 29,512. The overlap leaves a sustained latency regression
unconfirmed. The full table added about 1.77 MiB of Brotli-compressed Wasm
over the 8,000-recipe build.
The raw timings and package sizes are in `artifacts/aarch64-linked-capacity/`.
