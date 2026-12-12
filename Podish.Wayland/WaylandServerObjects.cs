using Microsoft.Extensions.Logging;
using Podish.Core.Graphics;

namespace Podish.Wayland;

public sealed record WaylandRect(int X, int Y, int Width, int Height);

internal sealed class WlDisplayResource : WaylandResource
{
    public WlDisplayResource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, WlDisplayProtocol.InterfaceName)
    {
    }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlDisplayProtocol.Requests;

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
            {
                var request = WlDisplayProtocol.DecodeSync(message.Body, message.Fds);
                var callback = Client.Register(new WlCallbackResource(Client, request.Callback, 1));
                await callback.SendDoneAndDisposeAsync(Client.NextSerial());
                break;
            }
            case 1:
            {
                var request = WlDisplayProtocol.DecodeGetRegistry(message.Body, message.Fds);
                var registry = Client.Register(new WlRegistryResource(Client, request.Registry, 1));
                await registry.AdvertiseGlobalsAsync();
                break;
            }
            default:
                throw new WaylandProtocolException(ObjectId, 0, $"Unsupported wl_display opcode {message.Header.Opcode}.");
        }

        return;
    }
}

internal sealed class WlRegistryResource : WaylandResource
{
    public WlRegistryResource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, WlRegistryProtocol.InterfaceName)
    {
    }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlRegistryProtocol.Requests;

    public async ValueTask AdvertiseGlobalsAsync()
    {
        foreach (WaylandGlobal global in Client.Server.Globals.Globals)
            await WlRegistryEventWriter.GlobalAsync(Client, ObjectId, global.Name, global.Interface, global.Version);
    }

    public override ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        var request = WlRegistryProtocol.DecodeBind(message.Body, message.Fds);
        WaylandGlobal global = Client.Server.Globals.Require(request.Name);
        if (!string.Equals(global.Interface, request.Interface, StringComparison.Ordinal))
            throw new WaylandProtocolException(ObjectId, 0,
                $"Global {request.Name} is {global.Interface}, not {request.Interface}.");
        if (request.Version == 0 || request.Version > global.Version)
            throw new WaylandProtocolException(ObjectId, 0,
                $"Requested version {request.Version} is invalid for global {global.Interface}@{global.Version}.");

        WaylandResource resource = global.Bind(Client, request.Id, request.Version);
        if (resource is PhysicalPresentationResource presentation)
            return presentation.AdvertiseClockAsync();
        if (resource is WlShmResource shm)
            return shm.AdvertiseFormatsAsync();
        if (resource is LinuxDmabufResource dmabuf)
            return dmabuf.AdvertiseAsync();
        if (resource is WlSeatResource seat)
            return seat.AdvertiseCapabilitiesAsync();
        if (resource is WlOutputResource output)
            return AdvertiseOutputAsync(output);
        if (resource is XdgWmBaseResource wmBase)
            return wmBase.PingAsync();
        if (resource is ForeignToplevelManagerResource toplevelManager)
            return toplevelManager.AdvertiseAsync();
        return ValueTask.CompletedTask;
    }

    private async ValueTask AdvertiseOutputAsync(WlOutputResource output)
    {
        await output.AdvertiseAsync();
        foreach (ForeignToplevelHandleResource handle in Client.Objects.All.OfType<ForeignToplevelHandleResource>().ToArray())
            await handle.SyncAsync();
    }
}

internal sealed class WlCallbackResource : WaylandResource
{
    public WlCallbackResource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, WlCallbackProtocol.InterfaceName)
    {
    }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlCallbackProtocol.Requests;

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        throw new WaylandProtocolException(ObjectId, 0, "wl_callback has no requests.");
    }

    public async ValueTask SendDoneAndDisposeAsync(uint callbackData)
    {
        await WlCallbackEventWriter.DoneAsync(Client, ObjectId, callbackData);
        Destroy();
        await Client.DeleteIdAsync(ObjectId);
    }
}

internal sealed class WlCompositorResource : WaylandResource
{
    public WlCompositorResource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, WlCompositorProtocol.InterfaceName)
    {
    }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlCompositorProtocol.Requests;

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
            {
                var request = WlCompositorProtocol.DecodeCreateSurface(message.Body, message.Fds);
                Client.Register(new WlSurfaceResource(Client, request.Id, Math.Min(Version, WlSurfaceProtocol.Version)));
                break;
            }
            case 1:
            {
                var request = WlCompositorProtocol.DecodeCreateRegion(message.Body, message.Fds);
                Client.Register(new WlRegionResource(Client, request.Id, 1));
                break;
            }
        }

        return;
    }
}

internal sealed class WlSurfaceState
{
    private WlBufferResource? _buffer;

    public WlBufferResource? Buffer
    {
        get => _buffer;
        set
        {
            if (ReferenceEquals(_buffer, value))
                return;

            value?.File.Get();
            var previous = _buffer;
            _buffer = value;
            previous?.File.Close();
        }
    }

    public List<WaylandRect> Damages { get; } = [];
    public List<WaylandRect> BufferDamages { get; } = [];
    public List<WlCallbackResource> FrameCallbacks { get; } = [];
    public int BufferScale { get; set; } = 1;
    public WlOutputTransform Transform { get; set; }
    public WaylandViewportSource? ViewportSource { get; set; }
    public (int Width, int Height)? ViewportDestination { get; set; }
}

internal enum WlSurfaceRole
{
    None,
    Xdg,
    Cursor,
    Subsurface,
    Layer
}

internal sealed partial class WlSurfaceResource : WaylandResource
{
    private readonly WlSurfaceState _pending = new();
    private readonly WlSurfaceState _current = new();
    private readonly HashSet<uint> _enteredOutputIds = [];
    private readonly List<WlSubsurfaceResource> _childSubsurfaces = [];
    private WlSurfaceRole _role;
    private WlPointerResource? _cursorOwner;
    private int _cursorHotspotX;
    private int _cursorHotspotY;
    private WlSubsurfaceResource? _subsurfaceRole;
    private bool _pendingAttachment;
    internal LinuxSurfaceSyncResource? ExplicitSync { get; set; }
    internal LinuxBufferReleaseResource? PendingExplicitRelease { get; set; }
    internal List<PhysicalPresentationFeedbackResource> PendingPresentationFeedback { get; } = [];
    internal VirtualGpuFence? PendingHwcRetirement { get; set; }
    private HwcRetirement? _currentHwcRetirement;
    internal HwcRetirement? CurrentHwcRetirement => _currentHwcRetirement;
    private WaylandSurfaceMapping? _mapping;

    public WlSurfaceResource(WaylandClient client, uint objectId, uint version, ulong? restoredSceneId = null)
        : base(client, objectId, version, WlSurfaceProtocol.InterfaceName)
    {
        SceneSurfaceId = restoredSceneId is { } id ? client.Server.ReserveSceneSurfaceId(id) : client.Server.AllocateSceneSurfaceId();
        client.Server.RegisterSceneSurface(this);
    }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlSurfaceProtocol.Requests;
    public ulong SceneSurfaceId { get; }
    public WlBufferResource? CurrentBuffer => _current.Buffer;
    internal int LogicalWidth => _mapping?.Width ?? 0;
    internal int LogicalHeight => _mapping?.Height ?? 0;
    internal ViewportResource? Viewport { get; set; }
    internal FractionalScaleResource? FractionalScale { get; set; }
    internal void SetViewportSource(WaylandViewportSource? source) => _pending.ViewportSource = source;
    internal void SetViewportDestination((int Width, int Height)? destination) => _pending.ViewportDestination = destination;
    public XdgSurfaceResource? XdgSurface { get; private set; }
    public LayerSurfaceResource? LayerSurface { get; private set; }
    public bool IsCursorRole => _role == WlSurfaceRole.Cursor;
    public WlSubsurfaceResource? Subsurface => _subsurfaceRole;
    public WaylandSceneLayer SceneLayer => LayerSurface?.SceneLayer ??
        XdgSurface?.Popup?.Parent?.SceneLayer ?? _subsurfaceRole?.ParentSurface.SceneLayer ??
        (XdgSurface?.Toplevel?.IsFullscreen == true ? WaylandSceneLayer.Fullscreen : WaylandSceneLayer.Window);

    public void AttachLayerSurface(LayerShellResource shell, LayerSurfaceResource layer)
    {
        if (_role != WlSurfaceRole.None || _pending.Buffer != null || _current.Buffer != null)
            throw new WaylandProtocolException(shell.ObjectId, (uint)ZwlrLayerShellV1Error.Role,
                "The layer surface already has a role or a buffer.");
        _role = WlSurfaceRole.Layer;
        LayerSurface = layer;
    }

    public void AttachXdgSurface(XdgSurfaceResource xdgSurface)
    {
        if (_role != WlSurfaceRole.None)
            throw new WaylandProtocolException(ObjectId, 0, "wl_surface already has a role.");
        _role = WlSurfaceRole.Xdg;
        XdgSurface = xdgSurface;
    }

    public async ValueTask SetCursorRoleAsync(WlPointerResource owner, int hotspotX, int hotspotY)
    {
        if (_role != WlSurfaceRole.None && _role != WlSurfaceRole.Cursor)
            throw new WaylandProtocolException(ObjectId, 0, "wl_surface already has a role.");

        if (_role == WlSurfaceRole.None)
            _role = WlSurfaceRole.Cursor;

        _cursorOwner = owner;
        _cursorHotspotX = hotspotX;
        _cursorHotspotY = hotspotY;

        if (Client.Server.FramePresenter != null)
            await Client.Server.FramePresenter.PresentSurfaceAsync(SceneSurfaceId, null);

        await owner.RefreshCursorAsync();
    }

    public async ValueTask ClearCursorRoleAsync(WlPointerResource owner)
    {
        if (_role != WlSurfaceRole.Cursor || !ReferenceEquals(_cursorOwner, owner))
            return;

        _cursorOwner = null;
        await owner.RefreshCursorAsync();
    }

    public WaylandCursorFrame? CreateCursorFrameForOwner(WlPointerResource owner)
    {
        if (_role != WlSurfaceRole.Cursor || !ReferenceEquals(_cursorOwner, owner) ||
            _current.Buffer == null || _current.Buffer.Gpu != null)
            return null;

        return new WaylandCursorFrame(SceneSurfaceId,
            _current.Buffer.ToFrame(SceneSurfaceId) with { Mapping = _mapping }, _cursorHotspotX, _cursorHotspotY);
    }

    public void AttachSubsurface(WlSubsurfaceResource subsurface)
    {
        if (_role != WlSurfaceRole.None)
            throw new WaylandProtocolException(ObjectId, (uint)WlSubcompositorError.BadSurface,
                "wl_surface already has a role.");

        _role = WlSurfaceRole.Subsurface;
        _subsurfaceRole = subsurface;
        subsurface.ParentSurface.AddChildSubsurface(subsurface);
    }

    public void ClearSubsurfaceAssociation(WlSubsurfaceResource subsurface)
    {
        if (ReferenceEquals(_subsurfaceRole, subsurface))
            _subsurfaceRole = null;
    }

    public void AddChildSubsurface(WlSubsurfaceResource subsurface)
    {
        if (!_childSubsurfaces.Contains(subsurface))
            _childSubsurfaces.Add(subsurface);
    }

    public void RemoveChildSubsurface(WlSubsurfaceResource subsurface)
    {
        _childSubsurfaces.Remove(subsurface);
    }

    public void UpdateChildSubsurfacePlacements()
    {
        foreach (WlSubsurfaceResource subsurface in _childSubsurfaces.ToArray())
            subsurface.UpdatePlacementRecursive();
        foreach (XdgPopupResource popup in Client.Server.GetChildPopups(this))
            popup.UpdatePlacement();
    }

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
                if (PendingExplicitRelease is { } release)
                    await release.CompleteAsync();
                Destroy();
                break;
            case 1:
            {
                var request = WlSurfaceProtocol.DecodeAttach(message.Body, message.Fds);
                _pending.Buffer = request.Buffer == 0 ? null : Client.Objects.Require<WlBufferResource>(request.Buffer);
                _pendingAttachment = true;
                break;
            }
            case 2:
            {
                var request = WlSurfaceProtocol.DecodeDamage(message.Body, message.Fds);
                _pending.Damages.Add(new WaylandRect(request.X, request.Y, request.Width, request.Height));
                break;
            }
            case 3:
            {
                var request = WlSurfaceProtocol.DecodeFrame(message.Body, message.Fds);
                _pending.FrameCallbacks.Add(Client.Register(new WlCallbackResource(Client, request.Callback, 1)));
                break;
            }
            case 4:
            case 5:
            {
                var reader = new WaylandWireReader(message.Body, message.Fds);
                uint regionId = reader.ReadObjectId();
                if (regionId != 0)
                    Client.Objects.Require<WlRegionResource>(regionId);
                reader.EnsureExhausted();
                break;
            }
            case 6:
                await CommitAsync();
                break;
            case 7:
            {
                var request = WlSurfaceProtocol.DecodeSetBufferTransform(message.Body, message.Fds);
                if ((uint)request.Transform > 7)
                    throw new WaylandProtocolException(ObjectId, (uint)WlSurfaceError.InvalidTransform, "Invalid buffer transform.");
                _pending.Transform = (WlOutputTransform)request.Transform;
                break;
            }
            case 8:
            {
                int scale = WlSurfaceProtocol.DecodeSetBufferScale(message.Body, message.Fds).Scale;
                if (scale <= 0)
                    throw new WaylandProtocolException(ObjectId, (uint)WlSurfaceError.InvalidScale, "Buffer scale must be positive.");
                _pending.BufferScale = scale;
                break;
            }
            case 9:
            {
                var request = WlSurfaceProtocol.DecodeDamageBuffer(message.Body, message.Fds);
                _pending.BufferDamages.Add(new WaylandRect(request.X, request.Y, request.Width, request.Height));
                break;
            }
            default:
                throw new WaylandProtocolException(ObjectId, 0, $"Unsupported wl_surface opcode {message.Header.Opcode}.");
        }
    }

    private async ValueTask CommitAsync()
    {
        var attachedBuffer = _pendingAttachment ? _pending.Buffer : null;
        if (_pending.Buffer is { IsLostGpu: true } lostBuffer)
        {
            // No host import or GPU work survives restore. Discard this
            // attachment without disconnecting the client or reporting a
            // presentation; the buffer is immediately safe for the client.
            ExplicitSync?.DiscardAcquire();
            bool lostAttachment = _pendingAttachment;
            _pendingAttachment = false;
            _pending.Buffer = _current.Buffer;
            _pending.Damages.Clear();
            _pending.BufferDamages.Clear();
            XdgSurface?.CommitWindowGeometry();
            if (lostAttachment) await lostBuffer.SendReleaseAsync();
            if (PendingExplicitRelease is { } lostRelease)
            {
                PendingExplicitRelease = null;
                await lostRelease.CompleteAsync();
            }
            foreach (var item in PendingPresentationFeedback.ToArray())
                await item.CompleteAsync(0);
            PendingPresentationFeedback.Clear();
            PendingHwcRetirement?.Fail();
            PendingHwcRetirement = null;
            var lostCallbacks = _pending.FrameCallbacks.ToArray();
            _pending.FrameCallbacks.Clear();
            Client.Server.EnqueueFrameCallbacks(lostCallbacks);
            return;
        }
        var epochs = (attachedBuffer?.Gpu as LinearPrimeScanoutBuffer)?.Epochs;
        ulong? published = epochs?.SnapshotForAcquire(ExplicitSync?.Acquire);
        if (attachedBuffer is { RequiresAcquireFence: true, Destroyed: true })
            throw new WaylandProtocolException(ObjectId, 0, "The attached PRIME buffer was destroyed before commit.");
        var release = PendingExplicitRelease;
        if (ExplicitSync is { } sync)
            await sync.WaitForAcquireAsync(attachedBuffer, attachedBuffer?.RequiresAcquireFence == true);
        else if (attachedBuffer?.RequiresAcquireFence == true || (release != null && attachedBuffer == null))
            throw new WaylandProtocolException(ObjectId, 0, "This commit requires a synchronized buffer attachment.");
        PendingExplicitRelease = null;
        PhysicalPresentationFeedbackResource[] feedback = [.. PendingPresentationFeedback];
        PendingPresentationFeedback.Clear();

        if (XdgSurface != null && _pending.Buffer != null && !XdgSurface.IsConfigured)
            throw new WaylandProtocolException(ObjectId, 0, "xdg_surface must ack_configure before first buffer commit.");

        WaylandSurfaceMapping? mapping = _pending.Buffer == null ? null :
            WaylandBufferMapping.Resolve(ObjectId, Viewport?.ObjectId, _pending);
        bool mappingChanged = mapping != _mapping;

        XdgSurface?.CommitWindowGeometry();
        XdgPopupResource? popup = XdgSurface?.Popup;
        if (popup != null)
            await popup.BeforeSurfaceCommitAsync();
        if (LayerSurface is { } layer)
            await layer.BeforeSurfaceCommitAsync(_pending.Buffer != null);

        bool wasMapped = _current.Buffer != null;
        bool attached = _pendingAttachment;
        var oldRetirement = attached ? _currentHwcRetirement : null;
        if (attached)
            _currentHwcRetirement = null;
        var retireFence = PendingHwcRetirement;
        PendingHwcRetirement = null;
        bool presentedGpuAttachment = false;
        _pendingAttachment = false;
        _current.Buffer = _pending.Buffer;
        _mapping = mapping;
        if (!wasMapped && _current.Buffer != null && XdgSurface?.Toplevel is { Destroyed: false } mappingToplevel)
            mappingToplevel.SyncSceneDecoration();
        _current.Damages.Clear();
        _current.Damages.AddRange(_pending.Damages);
        _pending.Damages.Clear();
        _current.BufferDamages.Clear();
        _current.BufferDamages.AddRange(_pending.BufferDamages);
        _pending.BufferDamages.Clear();

        if (_role == WlSurfaceRole.Cursor)
        {
            if (_cursorOwner != null)
                await _cursorOwner.RefreshCursorAsync();
        }
        else if (Client.Server.FramePresenter != null && (wasMapped || _current.Buffer != null) &&
                 (XdgSurface?.Toplevel is not { Destroyed: true }) &&
                 (popup == null || popup.CanPresent) &&
                 (LayerSurface == null || !LayerSurface.Destroyed))
        {
            if (_current.Buffer is { Gpu: not null } gpuBuffer)
            {
                if (Client.Server.FramePresenter is IWaylandGpuFramePresenter presenter)
                {
                    var canvasMapping = _mapping is { } m
                        ? m with
                        {
                            Width = Math.Max(1, Client.ToCanvasWidth(m.Width)),
                            Height = Math.Max(1, Client.ToCanvasHeight(m.Height))
                        }
                        : (WaylandSurfaceMapping?)null;
                    if (attached)
                    {
                        SharedGpuEpochs.ConsumerLease? reader = null;
                        if (epochs != null && (published == null || !epochs.TryRead(published.Value, out reader)))
                            throw new WaylandProtocolException(ObjectId, 0, "PRIME publication is no longer readable.");
                        try
                        {
                            var frame = gpuBuffer.ToGpuFrame() with { Mapping = canvasMapping, Consumer = reader };
                            frame = frame with { PhysicalPresent = TakePhysicalPresentReceipt(frame.LeaseToken) };
                            TrackRelease(frame.LeaseToken);
                            await presenter.PresentGpuSurfaceAsync(SceneSurfaceId, frame);
                            presentedGpuAttachment = true;
                        }
                        finally { reader?.Release(); }
                    }
                    else if (mappingChanged && canvasMapping is { } newMapping)
                        presenter.UpdateGpuSurfaceMapping(SceneSurfaceId, newMapping);
                }
            }
            else
            {
                var canvasMapping = _mapping is { } m
                    ? m with
                    {
                        Width = Math.Max(1, Client.ToCanvasWidth(m.Width)),
                        Height = Math.Max(1, Client.ToCanvasHeight(m.Height))
                    }
                    : (WaylandSurfaceMapping?)null;
                WaylandRect? damageBounds = ComputeBufferDamageBounds();
                WaylandShmFrame? frame = _current.Buffer == null ? null :
                    _current.Buffer.ToFrame(SceneSurfaceId, ExplicitSync != null || release != null) with
                    { Mapping = canvasMapping, DamageBounds = damageBounds };
                if (frame is { } used)
                {
                    if (attached)
                        frame = used with { PhysicalPresent = TakePhysicalPresentReceipt(used.LeaseToken) };
                    TrackRelease(used.LeaseToken);
                }
                await Client.Server.FramePresenter.PresentSurfaceAsync(SceneSurfaceId, frame);
            }
        }

        if (attached && !presentedGpuAttachment && _current.Buffer is { Gpu: not null } unusedGpuBuffer)
            await unusedGpuBuffer.ReleaseIfNotInUseAsync();

        if (XdgSurface?.Toplevel is { } toplevel)
        {
            if (_current.Buffer != null)
                await toplevel.MaybeSendPostCommitConfigureAsync(LogicalWidth, LogicalHeight);
            else if (wasMapped)
                toplevel.ClearActivationOnUnmap();
            if (wasMapped != (_current.Buffer != null))
                await Client.Server.UpdateForeignToplevelAsync(toplevel);
        }

        if (_current.Buffer == null && wasMapped)
        {
            await Client.Server.DismissChildPopupsAsync(this);
            if (XdgSurface?.Toplevel != null)
                await Client.Server.Focus.HandleSurfaceDestroyedAsync(SceneSurfaceId);
        }
        if (LayerSurface is { Destroyed: false } committedLayer)
            await committedLayer.AfterSurfaceCommitAsync(wasMapped);
        if (popup != null)
            await popup.AfterSurfaceCommitAsync(wasMapped);

        _subsurfaceRole?.UpdatePlacementRecursive();
        UpdateChildSubsurfacePlacements();
        await Client.Server.ReconfigureChildPopupsAsync(this);

        await SyncOutputPresenceAsync(_role != WlSurfaceRole.Cursor && _current.Buffer != null);

        List<WlCallbackResource> callbacks = [.. _pending.FrameCallbacks];
        _pending.FrameCallbacks.Clear();
        Client.Server.EnqueueFrameCallbacks(callbacks);

        if (release != null)
            await release.CompleteAsync();
        // A feedback request on an unmapped/unchanged/unsupported attachment
        // must terminate without inventing a physical refresh.
        foreach (var item in feedback)
            await item.CompleteAsync(0);
        oldRetirement?.Replacement(0);
        // No renderer lease was assigned to this requested retire fence.
        // Its target was never sampled. Safe reuse, no actual present time.
        retireFence?.SignalDiscardedRetirement();

        PhysicalPresentReceipt? TakePhysicalPresentReceipt(ulong leaseToken)
        {
            var receipt = Client.Server.CreatePhysicalPresentReceipt(feedback, oldRetirement);
            if (receipt != null)
            {
                feedback = [];
                oldRetirement = null;
                if (retireFence != null)
                {
                    _currentHwcRetirement = new HwcRetirement(retireFence);
                    Client.Server.TrackHwcRetirement(leaseToken, _currentHwcRetirement);
                    retireFence = null;
                }
            }
            return receipt;
        }

        void TrackRelease(ulong leaseToken)
        {
            if (release == null)
                return;
            Client.Server.TrackExplicitBufferRelease(leaseToken, release);
            release = null;
        }
    }

    private WaylandRect? ComputeBufferDamageBounds()
    {
        if (_current.Buffer is not { } buf || buf.Width <= 0 || buf.Height <= 0)
            return null;
        if (_current.Transform != WlOutputTransform.Normal || _current.ViewportSource != null)
            return null;
        if (_current.Damages.Count == 0 && _current.BufferDamages.Count == 0)
            return null;

        int minX = buf.Width, minY = buf.Height, maxX = 0, maxY = 0;
        int scale = Math.Max(1, _current.BufferScale);
        foreach (WaylandRect r in _current.Damages)
        {
            if (r.Width <= 0 || r.Height <= 0) continue;
            long x0 = Math.Clamp((long)r.X * scale, 0, buf.Width);
            long y0 = Math.Clamp((long)r.Y * scale, 0, buf.Height);
            long x1 = Math.Clamp(((long)r.X + r.Width) * scale, 0, buf.Width);
            long y1 = Math.Clamp(((long)r.Y + r.Height) * scale, 0, buf.Height);
            if (x1 > x0 && y1 > y0)
            {
                if (x0 < minX) minX = (int)x0;
                if (y0 < minY) minY = (int)y0;
                if (x1 > maxX) maxX = (int)x1;
                if (y1 > maxY) maxY = (int)y1;
            }
        }
        foreach (WaylandRect r in _current.BufferDamages)
        {
            if (r.Width <= 0 || r.Height <= 0) continue;
            long x0 = Math.Clamp((long)r.X, 0, buf.Width);
            long y0 = Math.Clamp((long)r.Y, 0, buf.Height);
            long x1 = Math.Clamp((long)r.X + r.Width, 0, buf.Width);
            long y1 = Math.Clamp((long)r.Y + r.Height, 0, buf.Height);
            if (x1 > x0 && y1 > y0)
            {
                if (x0 < minX) minX = (int)x0;
                if (y0 < minY) minY = (int)y0;
                if (x1 > maxX) maxX = (int)x1;
                if (y1 > maxY) maxY = (int)y1;
            }
        }
        if (maxX <= minX || maxY <= minY)
            return null;
        return new WaylandRect(minX, minY, maxX - minX, maxY - minY);
    }

    private async ValueTask SyncOutputPresenceAsync(bool entered)
    {
        List<WlOutputResource> outputs = Client.Objects.All.OfType<WlOutputResource>().ToList();
        if (entered)
        {
            foreach (WlOutputResource output in outputs)
            {
                if (_enteredOutputIds.Add(output.ObjectId))
                    await WlSurfaceEventWriter.EnterAsync(Client, ObjectId, output.ObjectId);
            }

            return;
        }

        foreach (uint outputId in _enteredOutputIds.ToArray())
        {
            await WlSurfaceEventWriter.LeaveAsync(Client, ObjectId, outputId);
            _enteredOutputIds.Remove(outputId);
        }
    }

    public override void Destroy()
    {
        if (Destroyed)
            return;
        Client.Server.DismissChildPopupsAsync(this).AsTask().GetAwaiter().GetResult();
        if (LayerSurface is { Destroyed: false } layer)
            layer.Destroy();
        if (XdgSurface?.Toplevel is { } toplevel)
            Client.Server.CloseForeignToplevelAsync(toplevel).AsTask().GetAwaiter().GetResult();
        foreach (WlSubsurfaceResource childSubsurface in _childSubsurfaces.ToArray())
            childSubsurface.UpdatePlacementRecursive();
        if (_enteredOutputIds.Count > 0)
            SyncOutputPresenceAsync(false).AsTask().GetAwaiter().GetResult();
        if (_role == WlSurfaceRole.Cursor && _cursorOwner != null)
            _cursorOwner.RefreshCursorAsync().AsTask().GetAwaiter().GetResult();
        else if (Client.Server.FramePresenter != null)
            Client.Server.FramePresenter.PresentSurfaceAsync(SceneSurfaceId, null).AsTask().GetAwaiter().GetResult();
        Client.Server.Focus.HandleSurfaceDestroyedAsync(SceneSurfaceId).AsTask().GetAwaiter().GetResult();
        Client.Server.UnregisterSceneSurface(this);
        ReleaseBuffers();
        base.Destroy();
    }

    internal void ReleaseBuffers()
    {
        _pending.Buffer = null;
        _current.Buffer = null;
        PendingExplicitRelease?.Destroy();
        PendingExplicitRelease = null;
        foreach (var feedback in PendingPresentationFeedback)
        {
            if (Client.IsDisconnecting)
                feedback.Destroy();
            else
                feedback.CompleteAsync(0).AsTask().GetAwaiter().GetResult();
        }
        PendingPresentationFeedback.Clear();
        PendingHwcRetirement?.SignalDiscardedRetirement();
        PendingHwcRetirement = null;
        _currentHwcRetirement?.Replacement(0);
        _currentHwcRetirement = null;
    }
}

internal sealed class WlRegionResource : WaylandResource
{
    public WlRegionResource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, WlRegionProtocol.InterfaceName)
    {
    }

    public List<WaylandRect> Added { get; } = [];
    public List<WaylandRect> Subtracted { get; } = [];

    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlRegionProtocol.Requests;

    public override ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
                Destroy();
                break;
            case 1:
            case 2:
            {
                var reader = new WaylandWireReader(message.Body, message.Fds);
                var rect = new WaylandRect(reader.ReadInt(), reader.ReadInt(), reader.ReadInt(), reader.ReadInt());
                reader.EnsureExhausted();
                if (message.Header.Opcode == 1)
                    Added.Add(rect);
                else
                    Subtracted.Add(rect);
                break;
            }
            default:
                throw new WaylandProtocolException(ObjectId, 0, $"Unsupported wl_region opcode {message.Header.Opcode}.");
        }

        return ValueTask.CompletedTask;
    }
}

internal sealed class WlSubcompositorResource : WaylandResource
{
    public WlSubcompositorResource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, WlSubcompositorProtocol.InterfaceName)
    {
    }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlSubcompositorProtocol.Requests;

    public override ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
                Destroy();
                break;
            case 1:
            {
                var request = WlSubcompositorProtocol.DecodeGetSubsurface(message.Body, message.Fds);
                WlSurfaceResource surface = Client.Objects.Require<WlSurfaceResource>(request.Surface);
                WlSurfaceResource parent = Client.Objects.Require<WlSurfaceResource>(request.Parent);
                for (WlSurfaceResource? ancestor = parent; ancestor != null; ancestor = ancestor.Subsurface?.ParentSurface)
                {
                    if (ReferenceEquals(surface, ancestor))
                        throw new WaylandProtocolException(ObjectId, (uint)WlSubcompositorError.BadParent,
                            "wl_subsurface parent cannot be the surface itself or its descendant.");
                }

                var subsurface = Client.Register(new WlSubsurfaceResource(Client, request.Id, 1, surface, parent));
                surface.AttachSubsurface(subsurface);
                subsurface.UpdatePlacementRecursive();
                break;
            }
            default:
                throw new WaylandProtocolException(ObjectId, 0,
                    $"Unsupported wl_subcompositor opcode {message.Header.Opcode}.");
        }

        return ValueTask.CompletedTask;
    }
}

internal sealed class WlSubsurfaceResource : WaylandResource
{
    private int _positionX;
    private int _positionY;
    private bool _sync = true;

    public WlSubsurfaceResource(WaylandClient client, uint objectId, uint version, WlSurfaceResource surface,
        WlSurfaceResource parentSurface)
        : base(client, objectId, version, WlSubsurfaceProtocol.InterfaceName)
    {
        Surface = surface;
        ParentSurface = parentSurface;
    }

    public WlSurfaceResource Surface { get; }
    public WlSurfaceResource ParentSurface { get; }
    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlSubsurfaceProtocol.Requests;

    public override ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
                Destroy();
                break;
            case 1:
            {
                var request = WlSubsurfaceProtocol.DecodeSetPosition(message.Body, message.Fds);
                _positionX = request.X;
                _positionY = request.Y;
                UpdatePlacementRecursive();
                break;
            }
            case 2:
            {
                WlSurfaceResource sibling = Client.Objects.Require<WlSurfaceResource>(
                    WlSubsurfaceProtocol.DecodePlaceAbove(message.Body, message.Fds).Sibling);
                ValidateSiblingRelationship(sibling);
                UpdatePlacementRecursive();
                break;
            }
            case 3:
            {
                WlSurfaceResource sibling = Client.Objects.Require<WlSurfaceResource>(
                    WlSubsurfaceProtocol.DecodePlaceBelow(message.Body, message.Fds).Sibling);
                ValidateSiblingRelationship(sibling);
                break;
            }
            case 4:
                _sync = true;
                break;
            case 5:
                _sync = false;
                break;
            default:
                throw new WaylandProtocolException(ObjectId, 0, $"Unsupported wl_subsurface opcode {message.Header.Opcode}.");
        }

        return ValueTask.CompletedTask;
    }

    public void UpdatePlacementRecursive()
    {
        if (Client.Server.FramePresenter is not IWaylandDesktopSceneController sceneController ||
            Client.Server.FramePresenter is not IWaylandSceneView sceneView ||
            !sceneView.TryGetSurfaceBounds(ParentSurface.SceneSurfaceId, out WaylandSurfaceBounds parentBounds))
            return;

        int width = Surface.LogicalWidth;
        int height = Surface.LogicalHeight;
        if (sceneView.TryGetSurfaceBounds(Surface.SceneSurfaceId, out WaylandSurfaceBounds currentBounds))
        {
            width = currentBounds.Width;
            height = currentBounds.Height;
        }

        if (width <= 0 || height <= 0)
            return;

        sceneController.SetSurfaceBounds(
            Surface.SceneSurfaceId,
            new WaylandSurfaceBounds(
                parentBounds.X + Client.ToCanvasWidth(_positionX),
                parentBounds.Y + Client.ToCanvasHeight(_positionY),
                width,
                height));
        sceneController.SetSurfaceLayer(Surface.SceneSurfaceId, ParentSurface.SceneLayer);

        if (!_sync)
            sceneController.RaiseSurface(Surface.SceneSurfaceId);

        Surface.UpdateChildSubsurfacePlacements();
    }

    public override void Destroy()
    {
        if (Destroyed)
            return;

        ParentSurface.RemoveChildSubsurface(this);
        Surface.ClearSubsurfaceAssociation(this);
        if (!Surface.Destroyed)
        {
            if (Client.Server.FramePresenter != null)
                Client.Server.FramePresenter.PresentSurfaceAsync(Surface.SceneSurfaceId, null).AsTask().GetAwaiter().GetResult();
            Surface.UpdateChildSubsurfacePlacements();
        }

        base.Destroy();
    }

    private void ValidateSiblingRelationship(WlSurfaceResource sibling)
    {
        if (ReferenceEquals(sibling, ParentSurface))
            return;

        if (!ReferenceEquals(sibling.Subsurface?.ParentSurface, ParentSurface))
        {
            throw new WaylandProtocolException(ObjectId, (uint)WlSubsurfaceError.BadSurface,
                "wl_subsurface sibling must be the parent or another child of the same parent.");
        }
    }
}

internal sealed class WlShmResource : WaylandResource
{
    public WlShmResource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, WlShmProtocol.InterfaceName)
    {
    }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlShmProtocol.Requests;

    public async ValueTask AdvertiseFormatsAsync()
    {
        await WlShmEventWriter.FormatAsync(Client, ObjectId, WlShmFormat.Argb8888);
        await WlShmEventWriter.FormatAsync(Client, ObjectId, WlShmFormat.Xrgb8888);
    }

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        var request = WlShmProtocol.DecodeCreatePool(message.Body, message.Fds);
        if (request.Size <= 0)
            throw new WaylandProtocolException(ObjectId, 0, "wl_shm_pool size must be positive.");

        Client.Server.Logger?.LogDebugDeferred(
            "Wayland shm create_pool poolObjectId={PoolObjectId} size={Size} fd={Fd}",
            $"{request.Id}{request.Size}{WaylandShmDebug.DescribeLinuxFile(request.Fd)}");

        Client.Register(new WlShmPoolResource(Client, request.Id, 1, request.Fd, request.Size));
    }
}

internal sealed class WlDataOfferResource : WaylandResource
{
    private WlDataSourceResource? _source;

    public WlDataOfferResource(WaylandClient client, uint objectId, uint version, WlDataSourceResource source)
        : base(client, objectId, version, WlDataOfferProtocol.InterfaceName)
    {
        _source = source;
    }

    public WlDataSourceResource? Source => _source;
    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlDataOfferProtocol.Requests;

    public void Invalidate()
    {
        _source = null;
    }

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
                _ = WlDataOfferProtocol.DecodeAccept(message.Body, message.Fds);
                break;
            case 1:
            {
                var request = WlDataOfferProtocol.DecodeReceive(message.Body, message.Fds);
                if (_source == null || _source.Destroyed || !_source.MimeTypes.Contains(request.MimeType, StringComparer.Ordinal))
                {
                    request.Fd.Close();
                    break;
                }

                request.Fd.Get();
                try
                {
                    await WlDataSourceEventWriter.SendAsync(_source.Client, _source.ObjectId, request.MimeType, request.Fd);
                }
                finally
                {
                    request.Fd.Close();
                }
                break;
            }
            case 2:
            case 3:
                Destroy();
                break;
            case 4:
                _ = WlDataOfferProtocol.DecodeSetActions(message.Body, message.Fds);
                break;
            default:
                throw new WaylandProtocolException(ObjectId, 0, $"Unsupported wl_data_offer opcode {message.Header.Opcode}.");
        }

        return;
    }
}

internal sealed class WlDataSourceResource : WaylandResource
{
    public WlDataSourceResource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, WlDataSourceProtocol.InterfaceName)
    {
    }

    public List<string> MimeTypes { get; } = [];
    public WlDataDeviceManagerDndAction DndActions { get; private set; }
    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlDataSourceProtocol.Requests;

    public override ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
            {
                string mimeType = WlDataSourceProtocol.DecodeOffer(message.Body, message.Fds).MimeType;
                if (!string.IsNullOrWhiteSpace(mimeType))
                    MimeTypes.Add(mimeType);
                break;
            }
            case 1:
                Destroy();
                break;
            case 2:
                DndActions = WlDataSourceProtocol.DecodeSetActions(message.Body, message.Fds).DndActions;
                break;
            default:
                throw new WaylandProtocolException(ObjectId, 0, $"Unsupported wl_data_source opcode {message.Header.Opcode}.");
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask SendCancelledAsync()
    {
        return WlDataSourceEventWriter.CancelledAsync(Client, ObjectId);
    }

    public override void Destroy()
    {
        if (Destroyed)
            return;

        Client.Server.HandleClipboardSourceDestroyed(this);
        base.Destroy();
    }
}

internal sealed class WlDataDeviceResource : WaylandResource
{
    private uint? _selectionOfferId;

    public WlDataDeviceResource(WaylandClient client, uint objectId, uint version, WlSeatResource seat)
        : base(client, objectId, version, WlDataDeviceProtocol.InterfaceName)
    {
        Seat = seat;
    }

    public WlSeatResource Seat { get; }
    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlDataDeviceProtocol.Requests;

    public ValueTask SendInitialSelectionAsync()
    {
        return Client.Server.SendClipboardSelectionAsync(this);
    }

    public ValueTask ClearSelectionAsync() =>
        _selectionOfferId.HasValue ? SendSelectionAsync(null) : ValueTask.CompletedTask;

    public async ValueTask SendSelectionAsync(WlDataSourceResource? source)
    {
        DestroySelectionOffer();
        if (source == null || source.Destroyed || source.MimeTypes.Count == 0)
        {
            await WlDataDeviceEventWriter.SelectionAsync(Client, ObjectId, 0);
            return;
        }

        uint offerId = Client.AllocateServerObjectId();
        _selectionOfferId = offerId;
        var offer = Client.Register(new WlDataOfferResource(Client, offerId, 3, source));
        await WlDataDeviceEventWriter.DataOfferAsync(Client, ObjectId, offerId);
        foreach (string mimeType in source.MimeTypes.Distinct(StringComparer.Ordinal))
            await WlDataOfferEventWriter.OfferAsync(Client, offer.ObjectId, mimeType);
        await WlDataDeviceEventWriter.SelectionAsync(Client, ObjectId, offerId);
    }

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
            {
                var request = WlDataDeviceProtocol.DecodeStartDrag(message.Body, message.Fds);
                if (request.Source != 0)
                    Client.Objects.Require<WlDataSourceResource>(request.Source);
                Client.Objects.Require<WlSurfaceResource>(request.Origin);
                if (request.Icon != 0)
                    Client.Objects.Require<WlSurfaceResource>(request.Icon);
                break;
            }
            case 1:
            {
                var request = WlDataDeviceProtocol.DecodeSetSelection(message.Body, message.Fds);
                WlDataSourceResource? source = request.Source == 0
                    ? null
                    : Client.Objects.Require<WlDataSourceResource>(request.Source);
                await Client.Server.SetClipboardSelectionAsync(source);
                return;
            }
            case 2:
                Destroy();
                break;
            default:
                throw new WaylandProtocolException(ObjectId, 0, $"Unsupported wl_data_device opcode {message.Header.Opcode}.");
        }

        return;
    }

    public override void Destroy()
    {
        if (Destroyed)
            return;

        DestroySelectionOffer();
        base.Destroy();
    }

    private void DestroySelectionOffer()
    {
        if (_selectionOfferId is not uint offerId)
            return;

        _selectionOfferId = null;
        if (Client.Objects.TryGet(offerId, out WaylandResource? resource) && resource is WlDataOfferResource offer)
            offer.Invalidate();
    }
}

internal sealed class WlDataDeviceManagerResource : WaylandResource
{
    public WlDataDeviceManagerResource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, WlDataDeviceManagerProtocol.InterfaceName)
    {
    }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlDataDeviceManagerProtocol.Requests;

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
            {
                var request = WlDataDeviceManagerProtocol.DecodeCreateDataSource(message.Body, message.Fds);
                Client.Register(new WlDataSourceResource(Client, request.Id, 3));
                break;
            }
            case 1:
            {
                var request = WlDataDeviceManagerProtocol.DecodeGetDataDevice(message.Body, message.Fds);
                WlSeatResource seat = Client.Objects.Require<WlSeatResource>(request.Seat);
                var dataDevice = Client.Register(new WlDataDeviceResource(Client, request.Id, 3, seat));
                dataDevice.SendInitialSelectionAsync().AsTask().GetAwaiter().GetResult();
                break;
            }
            default:
                throw new WaylandProtocolException(ObjectId, 0,
                    $"Unsupported wl_data_device_manager opcode {message.Header.Opcode}.");
        }

        await ValueTask.CompletedTask;
    }
}

internal sealed class ZwpPrimarySelectionOfferV1Resource : WaylandResource
{
    private ZwpPrimarySelectionSourceV1Resource? _source;

    public ZwpPrimarySelectionOfferV1Resource(
        WaylandClient client,
        uint objectId,
        uint version,
        ZwpPrimarySelectionSourceV1Resource source)
        : base(client, objectId, version, ZwpPrimarySelectionOfferV1Protocol.InterfaceName)
    {
        _source = source;
    }

    public ZwpPrimarySelectionSourceV1Resource? Source => _source;
    public override IReadOnlyList<WaylandMessageMetadata> Requests => ZwpPrimarySelectionOfferV1Protocol.Requests;

    public void Invalidate()
    {
        _source = null;
    }

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
            {
                var request = ZwpPrimarySelectionOfferV1Protocol.DecodeReceive(message.Body, message.Fds);
                if (_source == null || _source.Destroyed || !_source.MimeTypes.Contains(request.MimeType, StringComparer.Ordinal))
                {
                    request.Fd.Close();
                    break;
                }

                request.Fd.Get();
                try
                {
                    await ZwpPrimarySelectionSourceV1EventWriter.SendAsync(_source.Client, _source.ObjectId, request.MimeType, request.Fd);
                }
                finally
                {
                    request.Fd.Close();
                }
                break;
            }
            case 1:
                Destroy();
                break;
            default:
                throw new WaylandProtocolException(ObjectId, 0,
                    $"Unsupported zwp_primary_selection_offer_v1 opcode {message.Header.Opcode}.");
        }
    }
}

internal sealed class ZwpPrimarySelectionSourceV1Resource : WaylandResource
{
    public ZwpPrimarySelectionSourceV1Resource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, ZwpPrimarySelectionSourceV1Protocol.InterfaceName)
    {
    }

    public List<string> MimeTypes { get; } = [];
    public override IReadOnlyList<WaylandMessageMetadata> Requests => ZwpPrimarySelectionSourceV1Protocol.Requests;

    public override ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
            {
                string mimeType = ZwpPrimarySelectionSourceV1Protocol.DecodeOffer(message.Body, message.Fds).MimeType;
                if (!string.IsNullOrWhiteSpace(mimeType))
                    MimeTypes.Add(mimeType);
                break;
            }
            case 1:
                Destroy();
                break;
            default:
                throw new WaylandProtocolException(ObjectId, 0,
                    $"Unsupported zwp_primary_selection_source_v1 opcode {message.Header.Opcode}.");
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask SendCancelledAsync()
    {
        return ZwpPrimarySelectionSourceV1EventWriter.CancelledAsync(Client, ObjectId);
    }

    public override void Destroy()
    {
        if (Destroyed)
            return;

        Client.Server.HandlePrimarySelectionSourceDestroyed(this);
        base.Destroy();
    }
}

internal sealed class ZwpPrimarySelectionDeviceV1Resource : WaylandResource
{
    private uint? _selectionOfferId;

    public ZwpPrimarySelectionDeviceV1Resource(WaylandClient client, uint objectId, uint version, WlSeatResource seat)
        : base(client, objectId, version, ZwpPrimarySelectionDeviceV1Protocol.InterfaceName)
    {
        Seat = seat;
    }

    public WlSeatResource Seat { get; }
    public override IReadOnlyList<WaylandMessageMetadata> Requests => ZwpPrimarySelectionDeviceV1Protocol.Requests;

    public ValueTask SendInitialSelectionAsync()
    {
        return Client.Server.SendPrimarySelectionAsync(this);
    }

    public ValueTask ClearSelectionAsync() =>
        _selectionOfferId.HasValue ? SendSelectionAsync(null) : ValueTask.CompletedTask;

    public async ValueTask SendSelectionAsync(ZwpPrimarySelectionSourceV1Resource? source)
    {
        DestroySelectionOffer();
        if (source == null || source.Destroyed || source.MimeTypes.Count == 0)
        {
            await ZwpPrimarySelectionDeviceV1EventWriter.SelectionAsync(Client, ObjectId, 0);
            return;
        }

        uint offerId = Client.AllocateServerObjectId();
        _selectionOfferId = offerId;
        var offer = Client.Register(new ZwpPrimarySelectionOfferV1Resource(Client, offerId, 1, source));
        await ZwpPrimarySelectionDeviceV1EventWriter.DataOfferAsync(Client, ObjectId, offerId);
        foreach (string mimeType in source.MimeTypes.Distinct(StringComparer.Ordinal))
            await ZwpPrimarySelectionOfferV1EventWriter.OfferAsync(Client, offer.ObjectId, mimeType);
        await ZwpPrimarySelectionDeviceV1EventWriter.SelectionAsync(Client, ObjectId, offerId);
    }

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
            {
                var request = ZwpPrimarySelectionDeviceV1Protocol.DecodeSetSelection(message.Body, message.Fds);
                ZwpPrimarySelectionSourceV1Resource? source = request.Source == 0
                    ? null
                    : Client.Objects.Require<ZwpPrimarySelectionSourceV1Resource>(request.Source);
                await Client.Server.SetPrimarySelectionAsync(source);
                return;
            }
            case 1:
                Destroy();
                break;
            default:
                throw new WaylandProtocolException(ObjectId, 0,
                    $"Unsupported zwp_primary_selection_device_v1 opcode {message.Header.Opcode}.");
        }

        await ValueTask.CompletedTask;
    }

    public override void Destroy()
    {
        if (Destroyed)
            return;

        DestroySelectionOffer();
        base.Destroy();
    }

    private void DestroySelectionOffer()
    {
        if (_selectionOfferId is not uint offerId)
            return;

        _selectionOfferId = null;
        if (Client.Objects.TryGet(offerId, out WaylandResource? resource) && resource is ZwpPrimarySelectionOfferV1Resource offer)
            offer.Invalidate();
    }
}

internal sealed class ZwpPrimarySelectionDeviceManagerV1Resource : WaylandResource
{
    public ZwpPrimarySelectionDeviceManagerV1Resource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, ZwpPrimarySelectionDeviceManagerV1Protocol.InterfaceName)
    {
    }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => ZwpPrimarySelectionDeviceManagerV1Protocol.Requests;

    public override ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
            {
                var request = ZwpPrimarySelectionDeviceManagerV1Protocol.DecodeCreateSource(message.Body, message.Fds);
                Client.Register(new ZwpPrimarySelectionSourceV1Resource(Client, request.Id, 1));
                break;
            }
            case 1:
            {
                var request = ZwpPrimarySelectionDeviceManagerV1Protocol.DecodeGetDevice(message.Body, message.Fds);
                WlSeatResource seat = Client.Objects.Require<WlSeatResource>(request.Seat);
                var device = Client.Register(new ZwpPrimarySelectionDeviceV1Resource(Client, request.Id, 1, seat));
                device.SendInitialSelectionAsync().AsTask().GetAwaiter().GetResult();
                break;
            }
            case 2:
                Destroy();
                break;
            default:
                throw new WaylandProtocolException(ObjectId, 0,
                    $"Unsupported zwp_primary_selection_device_manager_v1 opcode {message.Header.Opcode}.");
        }

        return ValueTask.CompletedTask;
    }
}

internal sealed class ZwpTextInputManagerV3Resource : WaylandResource
{
    public ZwpTextInputManagerV3Resource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, ZwpTextInputManagerV3Protocol.InterfaceName)
    {
    }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => ZwpTextInputManagerV3Protocol.Requests;

    public override ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
                Destroy();
                break;
            case 1:
            {
                ZwpTextInputManagerV3GetTextInputRequest request = ZwpTextInputManagerV3Protocol.DecodeGetTextInput(message.Body, message.Fds);
                WlSeatResource seat = Client.Objects.Require<WlSeatResource>(request.Seat);
                Client.Register(new ZwpTextInputV3Resource(Client, request.Id, 1, seat));
                Client.Server.HandleKeyboardFocusTextInputChangedAsync().AsTask().GetAwaiter().GetResult();
                break;
            }
            default:
                throw new WaylandProtocolException(ObjectId, 0,
                    $"Unsupported zwp_text_input_manager_v3 opcode {message.Header.Opcode}.");
        }

        return ValueTask.CompletedTask;
    }
}

internal sealed class ZwpTextInputV3Resource : WaylandResource
{
    private bool? _pendingEnabled;
    private uint _commitCount;
    private string _pendingSurroundingText = string.Empty;
    private int _pendingCursor;
    private int _pendingAnchor;
    private ZwpTextInputV3ChangeCause _pendingChangeCause;
    private ZwpTextInputV3ContentHint _pendingContentHint;
    private ZwpTextInputV3ContentPurpose _pendingContentPurpose;
    private WaylandRect? _pendingCursorRectangle;

    public ZwpTextInputV3Resource(WaylandClient client, uint objectId, uint version, WlSeatResource seat)
        : base(client, objectId, version, ZwpTextInputV3Protocol.InterfaceName)
    {
        Seat = seat;
    }

    public WlSeatResource Seat { get; }
    public bool IsEnabled { get; private set; }
    public bool IsFocused => FocusedSurfaceId.HasValue;
    public bool HasActivePreedit { get; private set; }
    public uint? FocusedSurfaceId { get; private set; }
    public string SurroundingText { get; private set; } = string.Empty;
    public int Cursor { get; private set; }
    public int Anchor { get; private set; }
    public ZwpTextInputV3ChangeCause ChangeCause { get; private set; }
    public ZwpTextInputV3ContentHint ContentHint { get; private set; }
    public ZwpTextInputV3ContentPurpose ContentPurpose { get; private set; }
    public WaylandRect? CursorRectangle { get; private set; }
    public override IReadOnlyList<WaylandMessageMetadata> Requests => ZwpTextInputV3Protocol.Requests;

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        if (message.Header.Opcode == 7)
            _commitCount++;
        if (!IsFocused && message.Header.Opcode != 0)
            return;

        switch (message.Header.Opcode)
        {
            case 0:
                Destroy();
                break;
            case 1:
                ResetPendingState();
                _pendingEnabled = true;
                break;
            case 2:
                ResetPendingState();
                _pendingEnabled = false;
                break;
            case 3:
            {
                ZwpTextInputV3SetSurroundingTextRequest request = ZwpTextInputV3Protocol.DecodeSetSurroundingText(message.Body, message.Fds);
                _pendingSurroundingText = request.Text;
                _pendingCursor = request.Cursor;
                _pendingAnchor = request.Anchor;
                break;
            }
            case 4:
                _pendingChangeCause = ZwpTextInputV3Protocol.DecodeSetTextChangeCause(message.Body, message.Fds).Cause;
                break;
            case 5:
            {
                ZwpTextInputV3SetContentTypeRequest request = ZwpTextInputV3Protocol.DecodeSetContentType(message.Body, message.Fds);
                _pendingContentHint = request.Hint;
                _pendingContentPurpose = request.Purpose;
                break;
            }
            case 6:
            {
                ZwpTextInputV3SetCursorRectangleRequest request = ZwpTextInputV3Protocol.DecodeSetCursorRectangle(message.Body, message.Fds);
                _pendingCursorRectangle = new WaylandRect(request.X, request.Y, request.Width, request.Height);
                break;
            }
            case 7:
                await CommitAsync();
                break;
            default:
                throw new WaylandProtocolException(ObjectId, 0,
                    $"Unsupported zwp_text_input_v3 opcode {message.Header.Opcode}.");
        }
    }

    public async ValueTask SetFocusAsync(uint surfaceId)
    {
        if (FocusedSurfaceId == surfaceId)
            return;

        await ClearFocusAsync();
        FocusedSurfaceId = surfaceId;
        await ZwpTextInputV3EventWriter.EnterAsync(Client, ObjectId, surfaceId);
    }

    public async ValueTask ClearFocusAsync()
    {
        if (FocusedSurfaceId is not uint surfaceId)
            return;

        await ClearPreeditAsync();
        FocusedSurfaceId = null;
        ResetPendingState();
        ApplyPendingState(false);
        await ZwpTextInputV3EventWriter.LeaveAsync(Client, ObjectId, surfaceId);
    }

    public async ValueTask SendPreeditStringAsync(string text, int cursorBegin, int cursorEnd)
    {
        if (!IsEnabled)
            return;

        if (text.Length == 0)
        {
            await ClearPreeditAsync();
            return;
        }

        HasActivePreedit = true;
        await SendUpdateAsync(text, cursorBegin, cursorEnd, null);
    }

    public async ValueTask SendCommitStringAsync(string text)
    {
        if (!IsEnabled)
            return;

        HasActivePreedit = false;
        await SendUpdateAsync(null, 0, 0, text);
    }

    private async ValueTask ClearPreeditAsync()
    {
        if (!HasActivePreedit)
            return;

        HasActivePreedit = false;
        await SendUpdateAsync(null, 0, 0, null);
    }

    public override void Destroy()
    {
        if (Destroyed)
            return;

        FocusedSurfaceId = null;
        ResetPendingState();
        ApplyPendingState(false);
        HasActivePreedit = false;
        Client.Server.HandleTextInputStateChangedAsync().AsTask().GetAwaiter().GetResult();
        base.Destroy();
    }

    private async ValueTask CommitAsync()
    {
        bool enabled = _pendingEnabled ?? IsEnabled;
        bool restart = _pendingEnabled == true && IsEnabled;
        if (enabled && !IsEnabled && Client.Server.GetFocusedEnabledTextInput() != null)
            enabled = false;
        if (_pendingEnabled.HasValue)
            await ClearPreeditAsync();
        if (!enabled)
            ResetPendingState();

        ApplyPendingState(enabled);
        _pendingEnabled = null;
        _pendingChangeCause = default;
        await Client.Server.HandleTextInputStateChangedAsync(restart);
    }

    private void ResetPendingState()
    {
        _pendingEnabled = null;
        _pendingSurroundingText = string.Empty;
        _pendingCursor = 0;
        _pendingAnchor = 0;
        _pendingChangeCause = default;
        _pendingContentHint = default;
        _pendingContentPurpose = default;
        _pendingCursorRectangle = null;
    }

    private void ApplyPendingState(bool enabled)
    {
        IsEnabled = enabled;
        SurroundingText = _pendingSurroundingText;
        Cursor = _pendingCursor;
        Anchor = _pendingAnchor;
        ChangeCause = _pendingChangeCause;
        ContentHint = _pendingContentHint;
        ContentPurpose = _pendingContentPurpose;
        CursorRectangle = _pendingCursorRectangle;
    }

    private async ValueTask SendUpdateAsync(string? preeditText, int cursorBegin, int cursorEnd, string? commitText)
    {
        await ZwpTextInputV3EventWriter.PreeditStringAsync(Client, ObjectId, preeditText, cursorBegin, cursorEnd);

        if (commitText != null)
            await ZwpTextInputV3EventWriter.CommitStringAsync(Client, ObjectId, commitText);
        await ZwpTextInputV3EventWriter.DoneAsync(Client, ObjectId, _commitCount);
    }
}

internal sealed class WlShmPoolResource : WaylandResource
{
    public WlShmPoolResource(WaylandClient client, uint objectId, uint version, LinuxFile fd, int size)
        : base(client, objectId, version, WlShmPoolProtocol.InterfaceName)
    {
        Fd = fd;
        Size = size;
    }

    public LinuxFile Fd { get; }
    public int Size { get; private set; }
    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlShmPoolProtocol.Requests;

    public bool Owns(LinuxFile fd) => ReferenceEquals(Fd, fd);

    public override ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
            {
                var request = WlShmPoolProtocol.DecodeCreateBuffer(message.Body, message.Fds);
                if (request.Width <= 0 || request.Height <= 0 || request.Stride <= 0 || request.Offset < 0)
                    throw new WaylandProtocolException(ObjectId, 0, "wl_buffer parameters must be positive.");
                Client.Server.Logger?.LogDebugDeferred(
                    "Wayland shm create_buffer poolObjectId={PoolObjectId} bufferObjectId={BufferObjectId} offset={Offset} width={Width} height={Height} stride={Stride} format={Format} size={PoolSize} fd={Fd}",
                    $"{ObjectId}{request.Id}{request.Offset}{request.Width}{request.Height}{request.Stride}{request.Format}{Size}{WaylandShmDebug.DescribeLinuxFile(Fd)}");
                Client.Register(new WlBufferResource(Client, request.Id, 1, this, request.Offset, request.Width,
                    request.Height, request.Stride, request.Format));
                // wl_buffer retains the pool's backing after wl_shm_pool.destroy.
                Fd.Get();
                break;
            }
            case 1:
                Destroy();
                break;
            case 2:
            {
                var request = WlShmPoolProtocol.DecodeResize(message.Body, message.Fds);
                if (request.Size <= 0)
                    throw new WaylandProtocolException(ObjectId, 0, "wl_shm_pool size must stay positive.");
                Size = request.Size;
                break;
            }
            default:
                throw new WaylandProtocolException(ObjectId, 0, $"Unsupported wl_shm_pool opcode {message.Header.Opcode}.");
        }

        return ValueTask.CompletedTask;
    }

    public override void Destroy()
    {
        if (Destroyed)
            return;

        base.Destroy();
        Fd.Close();
    }
}

internal sealed partial class WlBufferResource : WaylandResource
{
    private readonly HashSet<ulong> _displayLeaseTokens = [];
    private bool _synchronizedShm;

    public WlBufferResource(WaylandClient client, uint objectId, uint version, WlShmPoolResource pool, int offset,
        int width, int height, int stride, WlShmFormat format)
        : base(client, objectId, version, WlBufferProtocol.InterfaceName)
    {
        File = pool.Fd;
        Offset = offset;
        Width = width;
        Height = height;
        Stride = stride;
        Format = format;
    }

    public WlBufferResource(WaylandClient client, uint objectId, LinuxFile file, DrmScanoutBuffer gpu, bool yInverted)
        : base(client, objectId, 1, WlBufferProtocol.InterfaceName)
    {
        File = file;
        Gpu = gpu;
        Width = (int)gpu.Width;
        Height = (int)gpu.Height;
        Stride = (int)gpu.Pitch;
        YInverted = yInverted;
    }

    // A restored retired DMA-BUF has no usable host import. Its protocol ID
    // remains valid until the client destroys it, including across loss recovery.
    public WlBufferResource(WaylandClient client, uint objectId, LinuxFile file,
        int width = 0, int height = 0, int stride = 0, bool releasePending = false, uint explicitReleaseId = 0)
        : base(client, objectId, 1, WlBufferProtocol.InterfaceName)
    {
        File = file;
        IsLostGpu = true;
        Width = width; Height = height; Stride = stride;
        ReleaseAfterRestore = releasePending;
        ExplicitReleaseAfterRestore = explicitReleaseId;
    }

    public LinuxFile File { get; }
    public DrmScanoutBuffer? Gpu { get; }
    internal bool IsLostGpu { get; }
    internal IEnumerable<ulong> CheckpointLeaseTokens => _displayLeaseTokens;
    internal bool ReleaseAfterRestore { get; private set; }
    internal uint ExplicitReleaseAfterRestore { get; private set; }
    internal async ValueTask ReleaseLostAfterRestoreAsync()
    {
        if (ExplicitReleaseAfterRestore != 0)
        {
            var release = Client.Objects.Require<LinuxBufferReleaseResource>(ExplicitReleaseAfterRestore);
            await release.CompleteAsync();
            ExplicitReleaseAfterRestore = 0;
        }
        if (ReleaseAfterRestore) { await SendReleaseAsync(); ReleaseAfterRestore = false; }
    }
    public bool RequiresAcquireFence => Gpu is LinearPrimeScanoutBuffer;
    private bool YInverted { get; }
    public int Offset { get; }
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public WlShmFormat Format { get; }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlBufferProtocol.Requests;

    public WaylandShmFrame ToFrame(ulong sceneSurfaceId, bool synchronized = false)
    {
        _synchronizedShm |= synchronized;
        ulong leaseToken = Client.Server.AllocateDisplayLeaseToken();
        _displayLeaseTokens.Add(leaseToken);
        Client.Server.Logger?.LogDebugDeferred(
            "Wayland shm to_frame sceneSurfaceId={SceneSurfaceId} bufferObjectId={BufferObjectId} leaseToken={LeaseToken} offset={Offset} width={Width} height={Height} stride={Stride} format={Format} fd={Fd}",
            $"{sceneSurfaceId}{ObjectId}{leaseToken}{Offset}{Width}{Height}{Stride}{Format}{WaylandShmDebug.DescribeLinuxFile(File)}");
        return new WaylandShmFrame(sceneSurfaceId, leaseToken, File, Offset, Width, Height, Stride, Format);
    }

    public WaylandGpuFrame ToGpuFrame()
    {
        ulong leaseToken = Client.Server.AllocateDisplayLeaseToken();
        _displayLeaseTokens.Add(leaseToken);
        return new WaylandGpuFrame(leaseToken, Gpu!, YInverted);
    }

    public ValueTask SendReleaseAsync()
    {
        if (Destroyed)
            return ValueTask.CompletedTask;
        return WlBufferEventWriter.ReleaseAsync(Client, ObjectId);
    }

    public ValueTask ReleaseIfNotInUseAsync() => _displayLeaseTokens.Count == 0
        ? SendReleaseAsync()
        : ValueTask.CompletedTask;

    public bool HasDisplayLease(ulong leaseToken)
    {
        return _displayLeaseTokens.Contains(leaseToken);
    }

    public async ValueTask CompleteDisplayLeaseAsync(ulong leaseToken)
    {
        if (!_displayLeaseTokens.Remove(leaseToken))
            return;

        if ((Gpu == null && !_synchronizedShm) || _displayLeaseTokens.Count == 0)
            await SendReleaseAsync();
    }

    public override ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        Destroy();
        return ValueTask.CompletedTask;
    }

    public override void Destroy()
    {
        if (Destroyed)
            return;

        base.Destroy();
        File.Close();
        if (RequiresAcquireFence)
            Gpu!.Release();
    }
}

internal static class WaylandShmDebug
{
    public static string DescribeLinuxFile(LinuxFile file)
    {
        Inode? inode = file.OpenedInode;
        string inodePart = inode == null
            ? "inode=null"
            : $"inodeHash=0x{inode.GetHashCode():x} ino={inode.Ino} dev={inode.Dev} type={inode.Type}";
        return $"fileHash=0x{file.GetHashCode():x} {inodePart} dentry={file.Dentry.Name}";
    }
}

internal sealed class WlSeatResource : WaylandResource
{
    public WlSeatResource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, WlSeatProtocol.InterfaceName)
    {
    }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlSeatProtocol.Requests;

    public async ValueTask AdvertiseCapabilitiesAsync()
    {
        await WlSeatEventWriter.CapabilitiesAsync(Client, ObjectId, WlSeatCapability.Pointer | WlSeatCapability.Keyboard);
        if (Version >= 2)
            await WlSeatEventWriter.NameAsync(Client, ObjectId, "seat0");
    }

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
            {
                var request = WlSeatProtocol.DecodeGetPointer(message.Body, message.Fds);
                Client.Register(new WlPointerResource(Client, request.Id, Math.Min(Version, WlPointerProtocol.Version)));
                break;
            }
            case 1:
            {
                var request = WlSeatProtocol.DecodeGetKeyboard(message.Body, message.Fds);
                var keyboard = Client.Register(new WlKeyboardResource(Client, request.Id, Math.Min(Version, WlKeyboardProtocol.Version)));
                await keyboard.SendInitialStateAsync();
                break;
            }
            case 2:
                throw new WaylandProtocolException(ObjectId, 0, "wl_touch is not implemented.");
            case 3:
                Destroy();
                break;
            default:
                throw new WaylandProtocolException(ObjectId, 0, $"Unsupported wl_seat opcode {message.Header.Opcode}.");
        }

        await ValueTask.CompletedTask;
    }
}

internal sealed class WlOutputResource : WaylandResource
{
    public WlOutputResource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, WlOutputProtocol.InterfaceName)
    {
    }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlOutputProtocol.Requests;

    public async ValueTask AdvertiseAsync()
    {
        WaylandServer.OutputInfo output = Client.EffectiveOutput;
        await WlOutputEventWriter.GeometryAsync(
            Client,
            ObjectId,
            0,
            0,
            output.PhysicalWidthMm,
            output.PhysicalHeightMm,
            WlOutputSubpixel.Unknown,
            output.Make,
            output.Model,
            WlOutputTransform.Normal);
        await WlOutputEventWriter.ModeAsync(
            Client,
            ObjectId,
            WlOutputMode.Current | WlOutputMode.Preferred,
            output.PixelWidth,
            output.PixelHeight,
            60000);
        if (Version >= 2)
            await WlOutputEventWriter.ScaleAsync(Client, ObjectId, output.Scale);

        if (Version >= 4)
        {
            await WlOutputEventWriter.NameAsync(Client, ObjectId, output.Name);
            await WlOutputEventWriter.DescriptionAsync(Client, ObjectId, output.Description);
        }

        foreach (XdgOutputResource xdgOutput in Client.Objects.All.OfType<XdgOutputResource>().ToArray())
            if (ReferenceEquals(xdgOutput.Output, this))
                await xdgOutput.AdvertiseAsync(initial: false);
        if (Version >= 2)
            await WlOutputEventWriter.DoneAsync(Client, ObjectId);
    }

    public override ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
                Destroy();
                break;
            default:
                throw new WaylandProtocolException(ObjectId, 0, $"Unsupported wl_output opcode {message.Header.Opcode}.");
        }

        return ValueTask.CompletedTask;
    }
}

internal sealed class WlPointerResource : WaylandResource
{
    private uint? _focusedSurfaceId;
    private uint? _cursorSurfaceId;
    private uint? _lastEnterSerial;
    private WpCursorShapeDeviceV1Resource? _cursorShapeDevice;
    private WaylandSystemCursorShape? _clientSystemCursorShape;
    private WaylandSystemCursorShape? _compositorCursorOverride;

    public WlPointerResource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, WlPointerProtocol.InterfaceName)
    {
    }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlPointerProtocol.Requests;
    public bool HasCursorShapeDevice => _cursorShapeDevice != null;

    public override ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
                return HandleSetCursorAsync(WlPointerProtocol.DecodeSetCursor(message.Body, message.Fds));
            case 1:
                Destroy();
                break;
            default:
                throw new WaylandProtocolException(ObjectId, 0, $"Unsupported wl_pointer opcode {message.Header.Opcode}.");
        }

        return ValueTask.CompletedTask;
    }

    private async ValueTask HandleSetCursorAsync(WlPointerSetCursorRequest request)
    {
        if (_cursorSurfaceId is uint oldCursorSurfaceId &&
            Client.Objects.TryGetValue(oldCursorSurfaceId, out WaylandResource? oldCursorResource) &&
            oldCursorResource is WlSurfaceResource oldCursorSurface)
            await oldCursorSurface.ClearCursorRoleAsync(this);

        _clientSystemCursorShape = null;
        _cursorSurfaceId = request.Surface == 0 ? null : request.Surface;

        if (request.Surface == 0)
        {
            await RefreshCursorAsync();
            return;
        }

        WlSurfaceResource surface = Client.Objects.Require<WlSurfaceResource>(request.Surface);
        await surface.SetCursorRoleAsync(this, request.HotspotX, request.HotspotY);
    }

    public async ValueTask HandleMotionAsync(uint surfaceId, int surfaceX, int surfaceY, uint time)
    {
        if (_focusedSurfaceId != surfaceId)
        {
            if (_focusedSurfaceId is uint oldSurfaceId)
                await WlPointerEventWriter.LeaveAsync(Client, ObjectId, Client.NextSerial(), oldSurfaceId);

            uint serial = Client.NextSerial();
            await WlPointerEventWriter.EnterAsync(Client, ObjectId, serial, surfaceId, surfaceX, surfaceY);
            _focusedSurfaceId = surfaceId;
            _lastEnterSerial = serial;
        }

        await SetCompositorCursorOverrideAsync(null);
        await WlPointerEventWriter.MotionAsync(Client, ObjectId, time, surfaceX, surfaceY);
        if (Version >= 5)
            await WlPointerEventWriter.FrameAsync(Client, ObjectId);
    }

    public async ValueTask HandleButtonAsync(uint button, bool pressed, uint time)
    {
        if (_focusedSurfaceId == null)
            return;

        await WlPointerEventWriter.ButtonAsync(
            Client,
            ObjectId,
            Client.NextInputSerial(),
            time,
            button,
            pressed ? WlPointerButtonState.Pressed : WlPointerButtonState.Released);
        if (Version >= 5)
            await WlPointerEventWriter.FrameAsync(Client, ObjectId);
    }

    public async ValueTask HandleAxisAsync(int deltaX, int deltaY, uint time)
    {
        if (_focusedSurfaceId == null || (deltaX == 0 && deltaY == 0))
            return;

        if (deltaY != 0)
            await WlPointerEventWriter.AxisAsync(Client, ObjectId, time, WlPointerAxis.VerticalScroll, deltaY);
        if (deltaX != 0)
            await WlPointerEventWriter.AxisAsync(Client, ObjectId, time, WlPointerAxis.HorizontalScroll, deltaX);
        if (Version >= 5)
            await WlPointerEventWriter.FrameAsync(Client, ObjectId);
    }

    public async ValueTask ClearFocusAsync()
    {
        if (_focusedSurfaceId is not uint surfaceId)
            return;

        _focusedSurfaceId = null;
        _lastEnterSerial = null;
        await WlPointerEventWriter.LeaveAsync(Client, ObjectId, Client.NextSerial(), surfaceId);
        await RefreshCursorAsync();
        if (Version >= 5)
            await WlPointerEventWriter.FrameAsync(Client, ObjectId);
    }

    public void AttachCursorShapeDevice(WpCursorShapeDeviceV1Resource device)
    {
        if (_cursorShapeDevice != null)
            throw new WaylandProtocolException(ObjectId, 0, "wl_pointer already has a wp_cursor_shape_device_v1.");

        _cursorShapeDevice = device;
    }

    public void DetachCursorShapeDevice(WpCursorShapeDeviceV1Resource device)
    {
        if (ReferenceEquals(_cursorShapeDevice, device))
            _cursorShapeDevice = null;
    }

    public async ValueTask SetSystemCursorShapeAsync(uint serial, WpCursorShapeDeviceV1Shape shape)
    {
        if (_lastEnterSerial != serial)
            return;

        if (!IsSupportedShape(shape))
            throw new WaylandProtocolException(ObjectId, (uint)WpCursorShapeDeviceV1Error.InvalidShape,
                $"Unsupported cursor shape {shape}.");

        if (_cursorSurfaceId is uint oldCursorSurfaceId &&
            Client.Objects.TryGetValue(oldCursorSurfaceId, out WaylandResource? oldCursorResource) &&
            oldCursorResource is WlSurfaceResource oldCursorSurface)
            await oldCursorSurface.ClearCursorRoleAsync(this);

        _cursorSurfaceId = null;
        _clientSystemCursorShape = MapSystemCursorShape(shape);
        await RefreshCursorAsync();
    }

    public async ValueTask SetCompositorCursorOverrideAsync(WaylandSystemCursorShape? shape)
    {
        if (_compositorCursorOverride == shape)
            return;

        _compositorCursorOverride = shape;
        await RefreshCursorAsync();
    }

    public async ValueTask RefreshCursorAsync()
    {
        if (Client.Server.FramePresenter is not IWaylandCursorPresenter cursorPresenter)
            return;

        if (_compositorCursorOverride is WaylandSystemCursorShape overrideShape)
        {
            await cursorPresenter.UpdateSystemCursorAsync(overrideShape);
            return;
        }

        if (_clientSystemCursorShape is WaylandSystemCursorShape systemShape)
        {
            await cursorPresenter.UpdateSystemCursorAsync(systemShape);
            return;
        }

        if (_cursorSurfaceId is uint cursorSurfaceId &&
            Client.Objects.TryGetValue(cursorSurfaceId, out WaylandResource? cursorResource) &&
            cursorResource is WlSurfaceResource cursorSurface)
        {
            WaylandCursorFrame? cursorFrame = cursorSurface.CreateCursorFrameForOwner(this);
            if (cursorFrame != null)
            {
                await cursorPresenter.UpdateCursorAsync(cursorSurface.SceneSurfaceId, cursorFrame);
                return;
            }
        }

        await cursorPresenter.UpdateSystemCursorAsync(WaylandSystemCursorShape.Default);
    }

    private static bool IsSupportedShape(WpCursorShapeDeviceV1Shape shape)
    {
        return Enum.IsDefined(shape);
    }

    private static WaylandSystemCursorShape MapSystemCursorShape(WpCursorShapeDeviceV1Shape shape)
    {
        return shape switch
        {
            WpCursorShapeDeviceV1Shape.Text or WpCursorShapeDeviceV1Shape.VerticalText => WaylandSystemCursorShape.Text,
            WpCursorShapeDeviceV1Shape.Pointer => WaylandSystemCursorShape.Pointer,
            WpCursorShapeDeviceV1Shape.Crosshair or WpCursorShapeDeviceV1Shape.Cell => WaylandSystemCursorShape.Crosshair,
            WpCursorShapeDeviceV1Shape.Move or WpCursorShapeDeviceV1Shape.AllScroll => WaylandSystemCursorShape.Move,
            WpCursorShapeDeviceV1Shape.EResize or WpCursorShapeDeviceV1Shape.WResize or WpCursorShapeDeviceV1Shape.EwResize or WpCursorShapeDeviceV1Shape.ColResize => WaylandSystemCursorShape.EwResize,
            WpCursorShapeDeviceV1Shape.NResize or WpCursorShapeDeviceV1Shape.SResize or WpCursorShapeDeviceV1Shape.NsResize or WpCursorShapeDeviceV1Shape.RowResize => WaylandSystemCursorShape.NsResize,
            WpCursorShapeDeviceV1Shape.NwResize or WpCursorShapeDeviceV1Shape.SeResize or WpCursorShapeDeviceV1Shape.NwseResize => WaylandSystemCursorShape.NwseResize,
            WpCursorShapeDeviceV1Shape.NeResize or WpCursorShapeDeviceV1Shape.SwResize or WpCursorShapeDeviceV1Shape.NeswResize => WaylandSystemCursorShape.NeswResize,
            WpCursorShapeDeviceV1Shape.NotAllowed or WpCursorShapeDeviceV1Shape.NoDrop => WaylandSystemCursorShape.NotAllowed,
            WpCursorShapeDeviceV1Shape.Wait => WaylandSystemCursorShape.Wait,
            WpCursorShapeDeviceV1Shape.Progress => WaylandSystemCursorShape.Progress,
            WpCursorShapeDeviceV1Shape.Grab => WaylandSystemCursorShape.Grab,
            WpCursorShapeDeviceV1Shape.Grabbing => WaylandSystemCursorShape.Grabbing,
            WpCursorShapeDeviceV1Shape.Help => WaylandSystemCursorShape.Help,
            _ => WaylandSystemCursorShape.Default
        };
    }
}

internal sealed class WpCursorShapeManagerV1Resource : WaylandResource
{
    public WpCursorShapeManagerV1Resource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, WpCursorShapeManagerV1Protocol.InterfaceName)
    {
    }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => WpCursorShapeManagerV1Protocol.Requests;

    public override ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
                Destroy();
                break;
            case 1:
            {
                WpCursorShapeManagerV1GetPointerRequest request = WpCursorShapeManagerV1Protocol.DecodeGetPointer(message.Body, message.Fds);
                WlPointerResource pointer = Client.Objects.Require<WlPointerResource>(request.Pointer);
                if (pointer.HasCursorShapeDevice)
                    throw new WaylandProtocolException(request.Pointer, 0, "wl_pointer already has a wp_cursor_shape_device_v1.");
                var device = Client.Register(new WpCursorShapeDeviceV1Resource(Client, request.CursorShapeDevice, 1, pointer));
                pointer.AttachCursorShapeDevice(device);
                break;
            }
            case 2:
                throw new WaylandProtocolException(ObjectId, 0, "wp_cursor_shape_manager_v1 tablet tool cursors are not implemented.");
            default:
                throw new WaylandProtocolException(ObjectId, 0,
                    $"Unsupported wp_cursor_shape_manager_v1 opcode {message.Header.Opcode}.");
        }

        return ValueTask.CompletedTask;
    }
}

internal sealed class WpCursorShapeDeviceV1Resource : WaylandResource
{
    public WpCursorShapeDeviceV1Resource(WaylandClient client, uint objectId, uint version, WlPointerResource pointer)
        : base(client, objectId, version, WpCursorShapeDeviceV1Protocol.InterfaceName)
    {
        Pointer = pointer;
    }

    public WlPointerResource Pointer { get; }
    public override IReadOnlyList<WaylandMessageMetadata> Requests => WpCursorShapeDeviceV1Protocol.Requests;

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
                Destroy();
                break;
            case 1:
            {
                WpCursorShapeDeviceV1SetShapeRequest request = WpCursorShapeDeviceV1Protocol.DecodeSetShape(message.Body, message.Fds);
                await Pointer.SetSystemCursorShapeAsync(request.Serial, request.Shape);
                break;
            }
            default:
                throw new WaylandProtocolException(ObjectId, 0,
                    $"Unsupported wp_cursor_shape_device_v1 opcode {message.Header.Opcode}.");
        }
    }

    public override void Destroy()
    {
        if (Destroyed)
            return;

        Pointer.DetachCursorShapeDevice(this);
        base.Destroy();
    }
}

internal sealed class WlKeyboardResource : WaylandResource
{
    private const uint ModShift = 1u << 0;
    private const uint ModLock = 1u << 1;
    private const uint ModControl = 1u << 2;
    private const uint Mod1 = 1u << 3;
    private const uint Mod2 = 1u << 4;
    private const uint Mod4 = 1u << 6;

    private uint? _focusedSurfaceId;
    private readonly HashSet<uint> _pressedKeys = [];
    private uint _modsDepressed;
    private uint _modsLocked;

    public WlKeyboardResource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, WlKeyboardProtocol.InterfaceName)
    {
    }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => WlKeyboardProtocol.Requests;

    public override ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
                Destroy();
                break;
            default:
                throw new WaylandProtocolException(ObjectId, 0, $"Unsupported wl_keyboard opcode {message.Header.Opcode}.");
        }

        return ValueTask.CompletedTask;
    }

    public async ValueTask SendInitialStateAsync()
    {
        LinuxFile keymap = Client.Server.KeyboardKeymap.OpenReadOnly();
        await WlKeyboardEventWriter.KeymapAsync(Client, ObjectId, WlKeyboardKeymapFormat.XkbV1, keymap,
            Client.Server.KeyboardKeymap.Size);
        if (Version >= 4)
            await WlKeyboardEventWriter.RepeatInfoAsync(Client, ObjectId, 25, 600);
    }

    public async ValueTask FocusAsync(uint surfaceId)
    {
        if (_focusedSurfaceId == surfaceId)
            return;

        if (_focusedSurfaceId is uint oldSurfaceId)
            await WlKeyboardEventWriter.LeaveAsync(Client, ObjectId, Client.NextSerial(), oldSurfaceId);

        _focusedSurfaceId = surfaceId;
        await WlKeyboardEventWriter.EnterAsync(Client, ObjectId, Client.NextSerial(), surfaceId, EncodePressedKeys());
        await WlKeyboardEventWriter.ModifiersAsync(Client, ObjectId, Client.NextSerial(), _modsDepressed, 0, _modsLocked, 0);
    }

    public async ValueTask HandleKeyAsync(uint key, bool pressed, uint time)
    {
        if (_focusedSurfaceId == null)
            return;

        bool modifiersChanged = UpdateModifierState(key, pressed);
        if (pressed)
            _pressedKeys.Add(key);
        else
            _pressedKeys.Remove(key);

        await WlKeyboardEventWriter.KeyAsync(
            Client,
            ObjectId,
            Client.NextInputSerial(),
            time,
            key,
            pressed ? WlKeyboardKeyState.Pressed : WlKeyboardKeyState.Released);

        if (modifiersChanged)
            await WlKeyboardEventWriter.ModifiersAsync(Client, ObjectId, Client.NextSerial(), _modsDepressed, 0, _modsLocked, 0);
    }

    public async ValueTask ClearFocusAsync()
    {
        if (_focusedSurfaceId is not uint surfaceId)
            return;

        _focusedSurfaceId = null;
        await WlKeyboardEventWriter.LeaveAsync(Client, ObjectId, Client.NextSerial(), surfaceId);
    }

    private bool UpdateModifierState(uint key, bool pressed)
    {
        if (!WaylandKeyboardLayout.TryGetByEvdevKey(key, out WaylandKeyboardKeyDescriptor descriptor))
            return false;

        uint oldDepressed = _modsDepressed;
        uint oldLocked = _modsLocked;
        uint mask = descriptor.ModifierRole switch
        {
            WaylandKeyboardModifierRole.Shift => ModShift,
            WaylandKeyboardModifierRole.Control => ModControl,
            WaylandKeyboardModifierRole.Alt => Mod1,
            WaylandKeyboardModifierRole.Super => Mod4,
            WaylandKeyboardModifierRole.CapsLock => ModLock,
            WaylandKeyboardModifierRole.NumLock => Mod2,
            _ => 0
        };

        if (mask == 0)
            return false;

        switch (descriptor.ModifierRole)
        {
            case WaylandKeyboardModifierRole.CapsLock:
            case WaylandKeyboardModifierRole.NumLock:
                if (pressed)
                    _modsLocked ^= mask;
                break;
            default:
                if (pressed)
                    _modsDepressed |= mask;
                else
                    _modsDepressed &= ~mask;
                break;
        }

        return oldDepressed != _modsDepressed || oldLocked != _modsLocked;
    }

    private byte[] EncodePressedKeys()
    {
        if (_pressedKeys.Count == 0)
            return [];

        byte[] bytes = new byte[_pressedKeys.Count * sizeof(uint)];
        int offset = 0;
        foreach (uint key in _pressedKeys.OrderBy(static x => x))
        {
            BitConverter.TryWriteBytes(bytes.AsSpan(offset, sizeof(uint)), key);
            offset += sizeof(uint);
        }

        return bytes;
    }
}

internal sealed partial class XdgWmBaseResource : WaylandResource
{
    public XdgWmBaseResource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, XdgWmBaseProtocol.InterfaceName)
    {
    }

    public uint? LastPingSerial { get; private set; }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => XdgWmBaseProtocol.Requests;

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
                Destroy();
                break;
            case 1:
            {
                var request = XdgWmBaseProtocol.DecodeCreatePositioner(message.Body, message.Fds);
                Client.Register(new XdgPositionerResource(Client, request.Id, Version));
                break;
            }
            case 2:
            {
                var request = XdgWmBaseProtocol.DecodeGetXdgSurface(message.Body, message.Fds);
                var surface = Client.Objects.Require<WlSurfaceResource>(request.Surface);
                var xdgSurface = Client.Register(new XdgSurfaceResource(Client, request.Id, Version, surface));
                surface.AttachXdgSurface(xdgSurface);
                break;
            }
            case 3:
            {
                var request = XdgWmBaseProtocol.DecodePong(message.Body, message.Fds);
                LastPingSerial = request.Serial;
                break;
            }
            default:
                throw new WaylandProtocolException(ObjectId, 0, $"Unsupported xdg_wm_base opcode {message.Header.Opcode}.");
        }
    }

    public async ValueTask PingAsync()
    {
        uint serial = Client.NextSerial();
        await XdgWmBaseEventWriter.PingAsync(Client, ObjectId, serial);
        LastPingSerial = serial;
    }
}

internal sealed partial class XdgSurfaceResource : WaylandResource
{
    private readonly List<uint> _outstandingConfigureSerials = [];
    private WaylandSurfaceBounds? _pendingWindowGeometry;

    public XdgSurfaceResource(WaylandClient client, uint objectId, uint version, WlSurfaceResource surface)
        : base(client, objectId, version, XdgSurfaceProtocol.InterfaceName)
    {
        Surface = surface;
    }

    public WlSurfaceResource Surface { get; }
    public XdgToplevelResource? Toplevel { get; private set; }
    public XdgPopupResource? Popup { get; private set; }
    public WaylandSurfaceBounds? WindowGeometry { get; private set; }
    public uint PendingConfigureSerial { get; private set; }
    public uint AckedConfigureSerial { get; private set; }
    public bool IsConfigured => AckedConfigureSerial != 0;

    public override IReadOnlyList<WaylandMessageMetadata> Requests => XdgSurfaceProtocol.Requests;

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
                Destroy();
                break;
            case 1:
            {
                var request = XdgSurfaceProtocol.DecodeGetToplevel(message.Body, message.Fds);
                EnsureRoleIsAvailable();
                Toplevel = Client.Register(new XdgToplevelResource(Client, request.Id, Version, this));
                await Toplevel.SendInitialConfigureAsync();
                break;
            }
            case 2:
            {
                var request = XdgSurfaceProtocol.DecodeGetPopup(message.Body, message.Fds);
                EnsureRoleIsAvailable();
                XdgSurfaceResource? parent = request.Parent == 0 ? null : Client.Objects.Require<XdgSurfaceResource>(request.Parent);
                if (parent != null && (ReferenceEquals(parent, this) || (parent.Toplevel == null && parent.Popup == null)))
                    throw new WaylandProtocolException(ObjectId, 0, "The popup parent must have an XDG role.");
                var positioner = Client.Objects.Require<XdgPositionerResource>(request.Positioner);
                Popup = Client.Register(new XdgPopupResource(Client, request.Id, Version, this, parent?.Surface, positioner.GetRules()));
                break;
            }
            case 3:
            {
                var request = XdgSurfaceProtocol.DecodeSetWindowGeometry(message.Body, message.Fds);
                if (request.Width <= 0 || request.Height <= 0)
                    throw new WaylandProtocolException(ObjectId, 0, "XDG window geometry must have a positive size.");
                _pendingWindowGeometry = new(request.X, request.Y, request.Width, request.Height);
                break;
            }
            case 4:
            {
                var request = XdgSurfaceProtocol.DecodeAckConfigure(message.Body, message.Fds);
                int serialIndex = _outstandingConfigureSerials.IndexOf(request.Serial);
                if (serialIndex < 0)
                    throw new WaylandProtocolException(ObjectId, 0, $"Unknown configure serial {request.Serial}.");

                AckedConfigureSerial = request.Serial;
                Popup?.AcknowledgeConfigure(_outstandingConfigureSerials.Take(serialIndex + 1));
                _outstandingConfigureSerials.RemoveRange(0, serialIndex + 1);
                PendingConfigureSerial = _outstandingConfigureSerials.Count > 0
                    ? _outstandingConfigureSerials[^1]
                    : 0;
                break;
            }
            default:
                throw new WaylandProtocolException(ObjectId, 0, $"Unsupported xdg_surface opcode {message.Header.Opcode}.");
        }
    }

    private void EnsureRoleIsAvailable()
    {
        if (Toplevel != null || Popup != null)
            throw new WaylandProtocolException(ObjectId, 0, "xdg_surface already has a role.");
    }

    public void CommitWindowGeometry()
    {
        if (_pendingWindowGeometry is { } geometry)
            WindowGeometry = geometry;
    }

    public async ValueTask<uint> SendConfigureAsync()
    {
        uint serial = Client.NextSerial();
        PendingConfigureSerial = serial;
        _outstandingConfigureSerials.Add(serial);
        await XdgSurfaceEventWriter.ConfigureAsync(Client, ObjectId, serial);
        return serial;
    }
}

internal sealed partial class XdgToplevelResource : WaylandResource
{
    private WaylandSurfaceBounds? _restoreBounds;
    private WaylandSurfaceBounds? _beforeFullscreenBounds;
    private bool _hasSentNonZeroConfigure;

    public XdgToplevelResource(WaylandClient client, uint objectId, uint version, XdgSurfaceResource surface)
        : base(client, objectId, version, XdgToplevelProtocol.InterfaceName)
    {
        Surface = surface;
    }

    public XdgSurfaceResource Surface { get; }
    public XdgToplevelResource? Parent { get; private set; }
    public string Title { get; private set; } = string.Empty;
    public string AppId { get; private set; } = string.Empty;
    public bool Activated { get; private set; }
    public bool IsMaximized { get; private set; }
    public bool IsMinimized { get; private set; }
    public bool IsFullscreen { get; private set; }
    public bool IsMapped => !Destroyed && !Surface.Surface.Destroyed && Surface.Surface.CurrentBuffer != null;
    public int MinWidth { get; private set; }
    public int MinHeight { get; private set; }
    public int MaxWidth { get; private set; }
    public int MaxHeight { get; private set; }
    public ZxdgToplevelDecorationV1Mode DecorationMode { get; private set; } = ZxdgToplevelDecorationV1Mode.ServerSide;
    public ZxdgToplevelDecorationV1Resource? DecorationResource { get; private set; }
    public bool IsServerSideDecorated => DecorationResource != null && DecorationMode == ZxdgToplevelDecorationV1Mode.ServerSide;

    public override IReadOnlyList<WaylandMessageMetadata> Requests => XdgToplevelProtocol.Requests;

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
                Destroy();
                break;
            case 1:
            {
                uint parentId = XdgToplevelProtocol.DecodeSetParent(message.Body, message.Fds).Parent;
                var parent = parentId == 0 ? null : Client.Objects.Require<XdgToplevelResource>(parentId);
                for (XdgToplevelResource? ancestor = parent; ancestor != null; ancestor = ancestor.Parent)
                {
                    if (ReferenceEquals(ancestor, this))
                        throw new WaylandProtocolException(ObjectId, (uint)XdgToplevelError.InvalidParent,
                            "A toplevel parent cannot be the toplevel itself or its descendant.");
                }
                Parent = parent;
                await Client.Server.UpdateForeignToplevelAsync(this);
                break;
            }
            case 2:
                Title = XdgToplevelProtocol.DecodeSetTitle(message.Body, message.Fds).Title;
                SyncSceneDecoration();
                await Client.Server.UpdateForeignToplevelAsync(this);
                break;
            case 3:
            {
                string appId = XdgToplevelProtocol.DecodeSetAppId(message.Body, message.Fds).AppId;
                bool changed = AppId != appId;
                if (changed)
                {
                    AppId = appId;
                    if (!string.IsNullOrWhiteSpace(appId))
                        Client.AppIdHint = appId;
                    _applicationIcon = Client.Server.ResolveApplicationIcon?.Invoke(appId);
                }
                SyncSceneDecoration();
                if (changed)
                    await Client.RefreshEffectiveOutputAsync();
                bool isHomeLauncher = WaylandServer.IsHomeLauncherWindow(this);
                if (isHomeLauncher && !IsMaximized && !IsFullscreen)
                {
                    await SetMaximizedAsync(true);
                }
                else if (changed && (Client.Server.MobileMode || isHomeLauncher) && IsMaximized && !IsFullscreen)
                {
                    await UpdateMaximizedBoundsAsync();
                }
                await Client.Server.UpdateForeignToplevelAsync(this);
                break;
            }
            case 4:
            {
                var request = XdgToplevelProtocol.DecodeShowWindowMenu(message.Body, message.Fds);
                Client.Objects.Require<WlSeatResource>(request.Seat);
                break;
            }
            case 5:
            {
                var request = XdgToplevelProtocol.DecodeMove(message.Body, message.Fds);
                Client.Objects.Require<WlSeatResource>(request.Seat);
                await Client.Server.Focus.BeginInteractiveMoveAsync(this);
                break;
            }
            case 6:
            {
                var request = XdgToplevelProtocol.DecodeResize(message.Body, message.Fds);
                Client.Objects.Require<WlSeatResource>(request.Seat);
                await Client.Server.Focus.BeginInteractiveResizeAsync(this, request.Edges);
                break;
            }
            case 7:
            {
                var request = XdgToplevelProtocol.DecodeSetMaxSize(message.Body, message.Fds);
                MaxWidth = Math.Max(0, request.Width);
                MaxHeight = Math.Max(0, request.Height);
                break;
            }
            case 8:
            {
                var request = XdgToplevelProtocol.DecodeSetMinSize(message.Body, message.Fds);
                MinWidth = Math.Max(0, request.Width);
                MinHeight = Math.Max(0, request.Height);
                break;
            }
            case 9:
                await SetMaximizedAsync(true);
                break;
            case 10:
                await SetMaximizedAsync(false);
                break;
            case 11:
            {
                var request = XdgToplevelProtocol.DecodeSetFullscreen(message.Body, message.Fds);
                if (request.Output != 0)
                    Client.Objects.Require<WlOutputResource>(request.Output);
                await SetFullscreenAsync(true);
                break;
            }
            case 12:
                await SetFullscreenAsync(false);
                break;
            case 13:
                await SetMinimizedAsync(true);
                break;
            default:
                throw new WaylandProtocolException(ObjectId, 0, $"Unsupported xdg_toplevel opcode {message.Header.Opcode}.");
        }
    }

    public async ValueTask SendInitialConfigureAsync()
    {
        if (Client.Server.MobileMode && Parent == null)
        {
            IsMaximized = true;
            SyncSceneDecoration();
            await UpdateMaximizedBoundsAsync();
            return;
        }

        await SendConfigureAsync(0, 0);
    }

    public async ValueTask SetActivatedAsync(bool activated)
    {
        if (Activated == activated)
            return;

        Activated = activated;
        SyncSceneDecoration();
        await SendConfigureAsync(0, 0);
        await Client.Server.UpdateForeignToplevelAsync(this);
    }

    public void ClearActivationOnUnmap() => Activated = false;

    public async ValueTask SendConfigureAsync(int width, int height, bool resizing = false)
    {
        if ((width <= 0 || height <= 0) && (IsMaximized || IsFullscreen))
        {
            WaylandSurfaceBounds desired = IsFullscreen ? Client.GetClientOutputBounds() : Client.GetClientWorkArea();
            if (Client.Server.FramePresenter is IWaylandSceneView view &&
                view.TryGetSurfaceBounds(Surface.Surface.SceneSurfaceId, out WaylandSurfaceBounds bounds) &&
                bounds.Width > 0 && bounds.Height > 0)
            {
                desired = Client.ToClientBounds(bounds);
            }

            if (width <= 0)
                width = desired.Width;
            if (height <= 0)
                height = desired.Height;
        }

        if (width > 0 || height > 0)
            _hasSentNonZeroConfigure = true;

        if (DecorationResource != null)
            await DecorationResource.SendConfigureAsync(DecorationMode);
        if (Version >= 4)
        {
            WaylandSurfaceBounds maxBounds = IsFullscreen ? Client.GetClientOutputBounds() : Client.GetClientWorkArea();
            await XdgToplevelEventWriter.ConfigureBoundsAsync(Client, ObjectId,
                Math.Max(1, maxBounds.Width), Math.Max(1, maxBounds.Height));
        }
        await XdgToplevelEventWriter.ConfigureAsync(Client, ObjectId, width, height, BuildStates(resizing));
        await Surface.SendConfigureAsync();
    }

    public async ValueTask MaybeSendPostCommitConfigureAsync(int width, int height)
    {
        if (_hasSentNonZeroConfigure || width <= 0 || height <= 0)
            return;

        await SendConfigureAsync(width, height);
    }

    public void AttachDecoration(ZxdgToplevelDecorationV1Resource decoration)
    {
        if (DecorationResource != null)
        {
            throw new WaylandProtocolException(ObjectId,
                (uint)ZxdgToplevelDecorationV1Error.AlreadyConstructed,
                "xdg_toplevel already has a decoration object.");
        }

        DecorationResource = decoration;
        DecorationMode = ZxdgToplevelDecorationV1Mode.ServerSide;
        SyncSceneDecoration();
    }

    public void DetachDecoration(ZxdgToplevelDecorationV1Resource decoration)
    {
        if (!ReferenceEquals(DecorationResource, decoration))
            return;

        DecorationResource = null;
        SyncSceneDecoration();
    }

    public async ValueTask SetDecorationModeAsync(ZxdgToplevelDecorationV1Mode? requestedMode)
    {
        DecorationMode = requestedMode ?? ZxdgToplevelDecorationV1Mode.ServerSide;
        SyncSceneDecoration();
        await SendConfigureAsync(0, 0);
    }

    public async ValueTask SendCloseAsync()
    {
        await XdgToplevelEventWriter.CloseAsync(Client, ObjectId);
    }

    public async ValueTask SetMaximizedAsync(bool maximized)
    {
        if (IsMaximized == maximized)
            return;

        ulong id = Surface.Surface.SceneSurfaceId;
        if (maximized && !IsFullscreen && Client.Server.FramePresenter is IWaylandSceneView view &&
            view.TryGetSurfaceBounds(id, out WaylandSurfaceBounds current))
            _restoreBounds = current;
        if (maximized && IsFullscreen)
            _restoreBounds = _beforeFullscreenBounds;
        if (!maximized && IsFullscreen)
            _beforeFullscreenBounds = _restoreBounds;

        IsMaximized = maximized;
        IsMinimized = false;
        SyncSceneDecoration();

        if (IsFullscreen || maximized)
        {
            await UpdateMaximizedBoundsAsync();
        }
        else if (Client.Server.FramePresenter is IWaylandDesktopSceneController scene && _restoreBounds is { } restore)
        {
            scene.SetSurfaceBounds(id, restore);
            await SendConfigureAsync(Client.ToClientWidth(restore.Width), Client.ToClientHeight(restore.Height));
        }
        else
        {
            await SendConfigureAsync(0, 0);
        }
        if (!maximized)
            _restoreBounds = null;
        Surface.Surface.UpdateChildSubsurfacePlacements();
        await Client.Server.ReconfigureChildPopupsAsync(Surface.Surface);
        await Client.Server.UpdateForeignToplevelAsync(this);
    }

    public async ValueTask SetFullscreenAsync(bool fullscreen)
    {
        if (fullscreen == IsFullscreen)
            return;

        if (fullscreen && Client.Server.FramePresenter is IWaylandSceneView view &&
            view.TryGetSurfaceBounds(Surface.Surface.SceneSurfaceId, out WaylandSurfaceBounds bounds))
            _beforeFullscreenBounds = bounds;
        IsFullscreen = fullscreen;
        SyncSceneDecoration();
        if (Client.Server.FramePresenter is IWaylandDesktopSceneController shellScene)
            shellScene.SetSurfaceLayer(Surface.Surface.SceneSurfaceId, fullscreen ? WaylandSceneLayer.Fullscreen : WaylandSceneLayer.Window);
        if (fullscreen || IsMaximized)
            await UpdateMaximizedBoundsAsync();
        else if (Client.Server.FramePresenter is IWaylandDesktopSceneController scene && _beforeFullscreenBounds is { } previous)
        {
            scene.SetSurfaceBounds(Surface.Surface.SceneSurfaceId, previous);
            await SendConfigureAsync(Client.ToClientWidth(previous.Width), Client.ToClientHeight(previous.Height));
        }
        else
        {
            await SendConfigureAsync(0, 0);
        }
        if (!fullscreen)
            _beforeFullscreenBounds = null;
        Surface.Surface.UpdateChildSubsurfacePlacements();
        await Client.Server.ReconfigureChildPopupsAsync(Surface.Surface);
        await Client.Server.UpdateForeignToplevelAsync(this);
    }

    public async ValueTask UpdateMaximizedBoundsAsync()
    {
        WaylandSurfaceBounds desired = IsFullscreen ? Client.Server.OutputBounds : Client.Server.WorkArea;
        ulong id = Surface.Surface.SceneSurfaceId;
        if (Client.Server.FramePresenter is IWaylandDesktopSceneController scene)
        {
            scene.SetWindowBounds(id, desired);
            if (Client.Server.FramePresenter is IWaylandSceneView view &&
                view.TryGetSurfaceBounds(id, out WaylandSurfaceBounds bounds))
                desired = bounds;
            Surface.Surface.UpdateChildSubsurfacePlacements();
        }
        await SendConfigureAsync(Math.Max(1, Client.ToClientWidth(desired.Width)), Math.Max(1, Client.ToClientHeight(desired.Height)));
    }

    public async ValueTask SetMinimizedAsync(bool minimized)
    {
        if (IsMinimized == minimized)
            return;

        IsMinimized = minimized;
        if (minimized)
            Activated = false;

        SyncSceneDecoration();
        if (minimized)
        {
            await Client.Server.DismissChildPopupsAsync(Surface.Surface);
            await Client.Server.Focus.HandleSurfaceDestroyedAsync(Surface.Surface.SceneSurfaceId);
        }
        else
            await SendConfigureAsync(0, 0);
        await Client.Server.UpdateForeignToplevelAsync(this);
    }

    public override void Destroy()
    {
        if (Destroyed)
            return;
        base.Destroy();
        Client.Server.DismissChildPopupsAsync(Surface.Surface).AsTask().GetAwaiter().GetResult();
        Client.Server.CloseForeignToplevelAsync(this).AsTask().GetAwaiter().GetResult();
        if (Client.Server.FramePresenter != null)
            Client.Server.FramePresenter.PresentSurfaceAsync(Surface.Surface.SceneSurfaceId, null).AsTask().GetAwaiter().GetResult();
        Client.Server.Focus.HandleSurfaceDestroyedAsync(Surface.Surface.SceneSurfaceId).AsTask().GetAwaiter().GetResult();
    }

    public (int Width, int Height) ClampConfiguredContentSize(int width, int height)
    {
        int clampedWidth = width;
        int clampedHeight = height;

        if (MinWidth > 0)
            clampedWidth = Math.Max(clampedWidth, MinWidth);
        if (MinHeight > 0)
            clampedHeight = Math.Max(clampedHeight, MinHeight);
        if (MaxWidth > 0)
            clampedWidth = Math.Min(clampedWidth, MaxWidth);
        if (MaxHeight > 0)
            clampedHeight = Math.Min(clampedHeight, MaxHeight);

        return (clampedWidth, clampedHeight);
    }

    private byte[] BuildStates(bool resizing)
    {
        var states = new List<byte>(8);

        if (Activated)
            states.AddRange(BitConverter.GetBytes((uint)XdgToplevelState.Activated));
        if (IsMaximized)
            states.AddRange(BitConverter.GetBytes((uint)XdgToplevelState.Maximized));
        if (IsFullscreen)
            states.AddRange(BitConverter.GetBytes((uint)XdgToplevelState.Fullscreen));
        if (resizing)
            states.AddRange(BitConverter.GetBytes((uint)XdgToplevelState.Resizing));

        return [.. states];
    }

    private WaylandApplicationIcon? _applicationIcon;
    internal WaylandApplicationIcon? ApplicationIcon => _applicationIcon;

    private WaylandDecorationSceneState BuildDecorationSceneState()
    {
        bool isLauncherMain = WaylandServer.IsHomeLauncherWindow(this);
        return new WaylandDecorationSceneState(
            IsServerSideDecorated && !IsFullscreen && !isLauncherMain,
            Activated,
            IsMaximized,
            IsMinimized,
            string.IsNullOrWhiteSpace(Title) ? AppId : Title)
        {
            ApplicationIcon = _applicationIcon
        };
    }

    public void SyncSceneDecoration()
    {
        if (Client.Server.FramePresenter is not IWaylandDesktopSceneController sceneController)
            return;

        sceneController.SetSurfaceDecoration(Surface.Surface.SceneSurfaceId, BuildDecorationSceneState());
        sceneController.SetSurfaceHidden(Surface.Surface.SceneSurfaceId, IsMinimized);
    }
}

internal sealed class ZxdgDecorationManagerV1Resource : WaylandResource
{
    public ZxdgDecorationManagerV1Resource(WaylandClient client, uint objectId, uint version)
        : base(client, objectId, version, ZxdgDecorationManagerV1Protocol.InterfaceName)
    {
    }

    public override IReadOnlyList<WaylandMessageMetadata> Requests => ZxdgDecorationManagerV1Protocol.Requests;

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
                Destroy();
                break;
            case 1:
            {
                var request = ZxdgDecorationManagerV1Protocol.DecodeGetToplevelDecoration(message.Body, message.Fds);
                XdgToplevelResource toplevel = Client.Objects.Require<XdgToplevelResource>(request.Toplevel);
                var decoration = Client.Register(new ZxdgToplevelDecorationV1Resource(Client, request.Id, 1, toplevel));
                toplevel.AttachDecoration(decoration);
                await decoration.SendConfigureAsync(toplevel.DecorationMode);
                await toplevel.SendConfigureAsync(0, 0);
                break;
            }
            default:
                throw new WaylandProtocolException(ObjectId, 0,
                    $"Unsupported zxdg_decoration_manager_v1 opcode {message.Header.Opcode}.");
        }
    }
}

internal sealed class ZxdgToplevelDecorationV1Resource : WaylandResource
{
    public ZxdgToplevelDecorationV1Resource(WaylandClient client, uint objectId, uint version, XdgToplevelResource toplevel)
        : base(client, objectId, version, ZxdgToplevelDecorationV1Protocol.InterfaceName)
    {
        Toplevel = toplevel;
    }

    public XdgToplevelResource Toplevel { get; }
    public override IReadOnlyList<WaylandMessageMetadata> Requests => ZxdgToplevelDecorationV1Protocol.Requests;

    public override async ValueTask DispatchAsync(WaylandIncomingMessage message)
    {
        switch (message.Header.Opcode)
        {
            case 0:
                Destroy();
                break;
            case 1:
            {
                ZxdgToplevelDecorationV1SetModeRequest request = ZxdgToplevelDecorationV1Protocol.DecodeSetMode(message.Body, message.Fds);
                await Toplevel.SetDecorationModeAsync(request.Mode);
                break;
            }
            case 2:
                await Toplevel.SetDecorationModeAsync(null);
                break;
            default:
                throw new WaylandProtocolException(ObjectId, 0,
                    $"Unsupported zxdg_toplevel_decoration_v1 opcode {message.Header.Opcode}.");
        }
    }

    public async ValueTask SendConfigureAsync(ZxdgToplevelDecorationV1Mode mode)
    {
        await ZxdgToplevelDecorationV1EventWriter.ConfigureAsync(Client, ObjectId, mode);
    }

    public override void Destroy()
    {
        if (Destroyed)
            return;

        Toplevel.DetachDecoration(this);
        base.Destroy();
    }
}
