namespace Podish.Core;

// Owned by one Browser runtime. The scheduler installs the callbacks once it is
// ready; callers cannot commit or abort a different run's frozen checkpoint.
public sealed class BrowserCheckpointController
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Func<Stream, Task>? _capture;
    private Action<bool>? _finish;
    internal void Register(Func<Stream, Task> capture, Action<bool> finish) { _capture = capture; _finish = finish; }
    internal void MarkReady() => _ready.TrySetResult();
    internal void Fail(Exception ex) => _ready.TrySetException(ex);
    internal void Clear() { _capture = null; _finish = null; _ready.TrySetException(new InvalidOperationException("Checkpoint runtime exited before becoming ready.")); }
    public Task WaitReadyAsync() => _ready.Task;
    public Task CaptureAsync(Stream output) => (_capture ?? throw new InvalidOperationException("Checkpoint runtime is not ready."))(output);
    public void Finish(bool commit) => (_finish ?? throw new InvalidOperationException("Checkpoint runtime is not ready."))(commit);
    internal void AbortIfFrozen()
    {
        try { _finish?.Invoke(false); }
        catch (InvalidOperationException) { }
    }
}
