# Lightweight synchronous syscall path

This investigation used the Android branch with .NET SDK
`12.0.100-alpha.1.26604.107`, CoreCLR browser ReadyToRun, and an AArch64-only
native library. The original ABI experiments below are synthetic; production
implementation and whole-guest results appear later.

## Original boundary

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

## Immediate ioctl and identity prototype

A separate experiment (`experiment/sync-ioctl-dispatch`, commit `4b9a33d1`)
selects identity queries and ioctl before the generic ValueTask dispatch, but
retains the same entry checks, error handling, restart handling and completion
logic. The ioctl dispatcher returns either an immediate result or an already
started pending operation. The Binder path uses the latter only when necessary,
without repeating the fd lookup or dispatching a request twice.

| Workload | Baseline ms | Prototype ms | Time reduction |
| --- | ---: | ---: | ---: |
| Native getpid, 1M | 363.711 | 249.834 | 31.3% |
| Native pipe FIONREAD ioctl, 1M | 570.804 | 465.148 | 18.5% |
| Native direct Vulkan-device version ioctl, 1M | 371.647 | 334.656 | 10.0% |
| Native clock, 1M (control) | 409.888 | 397.953 | 2.9% |
| Node CoreCLR R2R getpid, 200K | 152.507 | 141.363 | 7.3% |
| Node CoreCLR R2R pipe ioctl, 200K | 350.276 | 345.340 | 1.4% |
| Node CoreCLR R2R clock, 200K (control) | 196.757 | 198.649 | -1.0% |

Native timings use seven alternating runs (five for the Vulkan-device query),
the same AArch64 native archive, and disabled guest JIT. Node/Wasm measurements
use five alternating runs of the same R2R build settings. The Vulkan-device
query exercises the actual `/dev/podish-vulkan` fd, ioctl and four-byte output,
not Vulkan command execution or GPU throughput. All fixture checks passed;
166 targeted Binder/socket/ptrace/wait/AArch64 tests passed in the prototype.
The production immediate dispatcher shares identity results with the generic
handlers and preserves the already-dispatched pending ioctl.

## Production syscall frame

The optional internal `X86_SyscallFrame` ABI is 72 bytes on both native and
wasm32: guest PC after the syscall, six 64-bit arguments, 64-bit result, 32-bit
number, and 32-bit flags. The frame is native-stack-owned and only valid for
the duration of the callback. Serial task-owned callbacks use the frame for
identity, ioctl, and clock queries. Trace, ptrace, other syscalls, and SMP
callbacks retain the existing dispatcher; device calls that suspend do not set
the result-valid flag and resume through the ordinary managed completion path.
Native writes the result register only when that flag is set, truncating to
32 bits on i386. The legacy 0x80 native hook registration replaces the frame
hook, and custom managed interrupt handlers retain the original behavior.

For comparisons, set `FIBERISH_DISABLE_SYSCALL_FRAME=1` to avoid registering the
frame hook (default is enabled in serial builds), or
`FIBERISH_DISABLE_IMMEDIATE_SYSCALLS=1` to disable the managed immediate
selection separately. Neither switch changes syscall semantics.

Same-binary A/B with only the frame hook toggled, five alternating runs per
configuration, .NET 12 Native managed JIT (tiered compilation disabled) and
same 1.5m native guest-specific artifact. JIT columns use
`JitMode=exact,JitHotThreshold=32`; off columns use the interpreter.

| Workload | AArch64 off old → frame (ms) | AArch64 exact | i386 off | i386 exact |
| --- | ---: | ---: | ---: | ---: |
| getpid, 1M | 210.228 → 184.863 | 95.168 → 75.884 | 149.653 → 119.387 | 155.767 → 124.557 |
| Pipe FIONREAD, 500K | 201.838 → 192.712 | 105.961 → 93.965 | 190.340 → 168.379 | 198.773 → 182.762 |
| clock, 500K | 143.558 → 139.833 | 90.746 → 81.408 | 116.815 → 107.956 | 115.264 → 109.944 |
| futex wake, 500K (control) | 163.082 → 158.058 | 99.705 → 101.554 | 135.092 → 137.646 | 136.731 → 131.278 |
| mmap/touch/munmap, 100K (control) | 258.472 → 258.208 | 252.250 → 257.885 | 414.583 → 404.230 | 395.292 → 396.578 |

Chromium CoreCLR R2R, AArch64 interpreter guest through NodeExports:

| Workload | Old ms | Frame ms |
| --- | ---: | ---: |
| getpid, 500K | 301.210 | 294.260 |
| FIONREAD, 200K | 282.935 | 279.200 |
| clock, 200K | 175.240 | 168.755 |
| futex wake, 200K | 170.655 | 165.845 |
| mmap/touch/munmap, 50K | 414.970 | 411.355 |

The same Native AArch64 artifact negotiated and checked version 1 on the actual
Apple-rendered `/dev/podish-vulkan` endpoint 300,000 times, 62.873 → 55.671 ms
(five alternating runs). These are syscall-level microbenchmarks, not Android
frame rates or Vulkan command throughput. The control differences are small
relative to run-to-run variation; no semantic changes or broad JIT speedup are
implied.

### IOCTL forwarding architecture

Use the same frame and completion path for ordinary identity syscalls and ioctl;
classify execution by the device implementation, not just the syscall number.
Inode ioctl calls returning immediately should not require an async state
machine. A device can also return a pending operation for a wait. Resolve the
active fd table and file/session under the existing lifetime rules, including
close/dup and shared fd tables. A future cache must be tied to file identity and
lifetime rather than just the numeric fd.

The existing direct Vulkan endpoint is still a Venus transport.
`VirtioGpuNode.Submit` copies a guest command stream and submits it to the Venus
renderer. Its EXECBUFFER input-fence wait may block the scheduler; classify and
move such waits to the appropriate completion path rather than treating all GPU
ioctls as short synchronous calls. The ANGLE device already demonstrates an
in-process custom ioctl with a fixed request header and managed session.

For a future direct Vulkan device, keep Linux fd/session dispatch in managed
code and use a native graphics shim to marshal the negotiated Vulkan interface
and dispatch to the host driver. Use a pinned [Vulkan XML registry](https://github.com/KhronosGroup/Vulkan-Docs/blob/main/xml/README.adoc)
for the generated interface. Guest addresses are not host pointers: use
permission-checked guest memory access and stable mapping lifetimes, with
small owned request data and separately managed mapped allocations for bulk
buffers. Preserve object lifetimes, synchronization, and separate Vulkan
results from Linux errno. Keep long host driver operations off the guest
scheduler's short path; do not suppress GC transitions on driver calls. Optional
batching of direct commands should not require the Venus wire protocol.
