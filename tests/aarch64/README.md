# AArch64 guest CPU tests

Run the register-instruction differential test on an AArch64 host with a C++23
compiler. The harness executes each fixture word both on the host CPU and through
the guest interpreter with and without block dispatch, then compares X and V
registers, SP, NZCV, and FPSR. It also
runs every bakeable word through its generated exact-word kernel and checks each
invalid encoding for a native illegal-instruction signal and an interpreter trap.

```sh
tests/aarch64/run-native-differential.sh
```

The corpus contains 267 words, including integer arithmetic, flags, carry and
borrow, XZR/WZR and SP operands, bitfields, shifts, compares and selects, scalar
floating-point conversion and arithmetic, and Advanced SIMD. The test runs 80
states per word with the MT19937-64 seed 194629, mixing random bits with boundary
values and varying the floating-point control register. Of those words, 77 also
exercise baking, and 20 check that dead-NZCV handlers preserve the input flags
and match the other native outputs. Eight separate invalid encodings test trap
handling. The differential runner also relocates identical instruction words to different guest addresses and checks ADR, ADRP, literal loads and BL in bound and baked blocks.

The cases are original to this repository and use its license. Their encodings
were generated with the Apple Clang 21.0.0 integrated assembler. The first full
run used an Apple M5 Max on Darwin 27.2.0. The corpus covers representative
instructions. [Repository license](../../LICENSE.md)

The CMake target `fibercpu_aarch64_test` adds memory, control flow, fault
precision, exclusive monitor, self-modifying code, and fused dispatch tests.
Configure with `-DFIBERCPU_TEST_AARCH64=ON` to register it with CTest. The
`build.sh` and `run.sh` scripts in this directory cover guest ELF startup
and architecture switching separately.

## Foreground terminal wake latency

The TTY fixture blocks the guest foreground process in a canonical terminal
read. A separate guest process group runs four AArch64 threads and records their
progress. The foreground process checks the exact input and acknowledges each
request once. The host runner alternates two Podish CLI builds and verifies the
acknowledgments, background progress, and process exit.

Copy `smp-urgent-tty.c` into a directory named `urgent-tty-fixture` in the
working directory with the Podish image store. Compile it there with the pinned
AArch64 GCC image available to that store. The measured
`gcc:13-bookworm` arm64 manifest was
`sha256:4b7dec7edbee1a8fa73502fb4fa17634d1a71d2afd0ec3ccaae1372b9d2d28c3`.

```sh
dotnet "$OLD_CLI" run --rm --log-driver none --fs-backend overlay-tmpfs \
  --platform linux/arm64 --vcpus 1 -XX:JitMode=off \
  -v ./urgent-tty-fixture:/probe:rw docker.io/library/gcc:13-bookworm -- \
  /usr/local/bin/aarch64-linux-gnu-gcc -std=c11 -Wall -Wextra -Werror -O2 \
  -static -pthread /probe/smp-urgent-tty.c -o /probe/smp-urgent-tty

python /path/to/tests/aarch64/smp-urgent-tty.py \
  --store "$PWD" --guest-dir urgent-tty-fixture --old "$OLD_CLI" --new "$NEW_CLI" \
  --workers 4 --requests 80 --pairs 3 --out /path/to/results
```

The samples run from just before the host writes to the CLI input pipe until the
host observes the guest acknowledgment on its output pipe. Both host pipe paths,
the terminal line discipline, the guest wake, and the guest reply contribute to
the timing. The default 65–75 ms pause before input gives the reader time to
block and the scheduler's foreground grace period time to expire. Report
per-run median and p95. Use `--workers 0` with the same vCPU setting for an idle
reader control, or pass the same build for both packages to measure host and
fixture variability.
