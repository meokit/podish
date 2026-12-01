# AArch64 Perl on Apple M5 Max

The frozen `blind-perl-groups` command was 29.84× slower in Podish at `cf4ee31e` than the same AArch64 Perl ELF in OrbStack. Keeping Perl alive for 32 reads of the same input reduced the gap to 15.90×. Both profiles identify the regex engine, Perl scalar and array operations, and `pp_*` dispatch as the largest work groups. Podish's hot host stacks also spend time in generic memory replay. An indirect target cache experiment reduced collisions by up to 99.4%, and a separate patch removed the duplicate decode on memory replay. Neither change produced a repeatable elapsed-time improvement. [Paired observations and profile counts](observations.json)

## Frozen input and phase timings

The Debian Bookworm Perl package is `perl-base 5.36.0-7+deb12u4`. The 1 MiB input has 32,768 records. The frozen Perl command matches an anchored numeric prefix with two captures, tests the amount modulo 3, updates two arrays, and prints 97 group rows. `startup` runs the same Perl source with `/dev/null`, so it includes ELF and Perl initialization, script and regex compilation, and the `END` block. `scan` runs empty `-ne` on the real file to estimate Perl's file traversal and line-reading cost. `resident` adds one `BEGIN` block to populate `@ARGV` with repeated copies of the same filename. It runs the original condition and updates and checks that all 97 grouped counts and sums are multiplied by the number of reads.

Both arms use `LC_ALL=C`, `LANG=C` and `TZ=UTC`, with the Perl environment overrides unset. Podish uses one vCPU, 1 GiB RAM, the frozen managed package with tiering disabled, and a fresh per-process JIT cache for each CLI launch. OrbStack uses one pinned VM vCPU and the staged copy of the same rootfs in a VM-local temporary filesystem. The measured Bash interval covers the command loop, including guest exec and redirection. Output files are precreated and verified after timing. Times exclude the outer CLI or native chroot launch and the OrbStack transport. The SHA-256 of each of the 97-row outputs was checked, including every iteration in a batch. Both roots matched the frozen Perl ELF and `records.txt` hashes, and the two arms matched libc, libm, libcrypt and dynamic-loader hashes. [Frozen manifest and input generator](../../20261126-joint-ranking/blind/README.md) [Prior full panel](../../20261201-a64-native-gap/README.md)

| Phase | Measured pairs | OrbStack | Podish region | Paired ratio and range |
| --- | ---: | ---: | ---: | ---: |
| Frozen invocation | 4 | 10.250 ms | 305.833 ms | 29.84× [28.74, 30.72] |
| Startup and empty input | 3 | 0.320 ms | 23.250 ms | 72.66× [58.13, 74.46] |
| Perl scan with empty loop body | 3 | 1.075 ms | 49.000 ms | 45.35× [36.98, 45.58] |
| Resident, 32 reads | 3 | 0.298 s | 4.727 s | 15.90× [15.84, 16.22] |

The startup control adds about 23 ms to Linux's 0.32 ms. The full case adds about 296 ms to Linux's 10.25 ms. The startup and scan controls execute different code paths from the full recipe, so their times give scale and cannot be subtracted as exact phase costs. The 32-read case amortizes startup as well as code-cache and JIT warmup. It averaged 147.7 ms per input in Podish and 9.32 ms natively, including one startup per process.

On the shipped Podish package, fresh invocations measured 277.167 ms with JIT off, 301.000 ms in exact, and 305.833 ms in default region. For 16 resident reads in two opposite-order rounds, off took 3.951 s, exact 2.876 s and region 2.832 s. Separate scheduler traces reported 47 region installations and 1.025 worker CPU seconds across a three-call frozen batch, and 136 installations and 2.658 worker CPU seconds in one 16-read process. Compiler CPU is summed across workers and overlaps guest execution. These traces confirm generated execution in both profiles. [Mode measurements and trace summaries](observations.json)

The separate diagnostic build recorded 783.39 million retired guest instructions in the three-call frozen batch. LLVM-generated instructions accounted for 105.62 million, or 13.5%. For 16 resident reads, LLVM-generated code accounted for 2.749 billion of 4.151 billion guest instructions in region mode, or 66.2%. An exact-mode profile recorded 65.4%. The retirement denominator includes the guest launcher. This shows how much more of the loop reaches generated code once repeated calls share one Perl process. [Retirement counters](observations.json)

## Linux and guest code profiles

The native profiler used software `perf` CPU-clock user samples and kept the Perl process samples with the corresponding executable mappings. Nominal frequency was 997 Hz for the complete and resident recipes. The no-input case used a 100 µs fixed sample period to collect samples from submillisecond processes. Podish's profile used a preload library that recorded interrupted AArch64 PC and LR from the signal context and emitted the loaded ELF ranges using `dl_iterate_phdr`. The wall timer requested 2.2 ms for the complete and resident recipes and 1.3 ms for startup. A second resident run requested 3.5 ms with `ITIMER_PROF`. The guest converts the intervals to whole milliseconds, delivers signals at service boundaries and may coalesce periods, so guest PC shares are approximate. The guest sampler starts in a DSO constructor after the loader has already executed. Native startup samples include loader work, and the loader category counts the module plus identifiable startup and parser functions. [Sampler](pc-sampler.c) [Mapping and symbolizer](symbolize.py)

The same stripped ELF supplied dynamic function names for both systems. Four additional Perl ranges are identified from their unwind ranges and direct branches from `Perl_regexec_flags` through the local matcher code. The main local paths start at `0x187a90`, `0x1809e0`, `0x177544` and `0x17ebd4`. The glibc copy routine at `0x9d100` is one target of its `memcpy` resolver, and the allocator range at `0x8fa84` has direct callers in `cfree` and `__libc_realloc`. The raw address and branch evidence are recorded with the ELF build IDs. Named and inferred ranges are counted once per leaf. Percentages are of all accepted samples, including unresolved leaves. [ELF references and counts](observations.json)

| Leaf group | Native frozen | Podish frozen | Native resident | Podish resident | Podish resident CPU timer |
| --- | ---: | ---: | ---: | ---: | ---: |
| Samples | 910 | 1,009 | 2,284 | 1,655 | 919 |
| Regex and match op | 23.1% | 30.8% | 26.7% | 30.0% | 31.0% |
| Perl dispatch and remaining `pp_*` | 18.8% | 15.4% | 18.6% | 14.8% | 15.3% |
| Scalar, array and reference helpers | 17.4% | 18.2% | 16.1% | 19.2% | 18.1% |
| Allocation and reclamation | 7.1% | 5.6% | 6.8% | 4.7% | 5.0% |
| libc copies and strings | 4.6% | 1.8% | 3.0% | 2.6% | 2.5% |
| Hash | 0 | 0.4% | 0 | 0 | 0 |
| Unresolved | 16.4% | 16.0% | 14.8% | 16.8% | 16.9% |

Examples in both resident profiles include `Perl_mg_get` (native 113, Podish 77), `Perl_regexec_flags` (57, 52), `Perl_re_intuit_start` (54, 31), `Perl_runops_standard` (50, 83), `Perl_pp_add` (47, 54) and `Perl_sv_2iv_flags` (52, 46). The ELF's `Perl_runops_standard` loop loads the op's function pointer at `0x10addc`, calls it with `blr x1` at `0x10ade0`, and stores the returned op at `0x10ade4`. The op functions include `pp_gvsv`, `pp_preinc`, `pp_add` and `pp_match`. The register-context captures report the same loop addresses under both guest timers. Native startup, with 789 samples, recorded 239 loader, startup or parser leaves and 40 hash leaves, including 32 in `Perl_hv_common`. In the 144 guest startup samples, `Perl_yyparse` accounted for 10, `Perl_hv_common` for four, and named or range-attributed allocation for 35. The absence of named hash samples in the resident work is consistent with the array-based accumulation.

Linux's frozen profile recorded 99 different main ELF load bases across 100 Perl launches. All 16 guest frozen profiles reported `0x56550000` for the main ELF while sampled guest library bases varied. Both arms used their normal mapping policies. The aux vectors reported native `AT_HWCAP=0x2fb3ffff`, `AT_HWCAP2=0x100184181` and zero for both in Podish. The measured libc copy routine at `0x9d100` appeared on both arms. These checks document execution conditions and do not estimate a timing contribution for capability or layout differences.

## Podish host and indirect target cache

macOS `sample` ran separately at a requested 1 ms interval against the same CLI, with output verification. The table counts leaf ticks in the `.NET Long Task` guest execution thread. Separate LLVM worker stacks showed BasicAA and memory-dependency work as well as idle waits. Anonymous execution-thread PCs remain unlabelled in these stacks. [Host stack counts](observations.json)

| Host leaf | Startup, 2,776 ticks | Frozen, 2,835 ticks | Resident, 3,718 ticks |
| --- | ---: | ---: | ---: |
| `FindBakedArmHandler`, `FindBakedArmPair`, `FindBakedArmSequence`, `FindPartialPair` | 875 | 55 | 3 |
| `MemoryOpGeneric` | 29 | 74 | 191 |
| `ProbeSharedTransfer` | 21 | 59 | 179 |
| `DecodeFields` | 118 | 61 | 160 |
| `DecodeLoadStore` | 20 | 14 | 42 |
| `ExecuteMemorySlow` | 4 | 1 | 35 |
| `ResolveIndirectBranchTarget` | 10 | 10 | 20 |
| Darwin `lstat` | 212 | 18 | 8 |

The 256-entry indirect cache originally uses guest word bits 2–9, so targets spaced 1 KiB apart contend for one slot. A fresh `cf4ee31e` source tree built a four-layout experiment with the same fixed backing array and runtime selection to isolate capacity and XOR folding. The folded layout XORs the next address bits into the index. Each layout retains full target PC and header validity checks. A separate counted build run classified a valid entry with a different guest PC as a collision. Counts cover both the interpreter and the generated code's probes of this table. The frozen batch ran three fresh Perl calls and the resident process read the file eight times. Timing disabled counters and rotated the four layouts and the shipped package. The private package passed the native CTest suite 15/15. [Layout generator](cache-experiment.py) [Probe totals and five timing rounds](observations.json)

| Layout | Frozen valid-PC collisions | Resident valid-PC collisions | Frozen wall vs direct256 | Resident wall vs direct256 |
| --- | ---: | ---: | ---: | ---: |
| Direct, 256 slots | 138,751 | 347,740 | Control | Control |
| Folded, 256 slots | 67,959 | 128,900 | −0.9% | +0.6% |
| Direct, 1,024 slots | 3,460 | 1,942 | −0.7% | +0.6% |
| Folded, 1,024 slots | 3,944 | 3,268 | −1.3% | +3.1% |

The direct 256-slot resident cache already hit 97.58% of probes, which rises to 99.95% with 1,024 direct slots. The largest frozen timing reduction was 1.3% against the same-binary control and became a 3.1% median loss in the resident loop. The traced resident host spends 20 of 3,718 ticks in the indirect resolver and six in the slow branch resolver, consistent with the small measured wall response. The two outlying timing pairs are retained in the data.

## Memory replay

The resident host profile records 191 leaves in `MemoryOpGeneric`, 179 in `ProbeSharedTransfer`, 160 in `DecodeFields`, and 35 in `ExecuteMemorySlow`. The replay path in the SMP build decodes the captured guest word for a shared TLB probe. If the probe cannot finish the access, the fallback decodes it again. The isolated candidate passes the first decoded instruction through to the fallback and leaves the original raw word in place for fault reporting. The two packages use the same build preset and managed CLI. The candidate keeps the fault callback after the state commit and preserves the SMP-off slow function's raw-word input. The branch cache experiment and the unrelated indexed FMUL fix were absent from this pair. On Windows, the AArch64 instruction suite passed in the SMP-on and SMP-off builds. The Mac native suite passed 15/15. [Replay source generator](replay-experiment.py)

| Work | Rebuilt control | Replay candidate | Five paired ratios, median and range |
| --- | ---: | ---: | ---: |
| Frozen invocation | 310.0 ms | 311.0 ms | 1.000 [0.974, 1.033] |
| Resident, 12 reads | 2.315 s | 2.349 s | 1.005 [0.772, 1.300] |

The paired resident results include one large elapsed outlier in each arm. The other three resident ratios range from 1.003 to 1.017. The cold batch and the resident run both verified the full expected output in every trial. The rejected prototype only affects the second decode after the shared replay attempt fails. Even a replay hit still spends one DecodeFields call and the cost of a generic transfer. The large inclusive replay cost can coexist with the small benefit from removing duplicate decode. [Paired replay observations](observations.json)

The Node investigation used the 875 startup leaves in baked lookup routines to test a separate prefix index for baked scalar, pair, and sequence lookup. Its Perl guard used three paired rounds per case. The empty-input startup control improved by 4.37% [3.87%, 6.03%]. The complete frozen invocation took 3.23% longer [0.65%, 5.45%], with all three pairs moving in the same direction. The 12-read process took 0.64% longer at the paired median [−1.23%, +10.17%]. Every result matched its expected SHA-256. The regression on the frozen invocation outweighed the empty-input improvement. [Perl cross-workload guard](observations.json) [Node investigation](../node/README.md)

## Reproduction

Use the [original rootfs staging](../../20261201-a64-native-gap/README.md), one Mac process at a time, and the same packaged CLI. `run.py` defaults to the preregistered manifest when run from this checkout. For a copied script outside the checkout, pass `--manifest` with the same `workloads.json`. The driver keeps scratch files under `.perl-native-profile` in the workload directory and verifies the input and every result. To repeat the measurements and profiles, use the following commands with the shared paths for the current host.

```sh
bench() {
  python3 run.py --rootfs "$PANEL_ROOT" --vm-root "$VM_ROOT/panel" \
    --dotnet "$DOTNET" --cli "$CLI" "$@"
}

bench --case frozen --arms native default off exact --pairs 4 \
  --native-batch 16 --podish-batch 3 --output frozen.json
bench --case resident --arms native default --rounds 32 --native-batch 3 \
  --podish-batch 1 --output resident.json
bench --case resident --action native-perf --arms native --rounds 128 \
  --native-batch 2 --perf /usr/lib/linux-tools/6.8.0-151-generic/perf --output native.json
bench --case resident --action host --arms default --rounds 60 \
  --podish-batch 1 --sample-seconds 5 --output host.json
```

Build `pc-sampler.so` with `zig cc -target aarch64-linux-gnu.2.36 -fPIC -shared -O2 -o pc-sampler.so pc-sampler.c` and copy it into `.perl-native-profile` in both roots. Run `bench --case resident --action guest-pc --arms default --rounds 48 --podish-batch 1 --interval 2200 --output guest.json`. Resolve the raw profiles with `symbolize.py timer guest.pcs --root "$PANEL_ROOT"` and `symbolize.py perf native.perf.txt --root "$PANEL_ROOT"`. Record Mac stacks without the guest preload and run `symbolize.py sample host.sample` beside its .NET perf map.
