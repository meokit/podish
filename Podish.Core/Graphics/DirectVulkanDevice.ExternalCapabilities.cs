#if PODISH_NATIVE_VULKAN
using Fiberish.Core;
using System.Security.Cryptography;

namespace Podish.Core.Graphics;

internal sealed unsafe partial class DirectVulkanDevice
{
    private const GuestExtension ExternalCapabilityMask = GuestExtension.ExternalMemoryCapabilities |
        GuestExtension.ExternalFenceCapabilities | GuestExtension.ExternalSemaphoreCapabilities;
    private GuestExtension _hostExternalCapabilities;

    private sealed partial class Session
    {
        internal nint ExternalBufferProperties, ExternalFenceProperties, ExternalSemaphoreProperties, ImageFormatProperties2;
    }

    private GuestExtension NativeExternalCapabilities(nint instance)
    {
        GuestExtension result = GuestExtension.None;
        if (Proc(instance, "vkGetPhysicalDeviceExternalBufferProperties\0"u8) != 0 &&
            Proc(instance, "vkGetPhysicalDeviceImageFormatProperties2\0"u8) != 0)
            result |= GuestExtension.ExternalMemoryCapabilities;
        if (Proc(instance, "vkGetPhysicalDeviceExternalFenceProperties\0"u8) != 0)
            result |= GuestExtension.ExternalFenceCapabilities;
        if (Proc(instance, "vkGetPhysicalDeviceExternalSemaphoreProperties\0"u8) != 0)
            result |= GuestExtension.ExternalSemaphoreCapabilities;
        return result;
    }

    private bool NativeExternalIdentity(nint instance, nint physical)
    {
        nint proc = Proc(instance, "vkGetPhysicalDeviceProperties2\0"u8);
        if (proc == 0) return false;
        Span<byte> root = stackalloc byte[840], node = stackalloc byte[64];
        InitHeader(root, 1000059001); InitHeader(node, 1000071004);
        fixed (byte* r = root, n = node)
        {
            PutPointer(root, 8, n);
            ((delegate* unmanaged<nint, void*, void>)proc)(physical, r);
        }
        return VirtualizeExternalIdentity(node);
    }

    private bool InitializeExternalQueries(Session s)
    {
        var enabled = s.InstanceExtensions;
        if ((enabled & GuestExtension.ExternalMemoryCapabilities) != 0)
        {
            s.ExternalBufferProperties = Proc(s.Instance, "vkGetPhysicalDeviceExternalBufferProperties\0"u8);
            s.ImageFormatProperties2 = Proc(s.Instance, "vkGetPhysicalDeviceImageFormatProperties2\0"u8);
            if (s.ExternalBufferProperties == 0 || s.ImageFormatProperties2 == 0) return false;
        }
        if ((enabled & GuestExtension.ExternalFenceCapabilities) != 0)
        {
            s.ExternalFenceProperties = Proc(s.Instance, "vkGetPhysicalDeviceExternalFenceProperties\0"u8);
            if (s.ExternalFenceProperties == 0) return false;
        }
        if ((enabled & GuestExtension.ExternalSemaphoreCapabilities) != 0)
        {
            s.ExternalSemaphoreProperties = Proc(s.Instance, "vkGetPhysicalDeviceExternalSemaphoreProperties\0"u8);
            if (s.ExternalSemaphoreProperties == 0) return false;
        }
        return true;
    }

    private static bool VirtualizeExternalIdentity(Span<byte> native)
    {
        // The virtual device is not a native external-handle peer. Use
        // stable domain-separated UUIDs based on real native identities,
        // not a host pointer or a fabricated interoperable device UUID.
        if (native[16..32].IndexOfAnyExcept((byte)0) < 0 || native[32..48].IndexOfAnyExcept((byte)0) < 0)
            return false;
        HashIdentity(native[16..32], "Podish Vulkan virtual device v1"u8);
        HashIdentity(native[32..48], "Podish Vulkan bridge driver v1"u8);
        native[48..64].Clear(); // no Win32 LUID/node interoperability
        return true;
    }

    private static void HashIdentity(Span<byte> uuid, ReadOnlySpan<byte> domain)
    {
        Span<byte> source = stackalloc byte[64], digest = stackalloc byte[32];
        domain.CopyTo(source); uuid.CopyTo(source[domain.Length..]);
        SHA256.HashData(source[..(domain.Length + 16)], digest);
        digest[..16].CopyTo(uuid);
    }

    private static bool KnownExternalMemoryType(uint type) => IsPowerOfTwo(type) && type <= 1024;
    private static bool CoreExternalMemoryType(uint type) => IsPowerOfTwo(type) && type <= 64;

    private static int QueryExternalProperties(Session s, FiberTask task, nint physical, ReadOnlySpan<ulong> f,
        GuestExtension bit)
    {
        bool memory = bit == GuestExtension.ExternalMemoryCapabilities;
        bool fence = bit == GuestExtension.ExternalFenceCapabilities;
        var inputType = memory ? DirectVulkanStruct.PhysicalDeviceExternalBufferInfo :
            fence ? DirectVulkanStruct.PhysicalDeviceExternalFenceInfo : DirectVulkanStruct.PhysicalDeviceExternalSemaphoreInfo;
        var outputType = memory ? DirectVulkanStruct.ExternalBufferProperties :
            fence ? DirectVulkanStruct.ExternalFenceProperties : DirectVulkanStruct.ExternalSemaphoreProperties;
        Span<byte> input = stackalloc byte[memory ? 32 : 24], result = stackalloc byte[32];
        if (!ReadPromotedInput(task, f[2], inputType, input) ||
            !PlainPromotedOutput(task, f[3], outputType)) return InitializationFailed;
        uint handleType = U32(input, memory ? 24 : 16);
        if (memory ? !KnownExternalMemoryType(handleType) || U32(input, 20) == 0 || (U32(input, 20) & ~0x1ffu) != 0 ||
                (U32(input, 16) & ~0xfu) != 0
            : !IsPowerOfTwo(handleType) || handleType > (fence ? 8u : 16u)) return InitializationFailed;
        nint proc = memory ? s.ExternalBufferProperties : fence ? s.ExternalFenceProperties : s.ExternalSemaphoreProperties;
        if (proc == 0) return ExtensionNotPresent;
        InitHeader(result, (uint)outputType);
        // Query actual native core handle enumerants for the reviewed
        // ordinary resource parameters. Guest optional handle types with
        // no enabled native extension are never forwarded.
        if (!memory || CoreExternalMemoryType(handleType) && U32(input, 16) == 0)
            fixed (byte* i = input, r = result)
                ((delegate* unmanaged<nint, void*, void*, void>)proc)(physical, i, r);

        // Guest capability intersection: no generic external handle import
        // or export ABI. PGR1's private backing is not an external handle
        // capability. Do not leak native feature or compatible-export bits.
        result[16..].Clear();
        if (memory) Put32(result, 24, handleType); // self compatibility required; no import/export features
        Write(task, GuestOffset(f[3], 16), result[16..28]);
        return Success;
    }

    private static int QueryImageFormatPromoted(Session s, FiberTask task, nint physical, ulong address, ulong output)
    {
        Span<byte> input = stackalloc byte[40], node = stackalloc byte[24], properties = stackalloc byte[32];
        if (!ReadChainedInput(task, address, DirectVulkanStruct.PhysicalDeviceImageFormatInfo2, input) ||
            !ReadPromotedOutput(task, output, DirectVulkanStruct.ImageFormatProperties2, out ulong next)) return FormatNotSupported;
        ulong inputNext = U64(input, 8);
        bool external = (s.InstanceExtensions & GuestExtension.ExternalMemoryCapabilities) != 0;
        uint handle = 0;
        if (inputNext != 0)
        {
            if (!external || !ReadPromotedInput(task, inputNext, DirectVulkanStruct.PhysicalDeviceExternalImageFormatInfo, node))
                return FormatNotSupported;
            handle = U32(node, 16);
            if (handle != 0 && !KnownExternalMemoryType(handle)) return FormatNotSupported;
        }
        if (next != 0 && (!external || !PlainPromotedOutput(task, next, DirectVulkanStruct.ExternalImageFormatProperties) ||
            Overlap(next, 32, output, 48))) return FormatNotSupported;
        uint format = U32(input, 16), type = U32(input, 20), tiling = U32(input, 24), usage = U32(input, 28);
        int rc = FormatNotSupported;
        properties.Clear();
        if ((TextureFormat(format) || format == DepthStencil) && type == Image2D && tiling <= 1 && U32(input, 32) is 0 or CubeCompatible)
        {
            if (handle == 0)
                rc = ImageFormat(s.PhysicalProfiles[physical], s.ImageFormatProperties, physical, usage, tiling, properties, format, U32(input, 32));
            else if (U32(input, 32) == 0 && s.ImageFormatProperties2 != 0 && CoreExternalMemoryType(handle) && ImageUsage(usage, format))
            {
                // Real native image capability query, with only local
                // reviewed-chain storage. Guest external image support is
                // empty regardless of native support.
                Span<byte> native = stackalloc byte[48], nativeExternal = stackalloc byte[32];
                InitHeader(native, 1000059003); InitHeader(nativeExternal, 1000071001);
                fixed (byte* i = input, n = node, r = native, ext = nativeExternal)
                {
                    PutPointer(input, 8, n); PutPointer(native, 8, ext);
                    ((delegate* unmanaged<nint, void*, void*, int>)s.ImageFormatProperties2)(physical, i, r);
                }
            }
        }
        if (rc != Success) properties.Clear();
        Write(task, GuestOffset(output, 16), properties);
        // handleType zero means the external output node is ignored.
        // On error the extension output is unspecified; do not publish
        // native external fields or claim any export/import capability.
        return rc;
    }
}
#endif
