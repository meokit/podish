# Node.js AArch64 hot paths

The cold probe runs one fresh Node 14.21.3 process at one guest vCPU. It uses the phase fixture, which resolves the same `fast-deep-equal` input and calls the same Terser options as the frozen cold fixture. One Node 16.20.2 process runs the 64 MiB probe at four guest vCPUs. Its four workers process 256 rounds of 65,536 bytes each. Every round checks the zlib round trip. The four output hashes and compressed byte totals must match, and each invocation must show concurrent compilation and a completed TurboFan optimization of `smpHot`. Mac and OrbStack SHA-256 checks matched for both Node ELFs, the cold fixture and resolved JavaScript input, the Terser bundle, and the staged worker fixture. [Fixture and output checks](capture.sh) · [Previous identity records](../../20261201-a64-native-profiles/node/identities.txt)

The two Podish-only diagnostics in the previous profiling run used dylib SHA-256 `776211fe2e7bdb1eb103caeabbb472b72feb4807b762eccbb6684c5801d60725`. Its separately sampled delivery dylib was `eeafbb81981beda6ad4a180741234a5a715701897587aaa2b993fff05f9a14db`. The new uninstrumented control is the integrated build with shared-safe region baking and the scalar FMUL change, SHA-256 `e65db9b44674c48183e1d476a96df0c423df2f7e3e4f6e8684ed74e96ac9c86e`. The two Node ELFs are fixed-address AArch64 executables. The filters use their symbol ranges with exclusive upper bounds. [Selected addresses](sites.json) · [Guest machine instructions](guest-sites.asm)

## Locating the work in the frozen ELFs

The table re-reduces existing recordings by ELF IP. Native `perf` sampled the userspace CPU clock at 997 Hz across 48 fresh frozen cold invocations and eight 64 MiB invocations. The cooperative Podish sampler logged the current guest PC at eligible checkpoints after randomized thread CPU intervals. It used one cold phase invocation and one 64 MiB invocation. Shares use all observations in the applicable recording. The Podish clock and checkpoints favor eligible boundaries. Host leaves and guest PCs are separate observations. [Cold per-PC samples](cold-samples.json) · [Worker per-PC samples](workers-samples.json) · [Original collection](../../20261201-a64-native-profiles/node/README.md)

| ELF guest range | Native CPU-clock samples | Podish cooperative PC samples |
| --- | ---: | ---: |
| Cold total | 2,391 | 1,325 |
| `Scanner::Next`, `0xfb21a8–0xfb334c` | 225 (9.41%) | 121 (9.13%) |
| Token switch table, `0xfb2238–0xfb2250` | 8 (0.33%) | 41 (3.09%) |
| UTF-16 identifier scan, `0xfa6fb0–0xfa744c` | 111 (4.64%) | 62 (4.68%) |
| First dependent scan chain, `0xfa70e4–0xfa7128` | 14 (0.59%) | 16 (1.21%) |
| Second dependent scan chain, `0xfa7140–0xfa7184` | 10 (0.42%) | 13 (0.98%) |
| 64 MiB worker total | 12,255 | 16,152 |
| `longest_match`, `0x14e2cb0–0x14e2eac` | 5,411 (44.15%) | 5,133 (31.78%) |
| Hash-chain advance and bounds, `0x14e2d28–0x14e2d40` | 2,936 (23.96%) | 3,393 (21.01%) |
| First candidate byte check, `0x14e2d40–0x14e2d58` | 1,382 (11.28%) | 828 (5.13%) |
| Further candidate byte checks, `0x14e2d58–0x14e2d88` | 444 (3.62%) | 339 (2.10%) |
| Unrolled byte compare loop, `0x14e2d90–0x14e2e20` | 216 (1.76%) | 320 (1.98%) |
| Second `longest_match` symbol, `0x1b3d9c8–0x1b3dbc4` | 0 | 0 |

All 41 cooperative token switch observations landed at the block entry `0xfb2238`. The six-instruction block loads a halfword at `0xfb2240`, sign-extends and scales it, then branches indirectly at `0xfb224c`. Its 115 static table entries map to 22 distinct addresses. Of those entries, 84 map to the scanner's range-check failure path at `0xfb2228` and 11 map to `0xfb2520`. Static occupancy gives the possible destinations. The two UTF-16 windows contain dependent pointer loads, each followed by a byte store, a length update and a halfword load for the next character. [Machine instructions](guest-sites.asm) · [Sample rows](cold-samples.json)

The first two `longest_match` windows account for 4,318 of 5,411 native observations and 4,221 of 5,133 cooperative observations in that function. Native leaf IPs peak on `ldrh w1, [x11, x1, lsl #1]` at `0x14e2d2c` (1,410), the chain budget decrement at `0x14e2d38` (1,336), and `ldrb w5, [x2, w7, sxtw]` at `0x14e2d4c` (1,259). Cooperative observations peak on the corresponding block starts `0x14e2d28`, `0x14e2d38` and `0x14e2d40`. The halfword load supplies the next candidate, and a failed first byte comparison branches back to advance the chain. The sampled native cost is concentrated in this search, with roughly 0.54 aggregate CPU seconds per invocation in those two windows at the recorded sampling interval. [Exact sampled PCs](workers-samples.json) · [Machine instructions](guest-sites.asm)

## Counter scope

The shared probe counts focused guest PCs across the whole invocation. The cold phase timer measures Node start, JavaScript entry, module readiness and first minification. The separate worker timer starts at the shared worker gate and stops at the final result. Generated retirement combines region and exact JIT. A generated replay may be followed by a second probe in the interpreter and eventual retirement there. Successful memory fast paths combine the micro-TLB and backing TLB. The generic slow-memory timer sums thread CPU time inside the native memory handler and includes the measurement overhead of that timer. It also counts the subset reached from a generated replay. [Shared probe and calibration](../gcc/arm-path-probe.patch)

The probe dylib SHA-256 is `76f2d9a83358ce0b0191b40368a9c7e4ed0082306aa9fcf9384f369af7c3c006`. It uses the integrated source as its base. The control and probe share the same managed CLI and Fiberish.Core binaries. These are one-invocation measurements per mode. The counters raised cold launch time from 2.007 to 2.482 s (+23.7%) and four-vCPU worker gate-to-result time from 2.849 to 3.230 s (+13.4%). This observation also changes the time available for asynchronous JIT installation. Use the counts to describe the observed path and conditional rates. The counter-free host snapshots used separate invocations with assembly dumps and macOS sampling. Every arm passed the minification digest or the worker check, including three or four completed TurboFan optimizations of `smpHot` in each worker capture. [Package, timing and acceptance records](captures.json)

| Focused function | Interpreter retired | Generated retired | Generated share |
| --- | ---: | ---: | ---: |
| `Scanner::Next` | 23,042,584 | 48,958,329 | 68.00% |
| UTF-16 identifier scan | 19,135,633 | 17,138,612 | 47.25% |
| `longest_match`, sampled copy | 115,358,234 | 9,032,859,624 | 98.74% |
| `longest_match`, second copy | 0 | 0 | — |

Retirement includes instructions reached inside fused and baked interpreter spans via their decoded guest slot indices. At the measured cold switch, the indexed load's interpreter retirements and the following branch retirements agree exactly. The probe records aggregate dispatch outcomes by source PC. The table occupancy above describes possible targets. [Cold counters](cold-counts.csv) · [Worker counters](workers-counts.csv) · [Counter implementation](../gcc/arm-path-probe.patch)

## Cold scanner switch

The switch block began in generated code 771,152 of 815,024 times (94.62%). At `0xfb2240`, all 771,152 generated `ldrh` attempts replayed. All 815,024 accesses at that PC retired under the interpreter's shared-memory retry with zero generic slow-memory calls and zero faults. The `br` at `0xfb224c` therefore ran entirely in the interpreter. Its 781,887 hits and 32,850 misses give a 95.97% hit rate among link probes. The other 287 dispatches exhausted their budget. The preceding token-class read at `0xfb221c` also had 763,194 generated replays. Its 815,024 interpreter visits used 811,583 immediate shared retries and 3,441 generic slow-memory calls. [Cold per-PC counters](cold-counts.csv)

The counter-free object puts the `0xfb2240` load in a solo recipe. Its indexed addresses are `0x1f5b18c + 2 × class` for classes 0 through 114. The halfwords are aligned and lie in one 4 KiB page of the ELF's file-backed read-only executable segment. The object checks just the tag at this load. It compares the guest page number to the sign-extended cached tag and takes the `FiberArmJitRetry` tail on mismatch. The interpreter's immediate shared retry accepts the cached tag after masking its shared-memory bits and completes the load before any MMU callback. Taken together, the guard and successful retries identify the shared tag as the reason for rejection. Solo mode flushes tags on a mode change, and its TLB fill sets the shared bit for backing without the stable-backing property. The managed mapping assigns stable backing to pooled pages, and the host snapshot shows read-only mapped-file ranges for the Node ELF. [Generated instructions, ELF and host mappings](generated-assembly.txt) · [TLB probe](../../../../../libfibercpu/src/aarch64/memory.h) · [TLB fill](../../../../../libfibercpu/src/mem/tlb.h) · [Retry handler](../../../../../libfibercpu/src/aarch64/aarch64.cpp) · [Mode change](../../../../../libfibercpu/src/mem/arm_mmu.cpp) · [Managed stable backing](../../../../../Fiberish.Core/Memory/HostPageRef.cs)

The two UTF-16 dependent access windows had 2,513,291 and 1,209,038 generated fast transfers, and 2,727 and 2,447 generated replays respectively. The byte stores at `0xfa710c` and `0xfa7168` replayed 355 of 279,629 and 315 of 242,486 generated attempts. The cold host sample mapped 22 out of 57 executable-arena leaves to selected objects, and one of these mapped to the token switch window. Per-retry CPU time at the switch remains unresolved. [Cold host mapping](cold-host.json) · [Cold per-PC counters](cold-counts.csv)

## Four-vCPU zlib search

All four host execution threads contributed to `longest_match` retirement. Its 1,947,850,975 generated fast memory transfers and 346,789 generated memory replays give a replay rate of 0.0178%. The halfword chain step at `0x14e2d2c` replayed 180,631 of 542,533,580 generated attempts (0.0333%). The first candidate byte load at `0x14e2d4c` replayed 81,242 of 574,356,731 (0.0141%). Generic slow memory service for the entire function took 53.1 ms of summed thread CPU time under the counting probe, including 41.4 ms on retries originating in generated code. The generated backward branch after the first byte comparison was taken 520,327,495 of 574,275,489 times (90.61%). All those taken edges stayed in-region. [Worker per-PC counters](workers-counts.csv)

The counter-free host snapshot matched 1,692 leaves to the installed shared `longest_match` region. The installed solo variant containing the same chain step received zero leaves. Across the focused compiled objects, 1,351 leaves map to guest lines in `longest_match`, including 645 in the chain-advance window and 335 in the first candidate byte window. This capture retained 16,138 non-wait leaves across all sampled host threads, with 3,264 in the executable arena. The DWARF association can cover adjacent guest operations because LLVM moves host instructions within a region. [Worker host mapping](workers-host.json) · [Installed memory modes](captures.json)

In the shared object, each of the two dominant scalar guest loads maps to a contiguous 13-instruction host sequence. The halfword path computes the address, checks its range and alignment, looks up the read TLB, compares the shared tag, loads the host addend, then issues the halfword load. The byte path repeats the address, range, tag and addend work. The sampled in-region code also performs budget checks, loads live guest values from state and materializes NZCV. The emitted code and the very low replay rates place most observed execution inside the generated fast path of the dependent zlib search. [Counter-free generated instructions](generated-assembly.txt)

## Reproduction

Use the archived Node workspace and runtime, and copy the previous Node directory's `profile.py`, `minify-phases.cjs` and `summarize.py` to `PREVIOUS` on the Mac. `CONTROL` and `PROBE` point to their respective `Podish.Cli.dll` files. The probe is built with the shared GCC investigation patch. Create `OUT` before capture.

```sh
for job in cold workers; do
  sh capture.sh control "$job" "$OUT/$job-control" "$PREVIOUS" "$WORKSPACE" "$RUNTIME" "$CONTROL"
  sh capture.sh counts "$job" "$OUT/$job-counts" "$PREVIOUS" "$WORKSPACE" "$RUNTIME" "$PROBE"
  sh capture.sh dump-host "$job" "$OUT/$job-host" "$PREVIOUS" "$WORKSPACE" "$RUNTIME" "$PROBE"
  python3 reduce-host.py "$job" "$OUT/$job-host" --previous "$PREVIOUS"
done
```

To reduce the archived native and cooperative samples, extract the native IPs with `perf script -F ip,dso --symfs "$native_root" -i "$perf_data"`, then run `python3 reduce.py "$job" --native "$native_ips" --guest "$guest_pc_csv"`. Sampled frames carry the runtime address. The host reducer aligns emitted Mach-O text using materialized wrapper addresses. DWARF line rows identify the currently associated guest offset inside a compiled object. Optimizer motion and shared exit code can reduce this mapping's precision. [Native and guest sample reducer](reduce.py) · [Host leaf and static object reducer](reduce-host.py)
