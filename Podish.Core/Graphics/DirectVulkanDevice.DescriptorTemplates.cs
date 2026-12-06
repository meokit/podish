#if PODISH_NATIVE_VULKAN
using Fiberish.Core;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const int MaxDescriptorTemplates = 16, MaxTemplateGuestBytes = 64 * 1024;
    private readonly record struct TemplateEntry(uint Binding, uint First, uint Type, int Count, int Size,
        ulong GuestOffset, ulong GuestStride, int NativeOffset);
    private sealed record DescriptorTemplate(ulong Handle, ulong Layout, DescriptorLayout Definition, TemplateEntry[] Entries, int NativeSize);

    private sealed partial class Device
    {
        internal nint CreateDescriptorTemplate, DestroyDescriptorTemplate, UpdateDescriptorTemplate;
        internal readonly Dictionary<ulong, DescriptorTemplate> DescriptorTemplates = [];
    }

    private static bool InitializeDescriptorTemplates(Session s, Device d)
    {
        d.CreateDescriptorTemplate = DeviceProc(s, d.Handle, "vkCreateDescriptorUpdateTemplate\0"u8);
        d.DestroyDescriptorTemplate = DeviceProc(s, d.Handle, "vkDestroyDescriptorUpdateTemplate\0"u8);
        d.UpdateDescriptorTemplate = DeviceProc(s, d.Handle, "vkUpdateDescriptorSetWithTemplate\0"u8);
        return d.CreateDescriptorTemplate != 0 && d.DestroyDescriptorTemplate != 0 && d.UpdateDescriptorTemplate != 0;
    }

    private static bool ReferencedByTemplates(Device d, ulong layout)
    {
        foreach (var template in d.DescriptorTemplates.Values)
            if (template.Layout == layout) return true;
        return false;
    }

    private static void CloseDescriptorTemplates(Device d)
    {
        foreach (var template in d.DescriptorTemplates.Values)
            DestroyDescriptorNative(d, d.DestroyDescriptorTemplate, template.Handle);
        d.DescriptorTemplates.Clear();
    }

    private static int DestroyDescriptorTemplate(Device d, ulong token, ulong allocator)
    {
        if (allocator != 0) return InitializationFailed;
        if (token == 0) return Success;
        if (!d.DescriptorTemplates.Remove(token, out var template)) return InitializationFailed;
        DestroyDescriptorNative(d, d.DestroyDescriptorTemplate, template.Handle);
        return Success;
    }

    private int CreateDescriptorTemplate(Session s, Device d, FiberTask task, ulong address, ulong allocator, ulong output)
    {
        if (allocator != 0 || d.DescriptorTemplates.Count >= MaxDescriptorTemplates) return InitializationFailed;
        Span<byte> info = stackalloc byte[72];
        if (!ReadPromotedInput(task, address, DirectVulkanStruct.DescriptorUpdateTemplateCreateInfo, info) ||
            U32(info, 16) != 0 || U32(info, 32) != 0) return InitializationFailed; // descriptor-set only, not push
        uint count = U32(info, 20);
        ulong layoutToken = U64(info, 40);
        if (count is 0 or > MaxDescriptorBatch || !d.DescriptorLayouts.TryGetValue(layoutToken, out var layout))
            return InitializationFailed;
        Span<byte> entries = stackalloc byte[(int)count * 32];
        Read(task, U64(info, 24), entries);
        var metadata = new TemplateEntry[count];
        int cursor = 0;
        var touched = new bool[layout.Slots];
        for (int i = 0; i < count; i++)
        {
            var entry = entries.Slice(i * 32, 32);
            uint binding = U32(entry, 0), first = U32(entry, 4), n = U32(entry, 8), type = U32(entry, 12);
            if (!layout.Find(binding, first, n, out var b) || b.Type != type) return InitializationFailed;
            int slot = b.Start + (int)first, size = type is 4 or 5 ? 8 : 24;
            for (int j = slot; j < slot + (int)n; j++)
            {
                if (touched[j]) return InitializationFailed; // no overlapping destination writes
                touched[j] = true;
            }
            ulong guestOffset = U64(entry, 16), guestStride = U64(entry, 24);
            if (guestOffset > MaxTemplateGuestBytes || guestStride > MaxTemplateGuestBytes ||
                guestOffset + guestStride * (n - 1) + (uint)size > MaxTemplateGuestBytes)
                return InitializationFailed;
            metadata[i] = new(binding, first, type, (int)n, size, guestOffset, guestStride, cursor);
            // Native data is compact, aligned, independent of guest data's
            // offsets/strides. No guest layout or pointer reaches native.
            Put64(entry, 16, (ulong)cursor); Put64(entry, 24, (ulong)size);
            cursor += (int)n * size;
        }
        InitHeader(info, 1000085000); Put32(info, 20, count); Put64(info, 40, layout.Handle);
        ulong handle = 0;
        WriteToken(task, output, 0);
        int rc;
        fixed (byte* p = info, e = entries)
        {
            PutPointer(info, 24, e);
            rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)d.CreateDescriptorTemplate)(d.Handle, p, null, &handle);
        }
        if (rc != Success) return rc;
        if (handle == 0) return InitializationFailed;
        ulong token = Token((uint)s.Token);
        try
        {
            d.DescriptorTemplates.Add(token, new(handle, layoutToken, layout, metadata, cursor));
            WriteToken(task, output, token);
        }
        catch
        {
            d.DescriptorTemplates.Remove(token);
            DestroyDescriptorNative(d, d.DestroyDescriptorTemplate, handle);
            throw;
        }
        return Success;
    }

    private static bool CompatibleTemplateLayout(DescriptorLayout expected, DescriptorLayout actual)
    {
        if (ReferenceEquals(expected, actual)) return true;
        // Flags zero and immutable samplers absent in this profile. Binding
        // order does not affect identical Vulkan layout definitions.
        if (expected.Bindings.Length != actual.Bindings.Length) return false;
        foreach (var binding in expected.Bindings)
            if (!actual.Find(binding.Binding, 0, binding.Count, out var found) ||
                binding.Count != found.Count || binding.Type != found.Type || binding.Stages != found.Stages)
                return false;
        return true;
    }

    private static int UpdateDescriptorTemplate(Device d, FiberTask task, ulong setToken, ulong templateToken, ulong address)
    {
        if (!d.DescriptorSets.TryGetValue(setToken, out var set) || PendingDescriptorSet(d, set) ||
            !d.DescriptorTemplates.TryGetValue(templateToken, out var template) || !CompatibleTemplateLayout(template.Definition, set.Layout))
            return InitializationFailed;
        Span<byte> payload = new byte[template.NativeSize];
        var changes = new DescriptorChanges();
        foreach (var entry in template.Entries)
        {
            if (!set.Layout.Find(entry.Binding, entry.First, (uint)entry.Count, out var binding) || binding.Type != entry.Type)
                return InitializationFailed;
            for (int i = 0; i < entry.Count; i++)
            {
                var data = payload.Slice(entry.NativeOffset + i * entry.Size, entry.Size);
                Read(task, GuestOffset(address, entry.GuestOffset + entry.GuestStride * (ulong)i), data);
                if (!TranslateDescriptor(d, entry.Type, data, out var reference)) return InitializationFailed;
                changes.Set(set, binding.Start + (int)entry.First + i, reference);
            }
        }
        // All typed references validated before the single real native update.
        fixed (byte* p = payload)
            ((delegate* unmanaged<nint, ulong, ulong, void*, void>)d.UpdateDescriptorTemplate)(d.Handle, set.Handle, template.Handle, p);
        changes.Apply(d);
        return Success;
    }
}
#endif
