namespace Fiberish.VFS;

/// <summary>Read-only diagnostics; call at a scheduler boundary while Binder state is stable.</summary>
public static class BinderCheckpointInventory
{
    public static bool Supports(LinuxFile file) => file.OpenedInode is BinderDeviceInode;
    public static string Inspect(LinuxFile file) => file.OpenedInode is BinderDeviceInode binder
        ? binder.InspectCheckpointInventory() : throw new ArgumentException("Not a Binder device file.", nameof(file));
}

internal sealed partial class BinderDeviceInode
{
    internal string InspectCheckpointInventory()
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        void Add(string key, int n = 1)
        {
            if (n != 0) counts[key] = counts.GetValueOrDefault(key) + n;
        }
        var transactions = new HashSet<PendingTransaction>(ReferenceEqualityComparer.Instance);
        var delivered = new HashSet<PendingTransaction>(ReferenceEqualityComparer.Instance);
        var queued = new HashSet<PendingTransaction>(ReferenceEqualityComparer.Instance);
        void Message(Message message, string queue)
        {
            Add($"{queue}.0x{message.Command:x8}");
            if (message.Pending != null) { transactions.Add(message.Pending); queued.Add(message.Pending); }
            if (message.Completes != null) transactions.Add(message.Completes);
            if (message.ReleasedNode != null) Add("message.release_node");
            if (message.OffsetsSize != 0) Add("message.parcel_offsets");
        }
        Add("context.manager", _contextNode == null ? 0 : 1);
        Add("connections", _connections.Count);
        foreach (var c in _connections)
        {
            Add("threads", c.Threads.Count);
            Add("nodes", c.Nodes.Count);
            Add("handles", c.HandlesByNode.Count);
            var alloc = new Dictionary<string, int>();
            c.AccumulateAllocationInventory(alloc);
            foreach (var (key, value) in alloc) Add(key, value);
            foreach (var reference in c.HandlesByNode.Values)
            {
                if (reference.DeathCookie.HasValue) Add($"death.watch.{c.Owner.TGID}->{reference.Node.Owner.OwnerPid}");
                if (reference.DeathPending) Add("death.pending");
                if (reference.ClearPending) Add("death.clear_pending");
                Add("reference.transfer_strong", reference.TransferStrong);
                Add("reference.transfer_weak", reference.TransferWeak);
            }
            foreach (var node in c.Nodes.Values.Concat(_contextNode != null && ReferenceEquals(_contextNode.Owner, c) ? [_contextNode] : []))
            {
                if (node.OneWayInFlight) Add("node.oneway_inflight");
                if (node.StrongAwaitingAck) Add("node.strong_ack");
                if (node.WeakAwaitingAck) Add("node.weak_ack");
                foreach (var message in node.Deferred) Message(message, "queue.deferred");
            }
            foreach (var message in c.Incoming) Message(message, "queue.process");
            foreach (var thread in c.Threads.Values)
            {
                foreach (var message in thread.Messages) Message(message, "queue.thread");
                foreach (var frame in thread.Frames)
                {
                    transactions.Add(frame.Transaction);
                    Add(frame.Outgoing ? "frame.outgoing" : "frame.incoming");
                    if (!frame.Outgoing) delivered.Add(frame.Transaction);
                }
            }
        }
        Add("calls.inflight", transactions.Count);
        Add("calls.delivered", delivered.Count);
        Add("calls.queued", queued.Count);
        Add("calls.other", transactions.Count(t => !delivered.Contains(t) && !queued.Contains(t)));
        return $"device=0x{Rdev:x} " + string.Join(" ", counts.Select(pair => $"{pair.Key}={pair.Value}"));
    }
}
