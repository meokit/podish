using Fiberish.Core;
using Fiberish.Native;
using Fiberish.Syscalls;
using Fiberish.VFS;

namespace Podish.Core.Graphics;

internal sealed partial class VirtioGpuNode
{
    internal sealed class Context(VenusRenderer renderer, uint id, uint ringCount, uint capset)
    {
        private readonly Lock _gate = new();
        private readonly object _timeline = new();
        private readonly ulong[] _nextFence = new ulong[ringCount];
        private readonly LinkedList<(ulong Sequence, VirtualGpuFence Fence)>?[] _pending =
            new LinkedList<(ulong, VirtualGpuFence)>[ringCount];
        private int _refs = 1;

        internal VenusRenderer Renderer { get; } = renderer;
        internal uint Id { get; } = id;
        internal uint RingCount { get; } = ringCount;
        internal bool IsVirgl { get; } = capset != VenusRenderer.CapsetId;

        internal void Retain() => Interlocked.Increment(ref _refs);

        internal void Release()
        {
            if (Interlocked.Decrement(ref _refs) != 0) return;
            Renderer.DestroyContext(this);
            for (uint ring = 0; ring < RingCount; ring++) Retire(ring, ulong.MaxValue);
        }

        internal VirtualGpuFence? CreateFence(uint ring, KernelScheduler scheduler)
        {
            LinkedListNode<(ulong Sequence, VirtualGpuFence Fence)> submission;
            lock (_gate)
            {
                var sequence = ++_nextFence[ring];
                var pending = _pending[ring] ??= new LinkedList<(ulong, VirtualGpuFence)>();
                submission = pending.AddLast((sequence, new VirtualGpuFence(scheduler, _timeline, ring, sequence, legacyVenus: true)));
            }

            if (Renderer.SubmitFence(this, ring, submission.Value.Sequence)) return submission.Value.Fence;
            // A failed submission must not retire preceding fences on this ring.
            lock (_gate) submission.List?.Remove(submission);
            return null;
        }

        internal void Retire(uint ring, ulong sequence)
        {
            if (ring >= RingCount) return;
            lock (_gate)
            {
                var pending = _pending[ring];
                while (pending?.First is { } next && next.Value.Sequence <= sequence)
                {
                    pending.RemoveFirst();
                    next.Value.Fence.Signal();
                }
            }
        }
    }

    private static int Execute(OpenFile open, FiberTask task, ulong arg, Span<byte> data, int size)
    {
        const uint fenceIn = 1, fenceOut = 2, ringIndex = 4;
        var flags = U32(data, 0);
        if (open.Context is not { } context || (flags & ~(fenceIn | fenceOut | ringIndex)) != 0 ||
            U32(data, 40) != 0 || U32(data, 44) != 0)
            return Invalid;

        var ring = (flags & ringIndex) != 0 ? U32(data, 32) : 0;
        if (ring >= context.RingCount) return Invalid;
        if ((flags & fenceIn) != 0)
        {
            var input = task.Process.Syscalls.GetFD((int)U32(data, 28), task);
            if (input == null) return -(int)Errno.EBADF;
            if (VirtualGpuSyncFile.GetFence(input) is not { } fenceInValue) return Invalid;
            var wait = fenceInValue.Wait();
            if (wait != 0) return wait;
        }

        var handles = U32(data, 24);
        if (handles > 4096) return Invalid;
        Span<byte> entries = handles <= 64 ? stackalloc byte[(int)handles * 4] : new byte[handles * 4];
        if (handles != 0 && !Read(task.CPU, U64(data, 16), entries)) return Fault;
        for (var offset = 0; offset < entries.Length; offset += 4)
            if (!open.Handles.ContainsKey(U32(entries, offset))) return Missing;

        var rc = Submit(context, task.CPU, U64(data, 8), U32(data, 4));
        if (rc != 0 || ((flags & fenceOut) == 0 && handles == 0)) return rc;

        var fence = context.CreateFence(ring, task.CommonKernel);
        if (fence == null) return Invalid;
        for (var offset = 0; offset < entries.Length; offset += 4)
            open.Handles[U32(entries, offset)].Resource.LastFence = fence;

        if ((flags & fenceOut) == 0) return 0;
        return WriteFd(task, arg, data[..size], 28, VirtualGpuSyncFile.CreateFenceFd(task, fence));
    }

    private static int WriteFd(FiberTask task, ulong arg, Span<byte> data, int offset, int fd) =>
        VirtualGpuSyncFile.WriteFd(task, arg, data, offset, fd);
}
