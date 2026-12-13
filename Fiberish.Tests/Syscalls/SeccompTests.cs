using System.Buffers.Binary;
using Fiberish.Auth.Cred;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.X86.Native;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public sealed class SeccompTests
{
    private const uint Allow = 0x7fff0000;
    private const uint ErrnoAction = 0x00050000;

#if FIBER_AARCH64_SMP
    [Fact]
    public void ParallelWorkerRequiresAllowFromEntireChainBeforeReadOrDescriptorMutation()
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        env.Scheduler.RegisterProcess(env.Process);
        env.Scheduler.RegisterTask(env.Task);
        env.Sm.RegisterTaskFileDescriptors(env.Task);
        env.Task.Status = FiberTaskStatus.Running;
        env.PutString(0x10000, "filtered");
        var fd = Invoke(env.Engine, 279, 0x10000, 0);
        Assert.True(fd >= 0);
        Assert.Equal(0, Invoke(env.Engine, 167, LinuxConstants.PR_SET_NO_NEW_PRIVS, 1));
        // Reject close and clock_gettime(CLOCK_MONOTONIC) only.
        // A later ALLOW must not override either restriction.
        WriteProgram(env, (0x20, 0, 0, 0), (0x15, 3, 0, 57), (0x15, 0, 3, 113),
            (0x20, 0, 0, 16), (0x15, 0, 1, 1),
            (0x06, 0, 0, ErrnoAction | (uint)Errno.EPERM), (0x06, 0, 0, Allow));
        Assert.Equal(0, Invoke(env.Engine, 277, 1, 0, 0x10000));
        WriteProgram(env, (0x06, 0, 0, Allow));
        Assert.Equal(0, Invoke(env.Engine, 277, 1, 0, 0x10000));

        SetRegisters(env.Engine, 172, []);
        Assert.True(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
        Assert.Equal((ulong)env.Process.TGID, env.Engine.ReturnValue);
        SetRegisters(env.Engine, 23, [(ulong)fd]);
        Assert.True(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
        var copy = env.Engine.ReturnValue;
        Assert.InRange(copy, 0UL, (ulong)int.MaxValue);
        Assert.NotEqual((ulong)fd, copy);
        SetRegisters(env.Engine, 57, [copy]);
        Assert.False(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
        Assert.Equal(copy, env.Engine.ReadArmRegister(0));
        Assert.Equal(-(int)Errno.EPERM, Invoke(env.Engine, 57, copy));
        Assert.Same(env.Sm.GetFD((int)fd, env.Task), env.Sm.GetFD((int)copy, env.Task));

        var sentinel = Enumerable.Repeat((byte)0x5a, 16).ToArray();
        Assert.True(env.Engine.CopyToUser(0x12000, sentinel));
        SetRegisters(env.Engine, 113, [1, 0x12000]);
        Assert.False(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
        var actual = new byte[16];
        Assert.True(env.Engine.CopyFromUser(0x12000, actual));
        Assert.Equal(sentinel, actual);
        SetRegisters(env.Engine, 113, [0, 0x12000]);
        Assert.True(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
        Assert.Equal(0UL, env.Engine.ReturnValue);
        Assert.True(env.Engine.CopyFromUser(0x12000, actual));
        Assert.NotEqual(sentinel, actual);
    }
#endif

    public static IEnumerable<object[]> Architectures()
    {
#if FIBER_GUEST_AARCH64
        yield return [GuestArchitecture.AArch64];
#endif
#if FIBER_GUEST_I386
        yield return [GuestArchitecture.I386];
#endif
    }

    [Theory]
    [MemberData(nameof(Architectures))]
    public void InstallationRequiresAuthorityAndEnforcesAcrossFork(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        CredentialService.InitializeCredentials(env.Process, 2000, 2000);
        uint pidNumber = env.Engine.IsAArch64 ? 172u : X86SyscallNumbers.getpid;
        uint uidNumber = env.Engine.IsAArch64 ? 174u : X86SyscallNumbers.getuid;
        uint prctlNumber = env.Engine.IsAArch64 ? 167u : X86SyscallNumbers.prctl;
        uint seccompNumber = env.Engine.IsAArch64 ? 277u : X86SyscallNumbers.seccomp;
        WriteProgram(env, (0x20, 0, 0, 0), (0x15, 0, 1, pidNumber),
            (0x06, 0, 0, ErrnoAction | (uint)Errno.EPERM), (0x06, 0, 0, Allow));

        Assert.Equal(-(int)Errno.EACCES, Invoke(env.Engine, seccompNumber, 1, 0, 0x10000));
        Assert.Equal(0, Invoke(env.Engine, prctlNumber, LinuxConstants.PR_SET_NO_NEW_PRIVS, 1));
        Assert.Equal(0, Invoke(env.Engine, seccompNumber, 1, 0, 0x10000));
        Assert.Equal(2, Invoke(env.Engine, prctlNumber, LinuxConstants.PR_GET_SECCOMP));
        var status = ProcFsManager.GenerateStatus(env.Process);
        Assert.Contains("Seccomp:\t2\nSeccomp_filters:\t1\n", status);
        Assert.Contains("NoNewPrivs:\t1\n", status);
        Assert.Contains("CapEff:\t0000000000000000\n", status);
        Assert.Equal(-(int)Errno.EPERM, Invoke(env.Engine, pidNumber));
        Assert.Equal(2000, Invoke(env.Engine, uidNumber));

        // A second, less restrictive filter must not replace the first.
        WriteProgram(env, (0x06, 0, 0, Allow));
        Assert.Equal(0, Invoke(env.Engine, prctlNumber, LinuxConstants.PR_SET_SECCOMP, 2, 0x10000));
        Assert.Equal(-(int)Errno.EPERM, Invoke(env.Engine, pidNumber));
        Assert.Contains("Seccomp_filters:\t2\n", ProcFsManager.GenerateThreadStatus(env.Task, env.Process));
        Assert.Equal(-(int)Errno.EINVAL, Invoke(env.Engine, prctlNumber, LinuxConstants.PR_SET_SECCOMP, 0));
        var pid = (int)(env.Engine.IsAArch64
            ? Invoke(env.Engine, 220, (uint)Signal.SIGCHLD)
            : Invoke(env.Engine, X86SyscallNumbers.fork));
        var child = env.Scheduler.GetProcess(pid)!;
        Assert.NotNull(child);
        try
        {
            var childEngine = child.Threads.Single().CPU;
            Assert.Equal(2, Invoke(childEngine, prctlNumber, LinuxConstants.PR_GET_SECCOMP));
            Assert.Equal(-(int)Errno.EPERM, Invoke(childEngine, pidNumber));
            Assert.Equal(2000, Invoke(childEngine, uidNumber));
        }
        finally
        {
            env.Scheduler.CleanupDeadProcess(child);
            child.Syscalls.Close();
        }
    }

    [Theory]
    [MemberData(nameof(Architectures))]
    public void InvalidProgramDoesNotInstall(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        uint prctl = env.Engine.IsAArch64 ? 167u : X86SyscallNumbers.prctl;
        foreach (var bad in new (ushort, byte, byte, uint)[][] {
            [(0x20, 0, 0, 64), (0x06, 0, 0, Allow)],
            [(0x05, 0, 0, uint.MaxValue), (0x06, 0, 0, Allow)],
            [(0x00, 0, 0, 0)],
            [(0xffff, 0, 0, 0), (0x06, 0, 0, Allow)]
        })
        {
            WriteProgram(env, bad);
            Assert.Equal(-(int)Errno.EINVAL, Invoke(env.Engine, prctl, LinuxConstants.PR_SET_SECCOMP, 2, 0x10000));
            Assert.Equal(0, Invoke(env.Engine, prctl, LinuxConstants.PR_GET_SECCOMP));
        }
    }

    [Theory]
    [MemberData(nameof(Architectures))]
    public void FilterUsesRawArchitectureAndFullWidthArguments(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        bool arm = env.Engine.IsAArch64;
        uint prctl = arm ? 167u : X86SyscallNumbers.prctl;
        uint getpid = arm ? 172u : X86SyscallNumbers.getpid;
        uint arch = arm ? 0xc00000b7u : 0x40000003u;
        // Inspect arch, syscall number and the upper half of argument 0.
        WriteProgram(env, (0x20, 0, 0, 4), (0x15, 0, 6, arch),
            (0x20, 0, 0, 0), (0x15, 0, 4, getpid),
            (0x20, 0, 0, 20), (0x15, 0, 2, arm ? 0x1234u : 0u),
            (0x06, 0, 0, ErrnoAction | (uint)Errno.EBUSY),
            (0x06, 0, 0, ErrnoAction | (uint)Errno.EINVAL),
            (0x06, 0, 0, Allow));
        Assert.Equal(0, Invoke(env.Engine, prctl, LinuxConstants.PR_SET_SECCOMP, 2, 0x10000));
        Assert.Equal(-(int)Errno.EBUSY, Invoke(env.Engine, getpid, arm ? 0x123400000000UL : 0));
        if (arm) Assert.Equal(env.Process.TGID, Invoke(env.Engine, getpid, 0));
    }

    [Theory]
    [MemberData(nameof(Architectures))]
    public void TrapDoesNotExecuteSyscallAndQueuesSigsys(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        uint prctl = env.Engine.IsAArch64 ? 167u : X86SyscallNumbers.prctl;
        uint getpid = env.Engine.IsAArch64 ? 172u : X86SyscallNumbers.getpid;
        WriteProgram(env, (0x20, 0, 0, 0), (0x15, 0, 1, getpid),
            (0x06, 0, 0, 0x00030042), (0x06, 0, 0, Allow));
        Assert.Equal(0, Invoke(env.Engine, prctl, LinuxConstants.PR_SET_SECCOMP, 2, 0x10000));
        Assert.Equal(-(int)Errno.ENOSYS, Invoke(env.Engine, getpid));
        var info = env.Task.DequeueSignalUnsafe((int)Signal.SIGSYS);
        Assert.NotNull(info);
        Assert.Equal(1, info.Value.Code);
        Assert.Equal(0x42, info.Value.Errno);
        Assert.Equal((int)getpid, info.Value.Pid);
        Assert.Equal(env.Engine.IsAArch64 ? 0xc00000b7u : 0x40000003u, info.Value.Uid);
        Assert.Equal(env.Task.SyscallEip, info.Value.ArmFaultAddress);
    }

    [Theory]
    [MemberData(nameof(Architectures))]
    public void KillActionsTerminateThreadOrProcess(GuestArchitecture architecture)
    {
        foreach (uint action in new[] { 0u, 0x80000000u })
        {
            using var env = new SyscallTestEnv(architecture: architecture);
            bool arm = env.Engine.IsAArch64;
            uint prctl = arm ? 167u : X86SyscallNumbers.prctl;
            uint getpid = arm ? 172u : X86SyscallNumbers.getpid;
            uint clone = arm ? 220u : X86SyscallNumbers.clone;
            WriteProgram(env, (0x20, 0, 0, 0), (0x15, 0, 1, getpid),
                (0x06, 0, 0, action), (0x06, 0, 0, Allow));
            Assert.Equal(0, Invoke(env.Engine, prctl, LinuxConstants.PR_SET_SECCOMP, 2, 0x10000));
            uint flags = LinuxConstants.CLONE_VM | LinuxConstants.CLONE_SIGHAND | LinuxConstants.CLONE_THREAD;
            int tid = (int)Invoke(env.Engine, clone, flags);
            var child = env.Scheduler.GetTask(tid)!;
            Assert.NotNull(child);
            Assert.Equal(2, Invoke(child.CPU, prctl, LinuxConstants.PR_GET_SECCOMP));
            // Directly exercise the dispatch path; no signal handler can catch a kill.
            child.SignalMask = ulong.MaxValue;
            SetRegisters(child.CPU, getpid, []);
            Assert.True(child.Process.Syscalls.Handle(child.CPU, 0x80));
            Assert.True(child.Exited);
            Assert.Equal(128 + (int)Signal.SIGSYS, child.ExitStatus);
            if (action == 0)
            {
                Assert.Single(env.Process.Threads);
                Assert.Same(env.Task, env.Process.Threads[0]);
                Assert.NotEqual(ProcessState.Zombie, env.Process.State);
            }
            else
            {
                Assert.Equal(ProcessState.Zombie, env.Process.State);
                Assert.Equal((int)Signal.SIGSYS, env.Process.TermSignal);
                Assert.Empty(env.Process.Threads);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Architectures))]
    public unsafe void NativeFrameCannotSkipInstalledFilter(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        bool arm = env.Engine.IsAArch64;
        uint seccomp = arm ? 277u : X86SyscallNumbers.seccomp;
        uint prctl = arm ? 167u : X86SyscallNumbers.prctl;
        uint getpid = arm ? 172u : X86SyscallNumbers.getpid;
        WriteProgram(env, (0x20, 0, 0, 0), (0x15, 0, 1, getpid),
            (0x06, 0, 0, ErrnoAction | (uint)Errno.EACCES), (0x06, 0, 0, Allow));
        // Unsupported logging-install flag must not falsely report success.
        Assert.Equal(-(int)Errno.EINVAL, Invoke(env.Engine, seccomp, 1, 2, 0x10000));
        Assert.Equal(0, Invoke(env.Engine, prctl, LinuxConstants.PR_GET_SECCOMP));
        Assert.Equal(0, Invoke(env.Engine, seccomp, 1, 0, 0x10000));

        var frame = new X86Native.SyscallFrame { Number = getpid, PcAfter = 0x14004 };
        Assert.True(env.Sm.HandleSyscallFrame(env.Engine, &frame));
        Assert.Equal(X86Native.SyscallFrame.ResultValid, frame.Flags);
        Assert.Equal(-(int)Errno.EACCES, unchecked((long)frame.Result));
    }

    [Theory]
    [MemberData(nameof(Architectures))]
    public void ThreadSyncAddsWholeChainToExistingThreads(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        CredentialService.InitializeCredentials(env.Process, 2000, 2000);
        bool arm = env.Engine.IsAArch64;
        uint seccomp = arm ? 277u : X86SyscallNumbers.seccomp;
        uint prctl = arm ? 167u : X86SyscallNumbers.prctl;
        uint getpid = arm ? 172u : X86SyscallNumbers.getpid;
        uint getuid = arm ? 174u : X86SyscallNumbers.getuid;
        uint clone = arm ? 220u : X86SyscallNumbers.clone;
        uint flags = LinuxConstants.CLONE_VM | LinuxConstants.CLONE_SIGHAND | LinuxConstants.CLONE_THREAD;
        int tid = (int)Invoke(env.Engine, clone, flags);
        var sibling = env.Scheduler.GetTask(tid)!;
        Assert.NotNull(sibling);
        Assert.Equal(0, Invoke(env.Engine, prctl, LinuxConstants.PR_SET_NO_NEW_PRIVS, 1));

        WriteProgram(env, (0x20, 0, 0, 0), (0x15, 0, 1, getpid),
            (0x06, 0, 0, ErrnoAction | (uint)Errno.EPERM), (0x06, 0, 0, Allow));
        Assert.Equal(0, Invoke(env.Engine, seccomp, 1, 0, 0x10000));
        Assert.Equal(-(int)Errno.EPERM, Invoke(env.Engine, getpid));
        Assert.Equal(env.Process.TGID, Invoke(sibling.CPU, getpid));
        Assert.Equal(0, Invoke(sibling.CPU, prctl, LinuxConstants.PR_GET_SECCOMP));

        WriteProgram(env, (0x20, 0, 0, 0), (0x15, 0, 1, getuid),
            (0x06, 0, 0, ErrnoAction | (uint)Errno.EACCES), (0x06, 0, 0, Allow));
        Assert.Equal(0, Invoke(env.Engine, seccomp, 1, 1, 0x10000));
        Assert.Equal(2, Invoke(sibling.CPU, prctl, LinuxConstants.PR_GET_SECCOMP));
        foreach (var task in env.Process.Threads)
        {
            Assert.Equal(-(int)Errno.EPERM, Invoke(task.CPU, getpid));
            Assert.Equal(-(int)Errno.EACCES, Invoke(task.CPU, getuid));
            Assert.Contains("Seccomp_filters:\t2\n", ProcFsManager.GenerateThreadStatus(task, env.Process));
        }
    }

    [Theory]
    [MemberData(nameof(Architectures))]
    public void ThreadSyncRejectsDivergedChainAtomically(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        bool arm = env.Engine.IsAArch64;
        uint seccomp = arm ? 277u : X86SyscallNumbers.seccomp;
        uint prctl = arm ? 167u : X86SyscallNumbers.prctl;
        uint getpid = arm ? 172u : X86SyscallNumbers.getpid;
        uint clone = arm ? 220u : X86SyscallNumbers.clone;
        uint flags = LinuxConstants.CLONE_VM | LinuxConstants.CLONE_SIGHAND | LinuxConstants.CLONE_THREAD;
        int tid = (int)Invoke(env.Engine, clone, flags);
        var sibling = env.Scheduler.GetTask(tid)!;
        Assert.NotNull(sibling);
        WriteProgram(env, (0x20, 0, 0, 0), (0x15, 0, 1, getpid),
            (0x06, 0, 0, ErrnoAction | (uint)Errno.EPERM), (0x06, 0, 0, Allow));
        Assert.Equal(0, Invoke(sibling.CPU, seccomp, 1, 0, 0x10000));
        WriteProgram(env, (0x06, 0, 0, Allow));

        Assert.Equal(tid, Invoke(env.Engine, seccomp, 1, 1, 0x10000));
        Assert.Equal(-(int)Errno.ESRCH, Invoke(env.Engine, seccomp, 1, 1 | 16, 0x10000));
        Assert.Equal(0, Invoke(env.Engine, prctl, LinuxConstants.PR_GET_SECCOMP));
        Assert.Equal(env.Process.TGID, Invoke(env.Engine, getpid));
        Assert.Equal(-(int)Errno.EPERM, Invoke(sibling.CPU, getpid));
        Assert.Contains("Seccomp_filters:\t1\n", ProcFsManager.GenerateThreadStatus(sibling, env.Process));
    }

    [Theory]
    [MemberData(nameof(Architectures))]
    public void StrictAndroidRoot_RealFilterConstrainsRetainedIdentityAuthority(GuestArchitecture architecture)
    {
        using var env = new SyscallTestEnv(architecture: architecture);
        CredentialService.InitializeCredentials(env.Process, 0, 0, null, androidServices: true,
            strictIdentityCapabilities: true);
        bool arm = env.Engine.IsAArch64;
        uint prctl = arm ? 167u : X86SyscallNumbers.prctl;
        uint setuid = arm ? 147u : X86SyscallNumbers.setresuid32;
        uint setgid = arm ? 149u : X86SyscallNumbers.setresgid32;
        uint capset = arm ? 91u : X86SyscallNumbers.capset;

        // Root's immutable base policy is a real filter. The later
        // identity policy independently constrains the delegated operation.
        uint getpid = arm ? 172u : X86SyscallNumbers.getpid;
        WriteProgram(env, (0x20, 0, 0, 0), (0x15, 0, 1, getpid),
            (0x06, 0, 0, ErrnoAction | (uint)Errno.EACCES), (0x06, 0, 0, Allow));

        Assert.Equal(0, Invoke(env.Engine, prctl, LinuxConstants.PR_SET_KEEPCAPS, 1));
        Assert.Equal(0, Invoke(env.Engine, prctl, LinuxConstants.PR_SET_SECCOMP, 2, 0x10000));
        Assert.Equal(0, Invoke(env.Engine, setgid, 2000, 2000, 2000));
        Assert.Equal(0, Invoke(env.Engine, setuid, 2000, 2000, 2000));
        const uint identity = (1U << Process.CapabilitySetUid) | (1U << Process.CapabilitySetGid);
        Assert.Equal(0U, env.Process.CapEffective[0] & identity);
        Assert.Equal(identity, env.Process.CapPermitted[0] & identity);

        void WriteCapabilitySets(uint value)
        {
            var header = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(header, 0x20080522);
            var data = new byte[24];
            BinaryPrimitives.WriteUInt32LittleEndian(data, value);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), value);
            Assert.True(env.Engine.CopyToUser(0x10000, header));
            Assert.True(env.Engine.CopyToUser(0x11000, data));
        }
        WriteCapabilitySets(identity);
        Assert.Equal(-(int)Errno.EPERM, Invoke(env.Engine, capset, 0x10000, 0x11000));
        Assert.Equal(0, Invoke(env.Engine, prctl, LinuxConstants.PR_SET_NO_NEW_PRIVS, 1));
        // A later arbitrary ALLOW policy is not an identity proof.
        WriteProgram(env, (0x06, 0, 0, Allow));
        Assert.Equal(0, Invoke(env.Engine, prctl, LinuxConstants.PR_SET_SECCOMP, 2, 0x10000));
        WriteCapabilitySets(identity);
        Assert.Equal(-(int)Errno.EPERM, Invoke(env.Engine, capset, 0x10000, 0x11000));

        // Canonical bounded policy, with synthetic isolated IDs and the
        // actual audit architecture. The same pattern is used by Bionic.
        var policy = new List<(ushort, byte, byte, uint)> { (0x20, 0, 0, 4) };
        if (arm)
        {
            policy.Add((0x15, 2, 0, 0xc00000b7));
            policy.Add((0x15, 30, 0, 0x40000028));
        }
        else
            policy.Add((0x15, 1, 0, 0x40000003));
        policy.Add((0x06, 0, 0, 0x00030000));

        void AppendBlock(uint uid, uint gid)
        {
            foreach (uint syscall in new[] { uid, gid })
            {
                policy.Add((0x20, 0, 0, 0));
                policy.Add((0x15, 0, 12, syscall));
                for (uint arg = 0; arg < 3; arg++)
                {
                    policy.Add((0x20, 0, 0, 16 + 8 * arg));
                    policy.Add((0x35, 0, 1, 90000));
                    policy.Add((0x35, 0, 1, 190012));
                    policy.Add((0x06, 0, 0, 0x00030000));
                }
            }
            policy.Add((0x06, 0, 0, Allow));
        }
        AppendBlock(setuid, setgid);
        if (arm) AppendBlock(208, 210);
        WriteProgram(env, [.. policy]);
        Assert.Equal(0, Invoke(env.Engine, prctl, LinuxConstants.PR_SET_SECCOMP, 2, 0x10000));
        WriteCapabilitySets(identity);
        Assert.Equal(0, Invoke(env.Engine, capset, 0x10000, 0x11000));
        Assert.Equal(-(int)Errno.ENOSYS, Invoke(env.Engine, setgid, 3000, 3000, 3000));
        Assert.Equal(1, env.Task.DequeueSignalUnsafe((int)Signal.SIGSYS)!.Value.Code);

        // The kernel's strict profile additionally requires Android's
        // isolated ID allocation classes, not just a broad numeric range.
        Assert.Equal(-(int)Errno.EPERM, Invoke(env.Engine, setgid, 120000, 120000, 120000));
        Assert.Equal(-(int)Errno.EPERM, Invoke(env.Engine, setuid, 120000, 120000, 120000));
        // 100011 passes the filter's numeric window but 100011 % 100000 = 11 is
        // outside the Android isolated-ID class, so the kernel must refuse it.
        Assert.Equal(-(int)Errno.EPERM, Invoke(env.Engine, setgid, 100011, 100011, 100011));
        Assert.Equal(-(int)Errno.EPERM, Invoke(env.Engine, setuid, 100011, 100011, 100011));
        Assert.Equal(0, Invoke(env.Engine, setgid, 90011, 90011, 90011));
        Assert.Equal(0, Invoke(env.Engine, setuid, 90011, 90011, 90011));
        Assert.Equal(-(int)Errno.EACCES, Invoke(env.Engine, getpid));
        // Delegated authority must not authorize non-range identity APIs.
        Assert.Equal(-(int)Errno.EPERM, env.Invoke("SysSetGid", 90010));
        Assert.Equal(-(int)Errno.EPERM, env.Invoke("SysSetUid", 90010));
        Assert.Equal(-(int)Errno.EPERM,
            CredentialService.SetGroups(env.Process, new[] { 3000 }));
        Assert.Equal(0, CredentialService.SetGroups(env.Process, Array.Empty<int>()));

        WriteCapabilitySets(0);
        Assert.Equal(0, Invoke(env.Engine, capset, 0x10000, 0x11000));
        Assert.Equal(-(int)Errno.EPERM, Invoke(env.Engine, setgid, 90010, 90010, 90010));
        Assert.Equal(-(int)Errno.EPERM, Invoke(env.Engine, setuid, 90010, 90010, 90010));
        WriteCapabilitySets(identity);
        Assert.Equal(-(int)Errno.EPERM, Invoke(env.Engine, capset, 0x10000, 0x11000));
    }

    private static void WriteProgram(SyscallTestEnv env, params (ushort Code, byte Jt, byte Jf, uint K)[] insns)
    {
        var header = new byte[env.Engine.IsAArch64 ? 16 : 8];
        BinaryPrimitives.WriteUInt16LittleEndian(header, (ushort)insns.Length);
        if (env.Engine.IsAArch64)
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(8), 0x11000);
        else
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 0x11000);
        var bytes = new byte[insns.Length * 8];
        for (int i = 0; i < insns.Length; i++)
        {
            var b = bytes.AsSpan(i * 8, 8);
            BinaryPrimitives.WriteUInt16LittleEndian(b, insns[i].Code);
            b[2] = insns[i].Jt;
            b[3] = insns[i].Jf;
            BinaryPrimitives.WriteUInt32LittleEndian(b[4..], insns[i].K);
        }
        Assert.True(env.Engine.CopyToUser(0x10000, header));
        Assert.True(env.Engine.CopyToUser(0x11000, bytes));
    }

    private static long Invoke(Engine engine, uint number, params ulong[] args)
    {
        SetRegisters(engine, number, args);
        Assert.True(((FiberTask)engine.Owner!).Process.Syscalls.Handle(engine, 0x80));
        return engine.IsAArch64 ? unchecked((long)engine.ReturnValue) : unchecked((int)engine.ReturnValue);
    }

    private static void SetRegisters(Engine engine, uint number, ulong[] args)
    {
        engine.InstructionPointer = 0x14004;
        if (engine.IsAArch64)
        {
            engine.WriteArmRegister(8, number);
            for (int i = 0; i < 6; i++) engine.WriteArmRegister(i, i < args.Length ? args[i] : 0);
        }
        else
        {
            engine.RegWrite(Reg.EAX, number);
            Reg[] regs = [Reg.EBX, Reg.ECX, Reg.EDX, Reg.ESI, Reg.EDI, Reg.EBP];
            for (int i = 0; i < 6; i++) engine.RegWrite(regs[i], i < args.Length ? checked((uint)args[i]) : 0);
        }
    }
}
