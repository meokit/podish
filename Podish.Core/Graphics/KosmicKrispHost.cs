using System.Runtime.InteropServices;

namespace Podish.Core.Graphics;

/// <summary>Trusted Apple native driver selection shared by the Vulkan and Zink producers.</summary>
internal static unsafe class KosmicKrispHost
{
    internal const string GuestLibraryEnvironment = "PODISH_KOSMICKRISP_LIBRARY";
    internal const string ZinkLibraryEnvironment = "PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY";

    // A successful call transfers one native library reference to its owner.
    // Validation creates only a temporary Vulkan instance, not a VkDevice or queue.
    internal static nint Load(string path, string environment, out nint resolver)
    {
        nint library = Open(path, environment, out resolver);
        try { Validate(resolver, (1u << 22) | (2u << 12)); return library; }
        catch { NativeLibrary.Free(library); throw; }
    }

    // Vulkan needs to select its native API ceiling before the one identity
    // probe. Open alone is never sufficient for exposing a driver to guests.
    internal static nint Open(string path, string environment, out nint resolver)
    {
        if (!(OperatingSystem.IsMacOS() || OperatingSystem.IsIOS()) ||
            RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            throw new PlatformNotSupportedException("Native Vulkan requires KosmicKrisp on an Apple ARM64 host.");
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException($"{environment} must be an absolute host path.", nameof(path));

        nint library = NativeLibrary.Load(path);
        try
        {
            // Bind the packaged ICD directly. A system loader is not supported.
            resolver = NativeLibrary.GetExport(library, "vk_icdGetInstanceProcAddr");
            return library;
        }
        catch
        {
            NativeLibrary.Free(library);
            throw;
        }
    }

    private static nint Proc(nint resolver, nint instance, ReadOnlySpan<byte> name)
    {
        fixed (byte* pointer = name)
            return ((delegate* unmanaged<nint, byte*, nint>)resolver)(instance, pointer);
    }

    // Native LP64 layouts checked against the pinned Vulkan-Headers. All
    // storage is host-owned, never taken from a guest structure.
    [StructLayout(LayoutKind.Explicit, Size = 48)]
    internal struct ApplicationInfo
    {
        [FieldOffset(0)] public uint SType;
        [FieldOffset(44)] public uint ApiVersion;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    internal struct InstanceInfo
    {
        [FieldOffset(0)] public uint SType;
        [FieldOffset(24)] public ApplicationInfo* Application;
    }

    [StructLayout(LayoutKind.Explicit, Size = 536)]
    private struct DriverProperties
    {
        [FieldOffset(0)] public uint SType;
        [FieldOffset(16)] public uint DriverId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 840)]
    private struct Properties2
    {
        [FieldOffset(0)] public uint SType;
        [FieldOffset(8)] public DriverProperties* Next;
        [FieldOffset(16)] public uint ApiVersion;
    }

    // Query the real device identity; a file name, path or ICD resolver alone
    // does not identify the driver. The configured native driver is trusted.
    internal static void Validate(nint resolver, uint apiVersion, Action<nint, nint, uint>? inspect = null)
    {
        const uint kosmicKrispDriverId = 28; // VK_DRIVER_ID_MESA_KOSMICKRISP
        const uint maxPhysicalDevices = 64;
        var createInstance = (delegate* unmanaged<InstanceInfo*, void*, nint*, int>)Proc(resolver, 0, "vkCreateInstance\0"u8);
        if (createInstance == null) throw new EntryPointNotFoundException("Host Vulkan vkCreateInstance");

        var application = new ApplicationInfo { SType = 0, ApiVersion = apiVersion };
        var info = new InstanceInfo { SType = 1, Application = &application };
        nint instance = 0;
        if (createInstance(&info, null, &instance) != 0 || instance == 0)
            throw new InvalidOperationException("Could not initialize the KosmicKrisp Vulkan 1.2 identity probe.");
        var destroy = (delegate* unmanaged<nint, void*, void>)Proc(resolver, instance, "vkDestroyInstance\0"u8);
        if (destroy == null) throw new EntryPointNotFoundException("KosmicKrisp vkDestroyInstance");
        try
        {
            var enumerate = (delegate* unmanaged<nint, uint*, nint*, int>)Proc(resolver, instance, "vkEnumeratePhysicalDevices\0"u8);
            var properties = (delegate* unmanaged<nint, Properties2*, void>)Proc(resolver, instance, "vkGetPhysicalDeviceProperties2\0"u8);
            if (enumerate == null || properties == null)
                throw new EntryPointNotFoundException("KosmicKrisp physical device identity queries");
            uint count = 0;
            if (enumerate(instance, &count, null) != 0 || count is 0 or > maxPhysicalDevices)
                throw new InvalidOperationException("KosmicKrisp reported no usable physical devices.");
            Span<nint> physical = stackalloc nint[(int)count];
            fixed (nint* devices = physical)
                if (enumerate(instance, &count, devices) != 0 || count != physical.Length)
                    throw new InvalidOperationException("KosmicKrisp physical device enumeration failed.");
            foreach (nint device in physical)
            {
                var driver = new DriverProperties { SType = 1000196000 };
                var props = new Properties2 { SType = 1000059001, Next = &driver };
                properties(device, &props);
                if (driver.DriverId != kosmicKrispDriverId)
                    throw new InvalidOperationException("Unsupported native Vulkan driver: only KosmicKrisp is supported.");
                inspect?.Invoke(instance, device, props.ApiVersion);
            }
        }
        finally { destroy(instance, null); }
    }
}
