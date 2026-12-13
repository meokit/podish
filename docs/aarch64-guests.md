# Linux AArch64 guests

Podish selects i386 or little-endian AArch64 from an executable's ELF class and machine. The same CLI can run both, including an `execve` that changes architecture. The ELF interpreter must match the executable. To pull an AArch64 image, pass `--platform linux/arm64` to `pull`. Guest processes use the shared VFS, scheduler and syscall services.

## ISA and ABI scope

The interpreter targets Armv8-A A64 user mode. It implements scalar integer and branch instructions, common register, pair and structure transfers, exclusive and selected LSE atomics, user-mode system registers, scalar floating point, and a subset of Advanced SIMD. CRC instructions and selected extensions are individually implemented. Half-precision format conversion supports the IEEE and Arm alternative formats. FP16 arithmetic, SVE, SME, privileged execution, and full conformance to an Arm architecture version are outside current coverage. AArch64 ELF auxiliary vectors advertise zero for HWCAP and HWCAP2.

The register file, virtual addresses, and Linux argument and return values are 64-bit. AArch64 uses the lower 39-bit user range, up to `0x8000000000` exclusive. The native MMU allocates three levels of 512 entries on demand for 4 KiB guest pages. The loader and the managed VMA allocator check the full range before mapping or accessing memory. AArch64 dynamically linked programs require an AArch64 userspace in their root filesystem.

The loader keeps the existing low-address stack, PIE, interpreter and vDSO placements. A fixed mapping or ELF segment can use the full range, and address selection can fall back above 4 GiB when the low window has no suitable gap. A `PROT_NONE` reservation creates a VMA without allocating the corresponding page tables or backing pages.

Instruction encodings and behavior follow the per-instruction encoding diagrams, constraints and Operation pseudocode in the [A64 ISA](https://developer.arm.com/documentation/ddi0602/latest/) and the [Arm Architecture Reference Manual](https://developer.arm.com/documentation/ddi0487/latest/). Linux userspace layouts follow the [ELF64 ABI](https://github.com/ARM-software/abi-aa/blob/main/aaelf64/aaelf64.rst), the [Linux syscall table](https://github.com/torvalds/linux/blob/master/scripts/syscall.tbl) and the [Linux arm64 signal implementation](https://github.com/torvalds/linux/blob/master/arch/arm64/kernel/signal.c).

## Build and run

With the SDK pinned in `global.json` and the repository's standard native toolchain installed, a normal Release build includes both guests.

```sh
dotnet build Podish.Cli -c Release
dotnet Podish.Cli/bin/Release/net12.0/Podish.Cli.dll run --rm --rootfs /path/to/arm64-rootfs /bin/sh
dotnet build Podish.Cli -c Release -p:FiberGuestI386=false
dotnet build Podish.Cli -c Release -p:FiberGuestAArch64=false
```

Standalone CMake builds use `FIBERCPU_GUEST_I386` and `FIBERCPU_GUEST_AARCH64`. Enable at least one. In a single-guest managed build the selected architecture is a compilation constant and syscall dispatch uses the concrete CPU type. ELF validation still checks incoming binaries. WebAssembly uses Berkeley SoftFloat. Native hosts can exercise the same arithmetic path with `-DFIBERCPU_AARCH64_SOFTFLOAT=ON`.

## AArch64 SMP

Enable SMP on a native host with `-p:FiberAArch64Smp=true` or standalone CMake with `-DFIBERCPU_AARCH64_SMP=ON`. Both switches default to off and exclude the SMP scheduler and memory paths from the default build. WebAssembly uses the single-vCPU path. A dual build can separately enable [i386 SMP](i386-guests.md).

```sh
dotnet build Podish.Cli -c Release -p:FiberAArch64Smp=true
dotnet Podish.Cli/bin/aarch64-smp/Release/net12.0/Podish.Cli.dll run --rm --vcpus 4 --rootfs /path/to/arm64-rootfs /bin/sh
```

`--vcpus` accepts 1–64 in an SMP build and defaults to 1. AArch64 `sched_getaffinity`, `getcpu`, `/proc/cpuinfo`, and `/proc/stat` report the virtual topology. Guest threads can move between vCPUs. Each vCPU executes on its own host thread, and the scheduler thread is vCPU 0. Running vCPUs check for pending owner work between short native instruction batches. A pending handoff can spin for up to eight microseconds on macOS and four microseconds on other native hosts before parking. Configurations with more vCPUs than available host logical CPUs park immediately. With one runnable task, vCPU 0 uses the normal single-task slice and services callbacks directly. Other vCPUs resume when there is parallel work.

In a full AArch64 round, a lane that uses its original 250,000-instruction budget can continue while another lane still has work in its original budget. The extra nominal budget is capped at 1,000,000 instructions if all selected lanes share one proven managed and native address space, or 250,000 otherwise. Continuation requires the configured vCPUs to fit within the process's available CPU count, an empty runnable queue after selection, no posted scheduler work, and no selected task with ptrace, single stepping or active CPU-time accounting deadlines. A live timer due by the end of the next two ticks also prevents continuation. The owner checks the current tick, any cascade boundaries in that window, and skips canceled timers. Once the last lane finishes its original budget, continued lanes return at their next short checkpoint. A service request can end the round sooner, and the owner still joins every lane before replaying a syscall or changing mappings. The [zstd build benchmark](aarch64-zstd-build-benchmark.md) measures the time lanes otherwise spent waiting at the end of budget-only rounds.

In an SMP-enabled build, external guest signals and explicitly urgent wakes, such as foreground terminal input, request an early return from active AArch64 slices. The scheduler publishes the work before requesting the stop and checks for pending urgent work when opening the next guest execution window. Parallel ARM lanes check for urgent work every 1,024 guest instructions and a solo ARM slice checks every 16,384 to keep longer interpreter and JIT chains. Both paths also check after completing a synchronous syscall. The owner still joins the lanes and applies the existing signal masks, ptrace rules and ready-queue policy. Solo slices retain direct memory mode, while a debugger single step or the one-instruction fault retry keeps its original execution guarantee. With i386 SMP disabled, a mixed round runs i386 on vCPU 0 for its usual slice or until a synchronous callback reaches the owner. The owner drains up to 64 urgent items per turn before servicing the ordinary ingress queue and ready tasks.

When all tasks are blocked, the owner waits for external work or the earliest live timer. If all remaining timer entries were canceled, the owner sleeps until the earliest sweep tick to release those entries. A finite scheduler run also bounds this wait by its tick limit.

### Syscalls and shared kernel state

A vCPU can complete a synchronous AArch64 syscall and resume guest instructions during its current slice. It uses the original 64-bit syscall arguments and writes the result to the current task. On Native, eligible identity and private futex calls use the [direct Rust entry](native-rust-kernel.md#direct-vcpu-entry). The managed dispatcher uses thread-local context for the active task and engine. A fallback leaves registers and guest memory untouched. A short private futex wait can resume on its own vCPU when a peer wakes it during the same slice. Longer waits keep the original ticket when the scheduler arms them after the join. In later rounds a worker can [claim an eligible parked task](native-rust-kernel.md#local-dispatch-of-parked-tasks) and resume it before the next join. Ptrace, single stepping, syscall tracing and custom interrupt handlers use the owner path to preserve their callback and restart semantics.

| State | Concurrent access | Mutation and lifetime |
| --- | --- | --- |
| PID/TID directory | Native workers resolve Rust registry slots under the corresponding managed root gate. See the [Native Rust kernel](native-rust-kernel.md). | vCPU 0 updates membership and retires tasks after workers finish using the previous snapshot. |
| Identity, time and topology | Worker handlers serve PID/TID, credential and process-group queries, real and monotonic clocks, `uname`, scheduling queries and read-only resource limits. | vCPU 0 changes credentials, process and signal state. CPU accounting clocks use the owner path so completed slices are included. |
| File descriptors | Native workers pin the file under the FD table gate, then release the gate before I/O. They can query or update eligible `fcntl` flags and seek regular files. Bounded reads and writes on eligible tmpfs files use an inode lock. Workers can also read immutable `O_RDONLY` OCI-layer data through overlay when cached, with cache misses and writable aliases handled by vCPU 0. | Workers serialize `dup`, `F_DUPFD`, `F_DUPFD_CLOEXEC` and eligible duplicate closes on the affected descriptor table. vCPU 0 handles final close, descriptor replacement and exec. Position changes serialize on the open file description. Inode locking also orders append and file contents across independent opens. |
| Guest user buffers | Approved calls preflight the complete resident ranges. Native copies use the same shared transfers as guest loads and stores. The copy can also use a newly published anonymous page once permissions and backing qualify. | vCPU 0 controls mapping changes, copy-on-write and executable aliases. Worker fault service can add an absent private anonymous page. A copy that would need to invoke a fault handler defers before changing guest data. |
| Signals, timers, blocking I/O and continuations | The task may continue executing until it needs a service or reaches a slice boundary. | vCPU 0 handles signal delivery, timers and wakeups, suspended syscalls, and C# service continuations. It also runs address-space maintenance at the boundary. |

With seccomp active, workers can serve the read-only queries above and eligible `dup`, `fcntl` and `close` calls only when the complete filter chain returns `ALLOW` for the original AArch64 syscall number, architecture, PC and arguments. The owner handles all other actions, including logging and traps.

Descriptor duplication looks up the source, chooses the lowest free slot, acquires a reference and publishes the new descriptor under the same table lock. A duplicate records its source number as a hint. Before removing a duplicate, the worker verifies under that lock that the source still references the same open file description and retains the lock through the reference decrement. This keeps final close and its callbacks on vCPU 0. Missing or reused sources, custom file types, FUSE flushes and inodes with lock state use the owner path.

Tmpfs `read`, `write`, `pread64` and `pwrite64` use the worker path for transfers up to 64 KiB when the guest buffer, open file and inode qualify. File mappings, notification watches, writes checked against a growth seal, resource-limit or signal handling, and writes that may reclaim memory use the owner path. Separate files can proceed concurrently. A shared open file description retains an ordered stream position for unpositioned I/O.

`readlinkat` can complete during a worker slice when the pathname and its directory entries are resident. The fast probe accepts up to 63 pathname bytes plus the terminator. It uses the normal path walker and search permissions with lookup limited to cached entries under tmpfs, immutable file layers, or overlays backed by those filesystems. Ordinary non-links return `EINVAL` without touching the output buffer. Cache misses, contextual links, external backends such as hostfs and Silk, and symlink buffers that need faults use the owner handler.

In a macOS LLVM exact zlib profile using `overlay-tmpfs`, workers completed 23,060 of 26,285 eligible `readlinkat` attempts. All completed calls returned `EINVAL` for cached non-links. Rounds first stopped by `readlinkat` fell from 24,003 to 2,789, and total early-stop rounds fell from 148,511 to 130,225. In a separate uninstrumented Windows interpreter run on the same backend, three rotated `make -j4` pairs showed a 1.075× paired build speedup (1.034–1.100×) and 1.067× CLI speedup (1.019–1.082×) over the preceding build. Every archive matched and passed the zlib self-test.

See the lock and round profiles, paired workload measurements, and reproduction commands in the [SMP performance investigation](aarch64-smp-performance.md).

This read window depends on existing resident mappings remaining stable until workers return. Concurrent replacement would need to pin the backing page for each reader, revoke permissions before reclaiming it, and wait for TLB and translated-code users to release old mappings. Copy-on-write installation and file truncation also need to coordinate with these readers and invalidations.

When only AArch64 SMP is enabled, i386 runs on vCPU 0. It can execute alongside AArch64 workers when their mapped addresses have no shared backing with a writer. The selector checks backing identity across different guest addresses and serializes writable shared file views when their isolation cannot be established. The i386 owner joins AArch64 workers before entering managed callbacks that could change memory or shared kernel state. Enabling both SMP switches lets either architecture use the same worker pool, subject to the same mixed-address-space isolation checks.

### Live anonymous faults and resident page cache

A vCPU can resolve and retry a restartable AArch64 store to an absent 4 KiB page of an ordinary private anonymous read/write mapping while its peers keep executing. The scheduler checks the native MMU and managed address space of every selected lane, including an i386 owner in a mixed round. When the faulting vCPU is the only active lane in its MMU, it installs the fresh backing directly and publishes an invalidation for inactive engines of the same address space. The runtime holds the backing for the lifetime of the mapping and keeps host-page metadata slots in stable segments as their table grows.

When several lanes share the MMU, workers provision zeroed backing outside a short per-address-space publication lock. Their managed bindings retain the backing before a bounded native table publishes the translation. Contenders for the same virtual page retry against the same backing. TLB hits and existing radix entries use the ordinary lookup. A miss can find the newly published page for data and atomic accesses. The runtime never changes an existing translation in this path, including a read-only zero-page mapping. At the next join, the owner promotes live entries into the radix table and alias index using nodes and index capacity reserved before publication. Promotion preserves the backing and dirty bits and runs before any owner callback, including callbacks from i386.

Pool slot selection and quota charging share the allocator lock, while zeroing runs outside it. When live admission fails, eligible workers can still reserve and zero backing for a retry on vCPU 0. The owner revalidates the VMA and private backing and discards stale reservations. A strict owner allocation can discard unused reservations before reclaiming pages. Protection changes, file and shared mappings, executable and locked mappings, inherited copy-on-write, tracing hooks, and reclaim use the owner fault path. Hard exhaustion in the native alias allocator follows the native runtime's existing policy. Guest quota exhaustion continues through the ordinary retry and reclaim path.

Immutable file-layer cache reads use a published slot directory. Borrowing and returning a page takes short locks on that page's reader state. The copy runs outside those locks, so readers can overlap, including on the same page. Ordinary eviction skips a borrowed page. A full removal or replacement withdraws the entry and transfers one backing pin to the last borrower if the old page is still in use. In-place tail truncation or transfer to a different owner drains the affected page first. Writers acquire the slot gate before the page reader gate, and the backing manager's gate is needed only if a withdrawal must retain an active borrower's page. Eligible reads require pooled backing with no writable alias. Mapping writers still run at safe points.

The managed tests synchronize live faults and check guest progress before owner replay, including two writes to distinct pages, contention on one page, cross-vCPU acquire loads, and two atomic increments of one word. Other cases cover existing zero and copy-on-write bindings, quota pressure, remapping before fault replay, and immutable cache withdrawal while two readers hold old backing. The guest fixture checks both page markers and untouched zero bytes. Compile it with AArch64 GCC and `-O2 -pthread -static`. Run `32768` pages per worker with `--vcpus 4`, adding fixture argument `--processes` for the forked-worker variant. A separate `PODISH_SKIP_BLOCKS_EXPORT=1` run with `--guest-stats-dir` reports live faults, shared-MM live faults, and the older prepared, committed and discarded counts. [First-touch fixture](../tests/aarch64/smp-fault-stress.c)

On Windows x64 with the interpreter, five rotated pairs touched and checked 131,072 guest pages (512 MiB) per run. With worker preparation, the median guest first-touch interval changed from 0.792 to 0.787 seconds and the CLI median changed from 1.396 to 1.383 seconds. The paired guest speedup was 1.006× (0.970–1.039×), within run-to-run variation. All runs produced checksum `5499705688064`. The separate stats run recorded 131,076 preparations and commits and zero discards across the full invocation.

Before live fault service, a separate Windows four-vCPU zlib `make -j4` diagnostic recorded 55,886 preparations and commits and zero discards across configuration, compilation and the self-test. The build produced the same checked archive as the timing runs below.

With live fault service on the same Windows interpreter host, zlib recorded 54,315 exclusive-MM live installs and 1,579 prepared owner retries. The Node 16.20.2 worker fixture recorded 4,911 shared-MM live installs and one prepared owner retry. Both workloads passed their existing checks. These counts cover the full invocation. Several faults can happen during one round, so live install counts differ from avoided round-stop counts.

Five rotated Windows pairs after warmup compared the final four-vCPU build against controls with identical native libraries. The forked fixture control disabled live faults. The threaded fixture and Node controls allowed live faults only when one vCPU used the address space. Both first-touch variants verified 131,072 pages (512 MiB) and checksum `5499705688064`. Node verified `2755658240,2063620608` in every run.

| Workload | Guest first-touch seconds | CLI elapsed seconds | Paired speedup for measured interval |
| --- | ---: | ---: | ---: |
| Forked first writes | 0.842 → 0.186 | 1.693 → 1.164 | 4.532× (3.421–5.301×) guest |
| Shared-MM first writes | 0.822 → 0.449 | 1.755 → 1.437 | 1.848× (1.444–1.983×) guest |
| Node workers | | 2.230 → 2.165 | 1.028× (0.998–1.046×) CLI |

Three rotated zlib `make -j4` pairs after warmup compared live faults with the same native library and live admission disabled. Make medians were 27.669 and 25.813 seconds, a paired 1.072× speedup (1.022–1.207×). CLI medians were 39.123 and 37.074 seconds, a paired 1.055× speedup (1.014–1.144×). Every run passed the zlib self-test and produced the same archive checksum.

### Shared memory and translated code

Naturally aligned shared 1-, 2-, 4-, and 8-byte transfers use host atomic accesses. Guest acquire, release, and barrier instructions apply the corresponding host ordering. Exclusive loads record the guest address and loaded bytes. An exclusive store compares those bytes atomically before committing a write. A write of the same value, or an intervening write followed by restoration of the original value, can leave the comparison successful. This is the same ABA limitation described for [QEMU's TCG exclusive operations](https://github.com/qemu/qemu/blob/master/docs/devel/multi-thread-tcg.rst).

Serial execution reuses one address-space cache for decoded blocks, links, and JIT installation state. Concurrent lanes in the same address space use separate caches. When a pure AArch64 round selects only one engine for a proven native and managed address space, that engine uses cache slot zero regardless of its physical vCPU. The slot can borrow the unused portion of the address space's parallel decoded-block budget after charging allocations retained by the other slots. Before the address space returns to shared or mixed execution, the owner restores the divided budget and releases any oversized slot with its decoded blocks and generated code. Address-space changes invalidate affected caches before those vCPUs run again. Executable backing with a writable alias in the same MMU uses synchronized instruction fetch until the alias is removed.

Native embedders opt into borrowing for a native MMU through `AArch64_PrepareParallelCodeCache`. After opting in, the MMU owner prepares the divided layout with `exclusive=0` after the last join and before sharing the MMU, changing the lane count for raw calls, or handing it back to unprepared `AArch64_RunSliceOnVirtualCpu` or `AArch64_RunCooperativeSlice` callers. Embedders that use the raw entry points throughout use the divided layout directly.

Native macOS arm64 builds can enable the direct emitter using `-p:AArch64Jit=ON` or `-DFIBERCPU_ENABLE_AARCH64_JIT=ON`. Select `-XX:JitMode=exact` for standalone prefixes or `-XX:JitMode=region` for same-page regions. Set `FIBERCPU_ARM_FAST_SHARED=1` to also compile code in shared-memory slices. Instructions that require interpreter handling resume at their original decoded slot. [AArch64 JIT options](instruction-specialization.txt)

The SMP acceptance runner exercises parallel Make/GCC and Node/V8 worker threads. The image store needs Docker Hub's `gcc:13-bookworm` and `node:16-bullseye-slim` images pulled for `linux/arm64`. [Acceptance runner source](../tests/aarch64/smp-acceptance.py)

```sh
python3 tests/aarch64/smp-acceptance.py --cli Podish.Cli/bin/aarch64-smp/Release/net12.0/Podish.Cli.dll --vcpus 4
```

On an AArch64 JIT build, pass `--jit-mode exact` or `--jit-mode region` to require code installation in a shared-memory slice. The native tests cover instruction behavior, address-space and cache changes, and shared-memory concurrency. The managed loader tests include two guest tasks sharing an address space across vCPUs.

```sh
cmake -S libfibercpu -B /tmp/fibercpu-a64-smp -DCMAKE_BUILD_TYPE=Release -DFIBERCPU_AARCH64_SMP=ON -DFIBERCPU_TEST_AARCH64=ON
cmake --build /tmp/fibercpu-a64-smp
ctest --test-dir /tmp/fibercpu-a64-smp --output-on-failure
dotnet test Fiberish.Tests -c Release -p:FiberAArch64Smp=true --filter 'FullyQualifiedName~Elf64LoaderTests'
```

### Validation

With four vCPUs, the AArch64 Make/GCC guest returned `make-check=171` and the Node 16.20.2 guest returned `node-check=2755658240,2063620608`. V8's trace recorded concurrent TurboFan optimization completing for both workers. These checks passed on Windows x64 with Podish's interpreter and on an Apple M5 Max running macOS 27.2.1 with the interpreter, LLVM exact mode, and LLVM region mode. The LLVM runs also recorded compiled AArch64 execution and CPU time in the background compiler workers.

The Windows x64 comparison used an AMD Ryzen AI Max PRO 390, .NET 11, and Clang 22.1.3. All variants used the Release AArch64-only build and had one runnable guest task. CoreMark used a static AArch64 ELF built by GCC 13.5.0 with `-O2`. Run that ELF with arguments `0x0 0x0 0x66 60000`. [Pinned EEMBC revision](../benchmark/coremark-static.md)

The SHA-256 workload ran `/bin/busybox sha256sum /usr/local/bin/node` in `docker.io/library/node:18-alpine` using `--fs-backend overlay-tmpfs --platform linux/arm64`. The input was 93,061,888 bytes and hashed to `121b6b8ae376f4de53592f1cca35ec4d4ee4691bb093dd650907e4eb7e6cef16`. Add `--vcpus 4` for the SMP variant of either workload.

The controlled repeat bound the launcher to Windows logical CPU 22 before starting each CLI and verified the child inherited that affinity. The table gives medians of three rotated CoreMark runs and six balanced SHA-256 runs per build.

| Build | CoreMark iterations/s | SHA-256 elapsed seconds |
| --- | ---: | ---: |
| Baseline `c26d9c19` | 3340.94 | 4.618 |
| SMP disabled | 3402.32 | 4.564 |
| SMP enabled, four configured vCPUs | 3311.62 | 4.716 |

CoreMark reports guest timing and validated CRCs `e714,1fd7,8e3a,bd59` in every run. SHA-256 timing includes CLI startup. The pinned SMP-enabled median was 0.88% lower for CoreMark and 2.12% longer for SHA-256 than the baseline.

The initial unpinned series had wider variation. Its three-run baseline, SMP-disabled, and SMP-enabled medians were 3235.55, 2983.15, and 2960.77 iterations/s for CoreMark and 4.573, 5.179, and 5.128 seconds for SHA-256. Individual SMP-enabled runs ranged from 2894.36 to 3342.25 iterations/s and from 4.614 to 5.734 seconds.

A subsequent repeat used three rotated runs per build on the same logical CPU after worker syscall dispatch was added. That four-vCPU build had 0.94% lower median CoreMark throughput and 1.89% longer median SHA-256 time than its SMP-disabled control. Every checksum matched. One SHA-256 run of the previous four-vCPU build took 9.589 seconds and remains in the sample.

| Build | CoreMark iterations/s | SHA-256 elapsed seconds |
| --- | ---: | ---: |
| SMP disabled | 3394.82 | 4.616 |
| Previous SMP build, four configured vCPUs | 3358.71 | 4.820 |
| Worker syscall build, four configured vCPUs | 3363.04 | 4.703 |

The repeat with cached `readlinkat` used three alternating pairs on logical CPU 22. Compared with a fresh SMP-disabled build, the final four-vCPU build with one runnable task had 1.01% lower median CoreMark throughput and 0.36% longer median SHA-256 time. All checksums matched. Individual SHA-256 pairs ranged from 0.19% to 6.85% longer.

| Final build | CoreMark iterations/s | SHA-256 elapsed seconds |
| --- | ---: | ---: |
| SMP disabled | 3396.16 | 4.737 |
| SMP enabled, four configured vCPUs | 3361.72 | 4.754 |

The same Windows host ran the Node worker workload with tracing disabled. Across five rotated measured runs per build after warmup, median elapsed times were 2.341 seconds at the baseline, 2.382 seconds with SMP disabled, 2.367 seconds with SMP enabled and one vCPU, and 2.216 seconds with SMP enabled and four vCPUs. Every run produced the same checksums.

A separate static AArch64 pthread program built by GCC 13.5.0 with `-O2` timed two workers from a shared start barrier through both joins. Each worker applied 50 million xorshift32 iterations to volatile local state, using shifts 13, 17, and 5 and seeds 17 and 18. The checksums were `2599871305,2960089664`. Median guest elapsed times across three rotated runs after warmup were 0.759 seconds at the baseline, 0.761 seconds with SMP disabled, 0.757 seconds with SMP enabled and one vCPU, and 0.473 seconds with SMP enabled and four vCPUs.

The macOS arm64 comparison used an Apple M5 Max, macOS 27.2.1, and LLVM 21.1.8. A static AArch64 CoreMark built by GCC 13.5.0 ran 200,000 iterations in LLVM exact mode with one runnable guest task. Each entry is the median of three rotated runs with tracing disabled. All runs validated their checksums.

| Build | Configured vCPUs | CoreMark iterations/s | Change from SMP disabled |
| --- | ---: | ---: | ---: |
| SMP disabled | 1 | 16,343.88 | |
| SMP enabled | 1 | 16,427.10 | +0.51% |
| SMP enabled | 4 | 16,265.45 | −0.48% |

The CoreMark repeat after worker syscall dispatch used the same LLVM exact workload. Its medians were 16,156.39 iterations/s with SMP disabled, 16,361.26 with one configured vCPU, and 16,311.88 with four configured vCPUs. The worker syscall build with four configured vCPUs was 0.96% faster than the repeat's SMP-disabled build.

The earlier Node worker comparison on the same Mac used five rotated runs with tracing disabled. All runs produced the expected checksums.

| Podish execution mode | SMP disabled | SMP enabled, one vCPU | SMP enabled, four vCPUs |
| --- | ---: | ---: | ---: |
| Interpreter | 1.502 s | 1.502 s | 1.493 s |
| LLVM exact | 1.546 s | 1.536 s | 1.581 s |
| LLVM region | 1.608 s | 1.597 s | 1.623 s |

The Node repeat after worker syscall dispatch used the same five-run method and verified the same checksums.

| Podish execution mode | SMP disabled | SMP enabled, one vCPU | SMP enabled, four vCPUs | Four-vCPU change |
| --- | ---: | ---: | ---: | ---: |
| Interpreter | 1.508 s | 1.514 s | 1.487 s | −1.43% |
| LLVM exact | 1.541 s | 1.562 s | 1.583 s | +2.73% |
| LLVM region | 1.614 s | 1.614 s | 1.616 s | +0.10% |

The same static pthread ELF ran in LLVM exact mode on this Mac. Across three rotated pairs, median guest elapsed time was 0.300 seconds with SMP disabled and 0.190 seconds with four vCPUs. Both builds produced the expected checksums.

### Parallel Make build timings

Use the same SMP-enabled Release CLI for each run. Pull the `linux/arm64` image before measuring and download the official `zlib-1.3.1.tar.gz` release archive. [zlib release archives](https://zlib.net/fossils/)

```sh
dotnet Podish.Cli/bin/aarch64-smp/Release/net12.0/Podish.Cli.dll pull --platform linux/arm64 docker.io/library/gcc:13-bookworm
python3 tests/aarch64/smp-make-benchmark.py --cli Podish.Cli/bin/aarch64-smp/Release/net12.0/Podish.Cli.dll \
    --zlib /path/to/zlib-1.3.1.tar.gz --repetitions 5
```

The runner alternates `make -j1` and `make -j4` on four vCPUs. It also runs zlib with one vCPU and `make -j4` to measure how much of the gain requires multiple vCPUs. Each run starts a fresh guest and builds in a new directory. The small fixture compiles five translation units and runs the linked executable. For zlib, the guest configures a static `-O3` build and times Make compiling 15 translation units and creating `libz.a`. The archive checksum and zlib self-test follow the timed build. CLI elapsed time includes guest startup, setup, and verification.

Both measured hosts used GCC 13.5.0 from the arm64 image manifest `sha256:4b7dec7edbee1a8fa73502fb4fa17634d1a71d2afd0ec3ccaae1372b9d2d28c3` with tracing disabled. The interpreter timings below are medians in seconds from five pairs per workload after warmup, with both orders represented. Speedups are the median and full range of the ratios within those pairs.

| Host | Workload | Make `-j1` → `-j4` | Paired Make speedup | CLI `-j1` → `-j4` | Paired CLI speedup |
| --- | --- | ---: | ---: | ---: | ---: |
| Windows x64 | Five translation units | 1.333 → 1.196 | 1.126× (1.061–1.151×) | 2.152 → 2.000 | 1.074× (1.051–1.088×) |
| Windows x64 | zlib 1.3.1 | 45.590 → 27.280 | 1.692× (1.609–1.742×) | 56.763 → 38.342 | 1.490× (1.438–1.534×) |
| macOS arm64 | Five translation units | 0.785 → 0.817 | 0.961× (0.950–0.969×) | 1.230 → 1.262 | 0.974× (0.966–0.978×) |
| macOS arm64 | zlib 1.3.1 | 24.305 → 12.582 | 1.932× (1.924–1.957×) | 30.567 → 18.806 | 1.624× (1.618–1.637×) |

Zlib with one vCPU and `make -j4` took 47.090 seconds in Make and 58.137 seconds end to end on Windows, and 24.755 seconds in Make and 30.967 seconds end to end on macOS. On macOS with four vCPUs, the CLI process used 2.51 CPU-seconds per elapsed second at `-j4`, up from 1.04 at `-j1`. The CPU measurement includes the runtime as well as the compiler. Windows process CPU accounting varied sharply with job count, so the Windows comparison uses elapsed time. The small fixture finished near one second in Make and had much less work to distribute.

In LLVM exact mode on macOS (`--jit-mode exact`), zlib Make medians were 23.293 seconds with four vCPUs at `-j1` and 13.431 seconds at `-j4`, a paired 1.738× speedup (1.702–1.770×). CLI elapsed medians were 29.691 and 19.997 seconds, a paired 1.489× speedup (1.461–1.510×). The one-vCPU `-j4` control took 23.688 seconds in Make and 30.114 seconds end to end. The five-file fixture took 0.858 and 0.857 seconds in Make at `-j1` and `-j4`.

The zlib repeats with worker syscall dispatch used three rotated pairs per host and execution mode. Both Windows Make medians were about 3% longer than in the earlier series.

| Host and execution mode | Make `-j1` → `-j4` | Paired Make speedup | CLI `-j1` → `-j4` | Paired CLI speedup |
| --- | ---: | ---: | ---: | ---: |
| Windows x64 interpreter | 47.109 → 28.153 | 1.655× (1.523–1.745×) | 59.062 → 39.623 | 1.469× (1.383–1.550×) |
| macOS arm64 interpreter | 24.358 → 12.615 | 1.931× (1.913–1.955×) | 30.649 → 18.900 | 1.622× (1.609–1.638×) |
| macOS arm64 LLVM exact | 23.233 → 13.225 | 1.757× (1.748–1.782×) | 29.692 → 19.823 | 1.498× (1.490–1.513×) |

In the Windows interpreter repeat with cached `readlinkat`, three rotated pairs used the same final CLI and four configured vCPUs throughout. The Make median fell from 45.734 seconds at `-j1` to 26.538 seconds at `-j4`, a paired 1.730× speedup (1.521–1.762×). CLI medians were 56.864 and 37.620 seconds, a paired 1.518× speedup (1.375–1.533×).

Every small run returned `make-check=171`. The zlib self-test passed and `libz.a` hashed to `5667f830a5b2c3827ee0393f736a8dac4f93ca22ba00a4f2782fe964d18f118d` across both hosts and all job counts.

### Parallel syscall timings

Build the guest stress program with AArch64 GCC 13.5.0 and `-O2 -pthread -static`. Run it with `clock 100000`, `fd 100000` or `dup 100000` using `--vcpus 4` and `-XX:JitMode=off`. The program times four pthread workers from a common start barrier through their joins. Each worker runs 100,000 iterations. The clock workload checks `gettid`, `sched_getscheduler` and monotonic `clock_gettime` on every iteration. The file workload writes and reads 256 bytes of checked data through a separate resident memfd per worker. The duplicate workload alternates `dup` and `F_DUPFD_CLOEXEC` in a shared descriptor table, checks the descriptor flags and worker-specific byte, then closes the copy. The expected checksum at 100,000 iterations is `1000000`. [Stress program source](../tests/aarch64/smp-syscall-stress.c)

On the Windows x64 host above, five rotated pairs compared the previous SMP implementation, which dispatched each syscall on vCPU 0, with the worker syscall path. Both builds used four configured vCPUs and ran the same guest binary with tracing disabled. Each pair ran after warmup. Every clock run returned checksum `1000000`, and every file run returned `60400000`. These measurements used unsealed files and preceded the final growth-seal guard.

| Workload | Median guest elapsed seconds, previous → worker dispatch | Paired guest speedup | Median CLI seconds, previous → worker dispatch |
| --- | ---: | ---: | ---: |
| Identity, task lookup and clock | 0.834 → 0.129 | 6.39× (5.33–7.68×) | 1.545 → 0.874 |
| Positioned I/O on four memfds | 0.906 → 0.226 | 4.04× (2.68–4.34×) | 1.664 → 0.966 |

In the same comparison, the five-file `make -j4` workload took 1.198 versus 1.216 seconds in Make and 1.988 versus 2.025 seconds end to end. The untraced Node worker workload took 2.202 versus 2.241 seconds end to end. Both ran five rotated pairs and verified their checksums.

## Interpreter and specialization

The fixed-width decoder indexes 256 buckets with bits 31–24, tests the candidate encoding masks, checks reserved operands and extracts fields. Lowering binds the operation to a handler. Integer and memory variants specialize common widths, operations, shift and addressing modes. Scalar FP and SIMD lowering classify their instruction families before execution. Hot operand and fusion plans use the very same integer and memory kernels. The x86 decoder retains the opcode maps, prefixes, and ModRM tables its variable-length encoding requires.

The decoder uses `DecodedInstruction` during lowering and writes `DecodedOp` records into a `BasicBlock`. A `ScalarHandlerFunc` implements the scalar fallback.

The `HandlerFunc` calling convention passes CPU state, the current `DecodedOp`, the remaining budget after the block, and NZCV. Configure `-DFIBERCPU_AARCH64_MICRO_TLB=ON` (default `OFF`) to also pass the register micro-TLB tags and addend before NZCV. The active CPU state holds the software TLB pointer. Nested runs restore the outer run's TLB pointer and frame on return.

A build can pass up to three guest GPRs as write-back arguments. Set `-DFIBERCPU_AARCH64_PIN_REGISTERS=SP,X0` in CMake or `-p:AArch64PinRegisters=SP%2CX0` in a managed build. The default `AUTO` setting pins `X0,X1` on supported ARM64 Clang builds (`preserve_none` and `clang::musttail`, excluding Emscripten) and disables pins elsewhere. The single-register settings `-DFIBERCPU_AARCH64_PIN_REG=9` and `-p:AArch64PinRegister=9` still select X9 when the list is `AUTO` or empty. Pass `OFF` as the list to explicitly disable pins. With `-DFIBERCPU_AARCH64_PIN_TOUCH_SPLIT=ON` (default `ON`), decoded integer, load/store, and compare-branch instructions whose operands do not touch any pinned GPR lower to pin-free generic handlers while still forwarding the pinned arguments unchanged through the ABI.

Built-in instructions bind directly to a `HandlerFunc`. Register-only SIMD, scalar FP and system handlers use the dispatch copies of NZCV and the configured write-back GPRs. On little-endian arm64 hosts, byte-vector pairwise min/max and equality use NEON. On little-endian non-ARM hosts, those handlers and the integer arithmetic, shift, reduction, permutation and table lookup kernels use SIMDe. The interpreter masks inactive lanes and updates guest FPSR.QC for saturating arithmetic. Floating-point operations retain their guest FPCR and FPSR handling through the host floating-point environment or SoftFloat. SIMD structure loads and stores use the interpreter's precise memory paths. `RunScalarHandler` adapts scalar-only bindings supplied by a profiling client.

The decoder scans each block backward for NZCV reads and writes. All four flags are live on block exit and at instructions that can fault or call an observer. When a later writer kills every output of an integer flag producer, lowering selects a handler that omits that write. Carry-consuming arithmetic still reads the incoming C. The word cache retains the precise handler for single steps and short budgets. Use `-DFIBERCPU_AARCH64_DFE=OFF` for a control build.

AArch64 uses the same block arena and backing-page invalidation policy as i386. Its block index keys executable host backing and the full guest PC. A 128-entry lookup cache precedes the page index. Both guests charge actual decoded block allocation bytes against `BlockCacheSize`, which defaults to 64 MiB. A managed AArch64 address space has one serial cache with that budget. Its parallel vCPU caches share a second budget of the same size. The owner divides that budget when more than one lane can run the address space or the round has an i386 owner. A managed address space can therefore allocate up to twice `BlockCacheSize` for decoded blocks when both cache scopes are active. Single-vCPU and SMP-disabled runs use the serial budget. Budget pressure exits the interpreter before releasing the arena. The next native run performs the pending flush. One instruction can retire through the scalar path when a block cannot fit.

The parallel budget charges the requested block bytes of every retained slot, including cold slots. Arena slab rounding, index storage, and the separate LLVM executable arena also contribute to host memory use.

The decoder emits a 16-byte `DecodedOp` for compact operands and a 32-byte slot for wide operands and bound addresses. Each slot carries its guest instruction ordinal. The interpreter recovers the PC from the block start and that ordinal, including at the interior of a fused sequence. Non-entry architectural NOPs are folded out of the slot stream. The block footer keeps the original words and any scalar fusion bindings. The guest budget still counts folded NOPs. A bounded run can stop at a folded NOP, and a branch directly to its PC starts a new block. Block binding precomputes ADR, ADRP, literal and immediate branch addresses. ALU handlers carry the remaining budget unchanged and an early exit refunds the unretired suffix. Each block has distinct taken and fallthrough links. A link loads the target entry and metadata together, validates the target PC and block validity, charges the budget, and tail-dispatches across executable pages. A cold lookup either installs the link and tail-dispatches or returns control to the decoder. A budget shorter than the target block uses bounded dispatch.

The managed runtime invalidates cached targets after host-side code changes. For example, `VMAManager.NotifyFileContentChanged` sends `ResetCodeCacheByRange` to the affected engines. Native remaps, removal of execute permission and guest writes through a writable alias invalidate blocks through the backing-page index. A stale link then fails its target validity check. The standalone callback interface, which has no managed invalidation protocol, keeps a per-run cache and checks bytes before reusing a block.

Loads, stores, SIMD structure transfers, exclusive and atomic instructions, and DC ZVA probe the software read and write TLB tables directly by default (or via the optional register micro-TLB when `-DFIBERCPU_AARCH64_MICRO_TLB=ON`). Atomic and exclusive handlers check the required permissions before updating guest state, so a miss can replay the current instruction through the MMU callbacks. A hit in the software read or write table (or optional register micro-TLB) performs the transfer inline. Each software data table defaults to 1024 entries and uses the `FIBERCPU_DATA_TLB_ENTRIES` CMake setting. When the register micro-TLB is enabled, an L2 hit promotes both tags and the addend into the handler ABI. The write table only holds dirty pages that require no write interception. The fast probe checks the entire page tag, address range and transfer width. A miss tail-calls replay at the current instruction before updating a register or guest memory. Replay publishes PC, NZCV and the pinned GPRs before a possible callback. A callback-free replay resumes the block. A transfer through the MMU slow path refetches the next instruction.

The compiler attribute probe for tail dispatch is shared with x86. Compilers without guaranteed tail calls use bounded dispatch. See [baked instruction variants and training](baked-instruction-variants.md) for profiling and regeneration.

## Linked handler code generation

On Apple Clang 21, the default Release AArch64 handler ABI (`FIBERCPU_AARCH64_MICRO_TLB=OFF`, `FIBERCPU_AARCH64_PIN_REGISTERS=AUTO`) uses `x20` for CPU state, `x21` for the slot, `x22` for the budget, `w23` for NZCV, and `x24`/`x25` for the default pinned guest `X0`/`X1` (with `FIBERCPU_AARCH64_MICRO_TLB=ON`, `x23` and `x24` hold the micro-TLB tags and addend, `w25` holds NZCV, and pinned guest GPRs follow in `x26`+). The inspected branch hit uses one link load, a paired `ldp` of the target header, validity and budget checks, and `br` through the loaded entry. The inspected 32-bit load and store handlers perform the access and tail-dispatch on a hit. Branch misses use a direct tail branch to `ResolveBranchTargetSlow`, and transfer misses use a direct tail branch to `MemoryOpGeneric`. The inspected hot entries have no stack frame.

To reproduce a probe, add an instruction's numeric encoding to an AArch64 version-1 plan (`entries`, each with `word` and `count`). Provide `pairs` or `sequences` to emit fused entries. Configure `FIBERCPU_AARCH64_OPERAND_PLAN_FILE` with this plan, build Release and resolve `BakedHandler`, `LoadStoreHandler`, `ResolveDirectBranchTarget`, and `MemoryOpGeneric` with `nm -n -C libfibercpu.dylib`. Pass the symbol's start and the next symbol's address to `xcrun llvm-objdump -d --no-show-raw-insn --start-address=... --stop-address=... libfibercpu.dylib`.

## Cache and TLB counters

Build with `-DENABLE_TLB_STATS=ON` and export the workload process's counters with `--guest-stats-dir`. Set `PODISH_SKIP_BLOCKS_EXPORT=1` for a counters-only run and `exec` the measured program when a shell prepares input and output. The `native_stats` field in `summary.json` contains direct-link hits, slow link resolutions, cross-page hits, link misses, dispatcher lookups, block allocations and bytes, memory replays, and individual L1/L2 TLB probe totals. Equal cache limits apply to allocation bytes. Code shape, block length and guest placement can change the number of blocks and TLB conflicts under that limit.

## Reproduce validation

```sh
cmake -S libfibercpu -B /tmp/fibercpu-a64 -DCMAKE_BUILD_TYPE=Release -DFIBERCPU_TEST_AARCH64=ON
cmake --build /tmp/fibercpu-a64
ctest --test-dir /tmp/fibercpu-a64 --output-on-failure
tests/aarch64/run-native-differential.sh
tests/aarch64/run.sh dotnet "$PWD/Podish.Cli/bin/Release/net12.0/Podish.Cli.dll"
tests/aarch64/run-qemu-tcg.sh /path/to/qemu-v10.1.0 dotnet "$PWD/Podish.Cli/bin/Release/net12.0/Podish.Cli.dll"
dotnet test Fiberish.Tests -c Release
dotnet test Fiberish.X86.Tests -c Release
```

The native differential runner requires an AArch64 host. It assembles the corpus, seeds architectural inputs reproducibly, and compares real hardware with the interpreter, including the exact baked path for eligible instructions. Reserved encodings, faults, SMC, cache behavior, budget boundaries and callback reentry have separate probes. The ELF fixtures exercise static, PIE, PT_INTERP and cross-architecture exec. The QEMU helper compiles selected upstream tests and compares the same Linux ELF's output and exit status with native arm64. It requires Zig and access to the native Linux oracle described in its usage. These sampled tests leave untested encodings and state combinations. The managed suites exercise the Linux signal frame and device layouts as well as existing i386 behavior.

For a reproducible guest-to-guest benchmark, compile both CoreMark binaries from the same EEMBC checkout and run them alternately through one Release CLI. Use enough iterations for both guests to satisfy CoreMark's ten-second validation rule.

```sh
python3 benchmark/compare_guest_coremark.py --coremark /path/to/coremark --cli Podish.Cli/bin/Release/net12.0/Podish.Cli.dll --iterations 60000 --repetitions 3
```

On an Apple M5 Max with macOS 27.2.1, the dual-guest Release CLI built from commit `27d317aa` used the stock 3.5m preset, LTO, and no AArch64 GPR pin. Zig 0.15.2 compiled both musl guest binaries at `-O2` from EEMBC CoreMark commit `1f483d5b8316753a742cbf5590caf5bd0a4e4777`. At 60,000 iterations, the three alternating measurements produced the following results.

| Guest | Iterations per second | Median |
| --- | --- | ---: |
| i386 | 3556.2, 3542.5, 3557.7 | 3556.2 |
| AArch64 | 3515.1, 3560.0, 3522.4 | 3522.4 |

AArch64 reached 99.0% of i386 throughput in this workload. All six runs passed CoreMark's time check and matched the four CRCs (`e714`, `1fd7`, `8e3a`, `bd59`).
