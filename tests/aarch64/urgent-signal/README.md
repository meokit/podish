# AArch64 external signal entry latency

Run from a clean host with at least four available logical CPUs. Use scratch source checkouts and matching SMP-enabled native Release builds. The script writes a temporary test beside the ELF loader tests in each scratch checkout. It needs .NET, Python 3, and the LLVM command-line tools on `PATH`.

```sh
sh tests/aarch64/urgent-signal/run.sh "$SCRATCH_SOURCE" "$NATIVE_BUILD" "$PWD/signals.json"
```

The runner defaults to the interpreter. To measure LLVM exact with an LLVM-enabled native library, prefix the invocation with `FIBERCPU_LLVM_JIT=1 FIBERCPU_LLVM_JIT_WORKERS=2 FIBERCPU_LLVM_JIT_HOT_THRESHOLD=32`.

The native guest has a single-instruction observation point at signal-handler entry. Its first instruction is `stlr w0, [x20]`, which publishes the delivered signal number to an already mapped page. A dedicated host thread waits for each participating guest's progress marker, timestamps immediately before calling `SignalTaskFromAnyThread`, and reads the signal marker with acquire semantics. The endpoint is the host's first observation after the call returns. It includes posting, publication visibility, and host polling latency. The guest makes no syscall and writes no pipe on this measured path. The progress marker confirms that each task reached its native loop in the sample's phase. Tasks can progress at different rates after the marker.

Both tests configure four vCPUs. One case runs only the target task. The other adds three threads in the same guest process. Each case records 200 trials and marks the first 15 as warmups. An additional functional case asserts that a blocked signal stays pending while the guest continues executing, then observes the handler after the guest unblocks it with `rt_sigprocmask`. All guest tasks must return status 42.

Use `frequency` from the JSON to convert tick differences to time. `before` is the pre-call timestamp, `posted` follows the call, and `seen` is the observation. For p50, p95, and p99, sort `seen - before` after excluding `warmup` rows and take ranks `ceil(p × N)`. Reverse the package order on a repeat to check for host drift.
