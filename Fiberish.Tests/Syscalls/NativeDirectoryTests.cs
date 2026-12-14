#if FIBER_NATIVE_KERNEL
using Fiberish.Syscalls;
using Fiberish.Core;
using Fiberish.VFS;
using Xunit;

namespace Fiberish.Tests.Syscalls;

public class NativeDirectoryTests
{
    [Fact]
    public void DirentsPreserveRawBytesAndAlignment()
    {
        byte[] name = [0x61, 0xff];
        Assert.Equal(16, NativeDirectory.Size(name.Length, false));
        var narrow = new byte[16];
        Assert.True(NativeDirectory.Pack(false, 7, 3, 8, name, narrow));
        Assert.Equal(name, narrow.AsSpan(10, 2).ToArray());
        Assert.Equal(8, narrow[^1]);
        var wide = new byte[NativeDirectory.Size(name.Length, true)];
        Assert.True(NativeDirectory.Pack(true, 7, 3, 8, name, wide));
        Assert.Equal(name, wide.AsSpan(19, 2).ToArray());
    }

    [Fact]
    public void ExchangeRollsBackWithoutReplacingOriginalError()
    {
        using var exchange = new NativeRenameExchange();
        Assert.Equal(1, exchange.Next(0));
        Assert.Equal(2, exchange.Next(0));
        Assert.Equal(3, exchange.Next(0));
        Assert.Equal(5, exchange.Next(-5));
        Assert.Equal(6, exchange.Next(-1));
        Assert.Equal(-5, exchange.Next(-1));
    }

    [Fact]
    public void RetiringTaskReleasesPendingNameReservation()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var scheduler = new KernelScheduler();
        var process = TestRuntimeFactory.CreateProcess(90001);
        var task = new FiberTask(90001, process, engine, scheduler);
        var type = new FileSystemType { Name = "tmpfs", Factory = static _ => new Tmpfs() };
        var sb = type.CreateAnonymousFileSystem().ReadSuper(type, 0, "reservation-test", null);
        var name = FsName.FromBytes([0x61, 0xff]);
        using var held = NativeNameReservations.Reserve(sb.Root, name, task);
        Assert.NotNull(held);
        Assert.Null(NativeNameReservations.Reserve(sb.Root, name));

        task.BeginTaskRetirement();

        using var reacquired = NativeNameReservations.Reserve(sb.Root, name);
        Assert.NotNull(reacquired);
        held!.Dispose(); // Normal completion after retirement is harmless.
        Assert.Null(NativeNameReservations.Reserve(sb.Root, name));
    }
}
#endif
