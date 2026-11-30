# i386 guest SMP

Enable i386 SMP on a native host with `-p:FiberI386Smp=true`. The standalone native option is `-DFIBERCPU_I386_SMP=ON`. The option defaults to off, works independently of `FiberAArch64Smp`, and requires the i386 guest backend. WebAssembly uses one vCPU.

```sh
dotnet build Podish.Cli -c Release -p:FiberI386Smp=true
dotnet Podish.Cli/bin/i386-smp/Release/net11.0/Podish.Cli.dll run --rm --rootfs /path/to/i386-rootfs --vcpus 4 /bin/sh
```

The CLI defaults to one vCPU and accepts up to 64 for an enabled architecture. A request for multiple vCPUs requires SMP support in the build for the architecture of the boot ELF. The guest sees the configured CPU count in `sched_getaffinity`, `/proc/cpuinfo`, `/proc/stat`, and `CPUID`. `getcpu` identifies the lane where the guest entered the syscall, even when vCPU 0 handles the request. i386 uses two 32-bit affinity words when the mask needs more than 32 bits.

Each lane has a fixed host thread. i386 work on different address spaces and threads sharing an address space can execute together. The owner prepares mapping and cache state before launching the lanes, joins them before servicing syscalls or resolving faults, and rechecks address-space isolation after owner-side preparations. Logging and other managed callbacks execute on vCPU 0. Debugged tasks and tasks with unsupported memory hooks use owner slices. With only one runnable task the ordinary serial execution path applies.

An i386 software interrupt has already advanced EIP when its handler runs on the owner. A fault or a memory operation that requires exclusive execution retains the exact restart location. The owner retries one instruction, using a bounded continuation for REP, while preserving registers and iterations already committed. If EIP is already on an executable page without qualified backing, the scheduler gives the task an ordinary owner slice.

On ARM64 hosts, two unsupported ordinary transfers crossing a 16-byte host boundary at the same restart EIP can give the next dispatch a short serial slice with a 1,024-instruction budget. The precise retry completes first. Native dispatch checkpoints enforce the budget and process urgent ingress. Guest page faults, interrupts, and locked instructions do not request this slice.

With multiple i386 vCPUs, cold private nonwritable HostFS mappings can use the inode's pooled file cache when they contain executable code or share the executable's inode. This covers text and read-only data in the same ELF file. An already cached host view remains eligible for ordinary owner execution. Guest writes, protection changes, truncation and reopen use the existing file mapping and code invalidation paths.

Parallel execution uses per-lane decoded caches. A guest request that touches an unsafe executable alias is serialized. Mixed-architecture cohorts also check resident backing aliases and writable file views. A pure i386 cohort can use direct access to certified anonymous backing when each address space has a single active engine and the alias checks establish isolation. Shared transfers apply where the scheduler has no direct access proof.

On ARM64 hosts, an i386 engine can also claim a private anonymous backing after an ordinary atomic transfer crosses the host's 16-byte granule and requires exact owner replay. This applies to pooled, page-aligned, writable nonexecutable RAM. The claim follows the guest engine across vCPU lanes. The owner joins the lanes before granting a claim and invalidates cached translations at every guest alias. While the claim is active, another engine's access to that backing requests precise owner replay before any data transfer. After that rendezvous the backing uses normal shared transfers, including the existing precise fallback for operations the host cannot perform atomically. Cross-address-space and mixed-architecture admission excludes cohorts that overlap an active claim.

The per-address-space claim table has at most 16,384 entries. A claim ends on peer access, executable alias installation, or removal of its last mapping. Its host address stays ineligible for a new claim until the address space is reset or destroyed, including when a pool recycles that address. This keeps reclamation independent of the engine's lifetime and bounds the table during a long run. A fork starts with its own translation state and the parent and child remain subject to the backing-alias admission checks.

The shared-memory path distinguishes ordinary data transfers from `LOCK` and implicit locked operations. A supported locked transfer performs atomic read-modify-write after checking its complete writable span. When host atomicity cannot be guaranteed for that span, the operation returns to vCPU 0 before committing an architectural effect. A failed comparison still checks the destination's write permissions.

Performance depends on the host and the guest's memory access pattern. Frequent transfers that need owner replay can make a shared-memory workload slower with several vCPUs. Independent compiler processes can use the address-space isolation path when their mappings qualify.

An ordinary unaligned transfer within one guest cache line keeps its atomicity. On AMD x86-64, an ordinary transfer crossing an aligned eight-byte boundary can use a locked host instruction within one host cache line. A store uses `XCHG`. A load can use `LOCK XADD` with zero only after the translation also confirms writable, dirty RAM and excludes write interception. Ordinary transfers crossing a guest cache line can use aligned pieces after the usual permission checks.

The native interpreter probes the ordinary L1 and L2 TLB tags first. If both miss, one inline aligned shared transfer can use either matching shared tag. Unaligned shared transfers use scalar replay on the same worker. LLVM memory templates retain their original probe order and can call the host primitive directly. A transfer stops the cohort when it needs owner work or lacks a safe host primitive.

A change between exclusive and shared data access invalidates the engine's data TLB before the next slice. Both modes apply the same page permission, executable write interception, and fault checks.

LLVM recipes record whether they were captured in a cooperative cache. The serial template drops shared-data probes. Cooperative templates retain them even if a particular round admits direct anonymous backing. Recipe equality, hashing, region identities, and offline linked keys all carry the mode. The former recipe flags still identify serial entries, and an incompatible linked-cache ABI is rejected independently.

Enable both SMP switches to run eligible mixed i386 and AArch64 work on one vCPU pool. Each architecture keeps its own syscall ABI. A dual build with only AArch64 SMP retains the previous mixed mode with i386 on vCPU 0.

Build native regression tests with `-DFIBERCPU_TEST_I386_SMP=ON`, then run `ctest --test-dir <build-dir> -R i386_smp --output-on-failure`. The memory fixture covers a shared L1 hit with a colliding L2 entry, a sibling replacing the same guest virtual page, and an ordinary cross-page store that faults on a read-only second page without changing either page. The managed suite includes `I386SmpTests` and `MixedArchitectureSmpTests`.

The [ELF32 acceptance instructions](../tests/i386/README.md) cover real Make, GCC, and Node workloads with guest checksums. Node tests exercise shared memory in one process and can confirm that V8 optimized its worker loop. The native suites separately verify Podish LLVM block compilation and execution on a guest vCPU.

## Windows x64 validation

The tests ran the Windows Release interpreter on an AMD Ryzen AI MAX PRO 390. The Linux/386 `buildpack-deps:bookworm` image matched digest `sha256:35a3d40a94d1e6083111a26d606b36369545910b971d1481e48c2da914329bbf` and supplied ELF32 GCC 12.2 and GNU Make 4.3. The zlib 1.3.1 archive and compiled library both matched the reference hashes, and every full Make run passed the zlib self-test.

The original HostFS Node run was still advancing through the ELF one instruction at a time. Selecting an ordinary owner slice for code with unqualified backing removed that loop. Staging the same ELF in guest RAM let the worker lanes enter, exposing a separate problem with ordinary unaligned accesses. In a 16-round profile, that category accounted for about 98% of 3.46–3.51 million explicit owner retries at two and four vCPUs. Same-host-line locked instructions on eligible AMD RAM and splitting at a guest line boundary reduced four-vCPU work from 20.698–21.302 seconds to 1.559–1.692 seconds in two opposite-order pairs. [Windows retry profile and disassembly](../artifacts/i386-smp/windows-elf32/node-smp-diagnosis/README.md) · [Matched staged Node samples](../artifacts/i386-smp/windows-elf32/node-amd-final/matched-v4/summary.json)

The initial Windows enabled build also took 12.83% longer in one full serial GCC pair and 15.19% longer at the median of four isolated `deflate.o` pairs. Profiling identified the Windows stack frame and security cookie on the hot MOV handler, even when the TLB hit required no helper. Moving the unaligned helper to the blocking worker path restored the handler's frameless form. Two isolated compiler pairs then measured +3.17% elapsed against SMP-off (range +1.87–4.46%). Three pinned full serial pairs with this first change measured +4.34% median Make elapsed (range +3.87% to +8.31%) and +3.61% median complete CLI elapsed (range −2.78% to +4.70%). All full zlib checks matched. [Native diagnosis](../artifacts/i386-smp/windows-elf32/solo-native-sample/README.md) · [Pinned paired controls](../artifacts/i386-smp/windows-elf32/serial-full-control/README.md)

The follow-up regrouped the native shared TLB probes after the two ordinary probes and kept the hot MOV handler frameless. In one pinned full zlib triplet its Make stage took 48.657 seconds, compared with 50.395 seconds for the preceding enabled build and 48.518 seconds for SMP off. The respective complete CLI times were 60.454, 62.535, and 60.357 seconds. Two opposite-order isolated GCC triplets also showed 1.30% and 2.38% lower Make elapsed against the preceding enabled build. [Controlled TLB ablation](../artifacts/i386-smp/windows-elf32/inline-regroup-ab/README.md)

| Final workload | Setting | Guest work (s) | Complete CLI (s) |
| --- | --- | ---: | ---: |
| Full zlib, one pinned serial pair | SMP-off, 1 vCPU, `-j1` | 48.668 | 60.307 |
| Full zlib, one pinned serial pair | SMP-on, 1 vCPU, `-j1` | 49.183 | 60.883 |
| Full zlib, one matched parallel pair | SMP-on, 4 vCPUs, `-j1` | 48.305 | 59.683 |
| Full zlib, one matched parallel pair | SMP-on, 4 vCPUs, `-j4` | 32.215 | 43.729 |
| Node, 32 rounds, two alternating pairs | SMP-on, 1 vCPU | 4.733–4.857 | 8.454–8.465 |
| Node, 32 rounds, two alternating pairs | SMP-on, 4 vCPUs | 2.119–2.476 | 6.767–6.982 |

The serial pair pinned both packages to the same host logical CPU. Enabling i386 SMP increased Make elapsed by 1.06% and complete CLI elapsed by 0.95%. The full parallel Make pair measured 1.499× work speedup and 1.365× complete CLI speedup. The two Node pairs measured 2.098× median work speedup (1.962–2.234×) and 1.231× median complete CLI speedup (1.211–1.251×). All four Node checksums matched in every timing run. Separate 16-round trace runs verified that V8 completed optimization of the worker function at one and four vCPUs. [Pinned serial output](../artifacts/i386-smp/windows-elf32/regroup-final/serial-full-zlib.log) · [Final parallel Make output](../artifacts/i386-smp/windows-elf32/regroup-final/zlib-j1-j4.log) · [Final Node samples](../artifacts/i386-smp/windows-elf32/regroup-final/node32/summary.json) · [V8 verification](../artifacts/i386-smp/windows-elf32/regroup-final/node-v8/summary.json)

The enabled dual build used native DLL SHA-256 `3de42aa6d7631a722e63cadd8b6cb1a7b671881667ffd3e9df6898028f4748e3` in CTest, the managed suite, and the CLI. The dual build passed 5 native and 623 managed tests with i386 SMP enabled, and 3 native and 615 managed with i386 SMP disabled. A pure i386 SMP build passed 2 native and 146 managed tests. The disabled build's normalized `X86_Run`, `X86_Step`, `X86_MemRead` and `X86_MemWrite` instruction bodies matched the legacy build. [Native and managed validation](../artifacts/i386-smp/windows-elf32/regroup-final/validation) · [SMP-off native comparison](../artifacts/i386-smp/regroup-final-off-native-exports.log)

## macOS AArch64 performance investigation

The [final build and measurements](#macos-release-with-16384-claim-entries) use enabled library `48280867…` and disabled control `1a0a31e9…`. The other macOS tables cover earlier snapshots, including the `a29cc1dd…` build before the native TLB regroup and the `10d10a8e…` build with the smaller claim table.

The guest fixture used an immutable image imported from a Debian i386 root filesystem on an Apple M5 Max host. Its layer digest was `sha256:1beef07ec162730a612c735d0105fd646b52f8f06d0dc8f99eaff9c52a216a98`. The image contains GNU Make 4.3, ELF32 GCC 14.2.0-19 targeting `i686-linux-gnu`, and Node 18.20.8 reporting `process.arch=ia32`. The Node ELF SHA-256 was `d445298bd6a418f5fe99a5e226433c033288efb8aefa5633bfe95d8fb3b43d1e`. The Make test built upstream zlib 1.3.1 with `-O3 -march=i686`, from freshly extracted source each time. Every matching run produced `libz.a` SHA-256 `16630b75ab5c76f2c4f7955be1c61eaa18e0bdb1598e55ca898713a168236dce` and passed zlib's tests. See the [i386 benchmark commands](../tests/i386/README.md).

An untimed initial four-vCPU interpreter probe recorded 2,626,774 owner retries in 4,917,516 Node lane slices. The most frequently sampled site was `deflate_slow` at `0x0924f07d`, a four-byte `MOV` whose address often crosses the host's 16-byte atomic granule. In 382 retained samples at that instruction, 86 crossed a 64-byte guest line and could safely use pieces. The remaining spans required their single-copy guest semantics. The GCC build independently produced 917,130 owner retries in 3,717,953 lane slices, with the top sampled compiler store wholly inside one guest line. The probe samples describe observed retry locations. They do not count all executions of those instructions.

| Independent change | Mode and workload | Samples | Work before → after | CLI before → after |
| --- | --- | ---: | ---: | ---: |
| Split ordinary spans crossing a guest line | Interpreter, Node 32 rounds per worker | 2 alternating pairs | 6.208 → 5.327 s | 9.025 → 8.029 s |
| Split ordinary spans crossing a guest line | LLVM exact, Node 32 rounds per worker | 2 alternating pairs | 7.856 → 6.533 s | 11.310 → 9.732 s |
| Split ordinary spans crossing a guest line | Interpreter, zlib `make -j4` | 1 pair | 27.154 → 27.438 s | 35.116 → 35.538 s |
| Direct anonymous RAM for independent address spaces | Interpreter, zlib `make -j4` | 2 alternating pairs | 26.503 → 20.419 s | 34.892 → 28.507 s |

All ablations used four configured vCPUs. The last row toggled the path in one experimental binary. Host CPU time fell from 97.965 to 69.490 seconds. The production build applies the same eligibility checks without a benchmark switch. The Node fixture launches four `worker_threads` with identical inputs across configurations and verifies four output checksums. Work time for Node spans its ready marker to its final work marker, while Make time covers the Make invocation and its children. CLI time includes startup and completion.

A scratch prototype used a mutex for all accesses to an affected page and serviced those accesses through the generic dispatcher. Its Node work time rose from 5.401 to 7.747 seconds in the interpreter and 6.755 to 8.129 seconds in LLVM exact, with two alternating pairs per mode. A second prototype let each page's first engine use direct accesses and downgraded to the page mutex after another engine accessed it. Work time rose from 5.388 to 6.913 seconds in the interpreter and 6.653 to 7.676 seconds in LLVM exact. Both prototypes stayed in scratch.

An independent probe compared a 1,024-instruction owner window after repeated ordinary transfers at the same guest PC crossed the host's 16-byte atomic boundary and required exact replay. The window runs on a subsequent scheduler dispatch and leaves the triggering instruction's precise restart in place. Across two alternating LLVM exact Node32 triplets, the work medians were 2.437 seconds at one vCPU, 6.563 seconds at four without the window, and 3.635 seconds at four with the window. The respective CLI medians were 5.745, 9.735, and 6.320 seconds. Host CPU time at four fell from 43.076 to 18.018 seconds. One interpreter triplet gave work times of 3.322, 5.321, and 4.454 seconds. One exact triplet with a 4,096-instruction window took 3.811 seconds for the four-vCPU workload.

In a separate exact diagnostic, sampling every 128th launched i386 cohort gave an estimated 3.674 seconds with two or more native calls in flight without the window and 0.932 seconds with it. The measured whole-CLI durations were 9.672 and 6.325 seconds. The new run spent 0.252 seconds across 155,903 owner windows and still had an estimated 0.317 seconds with four native calls in flight. These are overlapping call intervals, including host scheduling delays. The window's offered instruction budget and these intervals do not measure simultaneously retired guest instructions.

The initial one-vCPU zlib `make -j1` interpreter control exposed a regression missed by the SHA-256 microbenchmark. Build times were 32.310 seconds with the i386 SMP build option off and 35.844 seconds with it on. On a fixed `deflate.i` input, two alternating trials per package measured 7.266 seconds with SMP off, 8.055 with the initial enabled build, and 7.585 with only aligned shared processing in the native fast path. Every compiler output had assembly SHA-256 `fa56e97a11870083dc97124cf58ffc871d2a08c4631432ef98d17ebb054ff605`. An earlier broader out-of-line helper took 8.202 and 8.227 seconds and was discarded. In one full zlib build pair, the aligned fast path reduced the enabled build time to 33.844 seconds versus its 32.362-second disabled control (+4.58%).

### Integrated Mac build before serial LLVM specialization

The integrated native build used LLVM 21 and the `3m` baking preset. The enabled dylib SHA-256 is `af64ae1f795bbf9b9e94e2c042a4247d36c83eb7984c9b4725f3380689dc7982`. The disabled package used the same source and build settings apart from the i386 SMP switch. Native tests passed 14/14 enabled and 10/10 disabled. The focused managed suite passed 68/68 with i386 SMP enabled. An independent direct HostFS `--rootfs` run built the five-source-file Make test to `make-check=171` and ran the asynchronous Node fixture to `node-check=2755658240,2063620608`. Both workloads also executed Podish cooperative exact LLVM entries.

Each zlib row is a single three-case ordered set on the same enabled package. The fresh Make output and the zlib self-tests matched in all cases.

| Podish mode | 1 vCPU `-j4` Make / CLI | 4 vCPUs `-j1` Make / CLI | 4 vCPUs `-j4` Make / CLI | Make speedup vs same jobs on 1 vCPU |
| --- | ---: | ---: | ---: | ---: |
| Interpreter | 34.952 / 42.619 s | 34.053 / 41.715 s | 21.390 / 29.093 s | 1.634× |
| LLVM exact | 36.789 / 45.092 s | 35.748 / 44.092 s | 23.329 / 31.689 s | 1.577× |

The 32-round Node test processed an 8 MiB input across four workers. Each median below uses two alternating triplets. Outputs matched all four checksums in every variant. The timing runs had tracing disabled. Separate smoke runs observed V8 complete TurboFan optimisation in all three Podish modes. Both LLVM modes executed cooperative guest JIT code in the Node smoke test.

| Podish mode | SMP off, 1 vCPU work / CLI | SMP on, 1 vCPU work / CLI | SMP on, 4 vCPUs work / CLI |
| --- | ---: | ---: | ---: |
| Interpreter | 3.078 / 5.096 s | 3.178 / 5.275 s | 4.121 / 6.587 s |
| LLVM exact | 2.005 / 4.194 s | 2.310 / 4.621 s | 3.728 / 6.176 s |

This Node workload still takes longer on four vCPUs than one on the Mac. The bounded owner window reduces the repeated alignment-related replay cost but does not remove it.

A 256-round extension processed 64 MiB across the same workers. One LLVM exact pair took 10.860 seconds in the work phase on one vCPU and 22.071 seconds on four, with CLI times of 13.150 and 24.553 seconds. All four checksums agreed.

### Serial LLVM recipe specialization

A second investigation distinguished the prior LLVM overhead from parallel scheduling. On one vCPU with a single `cc1`, the checked `deflate.i` input took 7.576 seconds with SMP compiled off and 8.080 seconds with it on, medians across two alternating pairs. A separate trace measured 7.651 versus 8.155 host CPU seconds in LLVM workers, even though the number of installs fell from 410 to 300. Different installed recipes make those counts unsuitable for a same-recipe compile-rate comparison. A one-worker pure JavaScript control, with no compression, measured 0.158 versus 0.174 seconds in the brief warmed work phase over three pairs. Its separate traced runs showed TurboFan compilation on both builds.

| Exact-mode ablation, one vCPU | SMP off | Previous SMP on | Serial recipe specialization |
| --- | ---: | ---: | ---: |
| Single `cc1` work | 7.576 s | 8.085 s | 7.936 s |
| Four-worker Node32 work | 1.958 s | 2.300 s | 2.051 s |
| Four-worker Node32 CLI | 4.096 s | 4.577 s | 4.287 s |

Both comparisons used two alternating triplets. Single-compiler output and all four Node results matched.

### macOS asynchronous LLVM validation before private page claims

The asynchronous compiler records the cooperative memory mode when it captures the decoded block, before handing the job to an LLVM worker. A page-region job records the same mode in each member's recipe. The Mac build used two LLVM compiler workers. Its native SHA-256 was `e5ca89288cd79034f65d074fd879a21d8a4e94dcd8c10b3f9d3a75688db86939`. It passed 14 native tests and 68 managed scheduler, loader, and mixed-architecture tests. The exact and region native fixtures exercise the same guest recipe in serial and cooperative caches, shared-memory publication, a locked instruction after a compiled prefix, and code remapping while another cache lane is inactive.

In separate traced runs, the ELF32 Make and Node guests produced `make-check=171` and `node-check=2755658240,2063620608` in all three Podish modes. The Node worker function completed concurrent TurboFan optimization. Exact ran generated code in an i386 worker lane for both guests. Region installed serial and cooperative page recipes in both guests. The cooperative regions contained 12 Make members and 11 Node members across two regions. Node also executed cooperative generated code. The short Make run finished before the trace recorded a cooperative JIT entry.

The new async regression failed in both LLVM modes against the preceding dylib, where the same operation recipe could reuse a serial entry on a cooperative lane. A separate offline check compiled a legacy-format serial recipe with the current ABI and linked it from disk. The same loop produced one linked hit in the serial cache and zero in the cooperative cache. Both loops completed with the expected data. A two-recipe bundle with identical instructions and different mode bits produced two separate Mach-O objects.

For that loop, the same LLVM pipeline emitted 924 bytes of serial host code and 1,460 bytes of cooperative host code. The cooperative entry contained `LDAPR` and `STLR` for the shared data paths. A separate mixed regression ran checked i386 and AArch64 memory loops in the same cohort and recorded generated execution by both architectures under exact and region settings. Those mixed loops used standalone JIT entries. The region installs above came from the real ELF32 workloads.

| Uninstrumented workload | Comparison | Guest work (s) | Complete CLI (s) |
| --- | --- | ---: | ---: |
| zlib exact, one set | SMP on, 1 vCPU `-j4` | 35.895 | 44.136 |
| zlib exact, same set | SMP on, 4 vCPUs `-j1` | 35.012 | 43.301 |
| zlib exact, same set | SMP on, 4 vCPUs `-j4` | 22.992 | 31.343 |
| Node exact, 32 rounds, median of two alternating triplets | SMP off, 1 vCPU | 1.968 | 4.111 |
| Node exact, same triplets | SMP on, 1 vCPU | 2.057 | 4.341 |
| Node exact, same triplets | SMP on, 4 vCPUs | 3.495 | 5.865 |
| Node exact, 256 rounds, one pair | SMP on, 1 vCPU | 9.021 | 11.294 |
| Node exact, same pair | SMP on, 4 vCPUs | 19.823 | 22.280 |

The full zlib Make stage was 1.56× faster at four vCPUs with the same `-j4` setting, and 1.52× faster from `-j1` to `-j4` with four vCPUs configured. All three archives matched and passed the self-test. The four-worker Node test still ran faster on one vCPU at both input sizes. [Benchmark commands](../tests/i386/README.md) · [Mac samples and trace records](../artifacts/i386-smp/async-final)

Separate one-vCPU full zlib builds compared the same serial specialization against the compiled-out control before the asynchronous capture correction. Across two opposite-order pairs the interpreter Make stage took 32.529 seconds with SMP off and 33.975 seconds with it on, a 4.44% increase. Exact took 32.938 and 34.665 seconds, a 5.24% increase. The individual exact Make changes were +5.52% and +4.96%. Exact complete CLI medians were 40.767 and 42.808 seconds. The isolated SHA-256 control showed less than 1% change at one or four configured vCPUs. The full serial exact result remains at the edge of the five-percent budget.

A scratch split of the native MOV binding reduced single-compiler exact work from 7.962 to 7.780 seconds in two opposite-order pairs. In one full serial zlib triplet, the disabled, current, and scratch Make stages took 32.935, 34.784, and 34.245 seconds, with CLI times of 40.780, 42.956, and 44.096 seconds. Four-vCPU Node32 work rose from 3.654 to 3.792 seconds in one pair. The scratch build changed the cooperative MOV bindings and was excluded.

A later scratch build replaced the mutex downgrade with a one-way transition to ordinary shared accesses when a second engine touched a page. It kept the 1,024-instruction owner window. At four vCPUs, two opposite-order exact Node32 pairs improved from 3.654 and 4.007 seconds to 1.597 and 1.579 seconds. In the same candidate, a separate two-pair one-versus-four comparison gave 2.372 versus 1.521 seconds. A 64 MiB pair still took 10.947 seconds at one vCPU and 14.113 seconds at four, although the four-vCPU toggle improved a separate 64 MiB pair from 21.822 to 15.126 seconds. The prototype used an earlier LLVM recipe implementation and these measurements describe that prototype. [Mac comparison logs](../artifacts/i386-smp/async-final)

### macOS private page claims before native TLB regrouping

The same source snapshot produced the enabled dylib `a29cc1ddf8b44bb57fc4b5730a9e5f2e330b097ffffa3698f63f3ff6ee9b02c1` and the disabled dylib `fc62ff92e9d91e7a53619d269e1d0f085fe9ae00757a874757727b8f9e8053a9`. The Apple M5 Max used the same immutable ELF32 Debian image and compiler settings as above. Native tests passed 14/14 with i386 SMP enabled and 10/10 with it disabled. The enabled build passed 68 focused managed tests. Separate real-guest smoke runs checked Make and Node outputs in interpreter, exact and region mode. Node completed concurrent V8 TurboFan optimization. Exact-mode Make and Node both ran generated code on i386 lanes. Region mode installed page regions in both guests and recorded cooperative generated execution in the Node guest. A direct HostFS run also verified both programs and observed cooperative exact LLVM execution.

The short Node test processed 8 MiB across four worker threads. Each table entry is the median of two opposite-order runs. The package and input stayed fixed for the enabled one-versus-four comparison. Timing excluded tracing.

| Podish mode | SMP off, 1 vCPU work / CLI | SMP on, 1 vCPU work / CLI | SMP on, 4 vCPUs work / CLI |
| --- | ---: | ---: | ---: |
| Interpreter | 3.084 / 5.090 s | 3.188 / 5.305 s | 1.739 / 4.076 s |
| LLVM exact | 1.966 / 4.138 s | 2.090 / 4.376 s | 1.702 / 4.159 s |

Four vCPUs accelerated the work phase by 1.83× in the interpreter and 1.23× in exact mode. These short runs produced all four expected checksums. At one vCPU, changing the build option increased the short interpreter work phase by 3.4% and the exact work phase by 6.3%. The one-runnable SHA-256 control, with three rotations after warm-up, took 0.672 seconds with SMP off and 0.666 and 0.667 seconds with SMP on at one and four configured vCPUs.

The 64 MiB workload used the same four workers with 256 rounds each. Each row is one uninstrumented pair with all four checksums verified.

| Podish mode | 1 vCPU work / CLI | 4 vCPUs work / CLI |
| --- | ---: | ---: |
| Interpreter | 20.217 / 22.327 s | 20.866 / 23.104 s |
| LLVM exact | 9.000 / 11.306 s | 16.116 / 18.559 s |

The longer workload did not retain the short-workload speedup. Exact-mode host CPU rose from 22.584 to 70.107 seconds in this pair, including LLVM compiler workers. A separate same-binary scratch toggle of the current claim policy reduced four-vCPU exact work from 20.167 to 16.132 seconds in a matched pair.

Each zlib row is one four-case set from clean source. Every case produced the same archive and passed the zlib self-test.

| Podish mode | SMP off, 1 vCPU `-j1` | SMP on, 1 vCPU `-j1` | SMP on, 4 vCPUs `-j1` | SMP on, 4 vCPUs `-j4` |
| --- | ---: | ---: | ---: | ---: |
| Interpreter, Make / CLI | 32.681 / 40.042 s | 34.145 / 41.725 s | 33.735 / 41.348 s | 22.297 / 29.933 s |
| LLVM exact, Make / CLI | 33.035 / 40.878 s | 34.700 / 42.895 s | 34.734 / 42.921 s | 23.848 / 32.142 s |

Changing Make from `-j1` to `-j4` with four vCPUs accelerated full compilation by 1.51× in the interpreter and 1.46× in exact. With one vCPU and `-j1`, the Make stage increased 4.48% in the interpreter and 5.04% in exact. The corresponding whole-CLI increases were 4.20% and 4.93%. [Benchmark commands](../tests/i386/README.md) · [Final raw runs and native tests](../artifacts/i386-smp/claim-ship)

### macOS native TLB probe regrouping

The subsequent native regroup checks both raw TLB levels before one inline shared transfer. It preserves the aligned shared fast path and the LLVM template. On the Apple M5 Max, two alternating fixed-`cc1` exact pairs reduced work from 7.905 to 7.727 seconds and from 7.842 to 7.758 seconds. In one full serial zlib triplet the Make times were 33.028 seconds with i386 SMP off, 34.590 with the previous enabled build, and 34.026 with the regroup. CLI times were 40.876, 42.817, and 42.043 seconds. The regroup took 3.02% longer in Make and 2.85% longer overall than the disabled control. All assemblies, library hashes, and self-tests matched.

The regroup build added focused TLB collision, permission revocation, and cross-page fault tests. With the original table limit its enabled library SHA-256 was `10d10a8ea60a500f4d15959d728fcd281d9f715a6e69ce2aeac54846a12f8e07`, and the disabled library was `1a0a31e993bf087cfc7dca56eb619178d6ef3f4bcbefe8c37b5476810ff4ac33`. Both Mach-O `__text` sections matched the respective timed variants byte for byte. The test target changes the linked-cache ABI fingerprint, which includes the CMake file. Native conformance passed 14/14 enabled and 10/10 disabled, and the enabled build passed 68 focused managed tests. The real Make and Node smoke outputs matched in interpreter, exact, and region. Separate 64-round Node traces in exact and region both recorded V8 TurboFan completion and cooperative Podish LLVM execution with asynchronous compiler-worker CPU time.

Three matched four-vCPU exact Node32 pairs showed a 2.71% median work increase over the previous enabled build, with a range of 1.77% to 8.22%. Complete CLI time increased 1.65% at the paired median. This was the measured cost of retaining the lower single-compiler overhead.

Two separate reverse-order exact Node32 triplets compared the final enabled runtime against the disabled control. Their work medians were 1.962 seconds with SMP off at one vCPU, 2.050 with SMP on at one, and 1.895 with SMP on at four. Complete CLI medians were 4.168, 4.246, and 4.455 seconds, and host CPU medians were 8.255, 8.469, and 14.112 seconds. The one-vCPU work increase had a paired median of 4.49%, with single pairs of 2.20% and 6.78%. In a separate same-package 1-vCPU versus 4-vCPU exact comparison the work medians were 2.106 and 1.790 seconds, and the CLI medians were 4.365 and 4.104 seconds. The shorter exact work phase scales to four vCPUs in these samples, while complete CLI time depends on the sample set.

| Full zlib at 4 vCPUs | `-j1` Make / CLI | `-j4` Make / CLI | Make speedup |
| --- | ---: | ---: | ---: |
| Interpreter | 33.010 / 40.485 s | 21.820 / 29.255 s | 1.51× |
| LLVM exact | 33.577 / 41.553 s | 23.631 / 31.744 s | 1.42× |

Each zlib row used one pair with the matching archive and passing self-test. [Paired samples and build provenance](../artifacts/i386-smp/claim-ship)

Two alternating interpreter Node32 triplets gave work medians of 3.056 seconds with SMP off and 3.092 and 1.770 seconds with SMP on at one and four vCPUs. Complete CLI medians were 5.060, 5.120, and 3.928 seconds. As in exact mode, longer input changed the result.

| Node with 64 MiB, one checked pair per mode | 1 vCPU work / CLI | 4 vCPUs work / CLI |
| --- | ---: | ---: |
| Interpreter | 19.596 / 21.680 s | 22.371 / 24.537 s |
| LLVM exact | 8.942 / 11.186 s | 15.860 / 18.202 s |

A separate exact four-vCPU trace used the same claim policy before regrouping. The Node address space reached all 8,192 claim-table entries between its work-start and work-end markers and recorded 1,707 rebindings of retired backing addresses. All entries had retired at process cleanup, which includes unmapping. These counts establish capacity pressure during work. They do not attribute the long-workload elapsed time to table capacity or to peer contention.

The next scratch package exposed only the numerical limit as a process-start setting and kept the ownership and retirement rules fixed. Across two opposite-order 64 MiB exact pairs at four vCPUs, increasing the limit from 8,192 to 32,768 reduced work from 16.541 to 12.508 seconds and CLI time from 19.228 to 14.891 seconds at the median. Host CPU fell from 71.665 to 57.075 seconds. A separate same-package one-versus-four pair at the higher limit took 8.944 versus 11.884 seconds in the work phase. Every run verified all four checksums.

Separate teardown-only measurements recorded 8,192 table entries at the lower limit and 10,814 at the higher limit. The entry array plus bucket storage was 256 KiB and 384 KiB, respectively, in that address space. These are measured allocations for the workload. [Capacity experiment logs](../artifacts/i386-smp/claim-ship)

In a separate same-binary pair, the 16,384-entry limit took 12.322 seconds in the exact four-vCPU work phase and 15.099 seconds end to end. The 32,768-entry limit took 12.659 and 15.072 seconds. The release uses 16,384 because it retained the gain and exceeded the measured peak while bounding the table more tightly.

### macOS release with 16,384 claim entries

The enabled dylib SHA-256 is `482808670c0a90ab780ff77c8bd0f2ff28e2c320365ff57d91b49340333627f1`. The only runtime change from the validated regroup build is the capacity constant within the ARM64-host i386 SMP guard. The compiled-off package remains the `1a0a31e9…` control. The timing runs use the same ELF32 image, Node version, and workload inputs described above.

| Node 32 rounds per worker, two alternating triplets | SMP off, 1 vCPU work / CLI | SMP on, 1 vCPU work / CLI | SMP on, 4 vCPUs work / CLI |
| --- | ---: | ---: | ---: |
| Interpreter | 3.080 / 5.116 s | 3.134 / 5.217 s | 1.742 / 3.952 s |
| LLVM exact | 1.993 / 4.396 s | 2.012 / 4.225 s | 1.793 / 4.140 s |

| Node 256 rounds per worker, one checked pair per mode | 1 vCPU work / CLI | 4 vCPUs work / CLI |
| --- | ---: | ---: |
| Interpreter | 19.740 / 21.860 s | 15.326 / 17.646 s |
| LLVM exact | 8.931 / 11.194 s | 12.754 / 15.368 s |

All Node checksums matched. Four vCPUs made the 64 MiB interpreter work phase 1.29× faster, while exact still ran faster on one vCPU. The single-runnable SHA-256 control had wall medians of 0.666 seconds with SMP off and 0.663 and 0.664 seconds with SMP on at one and four configured vCPUs. [Final raw runs](../artifacts/i386-smp/claim-release16)

The final one-compiler exact check gave work medians of 7.502 seconds with SMP off and 7.730 with it on, or +3.04%, across two opposite-order `cc1` pairs. CLI medians were 7.923 and 8.154 seconds. All four runs emitted the same assembly. The separate full exact zlib pair at one vCPU with `-j1` took 32.881 seconds with SMP off and 33.838 with it on, or +2.91%. Complete CLI time was 40.710 and 41.824 seconds, or +2.74%.

| Final full zlib at 4 vCPUs, one pair per mode | `-j1` Make / CLI | `-j4` Make / CLI | Make speedup |
| --- | ---: | ---: | ---: |
| Interpreter | 33.142 / 40.548 s | 21.816 / 29.259 s | 1.52× |
| LLVM exact | 34.018 / 42.086 s | 23.799 / 31.982 s | 1.43× |

Every full zlib build produced the same archive hash and passed the self-test.

The enabled build passed all 14 native and 68 focused managed tests. Real Make and Node checks passed in interpreter, exact, and region mode. Separate 64-round exact and region runs each recorded completed V8 TurboFan optimization, i386 worker execution through Podish LLVM, and nonzero asynchronous compiler-worker CPU time. The final offline codec produced distinct serial and cooperative objects, accepted a legacy serial recipe under the matching ABI, and rejected the foreign fingerprint.
