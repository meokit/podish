# Lightweight synchronous syscall path

This investigation used the Android branch with .NET SDK
`12.0.100-alpha.1.26604.107`, CoreCLR browser ReadyToRun, and an AArch64-only
native library. The ABI experiments are synthetic; they do not implement a new
syscall path yet.

## Current boundary

On the serial CPU path `Engine.OnNativeInterrupt` invokes
`SyscallManager.HandleSyscall`. For a normal AArch64 `getpid`, the managed
callback reads the guest PC, obtains the number and six arguments through
`AArch64_ReadSyscall`, and writes the result register. For i386 the argument
collection still uses seven individual register reads. That is one reverse
callback plus at least three (AArch64) or nine (i386) imports. Both paths also
perform scheduler and tracing checks. The SMP path has a separate guarded
synchronous whitelist in `SyscallManager.Parallel.cs`.

## Isolated ABI measurements

Each measurement is the median of 15 groups of two million checked callbacks.
Native and Chromium Worker CoreCLR R2R used the same C/C# fixture.

| Bridge | Native ns/call | Wasm ns/call |
| --- | ---: | ---: |
| Reverse callback with three nested imports | 10.73 | 29.64 |
| Two short read imports with SuppressGCTransition | 5.71 | 19.56 |
| One callback reading/writing a shared frame | 2.29 | 8.91 |

The isolated bridge improves substantially, but the complete Native guest
`getpid` measured about 331.5 ns/call and the earlier Wasm R2R guest benchmark
about 450–470 ns/call. The expected bridge-only end-to-end reduction is therefore
only about 2.5% Native and 4–5% Wasm with those baselines. This is an estimate,
not a full guest measurement of a new ABI. Managed dispatch and scheduling are
the larger costs.

## Proposed work

1. Split demonstrably synchronous handlers from the generic async dispatch
   while sharing the existing syscall completion and scheduler logic. Start
   with identity queries. Keep the architecture-specific result ABI and all
   normal tracing, ptrace, signal, restart and exception behavior.
2. Benchmark the short register read imports independently. Only consider
   suppressing the GC transition on fixed-duration leaf functions. The generic
   AArch64 register write may initialize state and is not such a leaf.
3. Introduce a dedicated internal native-to-managed syscall frame carrying the
   architecture, instruction PC, number and arguments, with the normal return
   value written back by native code. Use a conservative fallback for special
   or incomplete paths, and keep the frame strictly within the callback
   lifetime. Compare complete guest results and timing on both guest ISAs,
   Native and Wasm, and with the SMP tests enabled.
4. Treat a real vDSO clock interface as a separate project. A cached identity or
   time result must not replace the existing Linux lifecycle and timing
   semantics.

The measurements establish the order of work; they do not justify bypassing
syscall semantics or moving the Linux kernel implementation into the CPU core.
