using System.Text.Json;
using Xunit;

namespace Podish.Wayland.Tests;

public sealed class WaylandCheckpointTests
{
    private sealed class NullPresenter : IWaylandFramePresenter
    {
        public ValueTask PresentSurfaceAsync(ulong sceneSurfaceId, WaylandShmFrame? frame,
            CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class GpuPresenter : IWaylandFramePresenter, IWaylandGpuFramePresenter, IWaylandPhysicalFramePresenter
    {
        public bool CanImportGpuBuffer(Fiberish.VFS.DrmScanoutBuffer buffer) => true;
        public ValueTask PresentGpuSurfaceAsync(ulong sceneSurfaceId, WaylandGpuFrame frame)
        {
            frame.PhysicalPresent?.Resolve(sceneSurfaceId, frame.LeaseToken, 1);
            return ValueTask.CompletedTask;
        }
        public ValueTask PresentSurfaceAsync(ulong sceneSurfaceId, WaylandShmFrame? frame,
            CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class FakeGpuBuffer() : Fiberish.VFS.DrmScanoutBuffer(4, 4, 16)
    {
        public override bool Ready => true;
        public override bool Present() => false;
        protected override void Destroy() { }
    }

    [Fact]
    public void UncommittedExplicitReleaseIsRejected()
    {
        var server = new WaylandServer(new NullPresenter(), enableExplicitSync: true);
        var client = server.CreateClient(message => ValueTask.FromResult(message.Buffer.Length));
        client.Register(new LinuxBufferReleaseResource(client, 9));
        Assert.Throws<NotSupportedException>(() => client.CaptureCheckpoint());
    }

    [Fact]
    public void CapturesOnlyTheExplicitReleaseAssociatedWithCurrentGpuLease()
    {
        using var env = new TestEnv();
        env.InvokeOnScheduler(() =>
        {
            var file = env.CreateMemfdLikeFile("gpu-lease", new string('x', 64));
            var server = new WaylandServer(new GpuPresenter(), enableGpuBuffers: true, enableExplicitSync: true);
            var client = server.CreateClient(message => ValueTask.FromResult(message.Buffer.Length));
            client.RestoreCheckpoint(new WaylandClientCheckpoint
            {
                Objects = [new() { Kind = "display", Id = 1, Version = 1 },
                    new() { Kind = "surface", Id = 4, Version = 1, SceneId = 42 },
                    new() { Kind = "xdg_surface", Id = 6, Version = 1, RelatedId = 4, AckedConfigure = 1 },
                    new() { Kind = "xdg_toplevel", Id = 8, Version = 1, RelatedId = 6, Title = "window", AppId = "app" }]
            });
            file.Get();
            client.Register(new WlBufferResource(client, 3, file, new FakeGpuBuffer(), false));
            var surface = client.Objects.Require<WlSurfaceResource>(4);
            surface.ExplicitSync = client.Register(new LinuxSurfaceSyncResource(client, 10, 1, surface));
            surface.PendingExplicitRelease = client.Register(new LinuxBufferReleaseResource(client, 9));
            var retirement = new Podish.Core.Graphics.VirtualGpuFence(env.Scheduler, externallyTimestamped: true);
            surface.PendingHwcRetirement = retirement;
            var attach = new WaylandWireWriter(); attach.WriteObjectId(3); attach.WriteInt(0); attach.WriteInt(0);
            Dispatch(client, attach.ToOutgoingMessage(4, 1));
            Dispatch(client, new WaylandWireWriter().ToOutgoingMessage(4, 6));
            var image = client.CaptureCheckpoint(_ => 0, allowPresentedSurface: true, allowGpuLoss: true);
            var saved = image.Objects.Single(o => o.Id == 3);
            Assert.Equal("lost_gpu_buffer", saved.Kind);
            Assert.False(saved.ReleasePending);
            Assert.Equal(9u, saved.ExplicitReleaseId);
            Assert.Contains(image.Objects, o => o.Id == 9 && o.Kind == "linux_buffer_release");
            Assert.Equal(0, retirement.Status); // Capturing must not signal the live source fence.
            client.Objects.Require(8).Destroy(); client.Objects.Require(4).Destroy(); client.Objects.Require(3).Destroy();
            file.Close();
        });
    }

    [Fact]
    public void ExplicitReleaseOfAbandonedGpuLeaseIsSentOnceBeforeDeleteId()
    {
        using var env = new TestEnv();
        env.InvokeOnScheduler(() =>
        {
            var file = env.CreateMemfdLikeFile("lost-explicit", new string('x', 64));
            var events = new List<WaylandOutgoingMessage>();
            var server = new WaylandServer(new NullPresenter(), enableExplicitSync: true);
            var client = server.CreateClient(message => { events.Add(message); return ValueTask.FromResult(message.Buffer.Length); });
            client.RestoreCheckpoint(new WaylandClientCheckpoint
            {
                Objects = [new() { Kind = "display", Id = 1, Version = 1 },
                    new() { Kind = "lost_gpu_buffer", Id = 3, Version = 1, FileId = 0,
                        Width = 4, Height = 4, Stride = 16, ExplicitReleaseId = 9 },
                    new() { Kind = "surface", Id = 4, Version = 1, SceneId = 42, BufferId = 3,
                        Mapping = new WaylandSurfaceMapping(4, 4, 0, 0, 1, 0, 0, 1) },
                    new() { Kind = "xdg_surface", Id = 6, Version = 1, RelatedId = 4, AckedConfigure = 1 },
                    new() { Kind = "xdg_toplevel", Id = 8, Version = 1, RelatedId = 6, Title = "window", AppId = "app" },
                    new() { Kind = "linux_buffer_release", Id = 9, Version = 1 }]
            }, _ => { file.Get(); return file; }, allowPresentedSurface: true, allowGpuLoss: true);
            client.ReleaseLostBuffersAfterRestoreAsync().AsTask().GetAwaiter().GetResult();
            client.ReleaseLostBuffersAfterRestoreAsync().AsTask().GetAwaiter().GetResult();
            var headers = events.Select(e => WaylandMessageHeader.Decode(e.Buffer)).ToArray();
            Assert.Equal(2, headers.Length);
            Assert.Equal((9u, (ushort)1), (headers[0].ObjectId, headers[0].Opcode));
            Assert.Equal((1u, (ushort)1), (headers[1].ObjectId, headers[1].Opcode));
            Assert.False(client.Objects.TryGet(9, out _));
            client.Objects.Require(8).Destroy(); client.Objects.Require(4).Destroy(); client.Objects.Require(3).Destroy();
            file.Close();
        });
    }

    [Fact]
    public void LostRetiredGpuBufferCanBeDiscardedAndDestroyedWithoutDisconnect()
    {
        using var env = new TestEnv();
        env.InvokeOnScheduler(() =>
        {
            var file = env.CreateMemfdLikeFile("lost-prime", new string('x', 64));
            var events = new List<WaylandOutgoingMessage>();
            var client = new WaylandServer().CreateClient(message => { events.Add(message); return ValueTask.FromResult(message.Buffer.Length); });
            client.RestoreCheckpoint(new WaylandClientCheckpoint
            {
                Objects = [new() { Kind = "display", Id = 1, Version = 1 },
                    new() { Kind = "lost_gpu_buffer", Id = 3, Version = 1, FileId = 0 },
                    new() { Kind = "surface", Id = 4, Version = 1, SceneId = 42 }]
            }, _ => { file.Get(); return file; });
            var attach = new WaylandWireWriter();
            attach.WriteObjectId(3); attach.WriteInt(0); attach.WriteInt(0);
            Dispatch(client, attach.ToOutgoingMessage(4, 1));
            Dispatch(client, new WaylandWireWriter().ToOutgoingMessage(4, 6));
            Assert.Contains(events, e => WaylandMessageHeader.Decode(e.Buffer).ObjectId == 3);
            var saved = client.CaptureCheckpoint(_ => 0);
            Assert.Contains(saved.Objects, r => r.Id == 3 && r.Kind == "lost_gpu_buffer");
            Dispatch(client, new WaylandWireWriter().ToOutgoingMessage(3, 0));
            Assert.False(client.Objects.TryGet(3, out _));
            client.Objects.Require(4).Destroy();
            file.Close();
        });
    }

    private static void Dispatch(WaylandClient client, WaylandOutgoingMessage message)
    {
        var header = WaylandMessageHeader.Decode(message.Buffer);
        client.ProcessMessageAsync(new WaylandIncomingMessage(header,
            message.Buffer[WaylandMessageHeader.SizeInBytes..], [])).AsTask().GetAwaiter().GetResult();
    }

    [Fact]
    public void IdleShmBackingsKeepFileIdentity()
    {
        using var env = new TestEnv();
        env.InvokeOnScheduler(() =>
        {
            var file = env.CreateMemfdLikeFile("checkpoint-shm", new string('x', 128));
            var client = new WaylandServer().CreateClient(_ => ValueTask.FromResult(0));
            client.RestoreCheckpoint(new WaylandClientCheckpoint
            {
                Objects = [new() { Kind = "display", Id = 1, Version = 1 },
                    new() { Kind = "shm_pool", Id = 2, Version = 1, FileId = 0, Size = 128 },
                    new() { Kind = "shm_buffer", Id = 3, Version = 1, FileId = 0,
                        Width = 4, Height = 4, Stride = 16 }]
            }, id =>
            {
                if (id != 0) throw new InvalidDataException();
                file.Get();
                return file;
            });
            var saved = client.CaptureCheckpoint(f => ReferenceEquals(f, file) ? 0 : -1);
            Assert.Equal(new[] { 0, 0 }, saved.Objects.Where(x => x.FileId >= 0).Select(x => x.FileId));
            client.Objects.Require(3).Destroy();
            client.Objects.Require(2).Destroy();
            file.Close();
        });
    }

    [Fact]
    public void PresentedShmSurfaceRequiresExplicitAuthorizationAndKeepsSceneAndBufferIds()
    {
        using var env = new TestEnv();
        env.InvokeOnScheduler(() =>
        {
            var file = env.CreateMemfdLikeFile("checkpoint-presented", new string('x', 128));
            var client = new WaylandServer().CreateClient(_ => ValueTask.FromResult(0));
            var image = new WaylandClientCheckpoint
            {
                Objects = [new() { Kind = "display", Id = 1, Version = 1 },
                    new() { Kind = "shm_buffer", Id = 3, Version = 1, FileId = 0, Width = 4, Height = 4, Stride = 16 },
                    new() { Kind = "surface", Id = 4, Version = 1, SceneId = 42, BufferId = 3,
                        PendingBufferScale = 2, ViewportSource = new WaylandCheckpointViewportSource(0, 0, 2, 2),
                        ViewportWidth = 4, ViewportHeight = 4,
                        Mapping = new WaylandSurfaceMapping(4, 4, 0, 0, 1, 0, 0, 1) },
                    new() { Kind = "viewport", Id = 5, Version = 1, RelatedId = 4 },
                    new() { Kind = "xdg_surface", Id = 6, Version = 1, RelatedId = 4, AckedConfigure = 1 },
                    new() { Kind = "xdg_toplevel", Id = 8, Version = 1, RelatedId = 6, Title = "window", AppId = "app" }]
            };
            client.RestoreCheckpoint(image, _ => { file.Get(); return file; }, allowPresentedSurface: true);
            Assert.Throws<NotSupportedException>(() => client.CaptureCheckpoint(_ => 0));
            var saved = client.CaptureCheckpoint(_ => 0, allowPresentedSurface: true);
            var surface = saved.Objects.Single(x => x.Id == 4);
            Assert.Equal(42ul, surface.SceneId);
            Assert.Equal(3u, surface.BufferId);
            Assert.Equal(image.Objects.Single(x => x.Id == 4).Mapping, surface.Mapping);
            Assert.Equal(2, surface.PendingBufferScale);
            Assert.Equal(image.Objects.Single(x => x.Id == 4).ViewportSource, surface.ViewportSource);
            client.Objects.Require(8).Destroy();
            client.Objects.Require(4).Destroy();
            client.Objects.Require(3).Destroy();
            file.Close();
        });
    }

    [Fact]
    public void ActiveGpuLossKeepsMappedProtocolIdsAndPendingRelease()
    {
        using var env = new TestEnv();
        env.InvokeOnScheduler(() =>
        {
            var file = env.CreateMemfdLikeFile("lost-gpu", new string('x', 64));
            var events = new List<WaylandOutgoingMessage>();
            var client = new WaylandServer().CreateClient(message => { events.Add(message); return ValueTask.FromResult(message.Buffer.Length); });
            var image = new WaylandClientCheckpoint
            {
                Objects = [new() { Kind = "display", Id = 1, Version = 1 },
                    new() { Kind = "lost_gpu_buffer", Id = 3, Version = 1, FileId = 0,
                        Width = 4, Height = 4, Stride = 16, ReleasePending = true },
                    new() { Kind = "surface", Id = 4, Version = 1, SceneId = 42, BufferId = 3,
                        Mapping = new WaylandSurfaceMapping(4, 4, 0, 0, 1, 0, 0, 1) },
                    new() { Kind = "xdg_surface", Id = 6, Version = 1, RelatedId = 4, AckedConfigure = 1 },
                    new() { Kind = "xdg_toplevel", Id = 8, Version = 1, RelatedId = 6, Title = "window", AppId = "app" }]
            };
            client.RestoreCheckpoint(image, _ => { file.Get(); return file; }, allowPresentedSurface: true, allowGpuLoss: true);
            Dispatch(client, new WaylandWireWriter().ToOutgoingMessage(4, 6));
            Assert.Empty(events); // A commit of the still-lost current buffer is discarded, not presented or re-released.
            Assert.Throws<NotSupportedException>(() => client.CaptureCheckpoint(_ => 0, allowPresentedSurface: true));
            var saved = client.CaptureCheckpoint(_ => 0, allowPresentedSurface: true, allowGpuLoss: true);
            Assert.True(saved.Objects.Single(o => o.Id == 3).ReleasePending);
            Assert.Equal(3u, saved.Objects.Single(o => o.Id == 4).BufferId);
            client.Objects.Require(8).Destroy(); client.Objects.Require(4).Destroy(); client.Objects.Require(3).Destroy();
            file.Close();
        });
    }

    [Fact]
    public async Task RestoresIdleXdgObjectsAndConfigureSerials()
    {
        var server = new WaylandServer();
        var source = server.CreateClient(_ => ValueTask.FromResult(0));
        source.RestoreCheckpoint(new WaylandClientCheckpoint
        {
            NextSerial = 9, NextServerObjectId = 0xfeffffff,
            Objects =
            [
                new() { Kind = "display", Id = 1, Version = 1 },
                new() { Kind = "registry", Id = 2, Version = 1 },
                new() { Kind = "compositor", Id = 3, Version = 1 },
                new() { Kind = "surface", Id = 4, Version = 1, SceneId = 42 },
                new() { Kind = "xdg_wm_base", Id = 5, Version = 1, PingSerial = 2 },
                new() { Kind = "xdg_surface", Id = 6, Version = 1, RelatedId = 4,
                    PendingConfigure = 7, Configures = [7] },
                new() { Kind = "xdg_toplevel", Id = 8, Version = 1, RelatedId = 6, Title = "window", AppId = "app" }
            ]
        });
        var json = JsonSerializer.Serialize(source.CaptureCheckpoint());
        var restored = new WaylandServer().CreateClient(_ => ValueTask.FromResult(0));
        restored.RestoreCheckpoint(JsonSerializer.Deserialize<WaylandClientCheckpoint>(json)!);
        Assert.Equal(9u, restored.NextSerial());
        Assert.Equal("xdg_toplevel", restored.Objects.Require(8).InterfaceName);
        var writer = new WaylandWireWriter();
        writer.WriteUInt(7);
        var message = writer.ToOutgoingMessage(6, 4);
        var header = WaylandMessageHeader.Decode(message.Buffer);
        await restored.ProcessMessageAsync(new WaylandIncomingMessage(header,
            message.Buffer[WaylandMessageHeader.SizeInBytes..], []));
        Assert.Empty(restored.CaptureCheckpoint().Objects.Single(x => x.Id == 6).Configures);
    }

    [Fact]
    public void RejectsUnknownResourceRatherThanDroppingIt()
    {
        var client = new WaylandServer().CreateClient(_ => ValueTask.FromResult(0));
        Assert.Throws<InvalidDataException>(() => client.RestoreCheckpoint(new WaylandClientCheckpoint
        {
            Objects = [new() { Kind = "display", Id = 1, Version = 1 },
                new() { Kind = "unknown", Id = 2, Version = 1 }]
        }));
    }
}
