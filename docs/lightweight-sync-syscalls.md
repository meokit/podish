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
It has not been merged or made the production ABI.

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
