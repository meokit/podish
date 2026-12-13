using Fiberish.Core;
using Fiberish.Memory;
using Fiberish.Syscalls;
using Xunit;

namespace Fiberish.Tests.Memory;

public class ProcessAddressSpaceRegistryTests
{
    [Fact]
    public void SyscallManagerClose_UnregistersEngineFromAddressSpaceRegistry()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();
        var sm = new SyscallManager(engine, mm, 0);

        Assert.Same(mm, engine.RegisteredAddressSpace);

        sm.Close();

        Assert.Null(engine.RegisteredAddressSpace);
    }

    [Fact]
    public void DetachTask_UnregistersEngineFromAddressSpaceRegistry()
    {
        var runtime = new TestRuntimeFactory();
        using var engine = runtime.CreateEngine();
        var mm = runtime.CreateAddressSpace();
        var sm = new SyscallManager(engine, mm, 0);

        try
        {
            using var scheduler = new KernelScheduler();

            var process = new Process(7001, mm, sm);
            scheduler.RegisterProcess(process);
            var task = new FiberTask(7001, process, engine, scheduler);
            engine.Owner = task;

            Assert.Same(mm, engine.RegisteredAddressSpace);

            _ = scheduler.DetachTask(task);

            Assert.Null(engine.RegisteredAddressSpace);
        }
        finally
        {
            sm.Close();
        }
    }

    [Fact]
    public void DirectDisposalDetachesOnlyItsOwnEngineBeforeManagerClose()
    {
        var runtime = new TestRuntimeFactory();
        using var first = runtime.CreateEngine();
        using var peer = first.Clone(shareMem: true);
        var mm = runtime.CreateAddressSpace();
        var manager = new SyscallManager(first, mm, 0);
        try
        {
            manager.RegisterEngine(peer);
            Assert.Equal(2, mm.RegisteredEngines.Count);
            first.Dispose();
            Assert.Null(first.RegisteredAddressSpace);
            Assert.Same(peer, Assert.Single(mm.RegisteredEngines));
            Assert.Same(mm, peer.RegisteredAddressSpace);
            manager.UnregisterEngine(peer);
            Assert.Empty(mm.RegisteredEngines);
        }
        finally { manager.Close(); }
    }
}
