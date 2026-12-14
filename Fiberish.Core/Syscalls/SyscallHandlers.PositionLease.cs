using Fiberish.Core;
using Fiberish.VFS;

namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    // Rust owns the reservation bit; waits never retain it.
    private static async ValueTask<bool> WaitForPosition(LinuxFile file, FiberTask? task)
    {
        while (!file.TryBeginPosition())
        {
            if (task == null) { Thread.Yield(); continue; }
            if (await new SleepAwaitable(1, task) == AwaitResult.Interrupted) return false;
        }
        return true;
    }

    private static bool TryBeginPositions(LinuxFile? first, LinuxFile? second)
    {
        if (first != null && !first.TryBeginPosition()) return false;
        if (second != null && !ReferenceEquals(first, second) && !second.TryBeginPosition())
        {
            first?.EndPosition();
            return false;
        }
        return true;
    }

    private static async ValueTask<bool> WaitForPositions(LinuxFile? first, LinuxFile? second, FiberTask? task)
    {
        while (!TryBeginPositions(first, second))
        {
            if (task == null) { Thread.Yield(); continue; }
            if (await new SleepAwaitable(1, task) == AwaitResult.Interrupted) return false;
        }
        return true;
    }
}
