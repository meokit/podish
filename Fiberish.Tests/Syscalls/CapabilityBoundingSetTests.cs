using System.Buffers.Binary;
using Fiberish.Auth.Cred;
using Fiberish.Core;
using Fiberish.Native;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public class CapabilityBoundingSetTests
{
    [Fact]
    public void Drop_PreservesCurrentSets_ButPreventsSetIdExecRegainingCapability()
    {
        using var env = new SyscallTestEnv();
        env.Process.SetCapability(Process.CapabilitySetPcap, true, true, false);
        Assert.Equal(1, env.Invoke("SysPrctl", LinuxConstants.PR_CAPBSET_READ, Process.CapabilitySysAdmin));
        Assert.Equal(0, env.Invoke("SysPrctl", LinuxConstants.PR_CAPBSET_DROP, Process.CapabilitySysAdmin));
        Assert.Equal(0, env.Invoke("SysPrctl", LinuxConstants.PR_CAPBSET_READ, Process.CapabilitySysAdmin));
        Assert.True(env.Process.HasEffectiveCapability(Process.CapabilitySysAdmin));
        Assert.Equal(0, SetCaps(env, 0, 0, 0));

        var executable = env.Sb.AllocInode();
        executable.Type = InodeType.File;
        executable.Mode = 0x9ED;
        executable.Uid = 0;
        CredentialService.ApplyExecSetIdOnExec(env.Process, executable);

        Assert.False(env.Process.HasEffectiveCapability(Process.CapabilitySysAdmin));
        Assert.All(env.Process.CapPermitted, word => Assert.Equal(0U, word));
        Assert.Equal(0, env.Invoke("SysPrctl", LinuxConstants.PR_CAPBSET_READ, Process.CapabilitySysAdmin));
    }

    [Fact]
    public void Fork_InheritsIndependentBoundingSet()
    {
        using var env = new SyscallTestEnv();
        env.Process.SetCapability(Process.CapabilitySetPcap, true, true, false);
        Assert.Equal(0, env.Invoke("SysPrctl", LinuxConstants.PR_CAPBSET_DROP, Process.CapabilitySysAdmin));
        var pid = env.Invoke("SysFork");
        Assert.True(pid > 0);
        var child = env.Scheduler.GetProcess(pid)!;
        Assert.NotNull(child);
        Assert.False(child.HasBoundingCapability(Process.CapabilitySysAdmin));
        child.DropBoundingCapability(Process.CapabilityKill);
        Assert.True(env.Process.HasBoundingCapability(Process.CapabilityKill));
        env.Scheduler.CleanupDeadProcess(child);
        child.Syscalls.Close();
    }

    [Fact]
    public void Drop_RequiresCapability_RejectsInvalidNumbers_AndIsIdempotent()
    {
        using var env = new SyscallTestEnv();
        Assert.Equal(-(int)Errno.EPERM,
            env.Invoke("SysPrctl", LinuxConstants.PR_CAPBSET_DROP, Process.CapabilitySysAdmin));
        Assert.Equal(1, env.Invoke("SysPrctl", LinuxConstants.PR_CAPBSET_READ, Process.CapabilitySysAdmin));
        env.Process.SetCapability(Process.CapabilitySetPcap, true, true, false);
        foreach (var cap in new uint[] { Process.CapabilityLast + 1, 63, uint.MaxValue })
        {
            Assert.Equal(-(int)Errno.EINVAL, env.Invoke("SysPrctl", LinuxConstants.PR_CAPBSET_READ, cap));
            Assert.Equal(-(int)Errno.EINVAL, env.Invoke("SysPrctl", LinuxConstants.PR_CAPBSET_DROP, cap));
        }
        for (var i = 0; i < 2; i++)
            Assert.Equal(0, env.Invoke("SysPrctl", LinuxConstants.PR_CAPBSET_DROP, Process.CapabilityLast));
        Assert.Equal(0, env.Invoke("SysPrctl", LinuxConstants.PR_CAPBSET_READ, Process.CapabilityLast));
    }

    [Fact]
    public void Capset_CannotRestoreDroppedPermittedBits_OrBypassBoundingSetViaInheritable()
    {
        using var env = new SyscallTestEnv();
        const uint admin = 1U << Process.CapabilitySysAdmin;
        const uint setPcap = 1U << Process.CapabilitySetPcap;
        env.Process.SetCapability(Process.CapabilitySetPcap, true, true, false);
        Assert.Equal(0, env.Invoke("SysPrctl", LinuxConstants.PR_CAPBSET_DROP, Process.CapabilitySysAdmin));
        Assert.Equal(-(int)Errno.EPERM, SetCaps(env, setPcap, setPcap, admin));
        Assert.True(env.Process.HasEffectiveCapability(Process.CapabilitySysAdmin)); // rejected atomically
        Assert.Equal(0, SetCaps(env, setPcap, setPcap, 0));
        Assert.Equal(-(int)Errno.EPERM, SetCaps(env, admin | setPcap, admin | setPcap, 0));
        Assert.False(env.Process.HasEffectiveCapability(Process.CapabilitySysAdmin));
        Assert.Equal(-(int)Errno.EPERM, SetCaps(env, admin | setPcap, setPcap, 0));
    }

    [Fact]
    public void KeepCaps_IsInheritedAndRetainsOnlyPermittedCapabilitiesAcrossUidDrop()
    {
        using var env = new SyscallTestEnv();
        Assert.Equal(0, env.Invoke("SysPrctl", LinuxConstants.PR_GET_KEEPCAPS));
        Assert.Equal(-(int)Errno.EINVAL, env.Invoke("SysPrctl", LinuxConstants.PR_SET_KEEPCAPS, 2));
        Assert.Equal(0, env.Invoke("SysPrctl", LinuxConstants.PR_SET_KEEPCAPS, 1));
        Assert.Equal(1, env.Invoke("SysPrctl", LinuxConstants.PR_GET_KEEPCAPS));

        var pid = env.Invoke("SysFork");
        Assert.True(pid > 0);
        var child = env.Scheduler.GetProcess(pid)!;
        Assert.True(child.KeepCapabilities);
        env.Scheduler.CleanupDeadProcess(child);
        child.Syscalls.Close();

        const uint admin = 1U << Process.CapabilitySysAdmin;
        Assert.Equal(0, env.Invoke("SysSetResUid", 1000, 1000, 1000));
        Assert.All(env.Process.CapEffective, word => Assert.Equal(0U, word));
        Assert.Equal(admin, env.Process.CapPermitted[0] & admin);
        Assert.Equal(0, SetCaps(env, admin, admin, 0));

        var executable = env.Sb.AllocInode();
        executable.Type = InodeType.File;
        executable.Mode = 0x1ED;
        CredentialService.ApplyExecSetIdOnExec(env.Process, executable);
        Assert.Equal(0, env.Invoke("SysPrctl", LinuxConstants.PR_GET_KEEPCAPS));
        Assert.All(env.Process.CapPermitted, word => Assert.Equal(0U, word));
        Assert.All(env.Process.CapEffective, word => Assert.Equal(0U, word));
    }

    [Fact]
    public void AndroidInit_CannotGrantSchedulingOutsideBoundingSet()
    {
        using var env = new SyscallTestEnv();
        env.Process.DropBoundingCapability(Process.CapabilitySysNice);
        CredentialService.InitializeCredentials(env.Process, 0, 0, null, androidServices: true);
        Assert.False(env.Process.HasEffectiveCapability(Process.CapabilitySysNice));
    }

    [Fact]
    public void AndroidInit_CanDropBoundingCapabilitiesAfterGroupChange()
    {
        using var env = new SyscallTestEnv();
        CredentialService.InitializeCredentials(env.Process, 0, 0, null, androidServices: true);
        Assert.Equal(0, env.Invoke("SysSetGid", 1000));
        Assert.Equal(0, env.Invoke("SysPrctl", LinuxConstants.PR_CAPBSET_DROP, Process.CapabilitySetPcap));
        Assert.True(env.Process.HasEffectiveCapability(Process.CapabilitySetPcap));
        Assert.True(env.Process.HasEffectiveCapability(Process.CapabilityBlockSuspend));
        Assert.True(env.Process.HasEffectiveCapability(Process.CapabilitySysNice));
        Assert.Equal(0, env.Invoke("SysSetUid", 1000));
        Assert.All(env.Process.CapPermitted, word => Assert.Equal(0U, word));
        Assert.All(env.Process.CapEffective, word => Assert.Equal(0U, word));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void AndroidZygote_CanGiveSystemServerKillCapability(bool androidServices, bool dropFromBoundingSet,
        bool canSignal)
    {
        using var env = new SyscallTestEnv();
        if (dropFromBoundingSet) env.Process.DropBoundingCapability(Process.CapabilityKill);
        CredentialService.InitializeCredentials(env.Process, 0, 0, null, androidServices);

        var executable = env.Sb.AllocInode();
        executable.Type = InodeType.File;
        executable.Mode = 0x1ED;
        CredentialService.ApplyExecSetIdOnExec(env.Process, executable);
        Assert.Equal(canSignal, env.Process.HasEffectiveCapability(Process.CapabilityKill));

        var pid = env.Invoke("SysFork");
        Assert.True(pid > 0);
        var app = env.Scheduler.GetProcess(pid)!;
        try
        {
            CredentialService.InitializeCredentials(app, 10046, 10046);
            Assert.Equal(0, env.Invoke("SysPrctl", LinuxConstants.PR_SET_KEEPCAPS, 1));
            Assert.Equal(0, env.Invoke("SysSetResUid", 1000, 1000, 1000));

            Assert.Equal(-(int)Errno.EPERM, env.Invoke("SysKill", (uint)pid, (uint)Signal.SIGKILL));
            Assert.Equal(0UL, app.PendingProcessSignals);

            const uint kill = 1U << Process.CapabilityKill;
            var expected = canSignal ? 0 : -(int)Errno.EPERM;
            Assert.Equal(expected, SetCaps(env, kill, kill, 0));
            Assert.Equal(expected, env.Invoke("SysKill", (uint)pid, (uint)Signal.SIGKILL));
            Assert.Equal(canSignal ? 1UL << ((int)Signal.SIGKILL - 1) : 0UL, app.PendingProcessSignals);
        }
        finally
        {
            env.Scheduler.CleanupDeadProcess(app);
            app.Syscalls.Close();
        }
    }

    // Linux UAPI constants: ordinary shell processes have neither effective
    // SETGID nor SETUID authority; permitted-only bits must not be sufficient.
    private const int SetGidCapability = 6;
    private const int SetUidCapability = 7;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnprivilegedShell_CannotChangeToUnrelatedIdentity(bool permittedOnly)
    {
        using var env = new SyscallTestEnv();
        CredentialService.InitializeCredentials(env.Process, 2000, 2000);
        env.Process.UseLinuxCapabilityTransitions = true;
        if (permittedOnly)
        {
            env.Process.SetCapability(SetGidCapability, false, true, false);
            env.Process.SetCapability(SetUidCapability, false, true, false);
        }
        Assert.Equal(-(int)Errno.EPERM, env.Invoke("SysSetResGid", 99000, 99000, 99000));
        Assert.Equal(-(int)Errno.EPERM, env.Invoke("SysSetResUid", 99000, 99000, 99000));
        Assert.Equal(2000, env.Process.UID);
        Assert.Equal(2000, env.Process.GID);
        Assert.Equal(2000, env.Process.EUID);
        Assert.Equal(2000, env.Process.EGID);
        Assert.Equal(2000, env.Process.SUID);
        Assert.Equal(2000, env.Process.SGID);
        Assert.Equal(2000, env.Process.FSUID);
        Assert.Equal(2000, env.Process.FSGID);
        Assert.All(env.Process.CapEffective, word => Assert.Equal(0U, word));
    }

    [Fact]
    public void OrdinaryCredentialUpdatesDoNotRestoreDiscardedCapabilities()
    {
        using var env = new SyscallTestEnv();
        Assert.Equal(0, env.Invoke("SysPrctl", LinuxConstants.PR_SET_NO_NEW_PRIVS, 1));
        Assert.Equal(0, SetCaps(env, 0, 0, 0));
        Assert.Equal(0, env.Invoke("SysSetGid", 1000));
        Assert.All(env.Process.CapEffective, word => Assert.Equal(0U, word));
        Assert.All(env.Process.CapPermitted, word => Assert.Equal(0U, word));
        Assert.Equal(0, env.Invoke("SysSetResUid", 1000, 1000, 0));
        Assert.Equal(0, env.Invoke("SysSetResUid", 1000, 0, 0));
        Assert.All(env.Process.CapEffective, word => Assert.Equal(0U, word));
        Assert.All(env.Process.CapPermitted, word => Assert.Equal(0U, word));
    }

    [Fact]
    public void StrictAndroidRoot_ExplicitIdentityCapabilitiesAreRequired()
    {
        using var env = new SyscallTestEnv();
        CredentialService.InitializeCredentials(env.Process, 0, 0, null, androidServices: true,
            strictIdentityCapabilities: true);
        Assert.True(env.Process.HasEffectiveCapability(Process.CapabilitySetUid));
        Assert.True(env.Process.HasEffectiveCapability(Process.CapabilitySetGid));
        Assert.Equal(0, SetCaps(env, 0, 0, 0));
        Assert.Equal(-(int)Errno.EPERM, env.Invoke("SysSetResUid", 2000, 2000, 2000));
        Assert.Equal(-(int)Errno.EPERM, env.Invoke("SysSetResGid", 2000, 2000, 2000));
        Assert.Equal(0, env.Process.EUID);
        Assert.Equal(0, env.Process.EGID);
    }

    [Fact]
    public void StrictAndroidRoot_UnfilteredKeepCapsCannotRetainIdentityAuthority()
    {
        using var env = new SyscallTestEnv();
        CredentialService.InitializeCredentials(env.Process, 0, 0, null, androidServices: true,
            strictIdentityCapabilities: true);
        // Explicit trusted-root fixture: exercise preservation even before the
        // production bootstrap provides these capabilities.
        env.Process.SetCapability(Process.CapabilitySetUid, true, true, false);
        env.Process.SetCapability(Process.CapabilitySetGid, true, true, false);
        Assert.Equal(0, env.Invoke("SysPrctl", LinuxConstants.PR_SET_KEEPCAPS, 1));
        Assert.Equal(0, env.Invoke("SysSetResUid", 2000, 2000, 2000));
        const uint identity = (1U << Process.CapabilitySetUid) | (1U << Process.CapabilitySetGid);
        Assert.Equal(0U, env.Process.CapPermitted[0] & identity);
        Assert.Equal(-(int)Errno.EPERM, SetCaps(env, identity, identity, 0));
        Assert.Equal(-(int)Errno.EPERM, env.Invoke("SysSetResGid", 3000, 3000, 3000));
        Assert.Equal(-(int)Errno.EPERM, env.Invoke("SysSetResUid", 3000, 3000, 3000));
    }

    private static int SetCaps(SyscallTestEnv env, uint effective, uint permitted, uint inheritable)
    {
        Span<byte> header = stackalloc byte[8];
        header.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(header, 0x20080522);
        Span<byte> data = stackalloc byte[24];
        data.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(data, effective);
        BinaryPrimitives.WriteUInt32LittleEndian(data[4..], permitted);
        BinaryPrimitives.WriteUInt32LittleEndian(data[8..], inheritable);
        Assert.True(env.Engine.CopyToUser(0x10000, header));
        Assert.True(env.Engine.CopyToUser(0x11000, data));
        return env.Invoke("SysCapset", 0x10000, 0x11000);
    }
}
