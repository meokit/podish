namespace Podish.Wayland;

/// <summary>Zero means discarded, never a synthesized display timestamp.</summary>
public readonly record struct PhysicalPresentResult(ulong SurfaceId, ulong LeaseToken, ulong TimestampNs)
{
    public bool Displayed => TimestampNs != 0;
}

/// <summary>One terminal result for a committed attachment, unrelated to buffer reuse.</summary>
public sealed class PhysicalPresentReceipt(Action<PhysicalPresentResult>? onCompleted = null)
{
    private readonly TaskCompletionSource<PhysicalPresentResult> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<PhysicalPresentResult> Completion => _completion.Task;

    public void Resolve(ulong surface, ulong lease, ulong timestampNs = 0)
    {
        var result = new PhysicalPresentResult(surface, lease, timestampNs);
        if (_completion.TrySetResult(result))
            onCompleted?.Invoke(result);
    }
}

/// <summary>
/// Render-thread state. Pending attachments can be superseded; captured attachments belong to
/// the exact output submission even if their texture is later replaced or safely released.
/// </summary>
public sealed class PhysicalPresentTracker
{
    private readonly Dictionary<ulong, (ulong Lease, PhysicalPresentReceipt Receipt)> _pending = [];
    public bool HasPending => _pending.Count != 0;

    public void Commit(ulong surface, ulong lease, PhysicalPresentReceipt? receipt)
    {
        Discard(surface);
        if (receipt != null)
            _pending.Add(surface, (lease, receipt));
    }

    public void Discard(ulong surface)
    {
        if (_pending.Remove(surface, out var old))
            old.Receipt.Resolve(surface, old.Lease);
    }

    public void DiscardAll()
    {
        foreach (var (surface, frame) in _pending)
            frame.Receipt.Resolve(surface, frame.Lease);
        _pending.Clear();
    }

    /// <summary>Only attachments actually included in this draw may be confirmed by the output.</summary>
    public PhysicalPresentBatch Capture(IEnumerable<ulong> drawnSurfaces)
    {
        var drawn = drawnSurfaces.ToHashSet();
        var frames = new List<(ulong, ulong, PhysicalPresentReceipt)>();
        foreach (var (surface, frame) in _pending)
        {
            if (drawn.Contains(surface))
                frames.Add((surface, frame.Lease, frame.Receipt));
            else
                frame.Receipt.Resolve(surface, frame.Lease);
        }
        _pending.Clear();
        return new PhysicalPresentBatch(frames);
    }
}

public sealed class PhysicalPresentBatch
{
    internal PhysicalPresentBatch(List<(ulong Surface, ulong Lease, PhysicalPresentReceipt Receipt)> frames) =>
        Frames = frames.AsReadOnly();

    public IReadOnlyList<(ulong Surface, ulong Lease, PhysicalPresentReceipt Receipt)> Frames { get; }

    public void Displayed(ulong timestampNs)
    {
        if (timestampNs == 0)
            throw new ArgumentOutOfRangeException(nameof(timestampNs));
        foreach (var (surface, lease, receipt) in Frames)
            receipt.Resolve(surface, lease, timestampNs);
    }

    public void Discard()
    {
        foreach (var (surface, lease, receipt) in Frames)
            receipt.Resolve(surface, lease);
    }
}
