#if PODISH_NATIVE_VULKAN
using System.Runtime.InteropServices;
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const int MaxDescriptorLayouts = 16, MaxDescriptorPools = 8, MaxDescriptorSets = 32;
    private const int MaxBindings = 8, MaxDescriptorBatch = 8, DescriptorTypes = 11;
    private readonly record struct DescriptorBinding(uint Binding, uint Type, uint Count, int Start, uint Stages);
    private readonly record struct DescriptorRef(ulong A, ulong B, ulong Offset = 0, ulong Range = 0)
    {
        internal bool Initialized => A != 0;
    }
    private sealed class DescriptorLayout(ulong handle, DescriptorBinding[] bindings, uint[] counts, int slots)
    {
        internal readonly ulong Handle = handle;
        internal readonly DescriptorBinding[] Bindings = bindings;
        internal readonly uint[] Counts = counts;
        internal readonly int Slots = slots;
        // Vulkan consumes offsets in binding-number order, then array order,
        // independent of the order in pBindings or descriptor writes.
        internal readonly DescriptorBinding[] DynamicBindings =
            bindings.Where(b => b.Type is 8 or 9).OrderBy(b => b.Binding).ToArray();
        internal int DynamicCount => (int)(Counts[8] + Counts[9]);
        internal bool Find(uint binding, uint first, uint count, out DescriptorBinding found)
        {
            foreach (var b in Bindings)
                if (b.Binding == binding && first < b.Count && count != 0 && count <= b.Count - first)
                { found = b; return true; }
            found = default;
            return false;
        }
    }
    private sealed class DescriptorPool(ulong handle, uint flags, uint maxSets, uint[] capacity)
    {
        internal readonly ulong Handle = handle;
        internal readonly uint Flags = flags, MaxSets = maxSets;
        internal readonly uint[] Capacity = capacity, Used = new uint[DescriptorTypes];
        internal uint Sets;
    }
    private sealed class DescriptorSet(ulong pool, ulong layoutToken, DescriptorLayout layout)
    {
        internal ulong Handle;
        internal readonly ulong Pool = pool, LayoutToken = layoutToken;
        internal readonly DescriptorLayout Layout = layout;
        internal readonly DescriptorRef[] Slots = new DescriptorRef[layout.Slots];
    }
    // Bounded copy-on-write transaction. At most two descriptor batches
    // touch destinations; clone each affected set once. Reads from copies
    // observe earlier writes and preceding copies in Vulkan order.
    private sealed class DescriptorChanges
    {
        private readonly Dictionary<DescriptorSet, DescriptorRef[]> _snapshots = [];
        internal DescriptorRef Get(DescriptorSet set, int slot) =>
            _snapshots.TryGetValue(set, out var snapshot) ? snapshot[slot] : set.Slots[slot];
        internal void Set(DescriptorSet set, int slot, DescriptorRef value)
        {
            if (!_snapshots.TryGetValue(set, out var snapshot))
            {
                snapshot = (DescriptorRef[])set.Slots.Clone();
                _snapshots.Add(set, snapshot);
            }
            snapshot[slot] = value;
        }
        internal void Apply(Device d)
        {
            foreach (var (set, snapshot) in _snapshots) snapshot.CopyTo(set.Slots, 0);
            foreach (var command in d.Commands.Values)
                foreach (var set in command.UsedDescriptorSets)
                    if (_snapshots.ContainsKey(set)) { command.State = CommandState.Invalid; break; }
        }
    }

    private sealed partial class Device
    {
        internal nint GetDescriptorLayoutSupport, CreateDescriptorLayout, DestroyDescriptorLayout, CreateDescriptorPool, DestroyDescriptorPool,
            ResetDescriptorPool, AllocateDescriptorSets, FreeDescriptorSets, UpdateDescriptorSets, BindDescriptorSets;
        internal ulong UniformAlignment, StorageAlignment;
        internal uint MaxUniformRange, MaxStorageRange;
        internal readonly Dictionary<ulong, DescriptorLayout> DescriptorLayouts = [];
        internal readonly Dictionary<ulong, DescriptorPool> DescriptorPools = [];
        internal readonly Dictionary<ulong, DescriptorSet> DescriptorSets = [];
    }

    private static bool InitializeDescriptors(Session s, Device d)
    {
        d.CreateDescriptorLayout = DeviceProc(s, d.Handle, "vkCreateDescriptorSetLayout\0"u8);
        d.DestroyDescriptorLayout = DeviceProc(s, d.Handle, "vkDestroyDescriptorSetLayout\0"u8);
        d.CreateDescriptorPool = DeviceProc(s, d.Handle, "vkCreateDescriptorPool\0"u8);
        d.DestroyDescriptorPool = DeviceProc(s, d.Handle, "vkDestroyDescriptorPool\0"u8);
        d.ResetDescriptorPool = DeviceProc(s, d.Handle, "vkResetDescriptorPool\0"u8);
        d.AllocateDescriptorSets = DeviceProc(s, d.Handle, "vkAllocateDescriptorSets\0"u8);
        d.FreeDescriptorSets = DeviceProc(s, d.Handle, "vkFreeDescriptorSets\0"u8);
        d.UpdateDescriptorSets = DeviceProc(s, d.Handle, "vkUpdateDescriptorSets\0"u8);
        d.BindDescriptorSets = DeviceProc(s, d.Handle, "vkCmdBindDescriptorSets\0"u8);
        // Native Vulkan 1.1+ always supplies this support query. Use it
        // internally even when the guest did not enable Maintenance3;
        // the promoted guest entrypoint remains extension-gated.
        d.GetDescriptorLayoutSupport = DeviceProc(s, d.Handle, "vkGetDescriptorSetLayoutSupport\0"u8);
        return d.CreateDescriptorLayout != 0 && d.DestroyDescriptorLayout != 0 && d.CreateDescriptorPool != 0 &&
            d.DestroyDescriptorPool != 0 && d.ResetDescriptorPool != 0 && d.AllocateDescriptorSets != 0 &&
            d.FreeDescriptorSets != 0 && d.UpdateDescriptorSets != 0 && d.BindDescriptorSets != 0 &&
            d.GetDescriptorLayoutSupport != 0;
    }

    // Basic, dynamic buffers and reviewed compute storage images; no immutable samplers,
    // descriptor indexing, mutation or push descriptors. One scalar color input attachment.
    private static bool DescriptorType(uint type) => type < DescriptorTypes;
    private static bool ReferencedByDescriptors(Device d, ulong token)
    {
        foreach (var set in d.DescriptorSets.Values)
            foreach (var slot in set.Slots)
                if (slot.A == token || slot.B == token) return true;
        return false;
    }

    private static void DestroyDescriptorNative(Device d, nint proc, ulong handle) =>
        ((delegate* unmanaged<nint, ulong, void*, void>)proc)(d.Handle, handle, null);

    private static void RemovePoolSets(Device d, ulong token)
    {
        Span<ulong> remove = stackalloc ulong[MaxDescriptorSets];
        int count = 0;
        foreach (var pair in d.DescriptorSets)
            if (pair.Value.Pool == token) remove[count++] = pair.Key;
        foreach (ulong key in remove[..count])
        {
            InvalidateDescriptorCommands(d, key);
            d.DescriptorSets.Remove(key);
        }
    }

    private static void CloseDescriptorPools(Device d)
    {
        foreach (var pool in d.DescriptorPools.Values) DestroyDescriptorNative(d, d.DestroyDescriptorPool, pool.Handle);
        d.DescriptorPools.Clear(); d.DescriptorSets.Clear();
    }

    private static void CloseDescriptorLayouts(Device d)
    {
        foreach (var layout in d.DescriptorLayouts.Values) DestroyDescriptorNative(d, d.DestroyDescriptorLayout, layout.Handle);
        d.DescriptorLayouts.Clear();
    }

    private int DispatchDescriptors(Session s, Device d, FiberTask task, ReadOnlySpan<ulong> f)
    {
        var op = (DirectVulkanOperation)f[0];
        switch (op)
        {
            case DirectVulkanOperation.DestroyDescriptorSetLayout:
                if (f[3] != 0) return InitializationFailed;
                if (f[2] == 0) return Success;
                foreach (var set in d.DescriptorSets.Values)
                    if (set.LayoutToken == f[2]) return InitializationFailed;
                if (ReferencedByTemplates(d, f[2]) || ReferencedByGraphics(d, f[2]) || !d.DescriptorLayouts.Remove(f[2], out var layout)) return InitializationFailed;
                DestroyDescriptorNative(d, d.DestroyDescriptorLayout, layout.Handle);
                return Success;
            case DirectVulkanOperation.DestroyDescriptorPool:
                if (f[3] != 0) return InitializationFailed;
                if (f[2] == 0) return Success;
                if (PendingDescriptorPool(d, f[2]) || !d.DescriptorPools.Remove(f[2], out var pool)) return InitializationFailed;
                DestroyDescriptorNative(d, d.DestroyDescriptorPool, pool.Handle);
                RemovePoolSets(d, f[2]);
                return Success;
        }
        if (d.Lost) return DeviceLost;
        switch (op)
        {
            case DirectVulkanOperation.CreateDescriptorSetLayout:
                return f[3] == 0 ? CreateDescriptorLayout(s, d, task, f[2], f[4]) : InitializationFailed;
            case DirectVulkanOperation.CreateDescriptorPool:
                return f[3] == 0 ? CreateDescriptorPool(s, d, task, f[2], f[4]) : InitializationFailed;
            case DirectVulkanOperation.ResetDescriptorPool:
                if (f[3] != 0 || PendingDescriptorPool(d, f[2]) || !d.DescriptorPools.TryGetValue(f[2], out var resetPool)) return InitializationFailed;
                int rc = ((delegate* unmanaged<nint, ulong, uint, int>)d.ResetDescriptorPool)(d.Handle, resetPool.Handle, 0);
                if (rc == Success) { RemovePoolSets(d, f[2]); resetPool.Sets = 0; Array.Clear(resetPool.Used); }
                return rc;
            case DirectVulkanOperation.AllocateDescriptorSets: return AllocateDescriptorSets(s, d, task, f[2], f[3]);
            case DirectVulkanOperation.FreeDescriptorSets: return FreeDescriptorSets(d, task, f[2], (uint)f[3], f[4]);
            case DirectVulkanOperation.UpdateDescriptorSets: return UpdateDescriptorSets(d, task, (uint)f[2], f[3], (uint)f[4], f[5]);
            default: return InitializationFailed;
        }
    }

    private int CreateDescriptorLayout(Session s, Device d, FiberTask task, ulong address, ulong output)
    {
        if (d.DescriptorLayouts.Count >= MaxDescriptorLayouts) return InitializationFailed;
        Span<byte> info = stackalloc byte[32], storage = stackalloc byte[MaxBindings * 24];
        if (!ReadDescriptorLayout(d.Profile, task, address, info, storage, out var layouts, out var totals, out int slots))
            return InitializationFailed;
        uint count = U32(info, 20);
        var native = storage[..((int)count * 24)];
        WriteToken(task, output, 0);
        ulong token = Token((uint)s.Token), handle = 0;
        InitHeader(info, 32); Put32(info, 20, count);
        int rc;
        fixed (byte* p = info, b = native)
        {
            if (count != 0) PutPointer(info, 24, b);
            if (!NativeDescriptorLayoutSupported(d, p))
                return FeatureNotPresent;
            rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)d.CreateDescriptorLayout)(d.Handle, p, null, &handle);
        }
        if (rc != Success) return rc;
        if (handle == 0) return InitializationFailed;
        try { d.DescriptorLayouts.Add(token, new(handle, layouts, totals, slots)); WriteToken(task, output, token); }
        catch { d.DescriptorLayouts.Remove(token); DestroyDescriptorNative(d, d.DestroyDescriptorLayout, handle); throw; }
        return Success;
    }

    private static bool ReadDescriptorLayout(DirectVulkanPhysicalProfile profile, FiberTask task, ulong address, Span<byte> info, Span<byte> native,
        out DescriptorBinding[] layouts, out uint[] totals, out int slots)
    {
        layouts = []; totals = []; slots = 0;
        Read(task, address, info);
        uint count = U32(info, 20);
        if (!CreateHeader(info, 32) || count > MaxBindings) return false;
        native = native[..((int)count * 24)];
        if (count != 0) Read(task, U64(info, 24), native);
        layouts = new DescriptorBinding[count]; totals = new uint[DescriptorTypes];
        // Maintenance3 layout support is a per-set size query, not a
        // pipeline-stage/aggregate limit query. An otherwise valid set
        // may exceed the executable pipeline limits and must be rejected
        // by CreatePipelineLayout, not by this query.
        for (int i = 0; i < count; i++)
        {
            var b = native.Slice(i * 24, 24);
            uint binding = U32(b, 0), type = U32(b, 4), n = U32(b, 8), stages = U32(b, 12);
            if (binding >= 32 || !DescriptorType(type) || n == 0 || n > profile.DescriptorSlots || stages == 0 || (stages & ~0x31u) != 0 ||
                type == 3 && stages != 32 || type == 10 && stages != 16 || U64(b, 16) != 0 || n > profile.DescriptorSlots - (uint)slots) return false;
            for (int j = 0; j < i; j++) if (layouts[j].Binding == binding) return false;
            totals[type] += n;
            layouts[i] = new(binding, type, n, slots, stages); slots += (int)n;
        }
        return true;
    }

    private static bool NativeDescriptorLayoutSupported(Device d, void* info)
    {
        Span<byte> support = stackalloc byte[24];
        InitHeader(support, (uint)DirectVulkanStruct.DescriptorSetLayoutSupport);
        fixed (byte* result = support)
            ((delegate* unmanaged<nint, void*, void*, void>)d.GetDescriptorLayoutSupport)(d.Handle, info, result);
        return U32(support, 16) != 0;
    }

    private static int DescriptorLayoutSupport(Device d, FiberTask task, ulong address, ulong output)
    {
        if (d.GetDescriptorLayoutSupport == 0 ||
            !PlainPromotedOutput(task, output, DirectVulkanStruct.DescriptorSetLayoutSupport)) return InitializationFailed;
        Span<byte> info = stackalloc byte[32], storage = stackalloc byte[MaxBindings * 24];
        uint supported = 0;
        if (ReadDescriptorLayout(d.Profile, task, address, info, storage, out _, out _, out _))
        {
            uint count = U32(info, 20);
            InitHeader(info, 32); Put32(info, 20, count);
            fixed (byte* p = info, b = storage)
            {
                if (count != 0) PutPointer(info, 24, b);
                supported = NativeDescriptorLayoutSupported(d, p) ? 1u : 0u;
            }
        }
        WriteCount(task, GuestOffset(output, 16), supported);
        return Success;
    }

    private int CreateDescriptorPool(Session s, Device d, FiberTask task, ulong address, ulong output)
    {
        if (d.DescriptorPools.Count >= MaxDescriptorPools) return InitializationFailed;
        Span<byte> info = stackalloc byte[40]; Read(task, address, info);
        uint flags = U32(info, 16), sets = U32(info, 20), count = U32(info, 24);
        if (!Header(info, 33) || (flags & ~1u) != 0 || sets is 0 or > MaxDescriptorBatch || count is 0 or > DescriptorTypes)
            return InitializationFailed;
        Span<byte> native = stackalloc byte[(int)count * 8];
        if (count != 0) Read(task, U64(info, 32), native);
        uint[] capacity = new uint[DescriptorTypes];
        uint remaining = d.Profile.DescriptorSlots * sets;
        for (int i = 0; i < count; i++)
        {
            uint type = U32(native, i * 8), n = U32(native, i * 8 + 4);
            if (!DescriptorType(type) || n == 0 || n > remaining || capacity[type] != 0) return InitializationFailed;
            capacity[type] = n; remaining -= n;
        }
        WriteToken(task, output, 0);
        ulong token = Token((uint)s.Token), handle = 0;
        InitHeader(info, 33); Put32(info, 16, flags); Put32(info, 20, sets); Put32(info, 24, count);
        int rc;
        fixed (byte* p = info, b = native)
        {
            PutPointer(info, 32, b);
            rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)d.CreateDescriptorPool)(d.Handle, p, null, &handle);
        }
        if (rc != Success) return rc;
        if (handle == 0) return InitializationFailed;
        try { d.DescriptorPools.Add(token, new(handle, flags, sets, capacity)); WriteToken(task, output, token); }
        catch { d.DescriptorPools.Remove(token); DestroyDescriptorNative(d, d.DestroyDescriptorPool, handle); throw; }
        return Success;
    }

    private int AllocateDescriptorSets(Session s, Device d, FiberTask task, ulong address, ulong output)
    {
        Span<byte> info = stackalloc byte[40]; Read(task, address, info);
        ulong poolToken = U64(info, 16); uint count = U32(info, 24);
        if (!Header(info, 34) || count is 0 or > MaxDescriptorBatch || !d.DescriptorPools.TryGetValue(poolToken, out var pool))
            return InitializationFailed;
        if (count > pool.MaxSets - pool.Sets) return DescriptorPoolExhausted(d);
        if (count > MaxDescriptorSets - d.DescriptorSets.Count) return OutOfDeviceMemory;
        Span<ulong> tokens = stackalloc ulong[(int)count], layouts = stackalloc ulong[(int)count], handles = stackalloc ulong[(int)count];
        Read(task, U64(info, 32), MemoryMarshal.AsBytes(layouts));
        var sets = new DescriptorSet[count]; Span<uint> needed = stackalloc uint[DescriptorTypes]; needed.Clear();
        for (int i = 0; i < count; i++)
        {
            if (!d.DescriptorLayouts.TryGetValue(layouts[i], out var layout)) return InitializationFailed;
            for (int j = 0; j < DescriptorTypes; j++) needed[j] += layout.Counts[j];
            sets[i] = new(poolToken, layouts[i], layout); layouts[i] = layout.Handle; tokens[i] = Token((uint)s.Token);
        }
        for (int j = 0; j < DescriptorTypes; j++)
            if (needed[j] > pool.Capacity[j] - pool.Used[j]) return DescriptorPoolExhausted(d);
        // Preallocate host bookkeeping and check the whole guest output
        // before native allocation. A later guest mapping race is rolled back.
        handles.Clear(); Write(task, output, MemoryMarshal.AsBytes(handles));
        d.DescriptorSets.EnsureCapacity(d.DescriptorSets.Count + (int)count);
        InitHeader(info, 34); Put64(info, 16, pool.Handle); Put32(info, 24, count);
        int rc;
        fixed (byte* p = info)
        fixed (ulong* l = layouts, h = handles)
        {
            PutPointer(info, 32, l);
            rc = ((delegate* unmanaged<nint, void*, ulong*, int>)d.AllocateDescriptorSets)(d.Handle, p, h);
        }
        if (rc != Success) return rc == OutOfPoolMemory ? DescriptorPoolExhausted(d) : rc;
        pool.Sets += count;
        for (int j = 0; j < DescriptorTypes; j++) pool.Used[j] += needed[j];
        bool published = false;
        try
        {
            for (int i = 0; i < count; i++)
            {
                if (handles[i] == 0) return InitializationFailed;
                sets[i].Handle = handles[i]; d.DescriptorSets.Add(tokens[i], sets[i]);
            }
            Write(task, output, MemoryMarshal.AsBytes(tokens)); published = true;
            return Success;
        }
        finally
        {
            if (!published)
            {
                foreach (ulong token in tokens) d.DescriptorSets.Remove(token);
                // No-free pools cannot free a subset. Charge unreachable
                // sets to that pool until its real reset/destroy (bounded).
                if ((pool.Flags & 1) != 0 && !handles.Contains(0UL))
                    fixed (ulong* h = handles)
                        if (((delegate* unmanaged<nint, ulong, uint, ulong*, int>)d.FreeDescriptorSets)(d.Handle, pool.Handle, count, h) == Success)
                        {
                            pool.Sets -= count;
                            for (int j = 0; j < DescriptorTypes; j++) pool.Used[j] -= needed[j];
                        }
            }
        }
    }

    private static int FreeDescriptorSets(Device d, FiberTask task, ulong poolToken, uint count, ulong address)
    {
        if (!d.DescriptorPools.TryGetValue(poolToken, out var pool) || (pool.Flags & 1) == 0 || count is 0 or > MaxDescriptorBatch)
            return InitializationFailed;
        Span<ulong> tokens = stackalloc ulong[(int)count], handles = stackalloc ulong[(int)count];
        Read(task, address, MemoryMarshal.AsBytes(tokens));
        for (int i = 0; i < count; i++)
        {
            if (tokens[i] == 0) { handles[i] = 0; continue; }
            if (tokens[..i].Contains(tokens[i]) || !d.DescriptorSets.TryGetValue(tokens[i], out var set) || set.Pool != poolToken || PendingDescriptorSet(d, set))
                return InitializationFailed;
            handles[i] = set.Handle;
        }
        int rc;
        fixed (ulong* h = handles)
            rc = ((delegate* unmanaged<nint, ulong, uint, ulong*, int>)d.FreeDescriptorSets)(d.Handle, pool.Handle, count, h);
        if (rc == Success)
            foreach (ulong token in tokens)
                if (d.DescriptorSets.TryGetValue(token, out var set))
                {
                    InvalidateDescriptorCommands(d, token);
                    d.DescriptorSets.Remove(token);
                    pool.Sets--;
                    for (int j = 0; j < DescriptorTypes; j++) pool.Used[j] -= set.Layout.Counts[j];
                }
        return rc;
    }

    private static bool TranslateDescriptor(Device d, uint type, Span<byte> b, out DescriptorRef reference)
    {
        reference = default;
        ulong token = U64(b, 0);
        if (type is 6 or 7 or 8 or 9)
        {
            if (!d.Buffers.TryGetValue(token, out var buffer)) return false;
            ulong offset = U64(b, 8), range = U64(b, 16), alignment = type is 6 or 8 ? d.UniformAlignment : d.StorageAlignment;
            if (offset >= buffer.Size || !IsPowerOfTwo(alignment) || offset % alignment != 0) return false;
            if (range == ulong.MaxValue) range = buffer.Size - offset;
            if (range > (type is 6 or 8 ? d.MaxUniformRange : d.MaxStorageRange) ||
                !TryResourceRange(d, token, offset, range, type is 6 or 8 ? 16u : 32u, out _, out _)) return false;
            Put64(b, 0, buffer.Handle); Put64(b, 16, range); reference = new(token, 0, offset, range); return true;
        }
        if (type is 4 or 5)
        {
            if (!GetGraphics(d, token, GraphicsKind.BufferView, out var view) ||
                !d.Buffers.TryGetValue(view.ParentA, out var buffer) ||
                (buffer.Usage & (type == 4 ? 4u : 8u)) == 0) return false;
            Put64(b, 0, view.Handle); reference = new(token, 0); return true;
        }
        ulong samplerToken = token, imageToken = U64(b, 8), sampler = 0, image = 0;
        if (type == 10)
        {
            if (U32(b, 16) != ShaderReadLayout || !InputAttachmentView(d, imageToken, out var inputView, out _)) return false;
            b.Clear(); Put64(b, 8, inputView.Handle); Put32(b, 16, ShaderReadLayout);
            reference = new(imageToken, 0);
            return true;
        }
        if (type == 3)
        {
            if (U32(b, 16) != GeneralLayout || !StorageImageView(d, imageToken, out var storageView, out _)) return false;
            b.Clear(); Put64(b, 8, storageView.Handle); Put32(b, 16, GeneralLayout);
            reference = new(imageToken, 0);
            return true;
        }
        if (type is 0 or 1)
        {
            if (!GetGraphics(d, samplerToken, GraphicsKind.Sampler, out var obj)) return false;
            sampler = obj.Handle;
        }
        if (type is 1 or 2)
        {
            if (U32(b, 16) != ShaderReadLayout || !GetGraphics(d, imageToken, GraphicsKind.View, out var view) ||
                !d.Images.TryGetValue(view.ParentA, out var resource) || (view.ViewUsage & SampledImage) == 0) return false;
            image = view.Handle;
        }
        b.Clear(); Put64(b, 0, sampler); Put64(b, 8, image); Put32(b, 16, type == 0 ? 0 : ShaderReadLayout);
        reference = type == 0 ? new(samplerToken, 0) : type == 1 ? new(imageToken, samplerToken) : new(imageToken, 0);
        return true;
    }

    private static int UpdateDescriptorSets(Device d, FiberTask task, uint writeCount, ulong writeAddress,
        uint copyCount, ulong copyAddress)
    {
        if (writeCount > MaxDescriptorBatch || copyCount > MaxDescriptorBatch) return InitializationFailed;
        Span<byte> writes = stackalloc byte[(int)writeCount * 64], copies = stackalloc byte[(int)copyCount * 56];
        if (writeCount != 0) Read(task, writeAddress, writes);
        if (copyCount != 0) Read(task, copyAddress, copies);
        // Fixed-size outer snapshots, then exact bounded heap payload.
        // Never size stack or heap directly from unvalidated guest counts.
        int payloadBytes = 0;
        for (int i = 0; i < writeCount; i++)
        {
            uint count = U32(writes, i * 64 + 32), type = U32(writes, i * 64 + 36);
            if (count == 0 || count > d.Profile.DescriptorSlots || !DescriptorType(type)) return InitializationFailed;
            payloadBytes += (int)count * (type is 4 or 5 ? 8 : 24);
        }
        Span<byte> payload = new byte[payloadBytes];
        var changes = new DescriptorChanges();
        fixed (byte* wp = writes, cp = copies, pp = payload)
        {
            int cursor = 0;
            for (int i = 0; i < writeCount; i++)
            {
                var w = writes.Slice(i * 64, 64);
                uint binding = U32(w, 24), first = U32(w, 28), count = U32(w, 32), type = U32(w, 36);
                if (!Header(w, 35) || !d.DescriptorSets.TryGetValue(U64(w, 16), out var set) ||
                    PendingDescriptorSet(d, set) || !set.Layout.Find(binding, first, count, out var b) || b.Type != type) return InitializationFailed;
                int field = type is 6 or 7 or 8 or 9 ? 48 : type is 4 or 5 ? 56 : 40, size = field == 56 ? 8 : 24;
                var data = payload.Slice(cursor, (int)count * size);
                Read(task, U64(w, field), data);
                for (int j = 0; j < count; j++)
                {
                    if (!TranslateDescriptor(d, type, data.Slice(j * size, size), out var reference)) return InitializationFailed;
                    changes.Set(set, b.Start + (int)first + j, reference);
                }
                InitHeader(w, 35); Put64(w, 16, set.Handle); Put32(w, 24, binding); Put32(w, 28, first);
                Put32(w, 32, count); Put32(w, 36, type); PutPointer(w, field, pp + cursor);
                cursor += data.Length;
            }
            for (int i = 0; i < copyCount; i++)
            {
                var c = copies.Slice(i * 56, 56);
                uint srcBinding = U32(c, 24), srcFirst = U32(c, 28), dstBinding = U32(c, 40), dstFirst = U32(c, 44), count = U32(c, 48);
                if (!Header(c, 36) || !d.DescriptorSets.TryGetValue(U64(c, 16), out var src) ||
                    !d.DescriptorSets.TryGetValue(U64(c, 32), out var dst) ||
                    PendingDescriptorSet(d, src) || PendingDescriptorSet(d, dst) || !src.Layout.Find(srcBinding, srcFirst, count, out var sb) || !dst.Layout.Find(dstBinding, dstFirst, count, out var db) ||
                    sb.Type != db.Type || ReferenceEquals(src, dst) && srcBinding == dstBinding && Overlap(srcFirst, count, dstFirst, count))
                    return InitializationFailed;
                for (int j = 0; j < count; j++)
                {
                    var value = changes.Get(src, sb.Start + (int)srcFirst + j);
                    if (!value.Initialized) return InitializationFailed;
                    changes.Set(dst, db.Start + (int)dstFirst + j, value);
                }
                InitHeader(c, 36); Put64(c, 16, src.Handle); Put32(c, 24, srcBinding); Put32(c, 28, srcFirst);
                Put64(c, 32, dst.Handle); Put32(c, 40, dstBinding); Put32(c, 44, dstFirst); Put32(c, 48, count);
            }
            // All nested arrays translated before the first native mutation.
            ((delegate* unmanaged<nint, uint, void*, uint, void*, void>)d.UpdateDescriptorSets)
                (d.Handle, writeCount, wp, copyCount, cp);
        }
        changes.Apply(d);
        return Success;
    }

    private static void InvalidateDescriptorCommands(Device d, ulong token)
    {
        if (!d.DescriptorSets.TryGetValue(token, out var set)) return;
        foreach (var command in d.Commands.Values)
            if (command.UsedDescriptorSets.Contains(set)) command.State = CommandState.Invalid;
    }

    private static bool ValidPipelineDescriptorLimits(DirectVulkanPhysicalProfile profile, Device d,
        ReadOnlySpan<ulong> tokens, uint fragmentColors = 0)
    {
        var budget = new DirectVulkanDescriptorBudget(profile);
        foreach (ulong token in tokens)
            foreach (var binding in d.DescriptorLayouts[token].Bindings)
                if (!budget.Add(binding.Type, binding.Count, binding.Stages)) return false;
        return budget.FragmentColorsFit(fragmentColors);
    }

    private static bool ShaderDescriptorCompatible(Device d, GraphicsObject layout,
        DirectVulkanShaderValidator.DescriptorAddress address, uint declaredCount, uint type, uint stage) =>
        address.Set < layout.SetLayouts.Length &&
        d.DescriptorLayouts.TryGetValue(layout.SetLayouts[address.Set], out var definition) &&
        definition.Find(address.Binding, 0, declaredCount, out var binding) &&
        CompatibleShaderDescriptor(type, binding.Type) && (binding.Stages & stage) == stage;

    private static bool CompatibleShaderDescriptor(uint shaderType, uint layoutType) =>
        shaderType == layoutType || shaderType == 6 && layoutType == 8 || shaderType == 7 && layoutType == 9;

    private static bool DynamicBufferRange(Device d, uint type, DescriptorRef reference, uint dynamicOffset, out DescriptorRef effective)
    {
        effective = default;
        ulong alignment = type == 8 ? d.UniformAlignment : d.StorageAlignment;
        if (!IsPowerOfTwo(alignment) || dynamicOffset % alignment != 0) return false;
        if (!reference.Initialized) return true; // unused descriptors may be uninitialized
        if (reference.Offset > ulong.MaxValue - dynamicOffset) return false;
        ulong offset = reference.Offset + dynamicOffset;
        if (!TryResourceRange(d, reference.A, offset, reference.Range, type == 8 ? 16u : 32u, out _, out _)) return false;
        effective = reference with { Offset = offset };
        return true;
    }

    private static int BindDescriptorSet(Device d, CommandBuffer c, FiberTask task, ReadOnlySpan<ulong> f)
    {
        uint bindPoint = (uint)f[2], first = (uint)f[4], count = (uint)f[5];
        if (!(bindPoint == 0 ? CanGraphicsRecord(d, c) : bindPoint == 1 && CanComputeRecord(d, c)) ||
            count == 0 || (uint)f[8] > d.Profile.DynamicUniforms + d.Profile.DynamicStorages || !GetGraphics(d, f[3], GraphicsKind.Layout, out var layout) ||
            first >= layout.SetLayouts.Length || count > layout.SetLayouts.Length - first)
            return Poison(c);
        Span<ulong> tokens = stackalloc ulong[(int)DirectVulkanPhysicalProfile.DescriptorSetsCap],
            native = stackalloc ulong[(int)DirectVulkanPhysicalProfile.DescriptorSetsCap];
        Read(task, f[6], MemoryMarshal.AsBytes(tokens[..(int)count]));
        var sets = new DescriptorSet[count];
        int additions = 0, dynamicCount = 0;
        for (int i = 0; i < count; i++)
        {
            if (!d.DescriptorSets.TryGetValue(tokens[i], out var set) ||
                !d.DescriptorLayouts.TryGetValue(layout.SetLayouts[first + i], out var definition) ||
                !CompatibleTemplateLayout(definition, set.Layout)) return Poison(c);
            sets[i] = set; native[i] = set.Handle; dynamicCount += set.Layout.DynamicCount;
            if (!c.UsedDescriptorSets.Contains(set)) additions++;
        }
        if (additions > MaxDescriptorSets - c.UsedDescriptorSets.Count || dynamicCount != (uint)f[8]) return Poison(c);
        // A bounded, immutable snapshot per touched set; no pointer to guest
        // data is retained. Validate every offset before recording natively.
        var dynamicOffsets = new uint[dynamicCount];
        if (dynamicCount != 0) Read(task, f[9], MemoryMarshal.AsBytes(dynamicOffsets.AsSpan()));
        var snapshots = new uint[count][];
        int cursor = 0;
        for (int i = 0; i < sets.Length; i++)
        {
            var set = sets[i];
            snapshots[i] = dynamicOffsets.AsSpan(cursor, set.Layout.DynamicCount).ToArray();
            foreach (var binding in set.Layout.DynamicBindings)
                for (int j = 0; j < binding.Count; j++)
                    if (!DynamicBufferRange(d, binding.Type, set.Slots[binding.Start + j], dynamicOffsets[cursor++], out _))
                        return Poison(c);
        }
        fixed (ulong* handles = native)
        fixed (uint* offsets = dynamicOffsets)
            ((delegate* unmanaged<nint, uint, ulong, uint, uint, ulong*, uint, uint*, void>)d.BindDescriptorSets)
                (c.Handle, bindPoint, layout.Handle, first, count, handles, (uint)dynamicCount, offsets);
        var bound = bindPoint == 0 ? c.BoundSets : c.BoundComputeSets;
        var boundOffsets = bindPoint == 0 ? c.BoundDynamicOffsets : c.BoundComputeDynamicOffsets;
        ref ulong boundLayout = ref (bindPoint == 0 ? ref c.BoundSetLayout : ref c.BoundComputeLayout);
        // Conservative compatible-layout domain: retain partial binds when
        // the exact pipeline layout is reused. A different layout requires
        // fresh binds rather than assuming native compatibility/disturbance.
        if (boundLayout != f[3]) { Array.Clear(bound); Array.Clear(boundOffsets); }
        boundLayout = f[3];
        tokens[..(int)count].CopyTo(bound.AsSpan((int)first));
        snapshots.CopyTo(boundOffsets, (int)first);
        foreach (var set in sets) if (!c.UsedDescriptorSets.Contains(set)) c.UsedDescriptorSets.Add(set);
        UseGraphics(c, f[3]); c.ImageOperations++;
        return Success;
    }

    private static bool TryBoundDescriptor(Device d, CommandBuffer c, GraphicsObject pipeline, bool compute,
        DirectVulkanShaderValidator.DescriptorAddress address, uint declaredCount, uint type, uint stages, out DescriptorRef reference)
    {
        reference = default;
        var bound = compute ? c.BoundComputeSets : c.BoundSets;
        ulong layout = compute ? c.BoundComputeLayout : c.BoundSetLayout;
        if (layout != pipeline.ParentA || address.Set >= bound.Length ||
            !d.DescriptorSets.TryGetValue(bound[address.Set], out var set) ||
            !set.Layout.Find(address.Binding, 0, declaredCount, out var binding) || !CompatibleShaderDescriptor(type, binding.Type) ||
            (binding.Stages & stages) != stages)
            return false;
        for (int i = 0; i < declaredCount; i++)
            if (!set.Slots[binding.Start + i].Initialized) return false;
        if (address.Element >= declaredCount) return false;
        reference = set.Slots[binding.Start + (int)address.Element];
        if (!reference.Initialized) return false;
        if (binding.Type is 8 or 9)
        {
            var offsets = (compute ? c.BoundComputeDynamicOffsets : c.BoundDynamicOffsets)[address.Set];
            if (offsets == null) return false;
            int ordinal = 0;
            foreach (var dynamicBinding in set.Layout.DynamicBindings)
            {
                if (dynamicBinding.Binding == binding.Binding)
                    return ordinal + address.Element < offsets.Length &&
                        DynamicBufferRange(d, binding.Type, reference, offsets[ordinal + address.Element], out reference);
                ordinal += (int)dynamicBinding.Count;
            }
            return false;
        }
        return true;
    }

    private static bool UniformRange(Device d, CommandBuffer c, GraphicsObject pipeline, bool compute,
        DirectVulkanShaderValidator.UniformRequirement requirement, out ResourceRange read)
    {
        read = default;
        if (!TryBoundDescriptor(d, c, pipeline, compute, requirement.Address, requirement.DeclaredCount, 6, requirement.Stages, out var reference)) return false;
        if (requirement.MinimumBytes > reference.Range)
            return requirement.RobustEligible && TryRobustRange(d, reference.A, reference.Offset, reference.Range,
                requirement.MinimumBytes, 16, out read);
        return TryResourceRange(d, reference.A, reference.Offset, requirement.MinimumBytes, 16, out _, out read);
    }

    private static bool RecordGraphicsDescriptorReads(Device d, CommandBuffer c, GraphicsObject pipeline)
    {
        int records = pipeline.Uniforms.Length + pipeline.Storages.Sum(resource => resource.Accesses.Length);
        if (!DirectVulkanCommandBudget.CanAddResources(c.Transfers.Count, records)) return false;
        foreach (var requirement in pipeline.Uniforms)
        {
            if (!UniformRange(d, c, pipeline, false, requirement, out var read)) return false;
            // CPU-supplied read-only data; reject overlap with GPU writes.
            c.ShaderReads.Add(read);
            c.Transfers.Add(new Transfer(read, null));
        }
        foreach (var resource in pipeline.Storages)
        {
            if (!TryBoundDescriptor(d, c, pipeline, false, resource.Address, resource.DeclaredCount,
                7, resource.Stages, out var reference) || resource.MinimumBytes > reference.Range) return false;
            foreach (var access in resource.Accesses)
            {
                if (!access.Read || access.Write ||
                    !TryResourceRange(d, reference.A, reference.Offset + access.Offset, access.Length, 32u, out _, out var read))
                    return false;
                c.ShaderReads.Add(read);
                c.Transfers.Add(new Transfer(read, null));
            }
        }
        return RecordTextureReads(d, c, pipeline) && RecordInputAttachmentReads(d, c, pipeline);
    }

    private static bool InputAttachmentView(Device d, ulong token, out GraphicsObject view, out Image image)
    {
        image = null!;
        return GetGraphics(d, token, GraphicsKind.View, out view) && view.ViewType == 1 &&
            view.ViewSelection == new ImageSelection(0, 1, 0, 1) && (view.ViewUsage & InputAttachment) != 0 &&
            d.Images.TryGetValue(view.ParentA, out image!) && image.Imported == null && image.MemoryToken != 0 &&
            image.Format == Rgba8 && image.Tiling == 0 && image.Samples == 1 && image.Mips == 1 && image.Layers == 1;
    }

    private static bool RecordInputAttachmentReads(Device d, CommandBuffer c, GraphicsObject pipeline)
    {
        if (pipeline.InputAttachments.Length == 0) return true;
        if (c.ActiveSubpass != 1 || c.Level != 0 ||
            !GetGraphics(d, c.ActiveFramebuffer, GraphicsKind.Framebuffer, out var frame) ||
            !GetGraphics(d, frame.ParentA, GraphicsKind.RenderPass, out var pass) || !pass.InputAttachmentPass ||
            c.ActiveColorCount != pass.InputAttachmentMap.Length + 1) return false;
        foreach (var input in pipeline.InputAttachments)
        {
            if (input.Index >= pass.InputAttachmentMap.Length) return false;
            uint source = pass.InputAttachmentMap[input.Index];
            if (c.ActiveColors[source].Uses.Length != 1 ||
                !TryBoundDescriptor(d, c, pipeline, false, input.Address, 1, 10, 16, out var reference) ||
                reference.A != frame.ColorViews[source] || !InputAttachmentView(d, reference.A, out var view, out var image))
                return false;
            var use = UseImage(d, c, image, view.ParentA, ShaderReadLayout, image.Subresource(0, 0));
            if (use == null || !use.Defined || !ReferenceEquals(use, c.ActiveColors[source].Uses[0])) return false;
            UseGraphics(c, reference.A);
        }
        return true;
    }

    private static bool StorageImageView(Device d, ulong token, out GraphicsObject view, out Image image)
    {
        image = null!;
        return GetGraphics(d, token, GraphicsKind.View, out view) && view.ViewType == 1 &&
            view.ViewSelection == new ImageSelection(0, 1, 0, 1) && (view.ViewUsage & StorageImage) != 0 &&
            d.Images.TryGetValue(view.ParentA, out image!) && image.Imported == null && image.MemoryToken != 0 &&
            image.Format == Rgba8 && image.Tiling == 0 && image.Samples == 1 && image.Mips == 1 && image.Layers == 1 &&
            (d.OptimalFeatures(Rgba8) & 2u) != 0;
    }

    private static bool RecordStorageImages(Device d, CommandBuffer c, GraphicsObject pipeline, uint groupsX, uint groupsY)
    {
        if (pipeline.Shader?.StorageImages is not { Length: > 0 } images) return true;
        var workgroup = pipeline.Shader.ComputeDomain!.Workgroup;
        uint width = workgroup.X * groupsX, height = workgroup.Y * groupsY;
        Span<ulong> seen = stackalloc ulong[8];
        int count = 0;
        foreach (var access in images)
        {
            if (!access.Global && (groupsX != 1 || groupsY != 1) ||
                !TryBoundDescriptor(d, c, pipeline, true, access.Address, 1, 3, 32, out var reference) ||
                !StorageImageView(d, reference.A, out var view, out var image) ||
                width > image.Width || height > image.Height ||
                count >= seen.Length || seen[..count].Contains(view.ParentA)) return false;
            // Images exclusively own their allocations, so parent identity
            // also excludes distinct views of the same writable storage.
            seen[count++] = view.ParentA;
            var use = UseImage(d, c, image, view.ParentA, GeneralLayout);
            if (use == null || access.Read && !use.Defined ||
                access.Write && !use.Defined && (width != image.Width || height != image.Height)) return false;
            if (access.Write) use.Defined = true; // every invocation writes once in straight-line code
            UseGraphics(c, reference.A);
        }
        return true;
    }

    private static bool RecordTextureReads(Device d, CommandBuffer c, GraphicsObject pipeline, bool compute = false)
    {
        foreach (var texture in pipeline.TextureSamples)
        {
            if (!TryBoundDescriptor(d, c, pipeline, compute, texture.Image, texture.ImageCount,
                    texture.Sampler.HasValue ? 2u : 1u, texture.Stages, out var imageRef)) return false;
            ulong samplerToken = imageRef.B;
            if (texture.Sampler is { } samplerAddress)
            {
                if (!TryBoundDescriptor(d, c, pipeline, compute, samplerAddress, 1, 0, texture.Stages, out var samplerRef)) return false;
                samplerToken = samplerRef.A;
            }
            if (!GetGraphics(d, samplerToken, GraphicsKind.Sampler, out var sampler) || !sampler.SampleAllowed || sampler.SampleCompare != texture.Compare ||
                !GetGraphics(d, imageRef.A, GraphicsKind.View, out var view) || view.ViewType != texture.ViewType ||
                (view.ViewUsage & SampledImage) == 0 || !d.Images.TryGetValue(view.ParentA, out var image) ||
                image.MemoryToken == 0 || image.Imported != null || (!TextureFormat(image.Format) && !DepthOnlyFormat(image.Format)) || image.Tiling != 0 ||
                image.Samples != 1 || texture.Compare && !d.DepthComparisonFormats.Contains(image.Format) ||
                DepthOnlyFormat(image.Format) && (texture.ViewType is not (1 or 5) || texture.Stages != 16) ||
                (texture.Stages & (1u | 32u)) != 0 && image.Format != Rgba8 || (d.OptimalFeatures(image.Format) & 1u) == 0 ||
                sampler.SampleLinear && (d.OptimalFeatures(image.Format) & 0x1000u) == 0)
                return false;
            // Require every mip/layer cell visible to the native view,
            // irrespective of the sampler's LOD clamp or selected layer. ImageUse retains each exact cell and
            // the same authoritative layout/content as transfers/attachments.
            var selection = view.ViewSelection;
            if (selection.Layers == 0 || selection.Levels == 0) return false;
            if (!compute && (image.Format != Rgba8 || selection.Layers != 1 || selection.Levels != 1))
                c.DeferredGraphicsOnly = false;
            for (uint mip = selection.Mip; mip < selection.Mip + selection.Levels; mip++)
            for (uint layer = selection.Layer; layer < selection.Layer + selection.Layers; layer++)
            {
                var use = UseImage(d, c, image, view.ParentA, ShaderReadLayout, image.Subresource(mip, layer));
                if (use == null || !use.Defined || ActiveColorImage(c, use)) return false;
            }
            UseGraphics(c, imageRef.A); UseGraphics(c, samplerToken);
        }
        return true;
    }
}
#endif
