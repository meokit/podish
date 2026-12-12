using Fiberish.VFS;

namespace Podish.Wayland;

// Transport, socket queues and the server's host presentation are deliberately
// separate from this record. Capture only at a daemon dispatch/ingress boundary.
public sealed record WaylandClientCheckpoint
{
    public int Version { get; init; } = 1;
    public uint NextSerial { get; init; }
    public uint NextServerObjectId { get; init; }
    public uint[] RecentInputSerials { get; init; } = [];
    public string? PeerExecutableName { get; init; }
    public string? AppIdHint { get; init; }
    public WaylandServer.OutputInfo? EffectiveOutput { get; init; }
    public List<WaylandCheckpointObject> Objects { get; init; } = [];
}

public sealed record WaylandCheckpointViewportSource(double X, double Y, double Width, double Height);

public sealed record WaylandCheckpointObject
{
    public required string Kind { get; init; }
    public uint Id { get; init; }
    public uint Version { get; init; }
    public uint RelatedId { get; init; }
    public uint? PingSerial { get; init; }
    public uint PendingConfigure { get; init; }
    public uint AckedConfigure { get; init; }
    public uint[] Configures { get; init; } = [];
    public WaylandSurfaceBounds? Geometry { get; init; }
    public WaylandSurfaceBounds? PendingGeometry { get; init; }
    public string? Title { get; init; }
    public string? AppId { get; init; }
    public WaylandApplicationIcon? ApplicationIcon { get; init; }
    public int MinWidth { get; init; }
    public int MinHeight { get; init; }
    public int MaxWidth { get; init; }
    public int MaxHeight { get; init; }
    public bool HasSentNonZeroConfigure { get; init; }
    public bool Used { get; init; }
    public bool ReleasePending { get; init; }
    public uint ExplicitReleaseId { get; init; }
    public int FileId { get; init; } = -1;
    public int Size { get; init; }
    public int Offset { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int Stride { get; init; }
    public WlShmFormat Format { get; init; }
    public ulong SceneId { get; init; }
    public uint BufferId { get; init; }
    public WaylandSurfaceMapping? Mapping { get; init; }
    public uint[] EnteredOutputs { get; init; } = [];
    public WaylandRect[] Damages { get; init; } = [];
    public WaylandRect[] BufferDamages { get; init; } = [];
    public WaylandRect[] RegionAdded { get; init; } = [];
    public WaylandRect[] RegionSubtracted { get; init; } = [];
    public int PendingBufferScale { get; init; } = 1;
    public WlOutputTransform PendingTransform { get; init; }
    public WaylandCheckpointViewportSource? ViewportSource { get; init; }
    public int? ViewportWidth { get; init; }
    public int? ViewportHeight { get; init; }
}

public sealed partial class WaylandClient
{
    /// <summary>Capture a protocol session at a caller-enforced quiescent boundary.
    /// Presented-state flags require a separately validated presenter snapshot.</summary>
    public WaylandClientCheckpoint CaptureCheckpoint(Func<LinuxFile, int>? captureFile = null,
        bool allowPresentedSurface = false, bool allowGpuLoss = false)
    {
        if (IsDisconnecting)
            throw new NotSupportedException("Wayland session is disconnecting.");
        if (allowPresentedSurface && (!Server.Focus.IsCheckpointIdle || Server.Clients.Count != 1 ||
            Objects.All.OfType<WlSurfaceResource>().Count(s => s.CurrentBuffer != null) != 1 ||
            Objects.All.OfType<XdgToplevelResource>().Count() != 1))
            throw new NotSupportedException("Wayland scene has unsupported clients, input focus or multiple presented surfaces.");
        if (allowGpuLoss && !Server.HasOnlyGpuLeaseState(Objects.All.OfType<WlBufferResource>()
                .SelectMany(b => b.CheckpointLeaseTokens)))
            throw new NotSupportedException("Wayland has unaccounted GPU lease or feedback state.");
        var records = new List<WaylandCheckpointObject>();
        foreach (var resource in Objects.All.OrderBy(x => x.ObjectId))
        {
            WaylandCheckpointObject record = resource switch
            {
                WlDisplayResource => Simple(resource, "display"),
                WlRegistryResource => Simple(resource, "registry"),
                WlCompositorResource => Simple(resource, "compositor"),
                WlShmResource => Simple(resource, "shm"),
                WlOutputResource => Simple(resource, "output"),
                WlSeatResource => Simple(resource, "seat"),
                WlRegionResource region => new() { Kind = "region", Id = region.ObjectId, Version = region.Version,
                    RegionAdded = region.Added.ToArray(), RegionSubtracted = region.Subtracted.ToArray() },
                LinuxDmabufResource => Simple(resource, "linux_dmabuf"),
                LinuxBufferParamsResource parameters => parameters.CaptureCheckpoint(),
                LinuxExplicitSyncResource => Simple(resource, "linux_explicit_sync"),
                LinuxSurfaceSyncResource sync when sync.Acquire == null && !sync.Surface.Destroyed => new()
                    { Kind = "linux_surface_sync", Id = sync.ObjectId, Version = sync.Version,
                        RelatedId = sync.Surface.ObjectId },
                LinuxBufferReleaseResource => Simple(resource, "linux_buffer_release"),
                PhysicalPresentationResource => Simple(resource, "physical_presentation"),
                HwcRetirementResource => Simple(resource, "hwc_retirement"),
                ViewporterResource => Simple(resource, "viewporter"),
                FractionalScaleManagerResource => Simple(resource, "fractional_scale_manager"),
                ViewportResource viewport when !viewport.Surface.Destroyed => new()
                    { Kind = "viewport", Id = viewport.ObjectId, Version = viewport.Version, RelatedId = viewport.Surface.ObjectId },
                FractionalScaleResource fractional when !fractional.Surface.Destroyed => new()
                    { Kind = "fractional_scale", Id = fractional.ObjectId, Version = fractional.Version, RelatedId = fractional.Surface.ObjectId },
                WlShmPoolResource pool when captureFile != null => new() { Kind = "shm_pool", Id = pool.ObjectId,
                    Version = pool.Version, FileId = CaptureFile(captureFile, pool.Fd), Size = pool.Size },
                WlBufferResource buffer when captureFile != null => buffer.CaptureCheckpoint(captureFile,
                    Objects.All.OfType<WlSurfaceResource>().Where(s => s.ReferencesBuffer(buffer)).ToArray(), allowGpuLoss),
                WlSurfaceResource surface => surface.CaptureCheckpoint(allowPresentedSurface, allowGpuLoss),
                XdgWmBaseResource wm => wm.CaptureCheckpoint(),
                XdgSurfaceResource xdg => xdg.CaptureCheckpoint(),
                XdgToplevelResource top => top.CaptureCheckpoint(allowPresentedSurface),
                _ => throw new NotSupportedException($"Wayland resource {resource.InterfaceName} cannot be checkpointed.")
            };
            records.Add(record);
        }
        var releaseIds = records.Where(r => r.Kind == "lost_gpu_buffer" && r.ExplicitReleaseId != 0)
            .Select(r => r.ExplicitReleaseId).ToArray();
        if (releaseIds.Distinct().Count() != releaseIds.Length ||
            !releaseIds.Order().SequenceEqual(records.Where(r => r.Kind == "linux_buffer_release").Select(r => r.Id).Order()))
            throw new NotSupportedException("Wayland explicit releases are not accounted by lost GPU buffers.");
        return new WaylandClientCheckpoint { NextSerial = _nextSerial, NextServerObjectId = _nextServerObjectId,
            RecentInputSerials = _recentInputSerials.ToArray(), PeerExecutableName = PeerExecutableName,
            AppIdHint = AppIdHint, EffectiveOutput = _effectiveOutput, Objects = records };
    }

    private static WaylandCheckpointObject Simple(WaylandResource r, string kind) =>
        new() { Kind = kind, Id = r.ObjectId, Version = r.Version };
    private static int CaptureFile(Func<LinuxFile, int> captureFile, LinuxFile file)
    {
        int id = captureFile(file);
        return id >= 0 ? id : throw new NotSupportedException("Wayland shm backing has no file graph ID.");
    }

    /// <summary>Restore into a newly created client before it can receive requests.</summary>
    public void RestoreCheckpoint(WaylandClientCheckpoint snapshot, Func<int, LinuxFile>? restoreFile = null,
        bool allowPresentedSurface = false, bool allowGpuLoss = false)
    {
        if (snapshot == null || snapshot.Version != 1 || snapshot.Objects == null || snapshot.RecentInputSerials == null ||
            snapshot.Objects.Count is < 1 or > 65536 || snapshot.RecentInputSerials.Length > 16 ||
            Objects.All.Count() != 1 || snapshot.Objects.Any(r => r == null || r.Id == 0 || r.Version == 0) ||
            snapshot.Objects.Select(r => r.Id).Distinct().Count() != snapshot.Objects.Count ||
            snapshot.Objects.Count(r => r.Kind == "display") != 1 ||
            snapshot.Objects.Count(r => r.Kind == "display" && r.Id == 1 && r.Version == WlDisplayProtocol.Version) != 1)
            throw new InvalidDataException("Invalid Wayland client checkpoint.");
        _nextSerial = snapshot.NextSerial;
        _nextServerObjectId = snapshot.NextServerObjectId;
        PeerExecutableName = snapshot.PeerExecutableName;
        AppIdHint = snapshot.AppIdHint;
        _effectiveOutput = snapshot.EffectiveOutput;
        foreach (var serial in snapshot.RecentInputSerials) _recentInputSerials.Enqueue(serial);
        // Restore dependencies before their roles, independent of object ID order.
        try
        {
        foreach (var r in snapshot.Objects.Where(r => r.Kind != "display").OrderBy(r => r.Kind switch
                 { "surface" => 1, "xdg_surface" or "linux_surface_sync" or "viewport" or "fractional_scale" => 2, "xdg_toplevel" => 3, _ => 0 }))
        {
            switch (r.Kind)
            {
                case "registry" when r.Version == 1: Register(new WlRegistryResource(this, r.Id, r.Version)); break;
                case "compositor" when r.Version <= WlCompositorProtocol.Version: Register(new WlCompositorResource(this, r.Id, r.Version)); break;
                case "shm" when r.Version <= WlShmProtocol.Version: Register(new WlShmResource(this, r.Id, r.Version)); break;
                case "output" when r.Version <= WlOutputProtocol.Version: Register(new WlOutputResource(this, r.Id, r.Version)); break;
                case "seat" when r.Version <= WlSeatProtocol.Version: Register(new WlSeatResource(this, r.Id, r.Version)); break;
                case "region" when r.Version == 1 && r.RegionAdded != null && r.RegionSubtracted != null:
                    var region = Register(new WlRegionResource(this, r.Id, r.Version));
                    region.Added.AddRange(r.RegionAdded); region.Subtracted.AddRange(r.RegionSubtracted); break;
                case "linux_dmabuf" when r.Version <= ZwpLinuxDmabufV1Protocol.Version &&
                    (Server.GpuBuffersEnabled || Server.LinearPrimeEnabled):
                    Register(new LinuxDmabufResource(this, r.Id, r.Version)); break;
                case "linux_buffer_params" when r.Version <= ZwpLinuxBufferParamsV1Protocol.Version &&
                    (Server.GpuBuffersEnabled || Server.LinearPrimeEnabled):
                    Register(new LinuxBufferParamsResource(this, r.Id, r.Version)).RestoreCheckpoint(r); break;
                case "linux_explicit_sync" when r.Version <= ZwpLinuxExplicitSynchronizationV1Protocol.Version && Server.ExplicitSyncEnabled:
                    Register(new LinuxExplicitSyncResource(this, r.Id, r.Version)); break;
                case "linux_surface_sync" when r.Version <= ZwpLinuxSurfaceSynchronizationV1Protocol.Version && Server.ExplicitSyncEnabled:
                    var syncSurface = Objects.Require<WlSurfaceResource>(r.RelatedId);
                    if (syncSurface.ExplicitSync != null) throw new InvalidDataException("Duplicate Wayland surface synchronization.");
                    syncSurface.ExplicitSync = Register(new LinuxSurfaceSyncResource(this, r.Id, r.Version, syncSurface)); break;
                case "linux_buffer_release" when r.Version == 1 && Server.ExplicitSyncEnabled:
                    Register(new LinuxBufferReleaseResource(this, r.Id)); break;
                case "physical_presentation" when r.Version == 1 && Server.FramePresenter is IWaylandPhysicalFramePresenter:
                    Register(new PhysicalPresentationResource(this, r.Id, r.Version)); break;
                case "hwc_retirement" when r.Version == 1 && Server.FramePresenter is IWaylandPhysicalFramePresenter:
                    Register(new HwcRetirementResource(this, r.Id, r.Version)); break;
                case "viewporter" when r.Version == 1: Register(new ViewporterResource(this, r.Id, r.Version)); break;
                case "fractional_scale_manager" when r.Version == 1: Register(new FractionalScaleManagerResource(this, r.Id, r.Version)); break;
                case "viewport" when r.Version == 1:
                    var viewportSurface = Objects.Require<WlSurfaceResource>(r.RelatedId);
                    if (viewportSurface.Viewport != null) throw new InvalidDataException("Duplicate Wayland viewport.");
                    viewportSurface.Viewport = Register(new ViewportResource(this, r.Id, r.Version, viewportSurface)); break;
                case "fractional_scale" when r.Version == 1:
                    var fractionalSurface = Objects.Require<WlSurfaceResource>(r.RelatedId);
                    if (fractionalSurface.FractionalScale != null) throw new InvalidDataException("Duplicate Wayland fractional scale.");
                    fractionalSurface.FractionalScale = Register(new FractionalScaleResource(this, r.Id, r.Version, fractionalSurface)); break;
                case "shm_pool" when r.Version == 1 && r.Size > 0 && r.FileId >= 0 && restoreFile != null:
                    var poolFile = restoreFile(r.FileId) ?? throw new InvalidDataException("Missing Wayland shm file.");
                    Register(new WlShmPoolResource(this, r.Id, r.Version, poolFile, r.Size)); break;
                case "shm_buffer" when r.Version == 1 && r.FileId >= 0 && r.Offset >= 0 && r.Width > 0 &&
                    r.Height > 0 && r.Stride > 0 && restoreFile != null:
                    var bufferFile = restoreFile(r.FileId) ?? throw new InvalidDataException("Missing Wayland shm file.");
                    var backing = new WlShmPoolResource(this, 0, 1, bufferFile, int.MaxValue);
                    Register(new WlBufferResource(this, r.Id, r.Version, backing, r.Offset, r.Width, r.Height, r.Stride, r.Format)); break;
                case "lost_gpu_buffer" when r.Version == 1 && r.FileId >= 0 && restoreFile != null &&
                    !(r.ReleasePending && r.ExplicitReleaseId != 0):
                    var lostFile = restoreFile(r.FileId) ?? throw new InvalidDataException("Missing lost DMA-BUF file.");
                    Register(new WlBufferResource(this, r.Id, lostFile, r.Width, r.Height, r.Stride,
                        r.ReleasePending, r.ExplicitReleaseId)); break;
                case "surface" when r.Version <= WlSurfaceProtocol.Version:
                    var restoredSurface = Register(new WlSurfaceResource(this, r.Id, r.Version, r.SceneId == 0 ? null : r.SceneId));
                    restoredSurface.RestoreCheckpoint(r, allowPresentedSurface, allowGpuLoss); break;
                case "xdg_wm_base" when r.Version <= XdgWmBaseProtocol.Version:
                    Register(new XdgWmBaseResource(this, r.Id, r.Version)).RestoreCheckpoint(r); break;
                case "xdg_surface" when r.Version <= XdgSurfaceProtocol.Version:
                    var surface = Objects.Require<WlSurfaceResource>(r.RelatedId);
                    var xdg = Register(new XdgSurfaceResource(this, r.Id, r.Version, surface));
                    surface.AttachXdgSurface(xdg); xdg.RestoreCheckpoint(r); break;
                case "xdg_toplevel" when r.Version <= XdgToplevelProtocol.Version:
                    var owner = Objects.Require<XdgSurfaceResource>(r.RelatedId);
                    owner.RestoreToplevel(r); break;
                default: throw new InvalidDataException($"Unsupported Wayland checkpoint object {r.Kind}.");
            }
        }
        var mapped = Objects.All.OfType<WlSurfaceResource>().Where(s => s.CurrentBuffer != null).ToArray();
        var expectedReleases = Objects.All.OfType<WlBufferResource>().Where(b => b.ExplicitReleaseAfterRestore != 0)
            .Select(b => b.ExplicitReleaseAfterRestore).ToArray();
        if (mapped.Length > 1 || (mapped.Length != 0 && Objects.All.OfType<XdgToplevelResource>().Count() != 1) ||
            mapped.Any(s => s.XdgSurface?.Toplevel == null || !s.XdgSurface.IsConfigured) ||
            Objects.All.OfType<WlSurfaceResource>().Any(s => s.HasViewportState && s.Viewport == null) ||
            expectedReleases.Distinct().Count() != expectedReleases.Length ||
            !expectedReleases.Order().SequenceEqual(Objects.All.OfType<LinuxBufferReleaseResource>().Select(r => r.ObjectId).Order()))
            throw new InvalidDataException("Restored mapped Wayland surface has no configured toplevel.");
        }
        catch
        {
            foreach (var resource in Objects.All.Where(r => r.ObjectId != 1).Reverse().ToArray())
                resource.Destroy();
            throw;
        }
    }

    internal async ValueTask ReleaseLostBuffersAfterRestoreAsync()
    {
        foreach (var buffer in Objects.All.OfType<WlBufferResource>().Where(b => b.IsLostGpu).ToArray())
            await buffer.ReleaseLostAfterRestoreAsync();
    }
}

internal sealed partial class LinuxBufferParamsResource
{
    internal WaylandCheckpointObject CaptureCheckpoint()
    {
        if (_file != null) throw new NotSupportedException("Wayland DMA-BUF params contain an unfinished plane.");
        return new() { Kind = "linux_buffer_params", Id = ObjectId, Version = Version, Used = _used };
    }
    internal void RestoreCheckpoint(WaylandCheckpointObject state) => _used = state.Used;
}

internal sealed partial class WlBufferResource
{
    internal WaylandCheckpointObject CaptureCheckpoint(Func<LinuxFile, int> captureFile, WlSurfaceResource[] surfaces,
        bool allowGpuLoss)
    {
        bool gpu = Gpu != null || IsLostGpu;
        bool surfaceReference = surfaces.Length != 0;
        if (surfaces.Length > 1) throw new NotSupportedException("Wayland buffer is referenced by multiple surfaces.");
        LinuxBufferReleaseResource? explicitRelease = null;
        if (_synchronizedShm || (!gpu && _displayLeaseTokens.Count != 0) ||
            (gpu && (_displayLeaseTokens.Count > 1 || (_displayLeaseTokens.Count != 0 && !allowGpuLoss) ||
                (_displayLeaseTokens.Count != 0 && !surfaceReference) ||
                _displayLeaseTokens.Any(id => !Client.Server.TryAbandonGpuLease(id, Client,
                    surfaces.FirstOrDefault()?.CurrentHwcRetirement, out explicitRelease)))))
            throw new NotSupportedException("Wayland buffer has active presentation state.");
        if (gpu && surfaceReference && !allowGpuLoss)
            throw new NotSupportedException("Wayland GPU buffer is still attached to a surface.");
        int fileId = captureFile(File);
        if (fileId < 0) throw new NotSupportedException("Wayland shm backing has no file graph ID.");
        if (gpu)
        {
            return new() { Kind = "lost_gpu_buffer", Id = ObjectId, Version = Version, FileId = fileId,
                Width = Width, Height = Height, Stride = Stride,
                ReleasePending = ReleaseAfterRestore || (_displayLeaseTokens.Count != 0 && explicitRelease == null),
                ExplicitReleaseId = ExplicitReleaseAfterRestore != 0 ? ExplicitReleaseAfterRestore : explicitRelease?.ObjectId ?? 0 };
        }
        return new() { Kind = "shm_buffer", Id = ObjectId, Version = Version, FileId = fileId,
            Offset = Offset, Width = Width, Height = Height, Stride = Stride, Format = Format };
    }
}

internal sealed partial class WlSurfaceResource
{
    internal bool ReferencesBuffer(WlBufferResource buffer) =>
        ReferenceEquals(_current.Buffer, buffer) || ReferenceEquals(_pending.Buffer, buffer);
    internal bool HasViewportState => _pending.ViewportSource != null || _pending.ViewportDestination != null;
    internal WaylandCheckpointObject CaptureCheckpoint(bool allowPresentedSurface, bool allowGpuLoss)
    {
        static bool Empty(WlSurfaceState s) => s.Damages.Count == 0 && s.BufferDamages.Count == 0 && s.FrameCallbacks.Count == 0;
        bool mapped = _current.Buffer != null;
        if ((!allowPresentedSurface && mapped) || !Empty(_pending) || _current.FrameCallbacks.Count != 0 ||
            _current.BufferScale != 1 || _current.Transform != WlOutputTransform.Normal ||
            _current.ViewportSource != null || _current.ViewportDestination != null ||
            !ReferenceEquals(_pending.Buffer, _current.Buffer) || _pendingAttachment ||
            _childSubsurfaces.Count != 0 || _role is not (WlSurfaceRole.None or WlSurfaceRole.Xdg) ||
            ExplicitSync?.Acquire != null || PendingExplicitRelease != null || PendingPresentationFeedback.Count != 0 ||
            PendingHwcRetirement != null || (_currentHwcRetirement != null &&
                (!allowGpuLoss || _current.Buffer?.Gpu == null)) ||
            (mapped && (_current.Buffer!.Destroyed ||
                ((_current.Buffer.Gpu != null || _current.Buffer.IsLostGpu) && !allowGpuLoss) || _mapping == null ||
                XdgSurface?.Toplevel == null)) || (!mapped && _mapping != null) ||
            ((_pending.ViewportSource != null || _pending.ViewportDestination != null) && Viewport == null) ||
            (_role == WlSurfaceRole.Xdg && (XdgSurface == null || XdgSurface.Destroyed)) ||
            (_role == WlSurfaceRole.None && XdgSurface != null))
            throw new NotSupportedException("Wayland surface has pending or presented state.");
        return new() { Kind = "surface", Id = ObjectId, Version = Version, SceneId = SceneSurfaceId,
            BufferId = _current.Buffer?.ObjectId ?? 0, Mapping = _mapping, EnteredOutputs = _enteredOutputIds.ToArray(),
            Damages = _current.Damages.ToArray(), BufferDamages = _current.BufferDamages.ToArray(),
            PendingBufferScale = _pending.BufferScale, PendingTransform = _pending.Transform,
            ViewportSource = _pending.ViewportSource is { } source ? new(source.X, source.Y, source.Width, source.Height) : null,
            ViewportWidth = _pending.ViewportDestination?.Width, ViewportHeight = _pending.ViewportDestination?.Height };
    }
    internal void RestoreCheckpoint(WaylandCheckpointObject r, bool allowPresentedSurface, bool allowGpuLoss)
    {
        if (r.EnteredOutputs == null || r.Damages == null || r.BufferDamages == null ||
            r.EnteredOutputs.Distinct().Count() != r.EnteredOutputs.Length ||
            r.PendingBufferScale <= 0 || (uint)r.PendingTransform > 7 ||
            (r.ViewportWidth.HasValue != r.ViewportHeight.HasValue) || r.ViewportWidth <= 0 || r.ViewportHeight <= 0 ||
            (r.ViewportSource is { } source && (!double.IsFinite(source.X) || !double.IsFinite(source.Y) ||
                !double.IsFinite(source.Width) || !double.IsFinite(source.Height) || source.X < 0 || source.Y < 0 ||
                source.Width <= 0 || source.Height <= 0)) ||
            (r.BufferId == 0) != (r.Mapping == null) ||
            (r.BufferId != 0 && (!allowPresentedSurface || r.SceneId == 0)))
            throw new InvalidDataException("Invalid Wayland surface checkpoint.");
        foreach (uint id in r.EnteredOutputs) { _ = Client.Objects.Require<WlOutputResource>(id); _enteredOutputIds.Add(id); }
        if (r.BufferId != 0)
        {
            var buffer = Client.Objects.Require<WlBufferResource>(r.BufferId);
            if (buffer.IsLostGpu && !allowGpuLoss) throw new InvalidDataException("Lost DMA-BUF cannot restore a presented surface.");
            _pending.Buffer = _current.Buffer = buffer;
        }
        _mapping = r.Mapping;
        _pending.BufferScale = r.PendingBufferScale; _pending.Transform = r.PendingTransform;
        _pending.ViewportSource = r.ViewportSource is { } crop ? new(crop.X, crop.Y, crop.Width, crop.Height) : null;
        _pending.ViewportDestination = r.ViewportWidth is { } w && r.ViewportHeight is { } h ? (w, h) : null;
        _current.Damages.AddRange(r.Damages); _current.BufferDamages.AddRange(r.BufferDamages);
    }
}

internal sealed partial class XdgWmBaseResource
{
    internal WaylandCheckpointObject CaptureCheckpoint() => new() { Kind = "xdg_wm_base", Id = ObjectId,
        Version = Version, PingSerial = LastPingSerial };
    internal void RestoreCheckpoint(WaylandCheckpointObject r) => LastPingSerial = r.PingSerial;
}

internal sealed partial class XdgSurfaceResource
{
    internal WaylandCheckpointObject CaptureCheckpoint()
    {
        if (Popup != null || Surface.Destroyed || Toplevel?.Destroyed == true)
            throw new NotSupportedException("Wayland xdg surface has an unsupported role or destroyed dependency.");
        return new() { Kind = "xdg_surface", Id = ObjectId, Version = Version, RelatedId = Surface.ObjectId,
            Geometry = WindowGeometry, PendingGeometry = _pendingWindowGeometry, PendingConfigure = PendingConfigureSerial,
            AckedConfigure = AckedConfigureSerial, Configures = _outstandingConfigureSerials.ToArray() };
    }
    internal void RestoreCheckpoint(WaylandCheckpointObject r)
    {
        if (r.Configures == null || (r.Configures.Length == 0 ? r.PendingConfigure != 0 : r.PendingConfigure != r.Configures[^1]))
            throw new InvalidDataException("Invalid xdg configure state.");
        WindowGeometry = r.Geometry; _pendingWindowGeometry = r.PendingGeometry;
        PendingConfigureSerial = r.PendingConfigure; AckedConfigureSerial = r.AckedConfigure;
        _outstandingConfigureSerials.AddRange(r.Configures);
    }
    internal void RestoreToplevel(WaylandCheckpointObject r)
    {
        if (Toplevel != null || Popup != null) throw new InvalidDataException("Duplicate xdg role.");
        Toplevel = Client.Register(new XdgToplevelResource(Client, r.Id, r.Version, this));
        Toplevel.RestoreCheckpoint(r);
    }
}

internal sealed partial class XdgToplevelResource
{
    internal WaylandCheckpointObject CaptureCheckpoint(bool allowPresentedSurface)
    {
        if (Parent != null || Activated || IsMaximized || IsMinimized || IsFullscreen || DecorationResource != null ||
            _restoreBounds != null || _beforeFullscreenBounds != null || (IsMapped && !allowPresentedSurface))
            throw new NotSupportedException("Wayland toplevel has active presentation state.");
        return new() { Kind = "xdg_toplevel", Id = ObjectId, Version = Version, RelatedId = Surface.ObjectId,
            Title = Title, AppId = AppId, ApplicationIcon = _applicationIcon,
            MinWidth = MinWidth, MinHeight = MinHeight, MaxWidth = MaxWidth,
            MaxHeight = MaxHeight, HasSentNonZeroConfigure = _hasSentNonZeroConfigure };
    }
    internal void RestoreCheckpoint(WaylandCheckpointObject r)
    {
        if (r.Title == null || r.AppId == null || r.MinWidth < 0 || r.MinHeight < 0 || r.MaxWidth < 0 || r.MaxHeight < 0)
            throw new InvalidDataException("Invalid Wayland toplevel state.");
        Title = r.Title; AppId = r.AppId; _applicationIcon = r.ApplicationIcon; MinWidth = r.MinWidth; MinHeight = r.MinHeight;
        MaxWidth = r.MaxWidth; MaxHeight = r.MaxHeight; _hasSentNonZeroConfigure = r.HasSentNonZeroConfigure;
    }
}
