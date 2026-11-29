# Guest ptrace regression tests

Run the smoke test with a dual-guest CLI build, Clang, LLD, and separate Linux
i386 and AArch64 root filesystems that contain `/usr/bin/strace`,
`/usr/bin/gdb`, `/bin/sh`, and `/bin/busybox`. Alpine 3.23 with its packaged
strace and GDB works.

```sh
dotnet test Fiberish.Tests -c Release --filter FullyQualifiedName~PtraceSyscallTests
tests/ptrace/run.sh /path/to/i386-rootfs /path/to/aarch64-rootfs \
  dotnet "$PWD/Podish.Cli/bin/Release/net11.0/Podish.Cli.dll"
```

The smoke test uses guest strace to inspect syscall arguments and return values,
inject a return value, follow a fork and exec, and attach during a blocked syscall.
Guest GDB sets a software
breakpoint, single-steps, checks the register value, and inspects the Linux
auxiliary vector of a dynamically linked executable. GDB uses ptrace for memory
access when `/proc/<pid>/mem` is unavailable. Hardware breakpoints and watchpoints
require CPU support beyond this implementation.
