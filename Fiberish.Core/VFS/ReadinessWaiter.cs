using Fiberish.Core;

namespace Fiberish.VFS;

internal sealed class ReadinessWaiter
{
    private readonly Func<LinuxFile, short, short> _poll;
    private readonly Func<LinuxFile, IReadyDispatcher, Action, short, IDisposable?> _registerWaitHandle;

    public ReadinessWaiter(
        Func<LinuxFile, short, short> poll,
        Func<LinuxFile, IReadyDispatcher, Action, short, IDisposable?> registerWaitHandle)
    {
        _poll = poll;
        _registerWaitHandle = registerWaitHandle;
    }

    public async ValueTask<bool> WaitAsync(LinuxFile file, IReadyDispatcher dispatcher, FiberTask task, short events)
    {
        const short terminal = Fiberish.Syscalls.PollEvents.POLLERR |
                               Fiberish.Syscalls.PollEvents.POLLHUP |
                               Fiberish.Syscalls.PollEvents.POLLNVAL;
        while (true)
        {
            if ((_poll(file, events) & (events | terminal)) != 0)
                return true;

            if (task.HasInterruptingPendingSignal())
                return false;

            var waitQueue = task.CommonKernel.RentAsyncWaitQueue();
            var active = 1;
            IDisposable? registration = null;
            try
            {
                Action callback = () =>
                {
                    if (Volatile.Read(ref active) == 0)
                        return;
                    if (!dispatcher.CanDispatch)
                        throw new InvalidOperationException(
                            "ReadinessWaiter callback requires an explicit dispatch-capable context.");
                    dispatcher.Post(() =>
                    {
                        if (Volatile.Read(ref active) != 0)
                            waitQueue.Signal();
                    });
                };

                registration = _registerWaitHandle(file, dispatcher, callback, events);

                if (registration == null)
                {
                    if ((_poll(file, events) & (events | terminal)) != 0)
                        return true;
                    var spin = await new SleepAwaitable(1, task);
                    if (spin == AwaitResult.Interrupted)
                        return false;
                    continue;
                }

                // A readiness source may publish completion between the initial
                // poll and waiter registration without retaining a callback for
                // this generation. Recheck after registration before parking.
                if ((_poll(file, events) & (events | terminal)) != 0)
                    return true;

                var result = await waitQueue.WaitInterruptiblyAsync(task);
                if (result == AwaitResult.Interrupted)
                    return false;
            }
            finally
            {
                Volatile.Write(ref active, 0);
                registration?.Dispose();
                task.CommonKernel.ReturnAsyncWaitQueue(waitQueue);
            }
        }
    }

    private bool WaitSynchronously(LinuxFile file, short events)
    {
        SpinWait spin = new();
        while (true)
        {
            if ((_poll(file, events) & events) != 0)
                return true;
            spin.SpinOnce();
        }
    }
}
