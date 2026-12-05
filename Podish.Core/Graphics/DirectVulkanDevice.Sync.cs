#if PODISH_NATIVE_VULKAN
using System.Runtime.InteropServices;
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const int MaxSyncObjects = 64, MaxSyncBatch = 8, MaxQueries = 64, MaxQueryActions = 64;
    private const int NotReady = 1;

    private enum SyncKind : byte { Fence, Semaphore, Event, QueryPool, TimelineSemaphore }
    private enum QueryState : byte { Uninitialized, Reset, Active, Available }
    private enum QueryActionKind : byte { Reset, Timestamp, Begin, End, Copy }

    private sealed class SyncObject(ulong handle, SyncKind kind, int queryCount, uint queryType)
    {
        internal readonly ulong Handle = handle;
        internal readonly SyncKind Kind = kind;
        internal readonly uint QueryType = queryType;
        // Binary semaphore state is authoritative only after a completed
        // synchronous submit. Fence and event status come from the driver.
        internal bool Signaled;
        internal ulong EventStage; // source stage of an unambiguous completed signal (0 = reset/unknown)
        internal EventDependency2? EventDependency;
        internal readonly QueryState[] Queries = new QueryState[queryCount];
    }

    private readonly record struct QueryAction(ulong Pool, uint First, uint Count, QueryActionKind Kind, bool Wait = false);

    private sealed partial class Device
    {
        internal readonly Dictionary<ulong, SyncObject> SyncObjects = [];
        internal uint TimestampBits;
        internal nint CreateFence, DestroyFence, ResetFences, GetFenceStatus, WaitForFences;
        internal nint CreateSemaphore, DestroySemaphore, CreateEvent, DestroyEvent, GetEventStatus, SetEvent, ResetEvent;
        internal nint CreateQueryPool, DestroyQueryPool, GetQueryPoolResults, CmdResetQueryPool, CmdWriteTimestamp;
        internal nint CmdBeginQuery, CmdEndQuery, CmdCopyQueryPoolResults;
    }

    private static bool InitializeSync(Session s, Device d, uint timestampBits)
    {
        d.TimestampBits = timestampBits;
        d.CreateFence = DeviceProc(s, d.Handle, "vkCreateFence\0"u8);
        d.DestroyFence = DeviceProc(s, d.Handle, "vkDestroyFence\0"u8);
        d.ResetFences = DeviceProc(s, d.Handle, "vkResetFences\0"u8);
        d.GetFenceStatus = DeviceProc(s, d.Handle, "vkGetFenceStatus\0"u8);
        d.WaitForFences = DeviceProc(s, d.Handle, "vkWaitForFences\0"u8);
        d.CreateSemaphore = DeviceProc(s, d.Handle, "vkCreateSemaphore\0"u8);
        d.DestroySemaphore = DeviceProc(s, d.Handle, "vkDestroySemaphore\0"u8);
        d.CreateEvent = DeviceProc(s, d.Handle, "vkCreateEvent\0"u8);
        d.DestroyEvent = DeviceProc(s, d.Handle, "vkDestroyEvent\0"u8);
        d.GetEventStatus = DeviceProc(s, d.Handle, "vkGetEventStatus\0"u8);
        d.SetEvent = DeviceProc(s, d.Handle, "vkSetEvent\0"u8);
        d.ResetEvent = DeviceProc(s, d.Handle, "vkResetEvent\0"u8);
        d.CreateQueryPool = DeviceProc(s, d.Handle, "vkCreateQueryPool\0"u8);
        d.DestroyQueryPool = DeviceProc(s, d.Handle, "vkDestroyQueryPool\0"u8);
        d.GetQueryPoolResults = DeviceProc(s, d.Handle, "vkGetQueryPoolResults\0"u8);
        d.CmdResetQueryPool = DeviceProc(s, d.Handle, "vkCmdResetQueryPool\0"u8);
        d.CmdWriteTimestamp = DeviceProc(s, d.Handle, "vkCmdWriteTimestamp\0"u8);
        d.CmdBeginQuery = DeviceProc(s, d.Handle, "vkCmdBeginQuery\0"u8);
        d.CmdEndQuery = DeviceProc(s, d.Handle, "vkCmdEndQuery\0"u8);
        d.CmdCopyQueryPoolResults = DeviceProc(s, d.Handle, "vkCmdCopyQueryPoolResults\0"u8);
        return d.CreateFence != 0 && d.DestroyFence != 0 && d.ResetFences != 0 &&
            d.GetFenceStatus != 0 && d.WaitForFences != 0 && d.CreateSemaphore != 0 &&
            d.DestroySemaphore != 0 && d.CreateEvent != 0 && d.DestroyEvent != 0 &&
            d.GetEventStatus != 0 && d.SetEvent != 0 && d.ResetEvent != 0 &&
            d.CreateQueryPool != 0 && d.DestroyQueryPool != 0 && d.GetQueryPoolResults != 0 &&
            d.CmdResetQueryPool != 0 && d.CmdWriteTimestamp != 0 && d.CmdBeginQuery != 0 && d.CmdEndQuery != 0 &&
            d.CmdCopyQueryPoolResults != 0 && InitializeEvents(s, d);
    }

    private static bool TrySync(Device d, ulong token, SyncKind kind, out SyncObject obj)
    {
        if (d.SyncObjects.TryGetValue(token, out var found) && found.Kind == kind)
        {
            obj = found;
            return true;
        }
        obj = null!;
        return false;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct SyncCreateInfo
    {
        [FieldOffset(0)] internal uint SType;
        [FieldOffset(8)] internal void* Next;
        [FieldOffset(16)] internal uint Flags;
        [FieldOffset(20)] internal uint QueryType;
        [FieldOffset(24)] internal uint QueryCount;
    }

    private int CreateSync(Session s, Device d, FiberTask task, SyncKind kind, ulong address,
        ulong allocator, ulong output)
    {
        if (d.Lost) return DeviceLost;
        if (allocator != 0 || d.SyncObjects.Count >= MaxSyncObjects) return InitializationFailed;
        Span<byte> bytes = stackalloc byte[kind == SyncKind.QueryPool ? 32 : 24];
        Read(task, address, bytes);
        uint type = kind switch
        {
            SyncKind.Fence => 8, SyncKind.Semaphore => 9, SyncKind.Event => 10, _ => 11
        };
        uint flags = U32(bytes, 16);
        if (U32(bytes, 0) != type || (flags & ~(kind == SyncKind.Fence ? 1u : 0u)) != 0)
            return InitializationFailed;
        Span<byte> semaphoreType = stackalloc byte[32];
        if (U64(bytes, 8) != 0)
        {
            if (kind != SyncKind.Semaphore || (d.Extensions & GuestExtension.TimelineSemaphore) == 0 ||
                !ReadPromotedInput(task, U64(bytes, 8), DirectVulkanStruct.SemaphoreTypeCreateInfo, semaphoreType) ||
                U32(semaphoreType, 16) > 1) return FeatureNotPresent;
            if (U32(semaphoreType, 16) == 1)
            {
                if (!d.TimelineEnabled) return FeatureNotPresent;
                kind = SyncKind.TimelineSemaphore;
            }
            else if (U64(semaphoreType, 24) != 0) return InitializationFailed;
        }
        var ci = new SyncCreateInfo { SType = type, Flags = flags };
        if (kind == SyncKind.QueryPool)
        {
            ci.QueryType = U32(bytes, 20);
            ci.QueryCount = U32(bytes, 24);
            // Imprecise core occlusion and native timestamp; no optional
            // pipeline statistics or extension query pools.
            if (ci.QueryType == 0 ? (d.QueueFlags & 1) == 0 : ci.QueryType != 2 || d.TimestampBits == 0)
                return FeatureNotPresent;
            if (ci.QueryCount is 0 or > MaxQueries || U32(bytes, 28) != 0) return InitializationFailed;
        }
        WriteToken(task, output, 0);
        ulong token = Token((uint)s.Token);
        nint create = kind switch
        {
            SyncKind.Fence => d.CreateFence, SyncKind.Semaphore or SyncKind.TimelineSemaphore => d.CreateSemaphore,
            SyncKind.Event => d.CreateEvent, _ => d.CreateQueryPool
        };
        ulong handle = 0;
        int rc;
        fixed (byte* node = semaphoreType)
        {
            if (kind == SyncKind.TimelineSemaphore) ci.Next = node;
            rc = ((delegate* unmanaged<nint, SyncCreateInfo*, void*, ulong*, int>)create)
                (d.Handle, &ci, null, &handle);
        }
        if (rc != Success) return rc;
        if (handle == 0) return InitializationFailed;
        try
        {
            d.SyncObjects.Add(token, new SyncObject(handle, kind, (int)ci.QueryCount, ci.QueryType));
            WriteToken(task, output, token);
        }
        catch
        {
            d.SyncObjects.Remove(token);
            DestroyNativeSync(d, kind, handle);
            throw;
        }
        return Success;
    }

    private static void DestroyNativeSync(Device d, SyncKind kind, ulong handle)
    {
        nint destroy = kind switch
        {
            SyncKind.Fence => d.DestroyFence, SyncKind.Semaphore or SyncKind.TimelineSemaphore => d.DestroySemaphore,
            SyncKind.Event => d.DestroyEvent, _ => d.DestroyQueryPool
        };
        ((delegate* unmanaged<nint, ulong, void*, void>)destroy)(d.Handle, handle, null);
    }

    private static int DestroySync(Device d, SyncKind kind, ulong token, ulong allocator)
    {
        if (allocator != 0) return InitializationFailed;
        if (token == 0) return Success;
        if (PendingSync(d, token) || PendingFenceWait(d, token)) return InitializationFailed;
        if (!TrySync(d, token, kind, out var obj))
        {
            if (kind != SyncKind.Semaphore || !TrySync(d, token, SyncKind.TimelineSemaphore, out obj)) return InitializationFailed;
            kind = SyncKind.TimelineSemaphore;
        }
        if (kind == SyncKind.TimelineSemaphore) CancelTimelineWaits(d, InitializationFailed, token);
        if (kind is SyncKind.Fence or SyncKind.Semaphore)
            foreach (var image in d.Images.Values)
                if (image.Imported?.PendingAcquire is { } acquire &&
                    (kind == SyncKind.Fence ? acquire.FenceToken == token : acquire.SemaphoreToken == token))
                    acquire.CancelLocked();
        d.SyncObjects.Remove(token);
        if (kind == SyncKind.QueryPool)
            foreach (var command in d.Commands.Values)
                foreach (var action in command.QueryActions)
                    if (action.Pool == token) { command.State = CommandState.Invalid; break; }
        if (kind == SyncKind.Event)
            foreach (var command in d.Commands.Values)
                foreach (var action in command.EventActions)
                    if (action.Token == token || action.WaitTokens?.Contains(token) == true)
                    { command.State = CommandState.Invalid; break; }
        DestroyNativeSync(d, kind, obj.Handle);
        return Success;
    }

    private static void CloseSyncObjects(Device d)
    {
        foreach (var obj in d.SyncObjects.Values) DestroyNativeSync(d, obj.Kind, obj.Handle);
        d.SyncObjects.Clear();
    }

    private static bool TranslateSyncArray(Device d, FiberTask task, ulong address, uint count,
        SyncKind kind, Span<ulong> tokens, Span<ulong> handles)
    {
        if (count > MaxSyncBatch || count > tokens.Length || count > handles.Length) return false;
        if (count == 0) return true;
        Read(task, address, MemoryMarshal.AsBytes(tokens[..(int)count]));
        for (int i = 0; i < count; i++)
        {
            if (tokens[..i].Contains(tokens[i]) || !TrySync(d, tokens[i], kind, out var obj)) return false;
            handles[i] = obj.Handle;
        }
        return true;
    }

    private static int FenceBatch(Device d, FiberTask task, bool wait, uint count, ulong address,
        ulong all, ulong timeout)
    {
        if (count == 0 || (wait && all > 1)) return InitializationFailed;
        Span<ulong> tokens = stackalloc ulong[MaxSyncBatch], handles = stackalloc ulong[MaxSyncBatch];
        if (!TranslateSyncArray(d, task, address, count, SyncKind.Fence, tokens, handles)) return InitializationFailed;
        fixed (ulong* native = handles)
        {
            if (!wait)
            {
                foreach (ulong token in tokens[..(int)count])
                    if (PendingSync(d, token) || PendingFenceWait(d, token)) return InitializationFailed;
                return ((delegate* unmanaged<nint, uint, ulong*, int>)d.ResetFences)(d.Handle, count, native);
            }
            // No other queue can progress under the synchronous owner gate.
            // Do not hold it indefinitely (or pretend an unsignaled fence is
            // signaled). Long waits are allowed only when already satisfied.
            int ready = 0;
            for (int i = 0; i < count; i++)
            {
                int rc = ((delegate* unmanaged<nint, ulong, int>)d.GetFenceStatus)(d.Handle, handles[i]);
                if (rc == Success) ready++;
                else if (rc != NotReady) return rc;
            }
            // A completed driver status already satisfies the wait. In
            // particular waitAny must not wait for the other fences.
            if (all != 0 ? ready == count : ready != 0) return Success;
            if (timeout > 100_000_000) return InitializationFailed;
            return ((delegate* unmanaged<nint, uint, ulong*, uint, ulong, int>)d.WaitForFences)
                (d.Handle, count, native, (uint)all, timeout);
        }
    }

    private int DispatchSync(Session s, Device d, FiberTask task, ReadOnlySpan<ulong> f)
    {
        var op = (DirectVulkanOperation)f[0];
        switch (op)
        {
            case DirectVulkanOperation.CreateFence: return CreateSync(s, d, task, SyncKind.Fence, f[2], f[3], f[4]);
            case DirectVulkanOperation.CreateSemaphore: return CreateSync(s, d, task, SyncKind.Semaphore, f[2], f[3], f[4]);
            case DirectVulkanOperation.CreateEvent: return CreateSync(s, d, task, SyncKind.Event, f[2], f[3], f[4]);
            case DirectVulkanOperation.CreateQueryPool: return CreateSync(s, d, task, SyncKind.QueryPool, f[2], f[3], f[4]);
            case DirectVulkanOperation.DestroyFence: return DestroySync(d, SyncKind.Fence, f[2], f[3]);
            case DirectVulkanOperation.DestroySemaphore: return DestroySync(d, SyncKind.Semaphore, f[2], f[3]);
            case DirectVulkanOperation.DestroyEvent: return DestroySync(d, SyncKind.Event, f[2], f[3]);
            case DirectVulkanOperation.DestroyQueryPool: return DestroySync(d, SyncKind.QueryPool, f[2], f[3]);
        }
        if (d.Lost) return DeviceLost;
        switch (op)
        {
            case DirectVulkanOperation.ResetFences: return FenceBatch(d, task, false, (uint)f[2], f[3], 0, 0);
            case DirectVulkanOperation.WaitForFences: return FenceBatch(d, task, true, (uint)f[2], f[3], (uint)f[4], f[5]);
            case DirectVulkanOperation.GetFenceStatus:
                if (!TrySync(d, f[2], SyncKind.Fence, out var fence)) return InitializationFailed;
                return DeferredFenceStatus(d, f[2], fence);
            case DirectVulkanOperation.GetEventStatus:
            case DirectVulkanOperation.SetEvent:
            case DirectVulkanOperation.ResetEvent:
                if (!TrySync(d, f[2], SyncKind.Event, out var ev)) return InitializationFailed;
                return HostEvent(d, ev, op);
            case DirectVulkanOperation.GetQueryPoolResults:
                return GetQueryResults(d, task, f[2], (uint)f[3], (uint)f[4], f[5], f[6], f[8], (uint)f[9]);
            default: return InitializationFailed;
        }
    }

    private static bool QueryRange(SyncObject pool, uint first, uint count) =>
        count > 0 && first < pool.Queries.Length && count <= pool.Queries.Length - first;

    private static int GetQueryResults(Device d, FiberTask task, ulong token, uint first, uint count,
        ulong size, ulong address, ulong stride, uint flags)
    {
        if (!TrySync(d, token, SyncKind.QueryPool, out var pool) || !QueryRange(pool, first, count) ||
            (flags & ~7u) != 0) return InitializationFailed;
        ulong width = (flags & 1) != 0 ? 8UL : 4UL;
        ulong row = width * ((flags & 4) != 0 ? 2UL : 1UL);
        // Bound the native write, including the last record; preserve guest
        // bytes in padding and unavailable result slots.
        if (stride < row || stride > 4096 || stride % width != 0 || address % width != 0)
            return InitializationFailed;
        ulong needed = (count - 1) * stride + row;
        if (size < needed || needed > 4096) return InitializationFailed;
        foreach (var q in pool.Queries.AsSpan((int)first, (int)count))
            if (q is QueryState.Uninitialized or QueryState.Active || ((flags & 2) != 0 && q != QueryState.Available))
                return InitializationFailed;
        Span<byte> bytes = stackalloc byte[(int)needed];
        Read(task, address, bytes);
        int rc;
        fixed (byte* pointer = bytes)
            rc = ((delegate* unmanaged<nint, ulong, uint, uint, nuint, void*, ulong, uint, int>)d.GetQueryPoolResults)
                (d.Handle, pool.Handle, first, count, (nuint)needed, pointer, stride, flags);
        if (rc is Success or NotReady) Write(task, address, bytes);
        return rc;
    }

    private static int RecordQuery(Device d, CommandBuffer command, ReadOnlySpan<ulong> f)
    {
        bool write = f[0] == (ulong)DirectVulkanOperation.CmdWriteTimestamp;
        ulong token = write ? f[3] : f[2];
        uint first = (uint)(write ? f[4] : f[3]), count = write ? 1 : (uint)f[4];
        if (!CanRecord(d, command) || command.QueryActions.Count >= MaxQueryActions ||
            !TrySync(d, token, SyncKind.QueryPool, out var pool) || !QueryRange(pool, first, count))
            return Poison(command);
        if (write)
        {
            uint stage = (uint)f[2];
            if (pool.QueryType != 2 || stage is not (1 or TransferStage or 0x2000)) return Poison(command);
            ((delegate* unmanaged<nint, uint, ulong, uint, void>)d.CmdWriteTimestamp)
                (command.Handle, stage, pool.Handle, first);
        }
        else
            ((delegate* unmanaged<nint, ulong, uint, uint, void>)d.CmdResetQueryPool)
                (command.Handle, pool.Handle, first, count);
        command.QueryActions.Add(new QueryAction(token, first, count, write ? QueryActionKind.Timestamp : QueryActionKind.Reset));
        return Success;
    }
}
#endif
