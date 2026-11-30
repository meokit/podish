#if FIBER_AARCH64_SMP
using Fiberish.Core;
using Fiberish.Native;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public class ParallelFutexSyscallTests
{
    private const uint Private = LinuxConstants.FUTEX_PRIVATE_FLAG;
    private const ulong Address = 0x10000;

    [Fact]
    public void PrivateWaitMismatchCompletesWithoutChangingQueueAndOtherWaitsDefer()
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        Assert.True(env.Engine.CopyToUser(Address, [7, 0, 0, 0]));
        env.Task.Status = FiberTaskStatus.Running;
        var key = FutexKey.Private(env.Mem, Address, 0);
        var waiter = env.Sm.Futex.PrepareWait(key);
        try
        {
            SetRegisters(env, Address, Private | LinuxConstants.FUTEX_WAIT, 1);
            Assert.True(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
            Assert.Equal(-(long)Errno.EAGAIN, (long)env.Engine.ReadArmRegister(0));
            SetRegisters(env, Address, Private | LinuxConstants.FUTEX_WAIT_BITSET, 1, bitset: 1);
            Assert.True(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
            Assert.Equal(-(long)Errno.EAGAIN, (long)env.Engine.ReadArmRegister(0));
            SetRegisters(env, Address + 1, Private | LinuxConstants.FUTEX_WAKE, 1);
            Assert.True(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
            Assert.Equal(-(long)Errno.EINVAL, (long)env.Engine.ReadArmRegister(0));
            SetRegisters(env, Address, Private | LinuxConstants.FUTEX_WAKE_BITSET, 1);
            Assert.True(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
            Assert.Equal(-(long)Errno.EINVAL, (long)env.Engine.ReadArmRegister(0));

            AssertDeferred(Address, Private | LinuxConstants.FUTEX_WAIT, 7);
            AssertDeferred(Address, Private | LinuxConstants.FUTEX_WAIT, 1, timeout: 0x10100);
            AssertDeferred(Address, LinuxConstants.FUTEX_WAKE, 1);
            AssertDeferred(Address, Private | LinuxConstants.FUTEX_REQUEUE, 1);
            AssertDeferred(0x50000, Private | LinuxConstants.FUTEX_WAKE, 1);
            AssertDeferred(0x50000, Private | LinuxConstants.FUTEX_WAIT, 1);
            Assert.Null(env.Task.PendingSyscall);
            Assert.False(waiter.IsCompleted);
            Assert.Equal(1, env.Sm.Futex.GetWaiterCount(key));
        }
        finally
        {
            env.Sm.Futex.CancelWait(key, waiter);
        }

        void AssertDeferred(ulong address, uint operation, uint value, ulong timeout = 0)
        {
            SetRegisters(env, address, operation, value, timeout);
            Assert.False(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
            Assert.Equal(address, env.Engine.ReadArmRegister(0));
        }
    }

    [Fact]
    public void PrivateWakePreservesQueueAndLeavesMatchingWaitersToOwnerInOrder()
    {
        using var env = new SyscallTestEnv(architecture: GuestArchitecture.AArch64);
        Assert.True(env.Engine.CopyToUser(Address, [0, 0, 0, 0]));
        env.Task.Status = FiberTaskStatus.Running;
        var key = FutexKey.Private(env.Mem, Address, 0);
        var skipped = env.Sm.Futex.PrepareWait(key, 2);
        var first = env.Sm.Futex.PrepareWait(key, 1);
        var second = env.Sm.Futex.PrepareWait(key, 1);
        var callbacks = new List<int>();
        first.BindSuccessCallback(() => callbacks.Add(1));
        second.BindSuccessCallback(() => callbacks.Add(2));

        try
        {
            SetRegisters(env, Address, Private | LinuxConstants.FUTEX_WAKE_BITSET, 2, bitset: 4);
            Assert.True(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
            Assert.Equal(0UL, env.Engine.ReadArmRegister(0));
            SetRegisters(env, Address, Private | LinuxConstants.FUTEX_WAKE, uint.MaxValue);
            Assert.True(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
            Assert.Equal(0UL, env.Engine.ReadArmRegister(0));
            SetRegisters(env, Address, Private | LinuxConstants.FUTEX_WAKE_BITSET, 2, bitset: 1);
            Assert.False(env.Sm.TryHandleParallelSyscall(env.Engine, env.Task));
            Assert.Equal(Address, env.Engine.ReadArmRegister(0));
            Assert.Empty(callbacks);
            Assert.Equal(3, env.Sm.Futex.GetWaiterCount(key));

            Assert.True(env.Sm.Handle(env.Engine, 0x80));
            Assert.Equal(2UL, env.Engine.ReadArmRegister(0));
            Assert.True(first.Result);
            Assert.True(second.Result);
            Assert.False(skipped.IsCompleted);
            Assert.Equal(1, env.Sm.Futex.GetWaiterCount(key));
            Assert.Equal(new[] { 1, 2 }, callbacks);
        }
        finally
        {
            env.Sm.Futex.CancelWait(key, skipped);
        }
    }

    private static void SetRegisters(SyscallTestEnv env, ulong address, uint operation, uint value, ulong timeout = 0,
        uint bitset = 0)
    {
        env.Engine.InstructionPointer = 0x14004;
        env.Engine.WriteArmRegister(8, 98);
        env.Engine.WriteArmRegister(0, address);
        env.Engine.WriteArmRegister(1, operation);
        env.Engine.WriteArmRegister(2, value);
        env.Engine.WriteArmRegister(3, timeout);
        env.Engine.WriteArmRegister(4, 0);
        env.Engine.WriteArmRegister(5, bitset);
    }
}
#endif
