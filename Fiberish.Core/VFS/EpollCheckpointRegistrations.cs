using Fiberish.Core;

namespace Fiberish.VFS;

// The scheduler captures a graph synchronously on its owner thread. Tag only registrations
// created while installing an epoll watch, and permit them only when that epoll is in the
// graph currently being captured. Unrelated direct waiters still reject the checkpoint.
internal static class EpollCheckpointRegistrations
{
    [ThreadStatic] internal static EpollInode? RegisteringOwner;
    [ThreadStatic] private static IReadOnlySet<EpollInode>? _capturedOwners;
    [ThreadStatic] internal static FiberTask? RegisteringPollTask;
    [ThreadStatic] internal static bool RegisteringPipeRead;
    [ThreadStatic] private static IReadOnlySet<FiberTask>? _capturedPollTasks;

    internal static bool Includes(EpollInode? owner, FiberTask? pollTask) =>
        (owner != null && _capturedOwners?.Contains(owner) == true) ||
        (pollTask != null && _capturedPollTasks?.Contains(pollTask) == true);

    internal static IDisposable CaptureScope(IReadOnlySet<EpollInode> owners, IReadOnlySet<FiberTask>? pollTasks = null)
    {
        var previous = _capturedOwners;
        var previousPoll = _capturedPollTasks;
        _capturedOwners = owners;
        _capturedPollTasks = pollTasks;
        return new Scope(() => { _capturedOwners = previous; _capturedPollTasks = previousPoll; });
    }

    internal static IDisposable RegistrationScope(EpollInode owner)
    {
        var previous = RegisteringOwner;
        RegisteringOwner = owner;
        return new Scope(() => RegisteringOwner = previous);
    }

    internal static IDisposable PollRegistrationScope(FiberTask task)
    {
        var previous = RegisteringPollTask;
        RegisteringPollTask = task;
        return new Scope(() => RegisteringPollTask = previous);
    }

    internal static IDisposable PipeReadScope(FiberTask task)
    {
        var previous = RegisteringPollTask;
        var previousPipe = RegisteringPipeRead;
        RegisteringPollTask = task;
        RegisteringPipeRead = true;
        return new Scope(() => { RegisteringPollTask = previous; RegisteringPipeRead = previousPipe; });
    }

    private sealed class Scope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}
