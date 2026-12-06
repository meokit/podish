#if PODISH_NATIVE_VULKAN
using System.Runtime.InteropServices;
using System.Text;
using Fiberish.Core;
using Microsoft.Extensions.Logging;
using G = Podish.Core.Graphics.PassthroughVulkanGenerated;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    internal static bool VersionEnabled(uint api, string token) =>
        token.StartsWith("VK_VERSION_1_", StringComparison.Ordinal) && token.Length == 14 &&
        api >= (V10 | ((uint)(token[^1] - '0') << 12));

    internal static Dictionary<string, uint> FilterExtensions(IReadOnlyDictionary<string, uint> host,
        string scope, uint api, IReadOnlySet<string>? instance = null)
    {
        var result = host.Where(p => G.Extensions.TryGetValue(p.Key, out var spec) &&
            spec.Scope == scope && !spec.Private && !G.Blacklist.Contains(p.Key))
            .ToDictionary(p => p.Key, p => Math.Min(p.Value, (uint)G.Extensions[p.Key].SpecVersion), StringComparer.Ordinal);
        bool changed;
        do
        {
            changed = false;
            foreach (string name in result.Keys.ToArray())
                if (!G.DependenciesSatisfied(G.Extensions[name].Depends,
                    x => VersionEnabled(api, x) || result.ContainsKey(x) || instance?.Contains(x) == true))
                { result.Remove(name); changed = true; }
        } while (changed);
        return result;
    }

    // Device extension dependencies use the API that the instance and
    // physical device can actually negotiate, not just the physical maximum.
    internal static Dictionary<string, uint> FilterDeviceExtensions(IReadOnlyDictionary<string, uint> host,
        uint instanceApi, uint physicalApi, IReadOnlySet<string> instanceExtensions) =>
        FilterExtensions(host, "device", Math.Min(instanceApi, physicalApi), instanceExtensions);

    private Dictionary<string, uint> EnumerateHostExtensions(nint instance, nint physical)
    {
        nint p = Proc(instance, physical == 0 ? "vkEnumerateInstanceExtensionProperties" : "vkEnumerateDeviceExtensionProperties");
        if (p == 0) throw new VkFailure(InitializationFailed);
        uint count = 0;
        int Invoke(uint* c, void* data) => physical == 0
            ? ((delegate* unmanaged<byte*, uint*, void*, int>)p)(null, c, data)
            : ((delegate* unmanaged<nint, byte*, uint*, void*, int>)p)(physical, null, c, data);
        if (Invoke(&count, null) != 0 || count > 65536) throw new VkFailure(InitializationFailed);
        byte[] bytes = new byte[checked((int)count * 260)];
        fixed (byte* b = bytes)
            if (Invoke(&count, b) != 0 || count > bytes.Length / 260) throw new VkFailure(InitializationFailed);
        var values = new Dictionary<string, uint>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            var text = bytes.AsSpan(i * 260, 256);
            int end = text.IndexOf((byte)0);
            if (end < 0) continue;
            values[Encoding.UTF8.GetString(text[..end])] = BitConverter.ToUInt32(bytes, i * 260 + 256);
        }
        return values;
    }

    private nint[] EnumeratePhysical(nint instance)
    {
        nint p = Proc(instance, "vkEnumeratePhysicalDevices");
        uint count = 0;
        var enumerate = (delegate* unmanaged<nint, uint*, nint*, int>)p;
        if (p == 0 || enumerate(instance, &count, null) != 0 || count > 65536)
            throw new VkFailure(InitializationFailed);
        nint[] values = new nint[count];
        fixed (nint* b = values)
            if (enumerate(instance, &count, b) != 0 || count != values.Length) throw new VkFailure(InitializationFailed);
        return values;
    }

    private uint PhysicalApi(nint instance, nint physical)
    {
        byte* props = stackalloc byte[824];
        ((delegate* unmanaged<nint, void*, void>)Proc(instance, "vkGetPhysicalDeviceProperties"))(physical, props);
        return CapApi(*(uint*)props, _ceiling);
    }

    private void ValidateDriver()
    {
        byte* app = stackalloc byte[48]; new Span<byte>(app, 48).Clear();
        *(uint*)(app + 44) = Math.Max(_instanceApi, V10 | (2u << 12));
        byte* ci = stackalloc byte[64]; new Span<byte>(ci, 64).Clear();
        *(uint*)ci = 1; *(nint*)(ci + 24) = (nint)app;
        nint instance = 0;
        if (((delegate* unmanaged<void*, void*, nint*, int>)Proc(0, "vkCreateInstance"))(ci, null, &instance) != 0)
            throw new InvalidOperationException("Could not initialize selected Vulkan ICD.");
        try
        {
            var physicals = EnumeratePhysical(instance);
            if (physicals.Length == 0) throw new InvalidOperationException("No KosmicKrisp physical devices");
            byte* props = stackalloc byte[840]; byte* driver = stackalloc byte[536];
            foreach (nint physical in physicals)
            {
                new Span<byte>(props, 840).Clear(); new Span<byte>(driver, 536).Clear();
                *(uint*)props = 1000059001; *(uint*)driver = 1000196000; *(nint*)(props + 8) = (nint)driver;
                nint get = Proc(instance, "vkGetPhysicalDeviceProperties2");
                if (get == 0) throw new InvalidOperationException("ICD identity query unavailable");
                ((delegate* unmanaged<nint, void*, void>)get)(physical, props);
                if (*(uint*)(driver + 16) != 28) throw new InvalidOperationException("Only KosmicKrisp is permitted.");
            }
        }
        finally { ((delegate* unmanaged<nint, void*, void>)Proc(instance, "vkDestroyInstance"))(instance, null); }
    }

    private void EnsurePhysical(Handle physical)
    {
        lock (physical)
        {
            if (physical.AvailableExtensions != null) return;
            var s = physical.Session;
            nint instance = s.Instance!.Native;
            byte* properties = stackalloc byte[824];
            ((delegate* unmanaged<nint, void*, void>)Proc(instance, "vkGetPhysicalDeviceProperties"))(physical.Native, properties);
            physical.Api = CapApi(*(uint*)properties, _ceiling);
            physical.MapAlignment = *(ulong*)(properties + 600);
            if (physical.MapAlignment == 0 || (physical.MapAlignment & (physical.MapAlignment - 1)) != 0)
                throw new VkFailure(InitializationFailed);
            var host = EnumerateHostExtensions(instance, physical.Native);
            physical.AvailableExtensions = FilterDeviceExtensions(host, s.Api, physical.Api, s.Extensions);
            physical.MemoryProperties = new byte[520];
            fixed (byte* p = physical.MemoryProperties)
                ((delegate* unmanaged<nint, void*, void>)Proc(instance, "vkGetPhysicalDeviceMemoryProperties"))(physical.Native, p);
            if (host.ContainsKey("VK_EXT_external_memory_host"))
            {
                byte* p = stackalloc byte[840]; byte* ext = stackalloc byte[24];
                new Span<byte>(p, 840).Clear(); new Span<byte>(ext, 24).Clear();
                *(uint*)p = 1000059001; *(nint*)(p + 8) = (nint)ext; *(uint*)ext = 1000178002;
                nint get = Proc(instance, "vkGetPhysicalDeviceProperties2");
                if (get == 0) get = Proc(instance, "vkGetPhysicalDeviceProperties2KHR");
                if (get != 0)
                {
                    ((delegate* unmanaged<nint, void*, void>)get)(physical.Native, p);
                    ulong align = *(ulong*)(ext + 16);
                    if (align != 0 && (align & (align - 1)) == 0 && align <= (ulong)Environment.SystemPageSize)
                    {
                        physical.HostImport = true; physical.ImportAlignment = align;
                        if (_nativeBuffersRequested && s.Hal && ExternalBufferImportable(instance, physical.Native, ForeignHostMemory, 0, 3))
                            physical.AvailableExtensions["VK_ANDROID_native_buffer"] = 7;
                    }
                }
            }
            _logger.LogInformation("Vulkan physical API {Api}; host pointer import {Import} ({Alignment}); native buffer requested {Requested}, session HAL {Hal}, advertised {Native}",
                VersionText(physical.Api), physical.HostImport, physical.ImportAlignment, _nativeBuffersRequested, s.Hal,
                physical.AvailableExtensions.ContainsKey("VK_ANDROID_native_buffer"));
            physical.GuestMemoryProperties = (byte[])physical.MemoryProperties.Clone();
            if (physical.HostImport)
            {
                uint count = BitConverter.ToUInt32(physical.MemoryProperties, 0), next = count;
                for (uint i = 0; i < count && next < 32; i++)
                    if ((MemoryFlags(physical, i) & HostVisible) != 0)
                    {
                        physical.ImportTypes.Add(next, i);
                        physical.MemoryProperties.AsSpan(4 + (int)i * 8, 8)
                            .CopyTo(physical.GuestMemoryProperties.AsSpan(4 + (int)next * 8, 8));
                        next++;
                    }
                BitConverter.TryWriteBytes(physical.GuestMemoryProperties.AsSpan(0, 4), next);
            }
            // An ordinary native allocation is staged, so the guest cannot
            // truthfully rely on coherent persistent visibility for it.
            uint nativeCount = BitConverter.ToUInt32(physical.MemoryProperties, 0);
            for (uint i = 0; i < nativeCount && i < 32; i++)
            {
                int offset = 4 + (int)i * 8;
                uint flags = BitConverter.ToUInt32(physical.GuestMemoryProperties, offset);
                BitConverter.TryWriteBytes(physical.GuestMemoryProperties.AsSpan(offset, 4), flags & ~HostCoherent);
            }
        }
    }

    // Host instance core and enabled instance extensions govern instance
    // functions. Physical device extension commands are queryable before a
    // logical device exists, using the driver's advertised device extensions.
    private bool Available(Session s, Handle? physical, Handle? device, string[] alternatives,
        HashSet<string>? requested = null, uint requestedApi = 0, bool instanceResolver = false)
    {
        if (physical != null) EnsurePhysical(physical);
        uint api = requestedApi != 0 ? requestedApi : device?.Api ?? s.Api;
        return G.Available(alternatives, token =>
        {
            if (VersionEnabled(api, token) || s.Extensions.Contains(token) || requested?.Contains(token) == true)
                return true;
            if (token.Contains("::", StringComparison.Ordinal)) return true; // feature requirements belong to the driver
            if (device != null) return device.Extensions.Contains(token);
            if (physical?.AvailableExtensions?.ContainsKey(token) == true) return true;
            if (instanceResolver && s.Instance != null && G.Extensions.TryGetValue(token, out var extension) && extension.Scope == "device")
                return ResolverPhysicalExtensions(s).Contains(token);
            return false;
        });
    }

    private HashSet<string> ResolverPhysicalExtensions(Session s)
    {
        lock (s)
        {
            if (s.ResolverExtensions != null) return s.ResolverExtensions;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (nint physical in EnumeratePhysical(s.Instance!.Native))
            {
                var host = EnumerateHostExtensions(s.Instance.Native, physical);
                names.UnionWith(FilterDeviceExtensions(host, s.Api, PhysicalApi(s.Instance.Native, physical), s.Extensions).Keys);
                if (_nativeBuffersRequested && s.Hal && host.ContainsKey("VK_EXT_external_memory_host") &&
                    ExternalBufferImportable(s.Instance.Native, physical, ForeignHostMemory, 0, 3)) names.Add("VK_ANDROID_native_buffer");
            }
            return s.ResolverExtensions = names;
        }
    }

    private static bool UnsupportedCore(string name) => name is "vkCopyMemoryToImage" or "vkCopyImageToMemory" or "vkCopyImageToImage" or
        "vkTransitionImageLayout" or "vkQueueBindSparse" or "vkGetDeviceQueue2Protected";

    private bool CommandAvailable(CallContext c, G.Command command) =>
        !UnsupportedCore(command.Canonical) && (command.Scope == "global" ||
            Available(c.Session, c.Physical, c.Device, command.Availability, c.Requested, c.RequestedApi));

    private bool StructureAvailable(CallContext c, G.Aggregate layout) =>
        layout.Name is not ("VkImageToMemoryCopy" or "VkMemoryToImageCopy" or "VkMemoryMapPlacedInfoEXT" or
            "VkExternalMemoryBufferCreateInfo" or "VkExternalMemoryImageCreateInfo" or "VkExportMemoryAllocateInfo" or
            "VkExportFenceCreateInfo" or "VkExportSemaphoreCreateInfo" or "VkMemoryOpaqueCaptureAddressAllocateInfo" or
            "VkBufferOpaqueCaptureAddressCreateInfo" or "VkDeviceQueueGlobalPriorityCreateInfo" or
            "VkNativeBufferANDROID" or "VkSwapchainImageCreateInfoANDROID" or "VkPhysicalDevicePresentationPropertiesANDROID") &&
        Available(c.Session, c.Physical, c.Device, layout.Availability, c.Requested,
            c.QueryOutput && c.Physical != null ? c.Physical.Api : c.RequestedApi);

    private bool Resolver(Session s, ReadOnlySpan<ulong> frame)
    {
        if (s.Instance == null || frame[3] > 1 || frame[2] > uint.MaxValue ||
            !G.Commands.TryGetValue((G.Operation)frame[2], out var command)) return false;
        bool device = frame[3] == 1;
        Handle root = Lookup(s, frame[1], device ? "VkDevice" : "VkInstance");
        lock (_lifecycleGate)
        {
            if (root.Destroying || root.Retired) return false;
            root.Pins++;
        }
        try
        {
            if (device && command.Scope != "device") return false;
            if (!Available(s, device ? root.Parent : null, device ? root : null, command.Availability, instanceResolver: !device))
                return false;
            if (command.Name.EndsWith("ANDROID", StringComparison.Ordinal)) return device ? root.NativeBuffers : _nativeBuffersRequested && s.Hal;
            return (device ? DeviceProc(root, command.Name) : Proc(root.Native, command.Name)) != 0;
        }
        finally { lock (_lifecycleGate) root.Pins--; }
    }

    internal static bool MaskedFeature(string name) =>
        name == "sparseBinding" || name.StartsWith("sparseResidency", StringComparison.Ordinal) ||
        name is "protectedMemory" or "bufferDeviceAddressCaptureReplay" or "bufferDeviceAddressMultiDevice" or
            "hostImageCopy" or "globalPriorityQuery" or "descriptorBufferCaptureReplay" or "multiDeviceAddress";

    private static void FeatureMask(G.Aggregate layout, nint address, bool reject)
    {
        bool features = layout.Name.Contains("Features", StringComparison.Ordinal);
        foreach (var f in layout.Fields)
        {
            if (features && MaskedFeature(f.Name) && f.Size == 4)
            {
                uint* value = (uint*)(address + f.Offset);
                if (reject && *value != 0) throw new VkFailure(FeatureNotPresent);
                *value = 0;
            }
            else if (f.PointerDepth == 0 && G.Structures.ContainsKey(f.Type))
                FeatureMask(G.Layout(f.Type), address + f.Offset, reject);
        }
    }

    private void FilterOutput(CallContext c, G.Aggregate layout, nint address)
    {
        FeatureMask(layout, address, false);
        if (layout.Name is "VkPhysicalDeviceMemoryProperties" or "VkPhysicalDeviceMemoryProperties2")
        {
            EnsurePhysical(c.Physical!);
            c.Physical!.GuestMemoryProperties!.CopyTo(new Span<byte>((void*)(address +
                (layout.Name == "VkPhysicalDeviceMemoryProperties2" ? 16 : 0)), 520));
        }
        if (layout.Name is "VkMemoryRequirements" or "VkMemoryRequirements2")
        {
            int offset = layout.Name == "VkMemoryRequirements2" ? 32 : 16;
            uint* bits = (uint*)(address + offset);
            if (c.ImportableResource)
                foreach (var (guest, native) in c.Device!.ImportTypes)
                    if ((*bits & (1u << (int)native)) != 0)
                        *bits |= 1u << (int)guest;
        }
        if (layout.Name == "VkPhysicalDeviceProperties") *(uint*)address = CapApi(*(uint*)address, _ceiling);
        if (layout.Name == "VkPhysicalDeviceProperties2") *(uint*)(address + 16) = CapApi(*(uint*)(address + 16), _ceiling);
        // Guest external handles never designate host file descriptors, host
        // memory or native semaphore payloads.
        if (layout.Name is "VkExternalBufferProperties" or "VkExternalImageFormatProperties" or "VkExternalFenceProperties" or "VkExternalSemaphoreProperties")
            new Span<byte>((void*)(address + (layout.SType.HasValue ? 16 : 0)), layout.Size - (layout.SType.HasValue ? 16 : 0)).Clear();
    }

    private static ulong Result(int rc) => unchecked((ulong)(long)rc);

    private ulong EnumerateGuest(CallContext c, ulong countAddress, ulong output, Dictionary<string, uint> values)
    {
        uint count = (uint)values.Count;
        if (output == 0) { Write32(c.Task, countAddress, count); return 0; }
        uint capacity = Read32(c.Task, countAddress);
        uint written = Math.Min(capacity, count);
        Span<byte> item = stackalloc byte[260];
        int i = 0;
        foreach (var (name, spec) in values.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (i >= written) break;
            item.Clear(); Encoding.UTF8.GetBytes(name, item);
            BitConverter.TryWriteBytes(item[256..], spec);
            Write(c.Task, checked(output + (ulong)i * 260), item); i++;
        }
        Write32(c.Task, countAddress, written);
        return capacity < count ? (ulong)Incomplete : 0;
    }

    private ulong DispatchCommand(CallContext c, ReadOnlySpan<ulong> a)
    {
        c.Begin(a);
        if (c.Command.Canonical == "vkQueueBindSparse") return Result(FeatureNotPresent);
        if (!CommandAvailable(c, c.Command)) return Result(-7);
        switch (c.Command.Canonical)
        {
            case "vkGetBufferMemoryRequirements": c.ImportableResource = c.Pin(a[1], "VkBuffer", c.Device).ImportableResource; break;
            case "vkGetImageMemoryRequirements": c.ImportableResource = c.Pin(a[1], "VkImage", c.Device).ImportableResource; break;
            case "vkGetBufferMemoryRequirements2":
                c.ImportableResource = c.Pin(Read64(c.Task, a[1] + 16), "VkBuffer", c.Device).ImportableResource; break;
            case "vkGetImageMemoryRequirements2":
                c.ImportableResource = c.Pin(Read64(c.Task, a[1] + 16), "VkImage", c.Device).ImportableResource; break;
        }
        switch (c.Command.Canonical)
        {
            case "vkEnumerateInstanceVersion": Write32(c.Task, a[0], _instanceApi); return 0;
            case "vkEnumerateInstanceLayerProperties": Write32(c.Task, a[0], 0); return 0;
            case "vkEnumerateDeviceLayerProperties": Write32(c.Task, a[1], 0); return 0;
            case "vkEnumerateInstanceExtensionProperties":
                return a[0] != 0 ? Result(-6) : EnumerateGuest(c, a[1], a[2], _instanceExtensions);
            case "vkEnumerateDeviceExtensionProperties":
                EnsurePhysical(c.Physical!);
                return a[1] != 0 ? Result(-6) : EnumerateGuest(c, a[2], a[3], c.Physical!.AvailableExtensions!);
            case "vkQueueBindSparse": return Result(FeatureNotPresent);
            case "vkCmdPushDescriptorSetWithTemplate": return TemplateUpdate(c, a);
            case "vkCmdPushDescriptorSetWithTemplate2": return TemplatePush2(c, a);
            case "vkDestroyImage":
                if (a[1] != 0 && Lookup(c.Session, a[1], "VkImage", c.Device).Data is NativeImage)
                    return DestroyNativeImage(c, a);
                break;
        }
        if (c.Root?.Kind == "VkQueue")
            lock (c.Device!.QueueLocks.GetOrAdd(c.Root.Native, _ => new object())) return G.Dispatch(c, c.Command.Op, a);
        return G.Dispatch(c, c.Command.Op, a);
    }

    private HashSet<string> RequestedExtensions(CallContext c, ulong ci, int countOffset, int listOffset,
        Dictionary<string, uint> available)
    {
        uint count = Read32(c.Task, ci + (ulong)countOffset);
        if (count > 65536) throw new VkFailure(-7);
        ulong list = Read64(c.Task, ci + (ulong)listOffset);
        var requested = new HashSet<string>(StringComparer.Ordinal);
        for (uint i = 0; i < count; i++)
        {
            string name = c.GuestString(Read64(c.Task, checked(list + i * 8ul)));
            if (!available.ContainsKey(name)) throw new VkFailure(-7);
            requested.Add(name);
        }
        return requested;
    }

    private ulong CreateInstance(CallContext c, ReadOnlySpan<ulong> a)
    {
        var s = c.Session;
        lock (s)
        {
            if (s.Instance != null || s.Control) return Result(InitializationFailed);
            EnsureArena(s, c.Task);
            c.Requested = RequestedExtensions(c, a[0], 48, 56, _instanceExtensions);
            if (Read32(c.Task, a[0] + 32) != 0) return Result(-6);
            ulong app = Read64(c.Task, a[0] + 24);
            uint api = app != 0 ? Read32(c.Task, app + 44) : V10;
            c.RequestedApi = s.Api = Math.Min(api == 0 ? V10 : api, _instanceApi);
            nint ci = c.Allocate(64, 8);
            G.MarshalIn(c, G.Layout("VkInstanceCreateInfo"), a[0], ci);
            if (*(nint*)(ci + 24) != 0) *(uint*)(*(nint*)(ci + 24) + 44) = s.Api;
            var host = c.Requested.ToList();
            if (s.Api < (V10 | 1u << 12) && _instanceExtensions.ContainsKey("VK_KHR_external_memory_capabilities") && !host.Contains("VK_KHR_external_memory_capabilities"))
            { host.Add("VK_KHR_external_memory_capabilities"); if (!host.Contains("VK_KHR_get_physical_device_properties2")) host.Add("VK_KHR_get_physical_device_properties2"); }
            if (_validation)
            {
                host.Add("VK_EXT_debug_utils");
                s.ValidationCookie = GCHandle.Alloc(_logger);
                nint debug = Header(c, 48, 1000128004);
                FillDebugInfo(debug, s.ValidationCookie);
                *(nint*)(debug + 8) = *(nint*)(ci + 8); *(nint*)(ci + 8) = debug;
                *(nint*)(ci + 40) = c.NativeStrings(new[] { "VK_LAYER_KHRONOS_validation" }, out uint layerCount);
                *(uint*)(ci + 32) = layerCount;
            }
            *(nint*)(ci + 56) = c.NativeStrings(host, out uint extCount); *(uint*)(ci + 48) = extCount;
            nint instance = 0;
            int rc = ((delegate* unmanaged<void*, void*, nint*, int>)Proc(0, "vkCreateInstance"))((void*)ci, null, &instance);
            if (rc != 0) { FreeValidationCookie(s); return Result(rc); }
            try
            {
                s.Extensions.UnionWith(c.Requested);
                s.Instance = Register(s, c.Task, "VkInstance", instance, null, null);
                if (_validation) AttachValidation(s);
                Write64(c.Task, a[2], s.Instance.Id);
                return 0;
            }
            catch
            {
                if (s.Instance != null) { DetachValidation(s); Retire(s.Instance); }
                ((delegate* unmanaged<nint, void*, void>)Proc(instance, "vkDestroyInstance"))(instance, null);
                FreeValidationCookie(s);
                s.Instance = null; throw;
            }
        }
    }

    private ulong CreateDevice(CallContext c, ReadOnlySpan<ulong> a)
    {
        Handle physical = c.Physical!;
        EnsurePhysical(physical);
        c.Requested = RequestedExtensions(c, a[1], 48, 56, physical.AvailableExtensions!);
        c.RequestedApi = Math.Min(c.Session.Api, physical.Api);
        if (Read32(c.Task, a[1] + 32) != 0) return Result(-6);
        nint ci = c.Allocate(72, 8);
        G.MarshalIn(c, G.Layout("VkDeviceCreateInfo"), a[1], ci);
        nint features = *(nint*)(ci + 64);
        if (features != 0) FeatureMask(G.Layout("VkPhysicalDeviceFeatures"), features, true);
        for (nint chain = *(nint*)(ci + 8); chain != 0; chain = *(nint*)(chain + 8))
            if (G.STypes.TryGetValue(*(int*)chain, out var l)) FeatureMask(l, chain, true);
        var host = c.Requested.Where(n => n != "VK_ANDROID_native_buffer").ToList();
        if (physical.HostImport)
        {
            if (c.Session.Api < (V10 | 1u << 12)) host.Add("VK_KHR_external_memory");
            host.Add("VK_EXT_external_memory_host");
        }
        *(nint*)(ci + 56) = c.NativeStrings(host, out uint extCount); *(uint*)(ci + 48) = extCount;
        nint device = 0;
        int rc = ((delegate* unmanaged<nint, void*, void*, nint*, int>)Proc(c.Session.Instance!.Native, "vkCreateDevice"))
            (physical.Native, (void*)ci, null, &device);
        if (rc != 0) return Result(rc);
        Handle? h = null;
        try
        {
            h = Register(c.Session, c.Task, "VkDevice", device, null, physical);
            h.DeviceProc = Proc(c.Session.Instance.Native, "vkGetDeviceProcAddr");
            h.Api = c.RequestedApi; h.Extensions.UnionWith(c.Requested);
            h.HostImport = physical.HostImport; h.ImportAlignment = physical.ImportAlignment; h.MapAlignment = physical.MapAlignment;
            h.NativeBuffers = h.HostImport && h.Extensions.Contains("VK_ANDROID_native_buffer");
            h.MemoryProperties = physical.MemoryProperties;
            h.GuestMemoryProperties = physical.GuestMemoryProperties; h.ImportTypes = physical.ImportTypes;
            nint queues = *(nint*)(ci + 24);
            if (*(uint*)(ci + 20) != 0 && queues != 0)
            {
                h.QueueFamily = *(uint*)(queues + 20);
                nint queue = 0;
                ((delegate* unmanaged<nint, uint, uint, nint*, void>)RequireProc(h, "vkGetDeviceQueue"))
                    (device, h.QueueFamily, 0, &queue);
                h.FirstQueue = queue;
            }
            Write64(c.Task, a[3], h.Id);
            return 0;
        }
        catch
        {
            if (h != null) Retire(h);
            ((delegate* unmanaged<nint, void*, void>)Proc(c.Session.Instance.Native, "vkDestroyDevice"))(device, null);
            throw;
        }
    }

    private ulong Manual(CallContext c, ReadOnlySpan<ulong> a)
    {
        c.Begin(a);
        switch (c.Command.Canonical)
        {
            case "vkCreateInstance": return CreateInstance(c, a);
            case "vkCreateDevice": return CreateDevice(c, a);
            case "vkDestroyInstance":
                lock (_lifecycleGate)
                    if (c.Session.Objects.Any(h => h.Kind == "VkDevice")) return Result(InitializationFailed);
                DetachValidation(c.Session);
                ulong result = c.Auto(a);
                c.Session.Instance = null;
                FreeValidationCookie(c.Session);
                return result;
            case "vkDestroyDevice":
                // A legal explicit destroy has no remaining native children
                // except queue handles. An interrupted/aborted call is left
                // to descriptor-close retirement, not destroyed underneath work.
                lock (_lifecycleGate)
                    if (c.Session.Objects.Any(h => h.Device == c.Device && h != c.Device && h.Kind != "VkQueue"))
                        return Result(InitializationFailed);
                return c.Auto(a);
            case "vkAllocateMemory": return AllocateMemory(c, a);
            case "vkFreeMemory": return FreeMemory(c, a);
            case "vkMapMemory": case "vkMapMemory2": return MapMemory(c, a);
            case "vkUnmapMemory": case "vkUnmapMemory2": return UnmapMemory(c, a);
            case "vkFlushMappedMemoryRanges": case "vkInvalidateMappedMemoryRanges": return SyncMemory(c, a);
            case "vkCreateImage": return CreateImage(c, a);
            case "vkCreateDescriptorUpdateTemplate": return CreateTemplate(c, a);
            case "vkUpdateDescriptorSetWithTemplate": return TemplateUpdate(c, a);
            case "vkGetSwapchainGrallocUsageANDROID": case "vkGetSwapchainGrallocUsage2ANDROID": return GrallocUsage(c, a);
            case "vkAcquireImageANDROID": return Result(FeatureNotPresent); // async path
            case "vkQueueSignalReleaseImageANDROID": return ReleaseNativeImage(c, a);
            default: return c.Auto(a);
        }
    }

    private sealed record TemplateEntry(uint Count, uint Type, ulong Offset, ulong Stride);
    private sealed record Template(TemplateEntry[] Entries, int Size);
    private ulong CreateTemplate(CallContext c, ReadOnlySpan<ulong> a)
    {
        int count = checked((int)Read32(c.Task, a[1] + 20));
        ulong address = Read64(c.Task, a[1] + 24);
        if (count > 65536) throw new OutOfMemoryException();
        var entries = new TemplateEntry[count]; ulong size = 0;
        for (int i = 0; i < count; i++)
        {
            ulong p = checked(address + (ulong)i * 32);
            uint n = Read32(c.Task, p + 8), type = Read32(c.Task, p + 12);
            ulong offset = Read64(c.Task, p + 16), stride = Read64(c.Task, p + 24);
            int width = DescriptorWidth(type);
            ulong end = type == 1000138000 ? checked(offset + n) : n == 0 ? offset : checked(offset + (n - 1ul) * stride + (ulong)width);
            size = Math.Max(size, end); entries[i] = new(n, type, offset, stride);
        }
        var template = new Template(entries, checked((int)size));
        ulong result = c.Auto(a);
        if (result == 0) Lookup(c.Session, Read64(c.Task, a[3]), "VkDescriptorUpdateTemplate", c.Device).Data = template;
        return result;
    }

    private static int DescriptorWidth(uint type) => type switch
    {
        0 or 1 or 2 or 3 or 10 => 24, 4 or 5 => 8, 6 or 7 or 8 or 9 => 24,
        1000138000 => 1, _ => throw new VkFailure(FeatureNotPresent)
    };

    private nint TranslateTemplate(CallContext c, ulong id, ulong guest)
    {
        var template = c.Pin(id, "VkDescriptorUpdateTemplate", c.Device).Data as Template ?? throw new VkFailure(InitializationFailed);
        nint native = c.Allocate(template.Size, 8);
        if (template.Size != 0) c.Read(guest, new Span<byte>((void*)native, template.Size));
        foreach (var e in template.Entries)
        {
            if (e.Type == 1000138000) continue;
            for (uint i = 0; i < e.Count; i++)
            {
                nint p = native + checked((int)(e.Offset + i * e.Stride));
                void Map(int offset, string kind) => *(ulong*)(p + offset) = c.MapHandle(kind, *(ulong*)(p + offset), false);
                if (e.Type is 0 or 1) Map(0, "VkSampler");
                if (e.Type is 1 or 2 or 3 or 10) Map(8, "VkImageView");
                if (e.Type is 4 or 5) Map(0, "VkBufferView");
                if (e.Type is 6 or 7 or 8 or 9) Map(0, "VkBuffer");
            }
        }
        return native;
    }

    private ulong TemplateUpdate(CallContext c, ReadOnlySpan<ulong> a)
    {
        if (!CommandAvailable(c, c.Command)) return Result(-7);
        bool push = c.Command.Canonical == "vkCmdPushDescriptorSetWithTemplate";
        int templateIndex = push ? 1 : 2, dataIndex = push ? 4 : 3;
        Span<ulong> args = stackalloc ulong[a.Length];
        for (int i = 0; i < a.Length; i++)
            args[i] = i == dataIndex ? (ulong)TranslateTemplate(c, a[templateIndex], a[dataIndex]) : c.Prepare(c.Command, i, a);
        nint proc = c.Resolve(c.Command, a);
        if (proc == 0) return Result(FeatureNotPresent);
        return G.InvokeNative(c.Command.Op, proc, args);
    }
    private ulong TemplatePush2(CallContext c, ReadOnlySpan<ulong> a)
    {
        nint info = c.Allocate(G.Layout("VkPushDescriptorSetWithTemplateInfo").Size, 8);
        // The opaque template payload is translated before entering the ICD.
        G.MarshalIn(c, G.Layout("VkPushDescriptorSetWithTemplateInfo"), a[1], info);
        *(nint*)(info + 40) = TranslateTemplate(c, Read64(c.Task, a[1] + 16), Read64(c.Task, a[1] + 40));
        nint proc = c.Resolve(c.Command, a);
        return proc == 0 ? Result(FeatureNotPresent) : G.InvokeNative(c.Command.Op, proc, [(ulong)c.Root!.Native, (ulong)info]);
    }
    private int OpaqueArgumentCount(CallContext c, G.Parameter p, ReadOnlySpan<ulong> args) => throw new VkFailure(FeatureNotPresent);
    private int OpaqueFieldCount(CallContext c, G.Aggregate layout, G.Field p, ulong address) => throw new VkFailure(FeatureNotPresent);

    private void AttachValidation(Session s)
    {
        nint instance = s.Instance!.Native;
        nint function = Proc(instance, "vkCreateDebugUtilsMessengerEXT");
        if (function == 0) throw new InvalidOperationException("Host debug utils unavailable");
        byte* ci = stackalloc byte[48]; new Span<byte>(ci, 48).Clear();
        FillDebugInfo((nint)ci, s.ValidationCookie);
        ulong messenger = 0;
        int rc = ((delegate* unmanaged<nint, void*, void*, ulong*, int>)function)(instance, ci, null, &messenger);
        if (rc != 0) throw new VkFailure(rc);
        s.DebugMessenger = messenger;
    }
    private static void FillDebugInfo(nint ci, GCHandle cookie)
    {
        *(uint*)ci = 1000128004; *(uint*)(ci + 20) = 0x1100; *(uint*)(ci + 24) = 7;
        *(nint*)(ci + 32) = (nint)(delegate* unmanaged<uint, uint, void*, nint, uint>)&ValidationCallback;
        *(nint*)(ci + 40) = GCHandle.ToIntPtr(cookie);
    }
    [UnmanagedCallersOnly]
    private static uint ValidationCallback(uint severity, uint type, void* data, nint cookie)
    {
        try
        {
            var logger = (ILogger)GCHandle.FromIntPtr(cookie).Target!;
            string? text = Marshal.PtrToStringUTF8(*(nint*)((byte*)data + 40));
            if ((severity & 0x1000) != 0) logger.LogError("Vulkan VVL ERROR: {Message}", text);
            else logger.LogWarning("Vulkan VVL WARNING: {Message}", text);
        }
        catch { }
        return 0;
    }
    private void DetachValidation(Session s)
    {
        if (s.DebugMessenger != 0 && s.Instance != null)
        {
            ((delegate* unmanaged<nint, ulong, void*, void>)Proc(s.Instance.Native, "vkDestroyDebugUtilsMessengerEXT"))
                (s.Instance.Native, s.DebugMessenger, null);
            s.DebugMessenger = 0;
        }
    }
    private static void FreeValidationCookie(Session s)
    {
        if (s.ValidationCookie.IsAllocated) s.ValidationCookie.Free();
    }
}
#endif
