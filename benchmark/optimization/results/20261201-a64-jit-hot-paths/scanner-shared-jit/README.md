# AArch64 Solo LLVM loads from shared native backing

Node 14.21.3's `Scanner::Next` reads a token class at guest `0xfb221c`, then reads an indexed halfword from the switch table at `0xfb2240` and branches at `0xfb224c`. With the integrated control's Solo LLVM recipe, the switch-table load rejected every observed generated attempt even when the interpreter immediately completed it from the same shared-tagged mapping. The table lies on one read-only file-backed page of the fixed-address Node ELF. [Original replay analysis and guest instructions](../node/README.md#cold-scanner-switch)

## Measurement

The clean control was `cf4ee31ebb0d7e2647536708df24a7ff301b2a7e` with the integrated shared-safe region baking and AArch64 FMUL changes. These runs used Release, LLVM 21.1.8, the 3 MiB baking preset, AArch64 and i386 SMP, and the default disabled AArch64 micro-TLB. The host was an Apple M5 Max on AC power running macOS 27.2.1 (`26B131`). LLVM 21.1.8's `llc` identified the host CPU as `apple-m4`. The packages use identical managed binaries. The JSON records include native and managed package SHA-256 values, fixture hashes, run order, and all run times. [Integrated build and fixture provenance](../../20261201-a64-native-profiles/integration.json)

Every observation launches a fresh Podish CLI and guest workload. The two Node 14 workloads each run one guest vCPU with the same Node ELF, Terser bundle, resolved `fast-deep-equal` input, and fixed random seed. The phase fixture measures Node startup to JavaScript entry, module setup, and first minification with SHA-256 verification of the minified output. The frozen fixture reports full CLI time and verifies the original output marker. In the worker guard, Node 16.20.2 runs at four guest vCPUs. Four workers process a total of 64 MiB, verify the zlib round trips and worker checksums, and show concurrent TurboFan completion. CoreMark checks the expected CRCs over 200,000 iterations at one guest vCPU. Direct GCC 13.5 `cc1` verifies the prepared `deflate.i` and assembly output digests at one guest vCPU. [Node fixture sources](../../20261201-a64-native-profiles/node/README.md) · [GCC fixture provenance](../../20261201-a64-native-profiles/gcc/README.md)

## Broad inline fallback

The first candidate added a shared-native retry probe after the existing direct probe for ordinary single-register integer loads. It improved the module setup interval in all six phase pairs, while CoreMark's work interval was slower in both run orders. The first worker control ran more slowly than the second. Both passed the same checksum and concurrent TurboFan checks. The measurements below show the cost of this candidate before narrowing the generated path. [Source patch](broad-inline.patch) · [Node timing records](release-node.json) · [Guard timing records](release-guards.json)

The elapsed change is the median of within-pair ratios, with the minimum and maximum in brackets. The control and candidate columns give their independent medians. Negative change denotes shorter elapsed time. Each group reverses arm order between pairs. The final phase pair took longer in both arms and is included.

| Workload window | Pairs | Control | Candidate | Paired elapsed change |
| --- | ---: | ---: | ---: | ---: |
| Node phase, Node startup to first minification | 6 | 1.571 s | 1.523 s | −2.01% [−6.86%, +0.58%] |
| Node phase, startup to JavaScript entry | 6 | 0.452 s | 0.445 s | −1.72% [−6.54%, +4.41%] |
| Node phase, JavaScript entry to module readiness | 6 | 0.771 s | 0.734 s | −3.40% [−8.94%, −0.04%] |
| Node phase, module readiness to first minification | 6 | 0.348 s | 0.344 s | −1.39% [−6.67%, +2.07%] |
| Node phase, full CLI | 6 | 2.237 s | 2.206 s | −1.32% [−4.41%, +3.56%] |
| Frozen Node Terser, full CLI | 6 | 2.306 s | 2.176 s | −3.64% [−16.35%, +4.98%] |
| Node 64 MiB workers, gate-to-result | 2 | 4.035 s | 3.431 s | −13.26% [−25.80%, −0.71%] |
| Single-vCPU CoreMark, timed iterations | 2 | 9.855 s | 10.321 s | +4.72% [+4.22%, +5.23%] |
| Direct GCC `cc1`, work through assembly emission | 2 | 6.104 s | 6.184 s | +1.30% [+0.59%, +2.02%] |

## Narrow indexed-load fallback

The second candidate limits the shared-native probe to ordinary byte and halfword indexed integer loads in the Solo LLVM recipe. The existing direct VPN probe runs first. The shared-native probe checks the guest virtual range and natural alignment and accepts an exact page tag with the native shared bit. A failed shared-native check exits through the normal replay path. Both Scanner loads in the diagnosis are indexed byte or halfword loads. [Scope change from the first candidate](narrow.patch) · [Guest machine instructions](../node/guest-sites.asm)

All six phase pairs finished the first minification faster. Five of six frozen launches were faster. The largest repeated phase improvement was in module setup. The 64 MiB worker guard completed every run with the expected digest and concurrent TurboFan. CoreMark CRCs matched across the three pairs, with a 0.65% median difference in its work interval. CoreMark's 200,000 iterations completed in under the official 10-second minimum in this set, so the comparison uses timed iterations and CRCs. The direct `cc1` pairs all produced the expected assembly and had a wide elapsed range, including one candidate observation at 7.945 s paired with a 6.098 s control. [Node timing records](narrow-node.json) · [Guard timing records](narrow-guards.json)

| Workload window | Pairs | Control | Candidate | Paired elapsed change |
| --- | ---: | ---: | ---: | ---: |
| Node phase, Node startup to first minification | 6 | 1.372 s | 1.326 s | −3.32% [−11.31%, −1.89%] |
| Node phase, startup to JavaScript entry | 6 | 0.399 s | 0.389 s | −2.36% [−10.89%, −1.48%] |
| Node phase, JavaScript entry to module readiness | 6 | 0.666 s | 0.633 s | −4.82% [−12.26%, −3.21%] |
| Node phase, module readiness to first minification | 6 | 0.308 s | 0.302 s | −1.51% [−9.78%, +2.44%] |
| Node phase, full CLI | 6 | 1.976 s | 1.915 s | −3.41% [−8.97%, −0.05%] |
| Frozen Node Terser, full CLI | 6 | 1.951 s | 1.890 s | −2.92% [−3.30%, +1.84%] |
| Node 64 MiB workers, gate-to-result | 3 | 3.139 s | 3.261 s | −2.93% [−4.83%, +3.90%] |
| Single-vCPU CoreMark, timed iterations | 3 | 9.198 s | 9.232 s | +0.65% [−0.04%, +1.06%] |
| Direct GCC `cc1`, work through assembly emission | 3 | 5.744 s | 5.803 s | +3.19% [+1.03%, +30.29%] |

### Matched Scanner replay counts

The same collector in two opposite-order diagnostic pairs focused on guest PCs `0xfb21a8` through `0xfb224c`, inclusive. The collector instruments the interpreter and generated code and can change when regions are selected and installed. The clean elapsed times come from the runs above. Every targeted PC retired exactly 815,024 times in each arm. [Collector implementation](../gcc/arm-path-probe.patch) · [Diagnostic records and binary identities](narrow-counts.json)

| Guest PC | Event | Control, pair 1 / pair 2 | Candidate, pair 1 / pair 2 |
| --- | --- | ---: | ---: |
| `0xfb221c` | Generated fast load | 0 / 0 | 670,354 / 724,617 |
| `0xfb221c` | Generated replay | 660,380 / 718,235 | 3,442 / 3,442 |
| `0xfb2240` | Generated fast load | 0 / 0 | 675,785 / 728,384 |
| `0xfb2240` | Generated replay | 660,595 / 718,846 | 0 / 0 |
| `0xfb224c` | Generated `br` retirement | 0 / 0 | 675,785 / 728,384 |
| `0xfb224c` | Generated decoded link hit | 0 / 0 | 647,915 / 697,992 |

The control replayed every generated load attempt at both PCs. The candidate reduced byte-load replay to 0.51% and 0.47% of generated attempts. All 3,442 generated byte replays in each candidate run reached generic memory service. The halfword load completed all of its generated attempts, and the following branch retired in generated code on every one of those visits. There were zero generic memory calls at the halfword in both arms. The second candidate capture also recorded 1,072 in-region branch targets. [Per-PC counters](narrow-counts.json)

The dump-only halfword objects show the existing direct signed tag comparison on both arms. After mismatch, the control branches to `FiberArmJitRetry`. The candidate checks the shared native tag and calls the generic `__atomic_load` helper before continuing in generated code. As a comparison point, the immediate halfword load at `0xfa711c` in the UTF-16 scan used the same 11-instruction page-edge, direct tag, addend and load sequence in both dumps. [Counter-free host instruction excerpts](narrow-assembly.txt)

## Native-aligned indexed-load fallback

The final candidate separates the shared probe's host pointer from the direct probe's stack buffer. Clang can then emit naturally aligned relaxed atomic byte and halfword loads into the JIT kernel bitcode. Its clean comparisons use a control rebuilt in the same physical source and build directories, with the same configuration and managed binaries. The earlier integrated control and this rebuild used the same source after newline normalization, with different Mach-O text. [Alignment change](aligned.patch)

All six phase pairs finished module setup faster, and five finished the first minification faster. The second phase pair's control had a longer startup, and two of the frozen pairs had a slower candidate launch. All phase runs verified the first-minification digest. [Same-tree Node timing records](aligned-node.json)

All six runs of each guard produced the expected output, and every worker run showed concurrent TurboFan completion. CoreMark's CRC-verified work interval was slower in all three pairs, with a median change of +1.93%. Its 200,000 iterations took less than the official 10-second minimum. The direct compiler and 64 MiB worker work intervals changed sign across pairs. [Same-tree guard timings and acceptance records](aligned-guards.json)

| Workload window | Pairs | Control | Candidate | Paired elapsed change |
| --- | ---: | ---: | ---: | ---: |
| Node phase, Node startup to first minification | 6 | 1.422 s | 1.386 s | −2.77% [−17.17%, +0.12%] |
| Node phase, startup to JavaScript entry | 6 | 0.414 s | 0.414 s | −0.95% [−33.85%, +5.19%] |
| Node phase, JavaScript entry to module readiness | 6 | 0.695 s | 0.662 s | −3.93% [−9.46%, −1.17%] |
| Node phase, module readiness to first minification | 6 | 0.313 s | 0.312 s | −1.51% [−5.46%, +2.07%] |
| Node phase, full CLI | 6 | 2.051 s | 2.008 s | −2.50% [−20.40%, −0.02%] |
| Frozen Node Terser, full CLI | 6 | 2.051 s | 2.031 s | −2.60% [−3.08%, +10.80%] |
| Node 64 MiB workers, gate-to-result | 3 | 2.793 s | 2.740 s | −1.92% [−12.56%, +1.45%] |
| Node 64 MiB workers, full CLI | 3 | 4.584 s | 4.585 s | +1.16% [−8.18%, +1.49%] |
| Single-vCPU CoreMark, timed iterations | 3 | 9.320 s | 9.511 s | +1.93% [+0.10%, +2.05%] |
| Direct GCC `cc1`, work through assembly emission | 3 | 5.536 s | 5.552 s | +0.38% [−0.61%, +2.38%] |

### Final replay and generated code

Two diagnostic pairs used the same collector and Scanner range as the earlier narrow candidate. The probe control was built from the integrated source. The probe candidate added the final native-aligned patch. Each targeted PC retired 815,024 times per invocation. The generated switch-table load completed every generated attempt, and the following branch retired in generated code on those same visits. The byte-load replay rates were 0.46% and 0.48% per generated attempt. These counts describe instrumented executions with asynchronous region installation. [Final diagnostic counts and instrumented package hashes](aligned-counts.json)

| Guest PC | Event | Control, pair 1 / pair 2 | Candidate, pair 1 / pair 2 |
| --- | --- | ---: | ---: |
| `0xfb221c` | Generated fast load | 0 / 0 | 736,912 / 700,869 |
| `0xfb221c` | Generated replay | 687,883 / 756,400 | 3,439 / 3,415 |
| `0xfb2240` | Generated fast load | 0 / 0 | 741,405 / 734,830 |
| `0xfb2240` | Generated replay | 710,011 / 771,309 | 0 / 0 |
| `0xfb224c` | Generated `br` retirement | 0 / 0 | 741,405 / 734,830 |
| `0xfb224c` | Generated decoded link hit | 0 / 0 | 710,702 / 704,410 |

In the dump-only candidate region, both indexed loads compare the full direct tag first. The miss branch checks the virtual range and exact native shared tag, then rejoins the same addend load and executes `ldrb` or `ldrh` directly on a hit. LLVM folded away the halfword alignment check for the aligned indexed address in this recipe. The immediate `ldrh` at `0xfa711c` uses 11 host instructions for the page-edge check, direct tag probe, addend and load. [Final host instruction excerpts](aligned-assembly.txt)

The macOS Release suite passed 15/15 with AArch64 SMP enabled in each micro-TLB configuration and 12/12 with AArch64 SMP disabled. The focused Solo test observes the decoded load handler after JIT installation. It detects the control's replay and verifies signed and unsigned indexed loads, replay on a populated slow tag or unsuitable alignment, and faults on invalid or high virtual addresses. With AArch64 SMP disabled, the same-tree builds have identical Mach-O text and identical LLVM kernel instructions. The kernel IR source-location metadata differs. [Native test outputs and build identity checks](native-tests.txt)

The optional `ENABLE_TLB_STATS` build counts the failed direct probe and the following shared probe as separate lookups. The per-PC diagnostic builds leave that option off and count the final generated transfer or replay.

## Reproduction

Stage the pinned Node and GCC fixtures and CoreMark ELF from the preceding studies. `WORKSPACE` contains the `panel-root`, `coremark-root`, and `vm.path`. `RUNTIME` contains `sdk11` and `store`. `NODE_RUNNER` is the archived Node `profile.py` beside `minify-phases.cjs`. `GCC_RUNNER` is the archived GCC `run-pipeline.py`. `CONTROL` and `CANDIDATE` are release `Podish.Cli.dll` paths from the matched native build. Use a new `OUT` directory namespace for each cohort. [Node fixture staging](../../20261201-a64-native-profiles/node/README.md#reproduction) · [GCC fixture staging](../../20261201-a64-native-profiles/gcc/README.md#reproduction)

```sh
run() {
  python3 run.py --repo "$SOURCE" --workspace "$WORKSPACE" --runtime "$RUNTIME" \
    --node-runner "$NODE_RUNNER" --gcc-runner "$GCC_RUNNER" "$@"
}

run --control "$CONTROL" --candidate "$CANDIDATE" --workloads phase cold \
  --pairs 6 --output "$OUT/node"
run --control "$CONTROL" --candidate "$CANDIDATE" --workloads cc1 coremark workers \
  --pairs 3 --first candidate --output "$OUT/guards"
```

For Scanner counters, use the same `arm-path-probe.patch` on each build. `build-probe.sh` applies the collector to an existing Release source and build directory, stages a separate CLI, and reverses the collector overlay. Use fresh invocations for counts and for dump-only object collection. [Collector build](../gcc/build-probe.sh) · [Dump-only capture](../node/capture.sh)

```sh
bash build-probe.sh "$SOURCE" "$BUILD" "$(dirname "$CANDIDATE")" \
  ../gcc/arm-path-probe.patch "$OUT/candidate-probe"
run --control "$CONTROL_PROBE" --candidate "$OUT/candidate-probe/Podish.Cli.dll" \
  --capture counts --workloads phase --pairs 2 --output "$OUT/counts"
sh ../node/capture.sh dump cold "$OUT/candidate-dump" "$(dirname "$NODE_RUNNER")" \
  "$WORKSPACE" "$RUNTIME" "$OUT/candidate-probe/Podish.Cli.dll"
```
