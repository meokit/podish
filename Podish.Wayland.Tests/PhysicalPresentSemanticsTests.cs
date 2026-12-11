using Xunit;
using static Podish.Wayland.Tests.WaylandTestHelpers;

namespace Podish.Wayland.Tests;

public sealed class PhysicalPresentSemanticsTests
{
    [Fact]
    public async Task ReplacedBeforeSubmissionIsDiscardedWithoutTimestamp()
    {
        var tracker = new PhysicalPresentTracker();
        var a = new PhysicalPresentReceipt();
        var b = new PhysicalPresentReceipt();
        tracker.Commit(1, 10, a);
        tracker.Commit(1, 11, b);
        Assert.Equal(new PhysicalPresentResult(1, 10, 0), await a.Completion.WaitAsync(TimeSpan.FromSeconds(1)));
        var batch = tracker.Capture([1]);
        Assert.False(b.Completion.IsCompleted);
        batch.Displayed(246810);
        Assert.Equal(new PhysicalPresentResult(1, 11, 246810), await b.Completion.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Empty(tracker.Capture([1]).Frames);
    }

    [Fact]
    public async Task HiddenAndFailedSubmissionsAreDiscarded()
    {
        var tracker = new PhysicalPresentTracker();
        var a = new PhysicalPresentReceipt();
        var b = new PhysicalPresentReceipt();
        tracker.Commit(1, 10, a);
        tracker.Commit(2, 11, b);
        var batch = tracker.Capture([2]);
        Assert.Equal(new PhysicalPresentResult(1, 10, 0), await a.Completion.WaitAsync(TimeSpan.FromSeconds(1)));
        batch.Discard();
        Assert.Equal(new PhysicalPresentResult(2, 11, 0), await b.Completion.WaitAsync(TimeSpan.FromSeconds(1)));
        batch.Displayed(100);
        Assert.Equal(0UL, (await b.Completion.WaitAsync(TimeSpan.FromSeconds(1))).TimestampNs);
    }

    [Fact]
    public async Task InFlightSubmissionIsNotReassignedToNewLease()
    {
        var tracker = new PhysicalPresentTracker();
        var a = new PhysicalPresentReceipt();
        var b = new PhysicalPresentReceipt();
        tracker.Commit(1, 10, a);
        var first = tracker.Capture([1]);
        tracker.Commit(1, 11, b);
        var second = tracker.Capture([1]);
        first.Displayed(100);
        second.Displayed(200);
        Assert.Equal(new PhysicalPresentResult(1, 10, 100), await a.Completion.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(new PhysicalPresentResult(1, 11, 200), await b.Completion.WaitAsync(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task ProtocolReportsOnlyExactAttachmentAndNeverReleaseOrRefreshTick()
    {
        using var env = new TestEnv();
        await env.InvokeOnSchedulerAsync(async () =>
        {
            var presenter = new PhysicalPresenter();
            var server = new WaylandServer(presenter, enableExplicitSync: true);
            var sent = new List<WaylandOutgoingMessage>();
            var client = server.CreateClient(message =>
            {
                sent.Add(Clone(message));
                return new ValueTask<int>(message.Buffer.Length);
            });

            await SendRequestAsync(client, 1, 1, w => w.WriteNewId(2));
            var globals = ParseGlobals(sent, 2);
            await Bind("wl_compositor", 3);
            await Bind("wl_shm", 4);
            await Bind("wp_presentation", 5);
            await Bind("zwp_linux_explicit_synchronization_v1", 6);
            var clock = sent.Single(m => DecodeHeader(m) is { ObjectId: 5, Opcode: 0 });
            Assert.Equal(1U, new WaylandWireReader(clock.Buffer[8..]).ReadUInt());

            await SendRequestAsync(client, 3, 0, w => w.WriteNewId(7));
            await SendRequestAsync(client, 6, 1, w =>
            {
                w.WriteNewId(8);
                w.WriteObjectId(7);
            });
            var file = env.CreateMemfdLikeFile("physical-present", new string('x', 16));
            await SendRequestAsync(client, 4, 0, w =>
            {
                w.WriteNewId(9);
                w.WriteFd(file);
                w.WriteInt(16);
            });
            await SendRequestAsync(client, 9, 0, w =>
            {
                w.WriteNewId(10);
                w.WriteInt(0);
                w.WriteInt(2);
                w.WriteInt(2);
                w.WriteInt(8);
                w.WriteUInt((uint)WlShmFormat.Xrgb8888);
            });
            await SendRequestAsync(client, 8, 2, w => w.WriteNewId(11));
            await Feedback(12);
            await Attach();
            ulong aLease = presenter.LastFrame!.Value.LeaseToken;
            await server.HandleBufferConsumedAsync(aLease);
            Assert.Contains(sent, m => DecodeHeader(m) is { ObjectId: 11, Opcode: 1 });
            await server.HandlePresentationTickAsync(50);
            await server.HandlePhysicalPresentationAsync();
            Assert.DoesNotContain(sent, m => DecodeHeader(m).ObjectId == 12);

            await Feedback(13);
            await Attach();
            ulong bLease = presenter.LastFrame!.Value.LeaseToken;
            Assert.NotEqual(aLease, bLease);
            await server.HandlePhysicalPresentationAsync();
            Assert.Contains(sent, m => DecodeHeader(m) is { ObjectId: 12, Opcode: 2 });
            Assert.DoesNotContain(sent, m => DecodeHeader(m).ObjectId == 13);

            // The renderer reports in the host monotonic domain; wp_presentation advertises
            // the guest clock, so the boundary subtracts the boot origin. Assert the
            // translation instead of the raw value: a fixed constant here would encode the
            // host origin of whichever machine ran the test.
            ulong physicalTime = Fiberish.Core.MonotonicClock.HostNanoseconds;
            presenter.Tracker.Capture([presenter.LastFrame.Value.SceneSurfaceId]).Displayed(physicalTime);
            await server.HandlePhysicalPresentationAsync();
            var presented = sent.Single(m => DecodeHeader(m) is { ObjectId: 13, Opcode: 1 });
            var reader = new WaylandWireReader(presented.Buffer[8..]);
            ulong seconds = ((ulong)reader.ReadUInt() << 32) | reader.ReadUInt();
            ulong presentedNs = seconds * 1_000_000_000UL + reader.ReadUInt();
            Assert.Equal(Fiberish.Core.MonotonicClock.FromHostNanoseconds(physicalTime), presentedNs);
            // Independent check that the advertised value really is the guest clock:
            // "host now" maps to "guest now", i.e. both are within a scheduling jitter.
            Assert.InRange(
                Math.Abs((long)presentedNs - Fiberish.Core.MonotonicClock.Nanoseconds),
                0L,
                5_000_000_000L);

            await Feedback(14);
            await SendRequestAsync(client, 7, 6, _ => { });
            Assert.Contains(sent, m => DecodeHeader(m) is { ObjectId: 14, Opcode: 2 });
            await server.HandlePresentationTickAsync(100);
            await server.HandlePhysicalPresentationAsync();
            Assert.Single(sent.Where(m => DecodeHeader(m) is { ObjectId: 13, Opcode: 1 }));
            await server.DisconnectClientAsync(client);

            Task Bind(string name, uint id)
            {
                var global = globals.Single(g => g.Interface == name);
                return SendRequestAsync(client, 2, 0, w =>
                {
                    w.WriteUInt(global.Name);
                    w.WriteString(name);
                    w.WriteUInt(1);
                    w.WriteNewId(id);
                });
            }

            Task Feedback(uint id) => SendRequestAsync(client, 5, 1, w =>
            {
                w.WriteObjectId(7);
                w.WriteNewId(id);
            });

            async ValueTask Attach()
            {
                await SendRequestAsync(client, 7, 1, w =>
                {
                    w.WriteObjectId(10);
                    w.WriteInt(0);
                    w.WriteInt(0);
                });
                await SendRequestAsync(client, 7, 6, _ => { });
            }
        });
    }

    private sealed class PhysicalPresenter : IWaylandFramePresenter, IWaylandPhysicalFramePresenter
    {
        internal WaylandShmFrame? LastFrame;
        internal PhysicalPresentTracker Tracker { get; } = new();
        public ValueTask PresentSurfaceAsync(ulong sceneSurfaceId, WaylandShmFrame? frame,
            CancellationToken cancellationToken = default)
        {
            LastFrame = frame;
            if (frame is { } next)
                Tracker.Commit(sceneSurfaceId, next.LeaseToken, next.PhysicalPresent);
            else
                Tracker.Discard(sceneSurfaceId);
            return ValueTask.CompletedTask;
        }
    }
}
