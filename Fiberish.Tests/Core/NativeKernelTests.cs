#if FIBER_NATIVE_KERNEL
using Fiberish.Auth.Cred;
using Fiberish.Core;
using Fiberish.Native;
using Xunit;

namespace Fiberish.Tests.Core;

public class NativeKernelTests
{
    [Fact]
    public void IndependentRegistriesAndRecycledSlotsDoNotAlias()
    {
        using var a = new KernelScheduler();
        using var b = new KernelScheduler();
        var first = TestRuntimeFactory.CreateProcess(int.MaxValue);
        var second = TestRuntimeFactory.CreateProcess(int.MaxValue);
        a.RegisterProcess(first);
        b.RegisterProcess(second);
        Assert.True(a.UnregisterProcess(int.MaxValue));
        var other = TestRuntimeFactory.CreateProcess(42);
        a.RegisterProcess(other);
        Assert.Null(a.GetProcess(int.MaxValue));
        Assert.Same(second, b.GetProcess(int.MaxValue));
        Assert.Same(other, a.GetProcess(42));
        Assert.Equal(1, a.AllocateTaskId());
        Assert.Equal(2, a.AllocateTaskId());
        Assert.Equal(1, b.AllocateTaskId());
    }

    [Fact]
    public void TaskSharesIdentitiesButForkedLimitsAreIndependent()
    {
        var parent = TestRuntimeFactory.CreateProcess(31);
        var child = TestRuntimeFactory.CreateProcess(32);
        child.PPID = parent.TGID;
        using var task = new NativeTask(child.NativeState, 33);
        CredentialService.InitializeCredentials(child, 7, 8);
        Assert.Equal(0, CredentialService.SetResUid(child, -1, 7, -1));
        Assert.Equal(-(int)Errno.EPERM, CredentialService.SetResUid(child, 7, 0, -1));
        const int fd = LinuxConstants.RLIMIT_NOFILE;
        Assert.True(parent.TrySetResourceLimit(fd, new(40, 55)));
        child.CopyResourceLimitsFrom(parent);
        Assert.False(child.TrySetResourceLimit(fd, new(70, 55)));
        Assert.False(child.TryGetResourceLimit(-1, out _));
        Assert.True(parent.TrySetResourceLimit(fd, new(32, 50)));
        Assert.Equal(new ResourceLimit(40, 55), child.ResourceLimits[fd]);
        int[] expected = [32, 31, 7, 7, 8, 8, 33];
        Parallel.For(0, 64, _ =>
        {
            for (uint i = 0; i < expected.Length; i++)
                Assert.Equal(expected[i], NativeTask.fk_identity_aarch64(task, 172 + i));
        });
    }

    [Fact]
    public void WakeHasOneWinnerAndDoesNotLeakAcrossWaits()
    {
        var process = TestRuntimeFactory.CreateProcess(45);
        using var task = new NativeTask(process.NativeState, 46);
        long id = NativeTask.fk_wait_begin(task);
        int successes = 0;
        Parallel.For(0, 64, i =>
        {
            var reason = i % 2 == 0 ? WakeReason.Timer : WakeReason.Signal;
            if (NativeTask.fk_wait_set(task, id, reason, 0) != 0)
                Interlocked.Increment(ref successes);
        });
        Assert.Equal(1, successes);
        Assert.NotEqual(WakeReason.None, NativeTask.fk_wait_complete(task, id));
        Assert.NotEqual(id, NativeTask.fk_wait_begin(task));
        Assert.Equal(0, NativeTask.fk_wait_set(task, id, WakeReason.Signal, 0));
        Assert.Equal(WakeReason.None, NativeTask.fk_wait_reason(task));
    }
}
#endif
