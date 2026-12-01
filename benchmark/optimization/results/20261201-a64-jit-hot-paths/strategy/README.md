# AArch64 region JIT scheduling

The two-worker default replenishes one CPU second of compiler credit per elapsed second. Setting `JitWorkers=4` also doubles the credit refill and raises both the global FIFO cap and the pending cap for each AArch64 MMU from two to four. This experiment varies worker count and refill independently with both caps fixed at two, then lifts both caps together in a stock four-worker arm. The 64 ms initial credit, moving compile cost estimate, hot threshold, region instruction cap and LLVM pipeline are common to all arms. [Scheduler experiment patch](strategy.patch) · [Original GCC queue experiment](../../20261201-a64-native-profiles/gcc/README.md#queue-capacity-and-recipe-reuse)

The recent-visit policy makes a hot candidate eligible when it records at least eight entries since its last ranking sample. Candidates still enter the ranking list at the default threshold of 64 block entries. The policy keeps existing scores and the 2 ms sample interval. It waits for evidence of repeat use before capturing a page region and spending compile credit. It applies to asynchronous AArch64 region mode. Exact mode and synchronous promotion use their existing admission rules. [Candidate ranking source](../../../../../libfibercpu/src/jit/llvm_hotness.h)

| Arm | Worker threads | CPU credit per elapsed second | Global FIFO cap | Pending per AArch64 MMU | Recent entries required |
| --- | ---: | ---: | ---: | ---: | ---: |
| `default` | 2 | 1 s | 2 | 2 | 0 |
| `moreworkers` | 4 | 1 s | 2 | 2 | 0 |
| `morebudget` | 2 | 2 s | 2 | 2 | 0 |
| `both` | 4 | 2 s | 2 | 2 | 0 |
| `stock4` | 4 | 2 s | 4 | 4 | 0 |
| `recent8` | 2 | 1 s | 2 | 2 | 8 |

## Measurement

The Apple M5 Max ran on AC power. The release package used `cf4ee31e` plus the validated shared-safe baked dispatch and AArch64 FMUL changes, then the scheduling experiment patch. Every arm uses the same binary. The native library used the 3 MiB baking preset, LLVM 21, Release and the same i386 and AArch64 SMP options as the integration package. Native CTest passed 15/15. Each workload starts a fresh Podish CLI. The direct compiler runs one guest vCPU and compiles the pinned `deflate.i`; the full zlib invocation uses four guest vCPUs and `make -j4 libz.a`. Timing rounds reverse variant order. The runner checks the direct assembly digest and the zlib archive digest and round trip. [Fixture and package provenance](../../20261201-a64-native-profiles/gcc/README.md) · [Integrated baseline](../../20261201-a64-native-profiles/integration.json)

## Release timing

Each cell reports the median paired elapsed change relative to `default` and the range across two opposite-order rounds. `default` took 5.520 s through direct `cc1` assembly emission and 9.508 s in `make -j4`, with a 16.485 s full zlib invocation. The first direct `cc1` control also had a longer CLI startup, so the direct comparison uses the guest work timer. [Per-run timings and output digests](screen.json)

| Arm | Direct `cc1` work | zlib `make -j4` work | Full zlib CLI |
| --- | ---: | ---: | ---: |
| `moreworkers` | +0.04% [−0.96%, +1.04%] | −0.06% [−0.07%, −0.05%] | −0.25% [−0.39%, −0.11%] |
| `morebudget` | −3.05% [−3.14%, −2.97%] | −0.13% [−1.59%, +1.34%] | −0.42% [−1.28%, +0.43%] |
| `both` | −3.26% [−3.73%, −2.78%] | +4.81% [+3.85%, +5.76%] | +2.49% [+1.79%, +3.19%] |
| `stock4` | −4.08% [−4.38%, −3.78%] | +4.77% [+4.39%, +5.14%] | +2.54% [+2.33%, +2.75%] |
| `recent8` | −0.44% [−0.88%, 0.00%] | −0.93% [−1.44%, −0.43%] | −0.41% [−0.52%, −0.30%] |

The larger refill accounts for most of the four-worker gain in these direct compiler runs. In the four-vCPU zlib build, either factor alone produced little change across the two rounds. Combining them made the build about 4.8% slower even with the queue and per-MMU caps held to two. A full build can still run more than two jobs at once because the guest processes use separate MMUs. Raising both caps alongside the worker count and refill produced a similar zlib slowdown in this screen.

## Compiler work and generated coverage

One separately instrumented invocation per arm counts compiler thread CPU, active jobs and retired guest instructions over the complete CLI invocation. The zlib counts include configuration and verification. The active-job interval includes time waiting for a shared recipe or linking, and cannot resolve host CPU placement. Generated retirement counts both single-member and multimember code and excludes replay in the interpreter. These runs provide attribution for the release comparisons. [Diagnostic records](profile.json) · [Profile run identities and fixture checks](profile-runs.json)

| Workload and arm | Worker CPU | Generated retired | Peak jobs | Elapsed with ≥3 jobs | Regions compiled / cache hits / cancelled | Regions installed |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `cc1` default | 6.00 s | 24.88% | 2 | 0 s | 248 / 0 / 5 | 246 |
| `cc1` moreworkers | 5.96 s | 25.10% | 2 | 0 s | 248 / 1 / 9 | 248 |
| `cc1` morebudget | 9.96 s | 34.46% | 2 | 0 s | 424 / 5 / 9 | 425 |
| `cc1` both | 10.10 s | 33.04% | 4 | 0.035 s | 422 / 5 / 17 | 425 |
| `cc1` stock4 | 11.42 s | 34.99% | 4 | 1.908 s | 484 / 4 / 15 | 485 |
| `cc1` recent8 | 6.10 s | 25.86% | 2 | 0 s | 247 / 0 / 4 | 246 |
| zlib default | 16.04 s | 8.94% | 2 | 0 s | 550 / 244 / 83 | 787 |
| zlib moreworkers | 16.14 s | 9.05% | 4 | 0.606 s | 527 / 302 / 99 | 823 |
| zlib morebudget | 30.50 s | 14.49% | 2 | 0 s | 1,039 / 646 / 130 | 1,669 |
| zlib both | 32.26 s | 15.33% | 4 | 4.156 s | 1,078 / 888 / 190 | 1,949 |
| zlib stock4 | 33.74 s | 14.50% | 4 | 6.248 s | 1,142 / 761 / 144 | 1,892 |
| zlib recent8 | 16.06 s | 8.44% | 2 | 0 s | 531 / 226 / 75 | 752 |

In zlib, `both` spends about 4.2 seconds with at least three compiler jobs active. `morebudget` spends nearly as much worker CPU over the full invocation while keeping at most two jobs active. The combination of longer compiler overlap and a slower build is consistent with short-term contention. The two-worker high refill yields 14.49% generated retirement, close to stock four-worker coverage at 14.50%. It also raises the count of queued work discarded after its MMU closes from 8 to 161, separately from the cancellations recorded inside a recipe lookup or compile. Requiring eight recent visits leaves worker CPU about level while changing which regions get installed. The gate's release timing differences are below 1% at the paired median.

### zlib make interval

A second profile records Podish's PID and timestamps the guest shell markers immediately before `make -j4` and after its timed return. The host marker intervals match the guest timer within 0.74 ms, and each pool event falls inside its launcher's monotonic lifetime. Active-job time is clipped to the marker interval. Compiler CPU is attributed to jobs that finish inside it, so a job spanning either boundary can shift CPU across that boundary. [Clock calibration and work checks](make-runs.json) · [Interval observations](make-profile.json)

| Arm | Make window | Compiler CPU from finished jobs | Elapsed with 0 / 1 / 2 / ≥3 active jobs |
| --- | ---: | ---: | ---: |
| `default` | 9.523 s | 9.51 s | 2.404 / 4.725 / 2.395 / 0 s |
| `morebudget` | 9.596 s | 18.95 s | 0.011 / 0.216 / 9.368 / 0 s |
| `both` | 10.299 s | 20.56 s | 1.236 / 2.547 / 3.032 / 3.485 s |

Two workers with the larger refill stayed active together through 97.6% of the make window. Four workers with that same refill spent 33.8% of the window with at least three active jobs and 12.0% with none. This overlap falls inside the four-vCPU build window. The trace records jobs in flight and leaves worker priority and vCPU scheduling unmeasured.

## Two-worker refill on Node and Perl

Three alternating-order pairs compare 1 CPU s/s to 2 CPU s/s using the same unprofiled CLI, managed assemblies, native library and staged guest scripts in both arms. The Node cold case runs the frozen Terser invocation once. The Node worker case starts four compression workers together and processes 64 MiB. Frozen Perl reports mean work time for three fresh Perl processes in one CLI. Resident Perl reads the same input twelve times in one Perl process. The scripts verified the Terser output marker, Node worker checksums and concurrent TurboFan completion, and Perl stdout digests. [Guard timings and checks](guards.json) · [Node fixtures](../../20261201-a64-native-profiles/node/README.md) · [Perl fixtures](../../20261201-a64-native-profiles/perl/README.md)

| Guard metric | Default median | Higher refill median | Paired elapsed change |
| --- | ---: | ---: | ---: |
| Node cold Terser, full CLI | 1.899 s | 1.889 s | −0.31% [−2.24%, −0.18%] |
| Node 64 MiB worker window | 2.680 s | 2.572 s | −4.04% [−7.86%, −1.82%] |
| Node 64 MiB, full CLI | 4.449 s | 4.349 s | −2.23% [−4.77%, −0.58%] |
| Perl frozen, one read per process | 0.318 s | 0.307 s | −5.46% [−8.09%, 0.00%] |
| Perl resident, twelve reads | 2.347 s | 2.097 s | −11.19% [−12.46%, −10.65%] |
| Perl resident, full CLI | 2.836 s | 2.551 s | −9.88% [−10.51%, −7.93%] |

## Policy implications

The experiments support keeping compiler parallelism and refill as independent controls. Two workers with higher refill improve direct `cc1`, Node workers and resident Perl in this cohort. The zlib build gains essentially no elapsed time from the same change while consuming about 90% more compiler CPU. The release default stays at two workers and 1 CPU s/s.

An opt-in higher refill could use the same two worker and pending caps. An adaptive policy could reserve extra credit for candidates that remain hot across successive samples in MMUs with sustained guest progress. The candidate scheduler already tracks recent visits. A follow-up could add individual install lifetimes alongside the existing retired-region and compiler CPU counters to check whether the extra capacity promotes durable work. A guest vCPU-count threshold alone would group Node workers and zlib together despite their different responses. The eight-visit screen also shows that recency alone is too weak a signal to choose a production policy.

A follow-up comparison should include long parallel GCC builds with repeated `cc1` children, a mix of short-lived and long-lived compiler processes, and a sustained one-MMU workload such as resident Perl or the Node worker test. Run on both an idle host and with competing guest load. Verify outputs and report work and full-launch time, worker CPU, queue cancellations, published recipe hits and retired generated coverage. The extra credit should fall back toward the default when expensive compiles reach short-lived MMUs too late to repay their cost. These measurements support testing that rule but do not establish a profitable admission threshold or the overhead of a production signal.

## Reproduction

Pass an integration tree that contains `src` and `candidate-cli`, the directory with `simde-src` and `unordered_dense-src`, and a new scratch directory to `build.sh`. Set `GCC` to the earlier GCC profile report directory, whose runner verifies the fixtures. Stage the compiler image, zlib archive and preprocessed input in the store as described in that report. [Fixtures](../../20261201-a64-native-profiles/gcc/README.md#reproduction)

```sh
mkdir -p "$SCRATCH"
bash build.sh "$SCRATCH" "$INTEGRATION" "$DEPS" release
python3 run.py --repo "$INTEGRATION/src" --dotnet "$DOTNET" --store "$STORE" \
  --cli "$SCRATCH/release-cli/Podish.Cli.dll" --gcc-runner "$GCC/run-pipeline.py" \
  --output "$SCRATCH/screen.json"

bash build.sh "$SCRATCH" "$INTEGRATION" "$DEPS" profile "$GCC/diagnostics.patch"
python3 run.py --repo "$INTEGRATION/src" --dotnet "$DOTNET" --store "$STORE" \
  --cli "$SCRATCH/profile-cli/Podish.Cli.dll" --gcc-runner "$GCC/run-pipeline.py" \
  --output "$SCRATCH/profile-runs.json" --pairs 1 --profile-dir "$SCRATCH/traces"
python3 summarize.py "$SCRATCH/traces" "$GCC/summarize.py" "$SCRATCH/profile.json"

python3 run.py --repo "$INTEGRATION/src" --dotnet "$DOTNET" --store "$STORE" \
  --cli "$SCRATCH/profile-cli/Podish.Cli.dll" --gcc-runner "$GCC/run-pipeline.py" \
  --output "$SCRATCH/make-runs.json" --workloads zlib-j4 --arms default morebudget both \
  --pairs 1 --profile-dir "$SCRATCH/make-traces" --make-window
python3 summarize.py "$SCRATCH/make-traces" "$GCC/summarize.py" "$SCRATCH/make-profile.json" \
  --runs "$SCRATCH/make-runs.json"
```

Use the release package for the refill guards. `NODE_RUNNER` and `PERL_RUNNER` refer to the earlier Node and Perl profile drivers. `PERL_MANIFEST` is the frozen workload manifest they used.

```sh
python3 run.py --repo "$INTEGRATION/src" --dotnet "$DOTNET" --store "$STORE" \
  --cli "$SCRATCH/release-cli/Podish.Cli.dll" --gcc-runner "$GCC/run-pipeline.py" \
  --node-runner "$NODE_RUNNER" --perl-runner "$PERL_RUNNER" --perl-manifest "$PERL_MANIFEST" \
  --panel-root "$PANEL_ROOT" --workloads node-cold node-workers perl-frozen perl-resident \
  --arms default morebudget --pairs 3 --output "$SCRATCH/guards.json"
```
