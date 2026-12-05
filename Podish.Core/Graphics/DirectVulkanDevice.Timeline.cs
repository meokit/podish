#if PODISH_NATIVE_VULKAN
using System.Runtime.InteropServices;
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private static readonly byte[] TimelineSemaphoreName = "VK_KHR_timeline_semaphore\0"u8.ToArray();
    private bool _hostAnyTimeline;
    private readonly record struct TimelineCapability(NativeTimelinePath Path, ulong MaxDifference);
    private const int Timeout = 2;

    private sealed partial class Session
    {
        internal Dictionary<nint, TimelineCapability>? TimelineCapabilities;
    }

    private sealed partial class Device
    {
        internal nint GetSemaphoreCounterValue, SignalSemaphore, WaitSemaphores;
        internal ulong MaxTimelineDifference;
        internal bool TimelineEnabled => WaitSemaphores != 0;
        internal readonly HashSet<PendingTimelineWait> TimelineWaits = [];
    }

    private TimelineCapability QueryNativeTimeline(nint instance, uint instanceApi, nint physical, uint physicalApi)
    {
        nint features = Proc(instance, "vkGetPhysicalDeviceFeatures2\0"u8);
        nint properties = Proc(instance, "vkGetPhysicalDeviceProperties2\0"u8);
        if (features == 0 || properties == 0) return default;
        bool extension = Math.Min(instanceApi, physicalApi) < Version12 &&
            HasNativeDeviceExtension(instance, physical, TimelineSemaphoreName);
        if (Math.Min(instanceApi, physicalApi) < Version12 && !extension) return default;
        Span<byte> root = stackalloc byte[240], node = stackalloc byte[24];
        InitHeader(root, 1000059000); InitHeader(node, 1000207000);
        fixed (byte* r = root, n = node)
        {
            PutPointer(root, 8, n);
            ((delegate* unmanaged<nint, void*, void>)features)(physical, r);
        }
        if (U32(node, 16) != 1) return default;
        Span<byte> propertyRoot = stackalloc byte[840];
        InitHeader(propertyRoot, 1000059001); InitHeader(node, 1000207001);
        fixed (byte* r = propertyRoot, n = node)
        {
            PutPointer(propertyRoot, 8, n);
            ((delegate* unmanaged<nint, void*, void>)properties)(physical, r);
        }
        ulong limit = U64(node, 16);
        var path = DirectVulkanCapabilityPolicy.Timeline(instanceApi, physicalApi, extension, true, limit);
        return path == NativeTimelinePath.None ? default : new(path, limit);
    }

    private TimelineCapability NativeTimeline(Session s, nint physical)
    {
        s.TimelineCapabilities ??= [];
        if (s.TimelineCapabilities.TryGetValue(physical, out var known)) return known;
        Span<byte> properties = stackalloc byte[824]; properties.Clear();
        fixed (byte* p = properties) ((delegate* unmanaged<nint, void*, void>)s.Properties)(physical, p);
        var value = QueryNativeTimeline(s.Instance, s.NativeApi, physical, U32(properties, 0));
        s.TimelineCapabilities.Add(physical, value);
        return value;
    }

    private static bool InitializeTimeline(Session s, Device d, TimelineCapability capability)
    {
        bool core = capability.Path == NativeTimelinePath.Core;
        d.GetSemaphoreCounterValue = DeviceProc(s, d.Handle, core ? "vkGetSemaphoreCounterValue\0"u8 : "vkGetSemaphoreCounterValueKHR\0"u8);
        d.SignalSemaphore = DeviceProc(s, d.Handle, core ? "vkSignalSemaphore\0"u8 : "vkSignalSemaphoreKHR\0"u8);
        d.WaitSemaphores = DeviceProc(s, d.Handle, core ? "vkWaitSemaphores\0"u8 : "vkWaitSemaphoresKHR\0"u8);
        d.MaxTimelineDifference = capability.MaxDifference;
        return d.GetSemaphoreCounterValue != 0 && d.SignalSemaphore != 0 && d.WaitSemaphores != 0;
    }

    private static int TimelineCounter(Device d, SyncObject semaphore, out ulong value)
    {
        ulong native = 0;
        int rc = ((delegate* unmanaged<nint, ulong, ulong*, int>)d.GetSemaphoreCounterValue)(d.Handle, semaphore.Handle, &native);
        value = native;
        return rc;
    }

    private static ulong ValueDifference(ulong first, ulong second) => first >= second ? first - second : second - first;

    private static int ValidateTimelineValue(Device d, ulong token, SyncObject semaphore, ulong value, bool signal)
    {
        int rc = TimelineCounter(d, semaphore, out ulong current);
        if (rc != Success) return rc;
        if (signal && value <= current ||
            ValueDifference(current, value) > d.MaxTimelineDifference) return InitializationFailed;
        ExpireTimelineWaits(d);
        if (!signal && !ValidateDeferredValue(d, token, value, false, false)) return InitializationFailed;
        // The driver limit also applies relative to outstanding host waits.
        // Admitted FIFO values are checked separately; host waiter records
        // are authoritative for pending host waits.
        foreach (var pending in d.TimelineWaits)
            for (int i = 0; i < pending.Tokens.Length; i++)
                if (pending.Tokens[i] == token &&
                    ValueDifference(pending.Values[i], value) > d.MaxTimelineDifference) return InitializationFailed;
        return Success;
    }

    private int DispatchTimeline(Device d, FiberTask task, ReadOnlySpan<ulong> f)
    {
        if (!d.TimelineEnabled) return FeatureNotPresent;
        if (f[0] == (ulong)DirectVulkanOperation.GetSemaphoreCounterValue)
        {
            if (!TrySync(d, f[2], SyncKind.TimelineSemaphore, out var sem)) return InitializationFailed;
            int rc = TimelineCounter(d, sem, out ulong value);
            if (rc == Success) WriteToken(task, f[3], value);
            return rc;
        }
        Span<byte> info = stackalloc byte[32];
        if (!ReadPromotedInput(task, f[2], DirectVulkanStruct.SemaphoreSignalInfo, info) ||
            !TrySync(d, U64(info, 16), SyncKind.TimelineSemaphore, out var semaphore)) return InitializationFailed;
        int result = ValidateTimelineValue(d, U64(info, 16), semaphore, U64(info, 24), true);
        if (result != Success) return result;
        if (!ValidateDeferredValue(d, U64(info, 16), U64(info, 24), true, true)) return InitializationFailed;
        Put64(info, 16, semaphore.Handle);
        fixed (byte* p = info)
            result = ((delegate* unmanaged<nint, void*, int>)d.SignalSemaphore)(d.Handle, p);
        if (result == Success) { NotifyTimelineWaits(d); PumpDeferred(d); }
        return d.Lost ? DeviceLost : result;
    }

    // A real native poll with timeout zero. No native wait can block the
    // Vulkan owner gate on a future guest signal.
    private static int PollTimelineWait(Device d, ReadOnlySpan<ulong> tokens, ReadOnlySpan<ulong> values, uint flags)
    {
        Span<ulong> handles = stackalloc ulong[tokens.Length];
        for (int i = 0; i < tokens.Length; ++i)
        {
            if (!TrySync(d, tokens[i], SyncKind.TimelineSemaphore, out var semaphore)) return InitializationFailed;
            handles[i] = semaphore.Handle;
        }
        Span<byte> info = stackalloc byte[40]; InitHeader(info, 1000207004);
        Put32(info, 16, flags); Put32(info, 20, (uint)tokens.Length);
        fixed (byte* p = info)
        fixed (ulong* h = handles, v = values)
        {
            PutPointer(info, 24, h); PutPointer(info, 32, v);
            return ((delegate* unmanaged<nint, void*, ulong, int>)d.WaitSemaphores)(d.Handle, p, 0);
        }
    }

    private int PrepareTimelineWait(Session? s, ulong deviceToken, Device d, FiberTask task,
        ReadOnlySpan<ulong> f, bool allowPending, out PendingTimelineWait? pending)
    {
        pending = null;
        if (!d.TimelineEnabled || (d.Extensions & GuestExtension.TimelineSemaphore) == 0) return FeatureNotPresent;
        if (d.Lost || d.Pending || d.BindStateUnknown) return DeviceLost;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        Span<byte> info = stackalloc byte[40];
        if (!ReadPromotedInput(task, f[2], DirectVulkanStruct.SemaphoreWaitInfo, info)) return InitializationFailed;
        uint count = U32(info, 20), flags = U32(info, 16);
        if (count is 0 or > MaxSyncBatch || flags > 1 || (U64(info, 24) & 7) != 0 || (U64(info, 32) & 7) != 0) return InitializationFailed;
        Span<ulong> tokens = stackalloc ulong[(int)count], values = stackalloc ulong[(int)count];
        Read(task, U64(info, 24), MemoryMarshal.AsBytes(tokens));
        Read(task, U64(info, 32), MemoryMarshal.AsBytes(values));
        for (int i = 0; i < count; i++)
        {
            if (tokens[..i].Contains(tokens[i]) ||
                !TrySync(d, tokens[i], SyncKind.TimelineSemaphore, out var semaphore)) return InitializationFailed;
            int valid = ValidateTimelineValue(d, tokens[i], semaphore, values[i], false);
            if (valid != Success) return valid;
        }
        int result = PollTimelineWait(d, tokens, values, flags);
        if (result != Timeout || f[3] == 0) return result;
        if (!allowPending || s == null || d.TimelineWaits.Count >= MaxSyncObjects) return FeatureNotPresent;
        if (TimelineRemainingMs(started, f[3]) == 0) return Timeout;
        pending = new PendingTimelineWait(this, task.CommonKernel, s, deviceToken, d,
            tokens.ToArray(), values.ToArray(), flags, started, f[3]);
        d.TimelineWaits.Add(pending);
        return Success;
    }

    private static int ValidateSubmitSemaphore(Device d, ulong token, ulong value, bool hasValue, bool wait, out ulong handle)
    {
        handle = 0;
        if (TrySync(d, token, SyncKind.Semaphore, out var semaphore))
        {
            // Binary semaphore readiness stays in its own completed-submit
            // state machine; timeline values are never used for binaries.
            if (semaphore.Signaled != wait) return InitializationFailed;
        }
        else
        {
            if (!hasValue || !d.TimelineEnabled || !TrySync(d, token, SyncKind.TimelineSemaphore, out semaphore))
                return InitializationFailed;
            int rc = ValidateTimelineValue(d, token, semaphore, value, !wait);
            if (rc != Success) return rc;
            if (!ValidateDeferredValue(d, token, value, !wait, false)) return InitializationFailed;
        }
        handle = semaphore.Handle;
        return Success;
    }

    private static int ReadSubmitSemaphores(Device d, FiberTask task, ulong address,
        Span<ulong> tokens, Span<ulong> native, Span<ulong> values, bool hasValues, uint valueCount,
        ulong valueAddress, bool wait)
    {
        if (tokens.Length == 0) return Success;
        Read(task, address, MemoryMarshal.AsBytes(tokens));
        bool needsValues = false;
        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[..i].Contains(tokens[i]) || !d.SyncObjects.TryGetValue(tokens[i], out var semaphore) ||
                semaphore.Kind is not (SyncKind.Semaphore or SyncKind.TimelineSemaphore)) return InitializationFailed;
            needsValues |= semaphore.Kind == SyncKind.TimelineSemaphore;
        }
        if (needsValues)
        {
            if (!hasValues || valueCount != tokens.Length) return InitializationFailed;
            Read(task, valueAddress, MemoryMarshal.AsBytes(values));
        }
        else values.Clear(); // Vulkan ignores the value array for binary-only groups.
        for (int i = 0; i < tokens.Length; i++)
        {
            if (d.SyncObjects[tokens[i]].Kind == SyncKind.Semaphore) values[i] = 0;
            int rc = ValidateSubmitSemaphore(d, tokens[i], values[i], hasValues, wait, out native[i]);
            if (rc != Success) return rc;
        }
        return Success;
    }

    private static bool ValidateSubmitOverlap(Device d, ReadOnlySpan<ulong> waits, ReadOnlySpan<ulong> signals,
        ReadOnlySpan<ulong> waitValues, ReadOnlySpan<ulong> signalValues)
    {
        for (int i = 0; i < signals.Length; i++)
        {
            int index = waits.IndexOf(signals[i]);
            if (index < 0) continue;
            if (d.SyncObjects[signals[i]].Kind != SyncKind.TimelineSemaphore ||
                signalValues[i] <= waitValues[index] ||
                signalValues[i] - waitValues[index] > d.MaxTimelineDifference) return false;
        }
        return true;
    }
}
#endif
