using Podish.Core.Graphics;

namespace Podish.Wayland;

/// <summary>
/// HWC1 retires frame N when its replacement N+1 is presented (or explicitly
/// discarded) AND the BO from N can be reused. This is not a new frame's
/// buffer-release fence. The stock HWC2-on-1 adapter retains the old retire.
/// </summary>
internal sealed class HwcRetirement(VirtualGpuFence fence)
{
    private readonly object _gate = new();
    private bool _safe;
    private ulong? _replacement;

    internal void BufferSafe()
    {
        lock (_gate)
        {
            _safe = true;
            CompleteIfReady();
        }
    }

    internal void ReplacementHostTimestamp(ulong timestampNs) => Replacement(fence.TranslateHostTimestamp(timestampNs));

    internal void Replacement(ulong timestampNs)
    {
        lock (_gate)
        {
            _replacement ??= timestampNs;
            CompleteIfReady();
        }
    }

    private void CompleteIfReady()
    {
        if (!_safe || _replacement is not { } timestamp)
            return;
        if (timestamp == 0)
            fence.SignalDiscardedRetirement();
        else
            fence.SignalAt(timestamp);
    }
}

// Private negotiation for the in-tree Android HWC1 HAL. This passes a virtual
// fence to the host, so the actual hardware timestamp can be associated with
// it without a new guest ioctl ABI. wp_presentation remains the exact
// per-lease feedback, independent of the HWC1 adapter's lag.
internal sealed class HwcRetirementResource(WaylandClient client, uint objectId, uint version)
    : WaylandResource(client, objectId, version, Interface)
{
    internal const string Interface = "podish_hwc_retirement_v1";
    public override IReadOnlyList<WaylandMessageMetadata> Requests { get; } =
    [
        new(Interface, "destroy", 0, 1, []),
        new(Interface, "retire", 1, 1,
        [
            new("surface", WaylandArgKind.Object, "wl_surface"),
            new("fence", WaylandArgKind.Fd)
        ])
    ];

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        if (message.Header.Opcode == 0)
        {
            Destroy();
            await Client.DeleteIdAsync(ObjectId);
            return;
        }

        var reader = new WaylandWireReader(message.Body, message.Fds);
        var surface = Client.Objects.Require<WlSurfaceResource>(reader.ReadObjectId());
        var fence = VirtualGpuSyncFile.GetGuestReleaseFence(reader.ReadFd());
        reader.EnsureExhausted();
        if (surface.PendingHwcRetirement != null || fence == null)
            throw new WaylandProtocolException(ObjectId, 0, "A new pending Podish guest release fence is required.");
        surface.PendingHwcRetirement = fence;
    }
}
