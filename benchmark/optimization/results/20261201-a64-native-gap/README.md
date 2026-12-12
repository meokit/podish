# AArch64 Podish and native performance on Apple M5 Max

The native baseline runs the same Linux AArch64 ELF files, libraries and inputs directly in the same Mac's OrbStack Linux VM. The utility panel uses a Debian Bookworm root filesystem copied to VM-local tmpfs. Native CPU affinity is one VM vCPU for the panel and CoreMark and four for zlib and the Node worker fixtures. Podish uses one or four configured guest vCPUs at the corresponding widths. The Mac ran on AC power. It has 18 CPU cores, including six Super cores and 12 Performance cores. OrbStack exposed 18 vCPUs with a 4 KiB Linux page size, and macOS scheduled the host threads on its own cores. The panel has a 1 GiB Podish guest memory budget. Linux uses VM memory. The results include each stack's filesystem and scheduler costs.

Podish used a dual-guest Release build with Clang/LLVM 21.1.8, .NET 11.0.100, ThinLTO, both SMP modes and the 3 MiB baking preset. The reference revision is `9e7eddc3`. The default package adds the LLVM mode change and omits `JitMode` from each command. `DOTNET_TieredCompilation=0` on the Podish packages matches the earlier panel's timing configuration. The timed runs leave the two compiler workers, hot threshold of 64 and cache sizes at their runtime defaults. Each measured launch starts with an empty per-process JIT cache. Filesystem and image caches are warm after the excluded warmup, and output is verified separately.

Slowdown is Podish wall time divided by native wall time. Added time as a percentage is `(slowdown - 1) * 100`. Ratios shown below are medians of the paired ratios. Ranges show the smallest and largest measured paired ratios.

## Integrated delivery build

This package combines default region JIT, the 96-instruction ceiling for AArch64 page regions, and Darwin bulk directory enumeration. Every Podish command below uses the same native library and managed package and omits the JIT mode switch. Mac native CTest passed 15/15, including the AArch64 region budget and cross-page fallback regression. A separate coverage run of the default command published 29 regions, executed generated code in a parallel vCPU slice and recorded 1.399 compiler worker CPU seconds. Both V8 worker optimizations completed with the expected checksums.

The separately configured i386 LLVM suite passed default region, explicit region with zero and two workers, and CPU run options. Its unlowerable-root fixture uses two lowerable instructions before the locked operation so the expected compiled prefix meets the planner's minimum length. The corrected fixture also passed against the frozen library with explicit region.

The utility results use three alternating pairs after a warmup per arm. All 102 measured output hash checks passed. Throughput loss for a fixed quantity of work is `(1 - 1 / slowdown) * 100`. The equal-weight geometric mean slowdown is 13.54×. The submillisecond Linux rows have a 1 ms batch timer. [Delivery package and paired observations](measurements.json)

| Utility workload | Linux native ms per call | Delivery ms per call | Slowdown | Paired range | Throughput loss |
| --- | ---: | ---: | ---: | ---: | ---: |
| gzip | 38.200 | 143.200 | 3.72× | 3.69–3.78× | 73.1% |
| gunzip | 8.583 | 46.083 | 5.37× | 5.37–5.50× | 81.4% |
| sed | 9.000 | 106.750 | 11.86× | 11.47–12.18× | 91.6% |
| sort | 3.750 | 29.583 | 7.91× | 7.78–8.07× | 87.4% |
| sha256 | 3.375 | 29.000 | 8.59× | 8.49–8.63× | 88.4% |
| tar | 0.450 | 11.550 | 25.67× | 23.00–25.78× | 96.1% |
| du | 0.750 | 28.650 | 38.20× | 38.07–38.20× | 97.4% |
| ls | 0.333 | 11.125 | 33.38× | 33.25–33.38× | 97.0% |
| grep-fixed | 1.050 | 11.925 | 11.36× | 11.36–11.52× | 91.2% |
| grep-regex | 1.550 | 24.350 | 15.81× | 15.71–16.20× | 93.7% |
| node-minify | 50.500 | 1,342.500 | 26.79× | 26.29–26.85× | 96.3% |
| mawk-aggregate | 6.000 | 92.500 | 15.08× | 15.00–15.47× | 93.4% |
| diff-revisions | 3.067 | 28.667 | 9.50× | 8.87–9.56× | 89.5% |
| blind-perl-groups | 9.667 | 296.000 | 29.60× | 28.66–32.03× | 96.6% |
| blind-rev-lines | 11.667 | 262.000 | 22.43× | 21.83–22.51× | 95.5% |
| codegen-gzip-o1 | 4.917 | 41.167 | 8.37× | 8.20–9.27× | 88.1% |
| codegen-gzip-o3 | 5.000 | 42.750 | 8.55× | 7.58–8.77× | 88.3% |

### Applications

These applications use two opposite-order pairs on warm filesystem and image caches. Every invocation is a fresh process. The Make rows cover `make libz.a`. CoreMark's work rows cover 200,000 iterations with CRC checks. The four-worker Node work row spans the start gate through all results for 64 MiB, timed inside Node. The shorter asynchronous workload uses the launch interval. Launch measures the whole Podish CLI and the native Linux `taskset`/`chroot` command from inside the VM. All zlib archives, zlib self-tests, Node worker results, and concurrent TurboFan activity checks passed.

| Workload | Interval | Linux native s | Delivery s | Slowdown | Paired range | Throughput loss |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| CoreMark GCC | Work | 3.651 | 9.279 | 2.54× | 2.54–2.54× | 60.7% |
| CoreMark GCC | Launch | 3.653 | 9.708 | 2.66× | 2.65–2.66× | 62.4% |
| CoreMark Clang | Work | 3.558 | 11.054 | 3.11× | 3.10–3.11× | 67.8% |
| CoreMark Clang | Launch | 3.561 | 11.479 | 3.22× | 3.22–3.23× | 69.0% |
| zlib Make `-j1` | Work | 1.010 | 24.958 | 24.72× | 24.68–24.77× | 96.0% |
| zlib Make `-j1` | Launch | 1.296 | 31.853 | 24.57× | 24.50–24.65× | 95.9% |
| zlib Make `-j4` | Work | 0.275 | 9.665 | 35.15× | 34.82–35.48× | 97.2% |
| zlib Make `-j4` | Launch | 0.567 | 16.586 | 29.26× | 28.87–29.66× | 96.6% |
| Node asynchronous TurboFan | Launch | 0.054 | 1.813 | 33.83× | 33.62–34.04× | 97.0% |
| Node four-worker zlib | Work | 0.369 | 2.847 | 7.72× | 7.21–8.23× | 87.0% |
| Node four-worker zlib | Launch | 0.421 | 4.642 | 11.05× | 10.46–11.64× | 90.9% |
| Zstd Make `-j4` | Work | 4.125 | 105.478 | 25.57× | One pair | 96.1% |
| Zstd Make `-j4` | Launch | 4.191 | 106.959 | 25.52× | One pair | 96.1% |

Zstd adds one native-first pair on warm tools with fresh build trees. Both arms built the 33 C translation units and one assembly object with GCC 13.5.0 and four available vCPUs. The libzstd.a SHA-256 and 256 KiB round trip matched. [Zstd fixture and checks](../../../../docs/aarch64-zstd-build-benchmark.md#workload-and-measurement)

The same Clang release and source flags produced a separate bare macOS arm64 Mach-O. It took 3.532 s for the fixed CoreMark work, giving 3.13× Podish slowdown against macOS. The GCC and Clang CoreMark binaries have different instruction streams. In the separately timed initial default-region batch below, the Clang ELF took 10.446 s under Podish. The integrated build measured 11.054 s with that ELF. The fixed workload CRCs matched, and the native samples took less than the 10 seconds required for an official score. [Application observations and CoreMark executable hashes](measurements.json)

## Initial default region panel

Each arm starts one Bash process. Its timer wraps the repeated utility command, including its shell, fork/exec, ELF loader and output redirection costs. CLI and Bash startup, output checking and VM command transport are outside that work window. Short commands are batched so Bash measures a longer interval. The last output of every batch matched the earlier panel's frozen SHA-256. Five alternating pairs followed a warmup per arm. The `codegen-gzip` rows execute compiler-built gzip binaries on the same compressed input. [Frozen workload manifest](../20261126-default-3m/measurements.json)

| Workload | Native ms per call | Default region ms per call | Slowdown | Paired range |
| --- | ---: | ---: | ---: | ---: |
| gzip | 38.700 | 152.800 | 3.95× | 3.80–4.16× |
| gunzip | 8.667 | 46.583 | 5.41× | 5.29–5.50× |
| sed | 9.125 | 115.625 | 12.70× | 12.37–13.84× |
| sort | 3.833 | 29.917 | 7.80× | 7.61–8.16× |
| sha256 | 3.417 | 29.208 | 8.51× | 8.45–8.68× |
| tar | 0.500 | 11.550 | 23.10× | 22.60–23.30× |
| du | 0.750 | 31.900 | 42.53× | 42.20–43.60× |
| ls | 0.333 | 14.958 | 44.88× | 44.38–45.00× |
| grep-fixed | 1.050 | 11.975 | 11.31× | 11.19–11.52× |
| grep-regex | 1.550 | 24.450 | 15.77× | 15.61–15.87× |
| node-minify | 51.000 | 1,368.500 | 26.83× | 26.39–27.53× |
| mawk-aggregate | 6.000 | 94.167 | 15.64× | 14.76–16.47× |
| diff-revisions | 3.000 | 31.800 | 10.60× | 10.11–10.89× |
| blind-perl-groups | 10.000 | 277.667 | 27.77× | 27.23–29.31× |
| blind-rev-lines | 11.667 | 265.333 | 22.36× | 22.31–22.97× |
| codegen-gzip-o1 | 4.917 | 47.333 | 9.56× | 9.29–9.68× |
| codegen-gzip-o3 | 5.000 | 47.167 | 9.43× | 9.22–9.54× |

`ls` and `du` had the largest ratios. The median time difference was 14.6 ms per `ls`, 31.2 ms per `du`, 1.318 s per Node minify invocation, 268 ms per Perl invocation and 254 ms per `rev` invocation. The equal-weight geometric mean of the 17 medians was 14.12×. The Linux `ls` batch lasted 8 ms, so its 1 ms timer resolution limits the precision of the ratio. [Paired observations and workload checksums](measurements.json)

An isolated 32-round directory walk used a single static ELF process to call `openat`, `getdents64` and `close` recursively. It took approximately 1 ms on Linux, 175 ms with Podish JIT off and 181 ms in region mode. Fork with output redirection took 3, 96 and 101 ms in the respective arms. These spot checks separate part of the filesystem and process overhead from the user program's own initialization. The native intervals are close to the timer resolution.

The Mac native CTest suite passed 15/15. An untimed four-vCPU Node run omitted all JIT switches and produced 17 `arm_region_install` events, `arm_parallel_execute` and 1.466 compiler worker CPU seconds. Both asynchronous V8 optimizations completed and the worker output matched the reference.

## Initial application workloads

Three alternating pairs followed a warmup per arm. CoreMark measures its fixed 200,000-iteration loop. zlib `work` covers `make libz.a`. Each launch extracts and configures a fresh source tree, builds with GCC 13.5.0 at `-O3`, checks the archive SHA-256 and passes `make test`. Both zlib rows configure four vCPUs. The long Node 16.20.2 workload measures elapsed time from release of four worker threads to receipt of their results after round-trip checks across 64 MiB of data. The short Node workload exercises V8 concurrent optimization with two workers. Each Node run checked its worker results and recorded concurrent TurboFan activity and completion.

The launch rows compare a fresh Podish CLI with a fresh Linux `taskset` and `chroot` invocation timed from inside the VM. Launch includes completion and teardown and excludes transport to the VM. Node's long work timer uses `process.hrtime.bigint()` inside both environments.

| Workload | Interval | Native s | Default region s | Slowdown | Paired range |
| --- | --- | ---: | ---: | ---: | ---: |
| CoreMark GCC | Work | 3.629 | 10.175 | 2.80× | 2.79–2.84× |
| CoreMark GCC | Launch | 3.631 | 10.614 | 2.92× | 2.90–2.96× |
| CoreMark Clang | Work | 3.538 | 10.446 | 2.96× | 2.61–2.97× |
| CoreMark Clang | Launch | 3.540 | 10.889 | 3.08× | 2.73–3.09× |
| zlib Make `-j1` | Work | 1.012 | 25.121 | 24.97× | 24.82–25.06× |
| zlib Make `-j1` | Launch | 1.299 | 32.030 | 24.78× | 24.65–24.82× |
| zlib Make `-j4` | Work | 0.273 | 9.713 | 35.37× | 35.32–35.78× |
| zlib Make `-j4` | Launch | 0.564 | 16.701 | 29.69× | 29.32–29.72× |
| Node asynchronous TurboFan | Launch | 0.043 | 1.894 | 44.36× | 34.20–46.78× |
| Node four-worker zlib | Work | 0.363 | 2.899 | 7.98× | 7.62–8.55× |
| Node four-worker zlib | Launch | 0.416 | 4.691 | 11.21× | 11.15–11.98× |

The matching native macOS CoreMark build took 3.513 s. Podish's paired work slowdown was 2.96× [2.64, 3.00] against the macOS Mach-O. The CoreMark CRCs matched in every run. The native fixed workloads took under CoreMark's 10-second minimum duration for an official score. These rows report elapsed time for the fixed workload. [Raw paired results, image digests and executable hashes](measurements.json)

## Darwin directory enumeration

The managed candidate uses `getattrlistbulk` to retrieve names and file identities together. A cached regular file can use the returned identity for its directory entry when the identity and current visibility rules match. The sampled baseline scanner attributed 92.4% of managed-thread samples to directory enumeration, with 67% in `lstat` under that path. In three paired 64-scan batches the candidate was 2.37× faster. The native interpreter/JIT library was identical in the baseline and candidate packages.

The complete 17-workload panel then ran three alternating comparisons of the baseline, candidate and Linux VM, after a warmup per arm. All 153 measured output checks passed. Median paired elapsed change was −25.00% for `ls` and −10.34% for `du`. Across all 17 workloads, the geometric mean of the elapsed ratios was 0.980. In this set `sed` and Perl took 3.74% and 3.26% longer respectively. [Full paired directory optimization data](measurements.json)

The Mac managed HostFS and directory syscall filter passed 92/92. It includes a comparison of real Darwin bulk identifiers with `lstat`, symlink fallback, hard links and current visibility checks.

| Workload | Native ms per call | Baseline ms per call | Bulk enumeration ms per call | Paired elapsed change | Bulk enumeration / native |
| --- | ---: | ---: | ---: | ---: | ---: |
| ls | 0.333 | 14.833 | 11.125 | −25.00% | 33.38× |
| du | 0.750 | 31.850 | 28.550 | −10.34% | 38.07× |
| sed | 9.000 | 113.750 | 118.000 | +3.74% | 13.00× |
| blind-perl-groups | 9.667 | 275.000 | 284.000 | +3.26% | 28.72× |

## AArch64 region size screen

A scratch build varied the 192-instruction region ceiling with a process setting. The 96-instruction arm reduced the GCC CoreMark and gzip times by about 9–10% and the short Node minification workload by 2.35%. The two zlib pairs moved by less than 0.3% at that ceiling. The 64-instruction arm gave a smaller gzip and Node gain. The Clang CoreMark ELF took 6.36% longer at 96 in two opposite orders. Both CoreMark binaries passed the matching CRCs at both ceilings. The Mac native suite passed 14/14 with the 96-instruction ceiling. The selected ceiling applies to AArch64 page regions. [Paired ceiling screen and package identity](measurements.json)

| Workload | Sample sets | 192 instructions | 96 instructions | Paired elapsed change |
| --- | ---: | ---: | ---: | ---: |
| gzip, ms per call | 3 | 170.200 | 154.400 | −9.28% |
| Node minify, ms per call | 3 | 1,389.000 | 1,357.000 | −2.35% |
| zlib Make `-j4`, s | 2 | 9.729 | 9.720 | −0.09% |
| CoreMark GCC, s | 2 | 10.326 | 9.318 | −9.77% |
| CoreMark Clang, s | 2 | 10.617 | 11.293 | +6.36% |

Two opposite-order comparisons of 128 against 96 took 4.13% longer in gzip, 0.52% longer in Node minification, 9.44% longer on the GCC CoreMark ELF and 4.70% longer on the Clang ELF. The full output checks and CoreMark CRCs passed. The delivery package uses 96.

In a separate ELF capability check on the same rootfs, OrbStack exposed `AT_HWCAP=0x2fb3ffff` and `AT_HWCAP2=0x100184181`. Podish supplied zero for both. The two compiler-built gzip executables depended on libc and had no SHA-256, CRC or AES instructions in their disassemblies.

An isolated compiler spot used the same `deflate.i` and GCC 13.5.0 `cc1` with one vCPU. From the `cc1` call through writing its `-O3` assembly, native Linux took 0.266 s and Podish took 5.682 s in the interpreter, 5.420 s in exact and 5.524 s in region. All four emitted the same assembly hash. The interpreter and JIT arms therefore all show a substantial cost inside the compiler invocation with the driver, assembler and Make outside the timing window. [Compiler phase measurements and digests](measurements.json)

An epoch revalidation prototype passed 8/8 focused Mac tests. In a separate traced Node minify invocation, it recovered 20 of 20 initially rejected publications and made 71 installations. The control observed 16 rejects and 58 installations. With tracing off, the same-binary paired median elapsed change was −0.43% in minification and +0.40% in the 64 MiB Node work window. The delivery build retained the original publication validation. [Revalidation samples and trace counts](measurements.json)

## JIT coverage and workload phases

Separate instrumented runs used the 192-instruction ceiling. The counters divide retired guest instructions in generated code by all retired guest instructions for that CLI invocation. The total includes the launcher, application and verification processes. [Coverage and compiler counters](jit-attribution.json)

| Workload | Retired guest instructions, region | Exact coverage | Region coverage |
| --- | ---: | ---: | ---: |
| gzip | 378.7 million | 56.28% | 1.69% |
| `rev` | 76.1 million | 66.94% | 1.29% |
| Node minify | 696.7 million | 19.94% | 8.32% |
| zlib Make `-j4` invocation | 19.316 billion | 18.17% | 6.49% |

The zlib invocation compiled 333 new region recipes in 14.50 CPU seconds of LLVM IR preparation and code generation. A further 1.38 CPU seconds went to canceled region compilations. The exact arm spent 14.86 CPU seconds on 2,293 new recipes and hit 4,741 cached exact recipes, compared with 156 cached region recipes. Region code took 163.3 million branches within compiled regions and attempted 58.6 million external branch links, of which 56.8 million hit. LLVM object linking and materialization CPU remained below 60 ms in each arm. The compiler counters sum work across threads and show lower generated coverage at similar compilation cost over configuration, Make and post-build verification. The Make timer separately measures build elapsed time on the critical path. [Coverage and compiler counters](jit-attribution.json)

Separate one-vCPU GCC 13.5.0 `cc1` checks used the same preprocessed `deflate.i` on both systems and the integrated delivery package for Podish. Each mode ran once per compiler phase. The `-fsyntax-only` runs took 0.006 s on Linux and 0.177, 0.190 and 0.193 s in Podish off, exact and region, respectively, at a 1 ms timer resolution. The full direct `-fpreprocessed -O3` runs emitted identical assembly. Linux took 0.266 s and Podish took 5.682, 5.420 and 5.524 s in the same modes. The 20.77× region slowdown in the full check places a substantial gap inside `cc1` through assembly output, beyond the driver, preprocessing, assembler and Make. [Direct compiler observations](jit-attribution.json)

The frozen Node case resolves and reads the source, loads Terser, and minifies once. One matching phase check per system preserved the frozen stdout and generated JavaScript digest. From Node process startup, Linux and the delivery build reached JavaScript entry in 19 and 394 ms, reached module readiness in 48 and 1,055 ms, and finished minifying in 59 and 1,357 ms. The first minification after module readiness took 11 and 302 ms. In a separate 80-round version using the same input and digest, rounds 9–80 took 0.244 and 4.118 s. The gap persisted during both startup and repeated minification. [Node phase and publication observations](jit-attribution.json)

With the original 192-instruction ceiling, all 15 observed region publication failures in the single-round Node witness and all 108 in the 80-round witness had a changed global invalidation epoch while the other stamp fields and current member identities matched. A separate 96-instruction scratch experiment rechecked current member revisions and the captured instruction bytes after a stamp mismatch. In separate diagnostic runs it recovered 20 of 20 rejected publications and recorded 71 installations, compared with 58 installations under the original check. Eight focused native tests passed. Three alternating timed pairs gave a median elapsed change of −0.43% for the frozen minify case and +0.40% for the 64 MiB Node worker workload, with both ranges crossing parity. The delivery build keeps the original publication check. [Separate revalidation measurements](jit-attribution.json)

## Reproduction

Use the rootfs and frozen inputs from the [17-workload panel](../20261128-a64-generic-fusions/README.md). Copy the same rootfs into the VM's local filesystem with `tar` so symlinks, modes and file contents survive the transfer. Under VM-local tmpfs, mount `/dev` and `/proc` at each native chroot root. The application run additionally requires the GCC and Node images already present in the Podish image store. Copy the unpacked image files into separate VM chroots named `gcc` and `node`, and put the same `/coremark` ELF into the Podish CoreMark root and into the VM chroot named `coremark`. Place the generated zlib and Node fixture inputs in `/benchmark` in their respective native chroots.

```sh
python3 tests/aarch64/native-gap-panel.py \
  --manifest benchmark/optimization/results/20261126-default-3m/measurements.json \
  --rootfs "$PANEL_ROOT" --vm-root "$VM_ROOT/panel" \
  --dotnet "$DOTNET" --cli "$PODISH_DLL" --modes default \
  --warmups 1 --pairs 3 --output panel.json

# Include the baseline CLI when comparing a directory optimization package.
python3 tests/aarch64/native-gap-panel.py \
  --manifest benchmark/optimization/results/20261126-default-3m/measurements.json \
  --rootfs "$PANEL_ROOT" --vm-root "$VM_ROOT/panel" --dotnet "$DOTNET" \
  --baseline-cli "$BASELINE_PODISH_DLL" --cli "$PODISH_DLL" --modes default \
  --warmups 1 --pairs 3 --output panel-ab.json

python3 tests/aarch64/native-gap-apps.py --prepare-input "$ZLIB_ARCHIVE" --store "$PODISH_STORE"
# Copy the prepared files from "$PODISH_STORE/podish-native-gap-input" into the VM chroots.
python3 tests/aarch64/native-gap-apps.py \
  --coremark-root "$COREMARK_ROOT" --vm-root "$VM_ROOT" --store "$PODISH_STORE" \
  --dotnet "$DOTNET" --cli "$PODISH_DLL" --native-mac "$COREMARK_MACHO" \
  --modes default --warmups 0 --pairs 2 --output apps.json
```

For the Clang comparison, compile CoreMark source revision `1f483d5b8316753a742cbf5590caf5bd0a4e4777` with the POSIX port in each OS. On the Linux side add `-static`, producing the ELF shared by both Podish and native Linux. On macOS use the same Clang release and source options for the arm64 Mach-O. The system libc and object ABI differ. Place the Linux ELF at `/coremark-clang` in both CoreMark roots.

```sh
clang -O3 -march=armv8-a -DPERFORMANCE_RUN=1 '-DFLAGS_STR="-O3 -march=armv8-a"' -I. -Iposix \
  core_main.c core_list_join.c core_matrix.c core_state.c core_util.c posix/core_portme.c \
  -o coremark-clang
```

For the Zstd pair, stage the pinned release archive, `smp-zstd-build.sh` and `smp-zstd-roundtrip.c` together as `podish-native-gap-zstd` under the Podish store. Copy the same fixture files to `/benchmark` in the Linux GCC chroot. Use a fresh `/tmp/podish-zstd-benchmark` in each arm and run the native command inside the VM.

```sh
sudo taskset -c 0-3 chroot "$VM_ROOT/gcc" /bin/bash /benchmark/smp-zstd-build.sh 4

cd "$PODISH_STORE"
PODISH_PREFIX="$PWD/.fiberpod" DOTNET_TieredCompilation=0 PODISH_SKIP_BLOCKS_EXPORT=1 "$DOTNET" "$PODISH_DLL" run \
  --rm --log-driver none --vcpus 4 --fs-backend overlay-tmpfs --platform linux/arm64 \
  -v ./podish-native-gap-zstd:/benchmark:ro docker.io/library/gcc:13-bookworm \
  -- /bin/bash /benchmark/smp-zstd-build.sh 4
```
