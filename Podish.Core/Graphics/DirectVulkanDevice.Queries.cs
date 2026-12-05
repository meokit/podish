#if PODISH_NATIVE_VULKAN
namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private static int RecordOcclusion(Device d, CommandBuffer c, ReadOnlySpan<ulong> f)
    {
        bool begin = f[0] == (ulong)DirectVulkanOperation.CmdBeginQuery;
        ulong token = f[2]; uint index = (uint)f[3];
        if (!CanGraphicsRecord(d, c) || !c.InRenderScope || c.QueryActions.Count >= MaxQueryActions ||
            !TrySync(d, token, SyncKind.QueryPool, out var pool) || pool.QueryType != 0 || !QueryRange(pool, index, 1))
            return Poison(c);
        // Multiview queries consume one native slot per selected view.
        // Our single-slot state machine is intentionally single-view only.
        if (c.Rendering is { ViewMask: not 0 } ||
            GetGraphics(d, c.ActiveFramebuffer, GraphicsKind.Framebuffer, out var frame) && frame.ViewMask != 0)
            return Poison(c);
        if (begin)
        {
            // occlusionQueryPrecise remains disabled; one imprecise query
            // inside one render pass/subpass, no inherited or nested queries.
            if (c.ActiveQuery != 0 || (uint)f[4] != 0) return Poison(c);
            ((delegate* unmanaged<nint, ulong, uint, uint, void>)d.CmdBeginQuery)(c.Handle, pool.Handle, index, 0);
            c.ActiveQuery = token; c.ActiveQueryIndex = index;
        }
        else
        {
            if (c.ActiveQuery != token || c.ActiveQueryIndex != index) return Poison(c);
            ((delegate* unmanaged<nint, ulong, uint, void>)d.CmdEndQuery)(c.Handle, pool.Handle, index);
            c.ActiveQuery = 0; c.ActiveQueryIndex = 0;
        }
        c.QueryActions.Add(new(token, index, 1, begin ? QueryActionKind.Begin : QueryActionKind.End));
        c.ImageOperations++;
        return Success;
    }

    private static int RecordQueryCopy(Device d, CommandBuffer c, ReadOnlySpan<ulong> f)
    {
        ulong token = f[2], bufferToken = f[5], offset = f[6], stride = f[8];
        uint first = (uint)f[3], count = (uint)f[4], flags = (uint)f[9];
        if (!CanRecord(d, c) || c.QueryActions.Count >= MaxQueryActions || count is 0 or > MaxSyncBatch ||
            !DirectVulkanCommandBudget.CanAddTransfers(c.TransferRows, c.Transfers.Count, (int)count) ||
            !TrySync(d, token, SyncKind.QueryPool, out var pool) || !QueryRange(pool, first, count) || (flags & ~7u) != 0)
            return Poison(c);
        ulong width = (flags & 1) != 0 ? 8UL : 4UL;
        ulong row = width * ((flags & 4) != 0 ? 2UL : 1UL);
        if (count == 1 && stride == 0) stride = row; // ignored for a single result
        if (stride < row || stride > 4096 || stride % width != 0 || offset % width != 0 ||
            !TryResourceRange(d, bufferToken, offset, (count - 1) * stride + row,
                TransferDestination, out var buffer, out _)) return Poison(c);
        for (int i = 0; i < count; i++)
        {
            if (!TryResourceRange(d, bufferToken, offset + (ulong)i * stride, row, TransferDestination, out _, out var range))
                return Poison(c);
            // The supported query rows are known available at execution.
            // Refresh only each native value/availability row, not its
            // stride padding or unrelated guest staging bytes.
            c.Transfers.Add(new Transfer(null, range)); c.TransferRows++;
        }
        ((delegate* unmanaged<nint, ulong, uint, uint, ulong, ulong, ulong, uint, void>)d.CmdCopyQueryPoolResults)
            (c.Handle, pool.Handle, first, count, buffer.Handle, offset, stride, flags);
        TransferBarrier(d, c);
        c.QueryActions.Add(new(token, first, count, QueryActionKind.Copy, (flags & 2) != 0));
        return Success;
    }

    private static QueryState QueryAfter(QueryActionKind kind) => kind switch
    {
        QueryActionKind.Reset => QueryState.Reset,
        QueryActionKind.Begin => QueryState.Active,
        QueryActionKind.Timestamp or QueryActionKind.End => QueryState.Available,
        _ => QueryState.Uninitialized
    };

    private static QueryState QueryBefore(SyncObject pool, CommandBuffer c, int before, ulong token, uint index, out bool inRecording)
    {
        inRecording = false;
        for (int j = before - 1; j >= 0; j--)
        {
            var action = c.QueryActions[j];
            if (action.Kind != QueryActionKind.Copy && action.Pool == token && index >= action.First &&
                index - action.First < action.Count)
            { inRecording = true; return QueryAfter(action.Kind); }
        }
        return pool.Queries[index];
    }

    private static bool ValidateQueryActions(Device d, CommandBuffer c)
    {
        for (int i = 0; i < c.QueryActions.Count; i++)
        {
            var action = c.QueryActions[i];
            if (!TrySync(d, action.Pool, SyncKind.QueryPool, out var pool)) return false;
            for (uint j = 0; j < action.Count; j++)
            {
                var state = QueryBefore(pool, c, i, action.Pool, action.First + j, out bool inRecording);
                bool valid = action.Kind switch
                {
                    QueryActionKind.Reset => state != QueryState.Active,
                    QueryActionKind.Begin or QueryActionKind.Timestamp => state == QueryState.Reset,
                    QueryActionKind.End => state == QueryState.Active,
                    // WAIT may depend on an earlier completed query in
                    // this ordered stream, never a future query. A no-WAIT
                    // copy only accepts a prior completed submission;
                    // unavailable query results are outside this profile.
                    QueryActionKind.Copy => state == QueryState.Available && (action.Wait || !inRecording),
                    _ => false
                };
                if (!valid) return false;
            }
        }
        return true;
    }

    private static void CommitQueryActions(Device d, CommandBuffer c)
    {
        foreach (var action in c.QueryActions)
            if (action.Kind != QueryActionKind.Copy)
                d.SyncObjects[action.Pool].Queries.AsSpan((int)action.First, (int)action.Count)
                    .Fill(QueryAfter(action.Kind));
    }
}
#endif
