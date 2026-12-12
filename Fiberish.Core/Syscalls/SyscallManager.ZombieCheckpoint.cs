namespace Fiberish.Syscalls;

public partial class SyscallManager
{
    internal bool IsClosedForZombieCheckpoint => Volatile.Read(ref _closed) != 0;
}
