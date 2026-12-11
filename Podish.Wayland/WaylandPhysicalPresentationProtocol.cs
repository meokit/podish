namespace Podish.Wayland;

// wp_presentation v1. Host timestamps are translated to the guest monotonic
// domain used by CLOCK_MONOTONIC and sync_file. No guessed refresh interval or MSC is emitted.
internal sealed class PhysicalPresentationResource(WaylandClient client, uint objectId, uint version)
    : WaylandResource(client, objectId, version, Interface)
{
    internal const string Interface = "wp_presentation";
    public override IReadOnlyList<WaylandMessageMetadata> Requests { get; } =
    [
        new(Interface, "destroy", 0, 1, []),
        new(Interface, "feedback", 1, 1,
        [
            new("surface", WaylandArgKind.Object, "wl_surface"),
            new("callback", WaylandArgKind.NewId, "wp_presentation_feedback")
        ])
    ];

    internal ValueTask AdvertiseClockAsync() => Client.SendEventAsync(ObjectId, 0, w => w.WriteUInt(1));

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
        uint id = reader.ReadNewId();
        reader.EnsureExhausted();
        surface.PendingPresentationFeedback.Add(Client.Register(new PhysicalPresentationFeedbackResource(Client, id)));
    }
}

internal sealed class PhysicalPresentationFeedbackResource(WaylandClient client, uint id)
    : WaylandResource(client, id, 1, "wp_presentation_feedback")
{
    public override IReadOnlyList<WaylandMessageMetadata> Requests => [];
    public override ValueTask DispatchAsync(WaylandIncomingMessage message) =>
        throw new WaylandProtocolException(ObjectId, 0, "Presentation feedback has no client requests.");

    internal async ValueTask CompleteAsync(ulong timestampNs)
    {
        if (Destroyed || Client.IsDisconnecting)
            return;
        if (timestampNs == 0)
            await Client.SendEventAsync(ObjectId, 2, _ => { });
        else
        {
            ulong seconds = timestampNs / 1_000_000_000UL;
            await Client.SendEventAsync(ObjectId, 1, writer =>
            {
                writer.WriteUInt((uint)(seconds >> 32));
                writer.WriteUInt((uint)seconds);
                writer.WriteUInt((uint)(timestampNs % 1_000_000_000UL));
                writer.WriteUInt(0); // variable/unknown refresh interval
                writer.WriteUInt(0); // hardware refresh sequence unavailable
                writer.WriteUInt(0);
                writer.WriteUInt(0); // do not claim VSYNC, HW_CLOCK or ZERO_COPY
            });
        }
        Destroy();
        await Client.DeleteIdAsync(ObjectId);
    }
}
