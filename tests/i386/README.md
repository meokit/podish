# i386 SMP checks

Configure the native build with `FIBERCPU_I386_SMP=ON` and
`FIBERCPU_TEST_I386_SMP=ON`. Run the conformance target and, separately, the
optional two-thread host primitive comparison.

```sh
ctest --test-dir "$NATIVE_BUILD" -C Release -R '^i386_smp_atomics$' --output-on-failure
"$NATIVE_BUILD/Release/fibercpu_i386_smp_atomic_test" --bench
```

The test covers i386 operand widths from byte through `CMPXCHG8B`,
implicit memory `XCHG`, overlapping writes through separate guest virtual
addresses, and owner retry at cache-line and guest-page boundaries. The
aligned-versus-unaligned host comparison checks the same final counter for
both the CAS loop and the direct fetch-add path. On a single-config build,
the executable is directly below the build directory.

On Windows 11 build 22631, an AMD Ryzen AI MAX PRO 390 reported a 64-byte
cache line. In five alternating two-thread pairs of 500,000 verified
operations per run, median time per completed operation fell from 14.103 to
6.047 ns for an aligned dword and from 13.960 to 6.072 ns for a dword at
offset one. The microbenchmark measures host primitives on a contended
counter. [Raw samples](../../artifacts/i386-smp/windows-host-rmw.txt)

On x86-64, the same-host-cache-line RMW path uses explicit machine
instructions with a raw address. The implementation reads the CLFLUSH
line-size field through CPUID to admit unaligned operands. A cross-line
operation uses owner retry because split-lock detection can raise #AC.
[Intel Software Developer’s Manual](https://cdrdv2-public.intel.com/843823/252046-sdm-change-document-1.pdf)

AMD guarantees ordinary atomic loads and stores within an aligned eight-byte
region. For a wider same-host-line span, the worker uses `XCHG` for a store
and can use `LOCK XADD` with zero for a load from dirty writable RAM. The
read and write tags share one backing and normal mapping invalidation
removes that permission proof. The native test checks permission revocation
and the guest-visible value, flags, and neighbor bytes.
[AMD64 Architecture Programmer’s Manual, Volume 1, §3.9.1.3](https://www.amd.com/content/dam/amd/en/documents/processor-tech-docs/programmer-references/24592.pdf)

On AArch64, a naturally aligned operand uses its native-size atomic. An
unaligned operand can use a naturally aligned 4-, 8-, or 16-byte CAS
container wholly inside the pinned, writable RAM page. The compare loop
preserves neighbor bytes from each observed container value. The 16-byte
case requires lock-free compiler lowering and OS-reported LSE. Each guest
LOCK orders memory before and after the RMW. Operands outside those
conditions retry on the owner once the other guest lanes have joined.
[Arm LSE and atomics](https://developer.arm.com/community/arm-community-blogs/b/tools-software-ides-blog/posts/making-the-most-of-the-arm-architecture-in-gcc-10) · [Apple feature discovery](https://developer.apple.com/documentation/Apple-Silicon/addressing-architectural-differences-in-your-macos-code)

## ELF32 Make and Node

Use the same image and compiler for each CLI package. The official
`buildpack-deps:bookworm` Linux/386 image provides native guest GCC and Make.
Verify that `/usr/bin/gcc`, `/usr/bin/make`, and the selected Node executable
are ELF32 for Intel 80386. Require the archive SHA-256
`66a47091528c657d554f1516d6d67616459e5ed3f5dce1a537e7db74090a3b89` for that
Node v18.20.8 build. [Official images manifest](https://github.com/docker-library/official-images/blob/master/library/buildpack-deps) · [Node.js x86 release](https://unofficial-builds.nodejs.org/download/release/v18.20.8/)

```sh
python3 tests/aarch64/smp-make-benchmark.py \
  --cli "$PODISH_CLI" --store "$PODISH_STORE" --platform linux/386 \
  --gcc-image docker.io/library/buildpack-deps:bookworm \
  --gcc /usr/bin/gcc --cflags '-O3 -march=i686' \
  --zlib "$ZLIB_ARCHIVE" --workload zlib --repetitions 3 \
  --control-repetitions 0 --jit-mode exact --timeout 400

python3 tests/i386/smp-node-benchmark.py \
  --cli "$PODISH_CLI" --baseline "$BASELINE_CLI" --store "$PODISH_STORE" \
  --image docker.io/library/buildpack-deps:bookworm \
  --node-binary "$ELF32_NODE" --stage-node --rounds 64 \
  --repetitions 3 --jit-mode exact --out "$RESULTS"
```

Make compares clean builds at `-j1` and `-j4`, checks the pinned zlib
source archive, compares library digests, and runs the zlib self-test.
Repeat the command for the baseline CLI. Node uses four actual
`worker_threads` in one process, a shared-memory start gate, and verified
zlib round trips. Its runner compares the four checksums across vCPU
counts and CLI packages and records both work-window and complete CLI time.
For a separate V8 code-generation check, add `--trace-v8` and use
`--repetitions 1 --warmups 0`. Use `--jit-mode off` and `--jit-mode region`
for the other Podish execution modes.

`--stage-node` copies the bind-mounted executable into guest tmpfs before
launch. The work interval begins after the copy and the workers' startup
barrier. The CLI interval includes both. For an unqualified imported OCI
image, use `--platform auto`. An image with Node already present can specify
its in-guest `--node` path directly.

To compare SMP-off and SMP-on builds with one configured vCPU in both runs,
keep the guest backends and JIT build options the same. Use the same GCC
image and compiler flags. `zlib-deflate` measures a clean
`make -j1 deflate.o` and checks the resulting object hash. Replace it with
`zlib` to repeat the comparison for the full serial library build and self-test.

```sh
python3 tests/aarch64/smp-make-benchmark.py \
  --cli "$PODISH_CLI" --baseline "$SMP_OFF_CLI" --store "$PODISH_STORE" \
  --platform linux/386 --gcc-image docker.io/library/buildpack-deps:bookworm \
  --gcc /usr/bin/gcc --cflags '-O3 -march=i686' --zlib "$ZLIB_ARCHIVE" \
  --workload zlib-deflate --repetitions 4 --warmups 1 --jit-mode off
```

### Windows x64 validation

The staged Node v18.20.8 ELF32 workload ran 16 rounds on four worker threads
on an AMD Ryzen AI MAX PRO 390. The profiled build counted 3.46–3.51 million
explicit owner retries at two or four vCPUs. Ordinary unaligned memory
accesses accounted for about 98% of those retries. Three indexed loads in
zlib `deflate_slow` and V8's bytecode deserializer accounted for more than
two million retries. The same-line locked-instruction ablation cut four-vCPU
retries to 950,274 while preserving the four worker checksums.
[Profiles and guest disassembly](../../artifacts/i386-smp/windows-elf32/node-smp-diagnosis/README.md)

The comparison below uses the Windows interpreter and the official Linux/386
image. Node measures the short staged fixture in two opposite-order pairs
with identical managed DLLs and workload checksums. The zlib rows come from
one `-j1`/`-j4` pair for each build, using guest GCC 12.2 and GNU Make 4.3.
All zlib runs produced the same library SHA-256 and passed the self-test.
The Make window excludes CLI startup, source extraction, configure and the
self-test. The Linux/386 image digest was
`sha256:35a3d40a94d1e6083111a26d606b36369545910b971d1481e48c2da914329bbf`.

| Workload | Build | Setting | Guest work (s) | Complete CLI (s) |
| --- | --- | --- | ---: | ---: |
| Node, 16 rounds | Earlier i386 SMP | 4 vCPUs | 20.698–21.302 | 28.127–31.933 |
| Node, 16 rounds | Same-line fast path and guest-line splitting | 4 vCPUs | 1.559–1.692 | 6.577–6.826 |
| Node, 16 rounds | Same-line fast path and guest-line splitting | 2 vCPUs | 2.523 | 7.308 |
| Node, 16 rounds | Same-line fast path and guest-line splitting | 1 vCPU | 3.511 | 7.640 |
| zlib library | Earlier i386 SMP | 4 vCPUs, `-j1` | 54.324 | 66.865 |
| zlib library | Earlier i386 SMP | 4 vCPUs, `-j4` | 67.344 | 80.006 |
| zlib library | Same-line fast path and guest-line splitting | 4 vCPUs, `-j1` | 54.464 | 67.001 |
| zlib library | Same-line fast path and guest-line splitting | 4 vCPUs, `-j4` | 38.214 | 50.832 |

[Windows Node and Make samples](../../artifacts/i386-smp/windows-elf32/node-amd-final) · [Earlier Make samples](../../artifacts/i386-smp/windows-elf32/zlib-final-one-pair.log)

The same Windows native build passed five native CTests and the 591-test
managed filter. In four rotated, pinned BusyBox SHA-256 triplets with one
runnable i386 task, median paired elapsed time against the i386 SMP-off
build was 3.27% higher at one configured vCPU and 1.87% higher at four. The
paired ranges were +2.18% to +8.71% and −4.00% to +6.40%, respectively. All
runs verified the same 32 MiB input checksum.
[Pinned timing samples](../../artifacts/i386-smp/windows-elf32/node-amd-final/solo.csv) · [Native validation](../../artifacts/i386-smp/windows-elf32/node-amd-final/native-ctest.log) · [Managed validation](../../artifacts/i386-smp/windows-elf32/node-amd-final/managed-validation.log)

GCC exposed a larger single-vCPU regression than BusyBox in the initial
SMP-on build. The Windows hot MOV handler set up a stack frame and a
security cookie even on an ordinary TLB hit. The cold unaligned branch
needed an addressable temporary for its helper call. Moving that call to
the same worker's blocking transfer restored the frameless MOV handler.
Aligned transfers stay in the TLB fast path and LLVM blocks can continue
to call the unaligned helper directly.
[Native samples and disassembly](../../artifacts/i386-smp/windows-elf32/solo-native-sample/README.md)

| Single-vCPU GCC comparison | Paired runs | Make elapsed change | CLI elapsed change |
| --- | ---: | ---: | ---: |
| Initial SMP-on vs SMP-off, full `-j1` | 1 | +12.83% | +12.22% |
| Initial SMP-on vs SMP-off, `deflate.o` | 4 | +15.19% [10.71%, 15.86%] | +12.68% [8.78%, 13.12%] |
| Aligned-leaf candidate vs SMP-off, `deflate.o` | 2 | +3.17% [1.87%, 4.46%] | +1.25% [0.84%, 1.66%] |
| Aligned-leaf SMP-on vs SMP-off, full `-j1` | 1 | +3.56% | +3.04% |

The table gives paired medians and observed ranges. The aligned-leaf full pair
took 48.858 s and 50.598 s in Make. Complete CLI times were 60.694 s and
62.538 s. Both runs produced the same library hash and passed the zlib
self-test.
[Initial serial timings](../../artifacts/i386-smp/windows-elf32/windows-final-verified) · [Isolated aligned-leaf control](../../artifacts/i386-smp/windows-elf32/solo-tlb-aligned-leaf/deflate.log) · [Aligned-leaf full serial pair](../../artifacts/i386-smp/windows-elf32/windows-aligned-final/solo-zlib.txt)

The aligned-leaf Windows interpreter build also preserved the four-vCPU Node
throughput. Three alternating 32-round pairs against the preceding SMP
build gave a median work speedup of 1.044× (1.007–1.114×) and a median
complete CLI speedup of 1.055× (1.051–1.055×). A separate 16-round trace
verified completed V8 optimization and the same checksums at one and four
vCPUs. Its work window was 3.102 s and 1.474 s, respectively.
[Matched 32-round samples](../../artifacts/i386-smp/windows-elf32/windows-aligned-final/node-staged/summary.json) · [V8 trace runs](../../artifacts/i386-smp/windows-elf32/windows-aligned-final/node-staged-v8)

The [final integrated Windows table](../../docs/i386-guests.md#windows-x64-validation)
records full Make `-j1`/`-j4` and same-package Node32 one/four-vCPU scaling.
