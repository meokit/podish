# Android decoded code-cache budgets

Android starts many independent guest address spaces. The device profile used
an 8 MiB decoded block budget for each address space, which did not bound the
sum across the device. A trace from the formal Android 13 ARM64 Browser image
(production boot and first visible content, approximately 604 seconds of log
timestamps) recorded 361 `CodeCacheBudgetFlush` events across 23 address spaces.
The three largest contributors had 106, 105 and 77 flushes; the flushed pools
represented approximately 2.82 GiB of cumulative decoded allocations. This is
allocation churn, **not** a measurement of resident cache size.

The earlier [software EGL comparison](browser-android-egl-native-compare.md)
found no worker cache flushes with a 64 MiB per-address-space budget, versus
repeated flushes at 8 MiB. That experiment also observed an approximately
102 MB higher Chrome renderer RSS near T+40 s, and did not pass the original
strict cold-fence timing gate. It supports raising the hot address-space
budget, but not an uncapped increase across all Android processes.

## Initial device policy

* `BlockCacheSize=64m`: on-demand decoded storage for each single-vCPU
  address space (the same per-cache ceiling as the general runtime default).
* `GlobalBlockCacheSize=384m`: a hard aggregate reservation limit for the
  decoded allocation bytes of **one CPU run / one emulator instance**. This
  leaves room for several hot Android address spaces without allowing each
  process to grow to the ceiling independently. It is opt-in for other
  workloads; existing profiles without this option retain their behavior.

The global budget counts the same requested block allocation bytes as
`BlockCacheSize`. It also includes serial, parallel-lane and engine-private
arenas. Existing SMP per-lane budgeting is unchanged; Android's device policy
uses one vCPU. Guest page memory, allocator rounding and index metadata,
native executable JIT arenas, and the Browser's compiled Wasm code are not
part of this counter. 384 MiB is an initial conservative aggregate budget,
not a claim that total Wasm or process memory is capped at 384 MiB.

## Reclamation

Reserve before allocating; release charges after the owning arena is
destroyed, including fork/exec/reset teardown. When a reservation is denied,
the decoder uses its existing scalar fallback and returns cache pressure.
The scheduler in its outer owner dispatch loop, after joining any guest
lanes, takes the pressure event and reclaims least-recently-executed
quiescent address spaces. It prefers keeping the next selected address space
and frees approximately one eighth of the total cap, or the largest denied
allocation if greater. A native guard refuses reclamation while an engine or
core has active execution. If a block cannot fit even an empty budget, the
scalar path remains available.

Logs distinguish local budget saturation (`CodeCacheBudgetFlush`) from
aggregate reclamation (`GlobalCodeCacheReclaimed`). Tune the two values
separately using cold and warm Android boot/application traces, renderer RSS,
and both event counts. Avoid changing the guest page budget or JIT mode when
performing a controlled cache-only comparison.

## Initial qualification of 64 / 384 MiB

The Release AArch64 Browser publish was served from a local HTTP server with
the exact same formal Android image (default 1.5 GiB guest page quota,
one vCPU, 960×540, exact JIT). In a 300.8-second fresh Chrome observation:

| Observation | 64 MiB / 384 MiB |
| --- | ---: |
| First Wayland frame | 158.7 s |
| First nonblank content | 274.6 s |
| Local budget flushes | 4 |
| Aggregate reclamation passes | 5 |
| Cumulative decoded bytes reclaimed globally | 262.1 MiB |
| Highest sampled renderer RSS | 3725.6 MiB |
| `SysPrctl` unhandled warnings | 0 |

The first global denial was at T+190.5 s: 402,653,088 requested bytes
against a limit of 402,653,184, a denied allocation of 128 bytes, and
54,211,296 bytes reclaimed at the next safe point. All five recorded
global pressure samples remained below the limit. No session failure was
observed through the end of the window. This demonstrates the distinct
limits under real Android load, not complete boot/input qualification or
a controlled speedup versus the older public-network trace: the latter
also used the older prctl implementation and different network conditions.
The relatively high renderer RSS argues for retaining the 384 MiB initial
global cap rather than increasing it without further long-session testing.

Native regressions exercise independent runs, shared address-space charges,
cache denial and scalar progress, oldest-quiescent victim selection, and
charge release after reset/destruction. AArch64 and i386 coverage passed
alongside syscall, MMU transfer, memory and Android device policy tests
(152 tests in the selected regression run).
The dual AArch64/i386 SMP build also passed all 18 selected SMP/cache tests,
including charging and retiring the distinct engine-private arenas of
threads sharing an address space.

## Warm WebGPU boot, 64 versus 128 MiB per address space

Two paired M5 Max / Chrome 158 runs cloned the same Browser data and warm
OPFS image cache. A diagnostic launch witness confirmed the address-space
budget in each run. The global budget stayed at 384 MiB and the image
network byte count was zero. The test order was 64, 128, 128, 64 MiB.

| Pair | First WebGPU frame 64 / 128 MiB | Init boot-completed action 64 / 128 MiB |
| --- | ---: | ---: |
| 1 | 87.256 / 89.609 s | 101.575 / 103.905 s |
| 2 | 81.991 / 82.359 s | 95.773 / 95.407 s |

The 64 MiB runs each flushed one address space at T+76–80 s. The 128 MiB
runs had zero local flushes in the observation window. Global reclamation
through the post-boot stop increased from one event to two per run. The
larger budget increased the maximum sampled renderer RSS through init by
about 151 MiB in the first pair and 40 MiB in the second. The init timing
changes differed in direction and the 64 MiB policy remains the baseline.
Evidence is in `artifacts/aarch64-linked-boot-investigation/budget-summary.json`.
