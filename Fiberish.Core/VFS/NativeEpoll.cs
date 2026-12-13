#if FIBER_NATIVE_KERNEL
using System.Collections;
using System.Runtime.InteropServices;
using Fiberish.Core;
using Fiberish.Native;
using Microsoft.Win32.SafeHandles;
using IBlockedWaiter = Fiberish.VFS.EpollInode.IBlockedWaiter;

namespace Fiberish.VFS;

// Owner-thread adapter. Managed dictionaries root the driver and continuation
// objects by immutable token. Rust never stores references to either object.
internal sealed class NativeEpoll
{
    private sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Handle() : base(true) => SetHandle(fk_epoll_new());
        protected override bool ReleaseHandle() { fk_epoll_free(handle); return true; }
    }

    private readonly Handle _state = new();
    private readonly Dictionary<ulong, EpollItem> _items = [];
    private ulong _nextToken;

    internal enum Queue { Ready, Deferred, Waiters }
    internal enum FollowUp : uint { None, Poll, ArmEdge, Requeue }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Watch
    {
        internal ulong Data;
        internal uint Events;
        internal short Observed;
        internal byte Ready;
        internal byte Disabled;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Delivery
    {
        internal ulong Data;
        internal uint Events;
        internal FollowUp Next;
    }

    internal void Add(EpollItem item, uint events, ulong data)
    {
        item.Native = this;
        item.Token = checked(++_nextToken);
        if (fk_epoll_ctl(_state, item.Token, LinuxConstants.EPOLL_CTL_ADD, events, data) == 0)
            throw new InvalidOperationException("Duplicate epoll watch token.");
        _items.Add(item.Token, item);
    }

    internal bool Modify(EpollItem item, uint events, ulong data) =>
        fk_epoll_ctl(_state, item.Token, LinuxConstants.EPOLL_CTL_MOD, events, data) != 0;

    internal void Remove(EpollItem item)
    {
        fk_epoll_ctl(_state, item.Token, LinuxConstants.EPOLL_CTL_DEL, 0, 0);
        _items.Remove(item.Token);
    }

    internal Watch View(ulong token)
    {
        fk_epoll_view(_state, token, out var watch);
        return watch;
    }

    internal void Restore(EpollItem item, short observed, bool disarmed) =>
        fk_epoll_restore(_state, item.Token, observed, disarmed ? (byte)1 : (byte)0);

    internal bool Observe(EpollItem item, short sample, bool risingOnly) =>
        fk_epoll_observe(_state, item.Token, sample, risingOnly ? 1 : 0) != 0;

    internal Delivery Harvest(EpollItem item, short sample)
    {
        fk_epoll_harvest(_state, item.Token, sample, item.PersistentNotifications ? 1 : 0, out var delivery);
        return delivery;
    }

    internal sealed class WatchQueue(NativeEpoll owner, Queue kind) : IEnumerable<EpollItem>
    {
        internal int Count => checked((int)fk_epoll_count(owner._state, kind));
        internal EpollItem this[int index] => owner._items[fk_epoll_at(owner._state, kind, (nuint)index)];
        internal bool Add(EpollItem item) => fk_epoll_push(owner._state, kind, item.Token) != 0;
        internal EpollItem Dequeue() => owner._items[fk_epoll_pop_deferred(owner._state)];
        internal void Clear() => fk_epoll_clear(owner._state, kind);

        public IEnumerator<EpollItem> GetEnumerator()
        {
            for (int i = 0, n = Count; i < n; i++) yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    internal sealed record WaitNode(ulong Token, IBlockedWaiter Value);

    internal sealed class WaitQueue(NativeEpoll owner) : IEnumerable<IBlockedWaiter>
    {
        private readonly Dictionary<ulong, WaitNode> _nodes = [];
        internal int Count => checked((int)fk_epoll_count(owner._state, Queue.Waiters));
        internal WaitNode? First => _nodes.GetValueOrDefault(fk_epoll_at(owner._state, Queue.Waiters, 0));

        internal WaitNode AddLast(IBlockedWaiter waiter)
        {
            var node = new WaitNode(checked(++owner._nextToken), waiter);
            _nodes.Add(node.Token, node);
            fk_epoll_push(owner._state, Queue.Waiters, node.Token);
            return node;
        }

        internal void Remove(WaitNode node)
        {
            fk_epoll_cancel_wait(owner._state, node.Token);
            _nodes.Remove(node.Token);
        }

        public IEnumerator<IBlockedWaiter> GetEnumerator()
        {
            for (int i = 0, n = Count; i < n; i++)
                yield return _nodes[fk_epoll_at(owner._state, Queue.Waiters, (nuint)i)].Value;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private const string Lib = NativeKernel.Library;
    [DllImport(Lib)] private static extern nint fk_epoll_new();
    [DllImport(Lib)] private static extern void fk_epoll_free(nint state);
    [DllImport(Lib)] private static extern int fk_epoll_ctl(Handle state, ulong key, int op, uint events, ulong data);
    [DllImport(Lib)] private static extern void fk_epoll_view(Handle state, ulong key, out Watch watch);
    [DllImport(Lib)] private static extern void fk_epoll_restore(Handle state, ulong key, short observed, byte disabled);
    [DllImport(Lib)] private static extern int fk_epoll_observe(Handle state, ulong key, short sample, int risingOnly);
    [DllImport(Lib)] private static extern void fk_epoll_harvest(Handle state, ulong key, short sample, int persistent, out Delivery delivery);
    [DllImport(Lib)] private static extern nuint fk_epoll_count(Handle state, Queue queue);
    [DllImport(Lib)] private static extern ulong fk_epoll_at(Handle state, Queue queue, nuint index);
    [DllImport(Lib)] private static extern int fk_epoll_push(Handle state, Queue queue, ulong key);
    [DllImport(Lib)] private static extern ulong fk_epoll_pop_deferred(Handle state);
    [DllImport(Lib)] private static extern void fk_epoll_cancel_wait(Handle state, ulong key);
    [DllImport(Lib)] private static extern void fk_epoll_clear(Handle state, Queue queue);
}
#endif
