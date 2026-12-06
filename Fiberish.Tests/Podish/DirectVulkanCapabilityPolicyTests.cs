using Podish.Core.Graphics;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanCapabilityPolicyTests
{
    private static uint Api(int minor) => (1u << 22) | ((uint)minor << 12);
    [Theory]
    [InlineData(0, 4, 4, 0)]
    [InlineData(1, 0, 4, 0)]
    [InlineData(1, 4, 0, 0)]
    [InlineData(1, 1, 4, 1)]
    [InlineData(4, 4, 4, 1)]
    public void ShaderTargetUsesGuestAndNativeApiIntersection(int guest, int instance, int physical, int expected)
    {
        var target = DirectVulkanCapabilityPolicy.ShaderEnvironment(Api(guest), Api(instance), Api(physical));
        Assert.Equal(expected == 0 ? ShaderTarget.Vulkan10 : ShaderTarget.Vulkan11, target);
        Assert.True(DirectVulkanCapabilityPolicy.SpirvVersionSupported(target, 0x00010000));
        for (uint v = 0x00010100; v <= 0x00010300; v += 0x100)
            Assert.Equal(expected != 0, DirectVulkanCapabilityPolicy.SpirvVersionSupported(target, v));
        Assert.False(DirectVulkanCapabilityPolicy.SpirvVersionSupported(target, 0x00010400));
    }

    [Fact]
    public void SubgroupRequiresNativeBasicComputeAndValidSize()
    {
        Assert.True(new NativeSubgroupCapability(32, 32, 1).BasicCompute);
        Assert.False(new NativeSubgroupCapability(32, 16, 1).BasicCompute);
        Assert.False(new NativeSubgroupCapability(32, 32, 2).BasicCompute);
        Assert.False(new NativeSubgroupCapability(0, 32, 1).BasicCompute);
        Assert.False(new NativeSubgroupCapability(3, 32, 1).BasicCompute);
    }

    [Theory]
    [InlineData(0, 4, true, false)]
    [InlineData(4, 0, true, false)]
    [InlineData(1, 4, true, true)]
    [InlineData(4, 1, false, false)]
    public void StorageClassRequiresNativeCoreAndTrustedValidator(int instance, int physical, bool validator, bool expected) =>
        Assert.Equal(expected, DirectVulkanCapabilityPolicy.StorageBufferStorageClass(Api(instance), Api(physical), validator));

    [Fact]
    public void Queue2ValidatesExactUnprotectedQueueIdentity()
    {
        Span<byte> info = stackalloc byte[32]; info.Clear();
        static void Put(Span<byte> b, int offset, uint value) =>
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b[offset..], value);
        Put(info, 0, 1000145003); Put(info, 20, 3);
        Assert.True(DirectVulkanCapabilityPolicy.Queue2Request(info, 3));
        Assert.False(DirectVulkanCapabilityPolicy.Queue2Request(info, 0));
        Assert.False(DirectVulkanCapabilityPolicy.Queue2Request(info[..24], 3));
        Put(info, 16, 1); Assert.False(DirectVulkanCapabilityPolicy.Queue2Request(info, 3)); // protected
        Put(info, 16, 0); Put(info, 24, 1); Assert.False(DirectVulkanCapabilityPolicy.Queue2Request(info, 3));
        Put(info, 24, 0); Put(info, 12, 1); Assert.False(DirectVulkanCapabilityPolicy.Queue2Request(info, 3));
    }

    [Theory]
    [InlineData(3, 4, false, true, 1)]
    [InlineData(1, 4, true, true, 2)]
    [InlineData(1, 4, false, true, 0)]
    [InlineData(3, 4, true, false, 0)]
    public void DynamicRenderingRequiresActualNativeFeatureAndPath(int instance, int physical, bool extension, bool feature, int expected) =>
        Assert.Equal(expected, (int)DirectVulkanCapabilityPolicy.DynamicRendering(Api(instance), Api(physical), extension, feature));

    [Fact]
    public void DepthResolveRequiresActualPathAndSampleZero()
    {
        var native = DirectVulkanCapabilityPolicy.DepthResolve(Api(3), Api(4), false, 47, 45, true, true, true);
        Assert.Equal(NativeDepthResolvePath.Core, native.Path);
        Assert.Equal(15u, native.DepthModes);
        Assert.Equal(13u, native.StencilModes);
        Assert.True(native.Supports(1, 1));
        Assert.True(native.Supports(1, 0));
        Assert.True(native.Supports(4, 8));
        Assert.False(native.Supports(0, 0));
        Assert.False(native.Supports(3, 1));
        Assert.False(native.Supports(1, 2));
        Assert.Equal(NativeDepthResolvePath.None, DirectVulkanCapabilityPolicy.DepthResolve(Api(1), Api(4), false, 15, 13, true, true, true).Path);
        var khr = DirectVulkanCapabilityPolicy.DepthResolve(Api(1), Api(4), true, 15, 13, false, false, true);
        Assert.Equal(NativeDepthResolvePath.Khr, khr.Path);
        Assert.True(khr.Supports(1, 1));
        Assert.False(khr.Supports(1, 0));
        Assert.True(khr.SupportsDepthOnly(1, 0));
        Assert.True(khr.SupportsDepthOnly(4, 0));
        Assert.False(khr.SupportsDepthOnly(0, 0));
        Assert.False(khr.SupportsDepthOnly(1, 1));
        Assert.False(khr.SupportsDepthOnly(3, 0));
        Assert.False(khr.Supports(4, 8));
        Assert.Equal(NativeDepthResolvePath.None, DirectVulkanCapabilityPolicy.DepthResolve(Api(3), Api(4), false, 15, 12, true, true, true).Path);
        Assert.Equal(NativeDepthResolvePath.None, DirectVulkanCapabilityPolicy.DepthResolve(Api(3), Api(4), false, 15, 13, true, true, false).Path);
    }

    [Theory]
    [InlineData(0, 4, true, 74)] // Lowered requirements/map/copy only.
    [InlineData(4, 0, true, 74)]
    [InlineData(1, 4, true, 196814)] // Native bind & maintenance3, no driver properties.
    [InlineData(4, 1, true, 196814)]
    [InlineData(3, 4, true, 196830)]
    [InlineData(4, 4, true, 196830)]
    [InlineData(4, 4, false, 196622)] // Not even native 1.4 satisfies guest dependency.
    [InlineData(0, 0, false, 10)]
    public void NativeApiAndGuestDependencyAreIndependent(int instance, int physical, bool properties2, uint expected)
    {
        var extensions = DirectVulkanCapabilityPolicy.DeviceExtensions(Api(instance), Api(physical),
            properties2 ? GuestExtension.Properties2 : GuestExtension.None);
        Assert.Equal(expected, (uint)extensions);
    }

    [Theory]
    [InlineData(2, 4, false, 1)]
    [InlineData(1, 4, true, 2)]
    [InlineData(1, 4, false, 0)]
    public void RenderPass2RequiresActualNativePath(int instance, int physical, bool extension, int expected) =>
        Assert.Equal(expected, (int)DirectVulkanCapabilityPolicy.RenderPass2(Api(instance), Api(physical), extension));

    [Fact]
    public void GuestRenderPass2RequiresBothDependencies()
    {
        Assert.False(DirectVulkanCapabilityPolicy.RenderPass2Dependencies(GuestExtension.Multiview));
        Assert.False(DirectVulkanCapabilityPolicy.RenderPass2Dependencies(GuestExtension.Maintenance2));
        Assert.True(DirectVulkanCapabilityPolicy.RenderPass2Dependencies(GuestExtension.Multiview | GuestExtension.Maintenance2));
    }

    [Theory]
    [InlineData(1, 4, false, true, 6, 134217727u, 6, 1)]
    [InlineData(0, 4, true, true, 32, uint.MaxValue, 8, 2)]
    [InlineData(0, 4, false, true, 32, uint.MaxValue, 8, 0)]
    [InlineData(4, 4, true, false, 32, uint.MaxValue, 8, 0)]
    [InlineData(4, 4, true, true, 5, uint.MaxValue, 8, 0)]
    [InlineData(4, 4, true, true, 32, 134217726u, 8, 0)]
    [InlineData(4, 4, true, true, 32, uint.MaxValue, 5, 0)]
    public void MultiviewRequiresRealFeaturePathAndMinimumCapacities(int instance, int physical,
        bool extension, bool feature, uint views, uint index, uint layers, int expected)
    {
        var result = DirectVulkanCapabilityPolicy.Multiview(Api(instance), Api(physical), extension, feature, views, index, layers);
        Assert.Equal(expected, (int)result.Path);
        if (expected != 0)
        {
            Assert.Equal(6u, result.ViewCount);
            Assert.Equal(134217727u, result.InstanceIndex);
        }
    }

    [Theory]
    [InlineData(1, 4, false, 1)]
    [InlineData(4, 0, true, 2)]
    [InlineData(0, 4, false, 0)]
    public void Maintenance2RequiresActualCoreOrExtension(int instance, int physical, bool extension, int expected) =>
        Assert.Equal(expected, (int)DirectVulkanCapabilityPolicy.Maintenance2(Api(instance), Api(physical), extension));

    [Theory]
    [InlineData(1, 4, false, false, 1)]
    [InlineData(4, 0, true, false, 2)]
    [InlineData(0, 4, false, false, 0)]
    [InlineData(4, 4, true, true, 0)]
    public void Maintenance1RequiresNativePathAndImplementedQueueDomain(int instance, int physical,
        bool extension, bool transferOnly, int expected) =>
        Assert.Equal(expected, (int)DirectVulkanCapabilityPolicy.Maintenance1(Api(instance), Api(physical), extension, transferOnly));

    [Theory]
    [InlineData(3, 4, false, true, 1)] // Actual native core path, no KHR required.
    [InlineData(4, 3, false, true, 1)]
    [InlineData(2, 4, true, true, 2)] // Native instance limits core qualification.
    [InlineData(4, 2, true, true, 2)]
    [InlineData(2, 4, false, true, 0)] // No actual extension and too low for core.
    [InlineData(3, 4, true, false, 0)] // Feature bit is required even with core/extension.
    [InlineData(2, 2, true, false, 0)]
    public void Synchronization2RequiresActualFeatureAndCoreOrExtension(int instance,
        int physical, bool extension, bool feature, int expected)
    {
        Assert.Equal(expected, (int)DirectVulkanCapabilityPolicy.Sync2(Api(instance), Api(physical), extension, feature));
    }

    [Theory]
    [InlineData(2, 4, false, true, 1)]
    [InlineData(4, 2, false, true, 1)]
    [InlineData(1, 4, true, true, 2)]
    [InlineData(4, 1, true, true, 2)]
    [InlineData(1, 4, false, true, 0)]
    [InlineData(3, 4, true, false, 0)]
    public void TimelineRequiresActualNativeFeatureAndCoreOrExtension(int instance, int physical,
        bool extension, bool feature, int expected) =>
        Assert.Equal(expected, (int)DirectVulkanCapabilityPolicy.Timeline(Api(instance), Api(physical), extension, feature, ulong.MaxValue));

    [Fact]
    public void TimelineRequiresNativeMinimumValueDifference() =>
        Assert.Equal(NativeTimelinePath.None, DirectVulkanCapabilityPolicy.Timeline(Api(3), Api(4), true, true, 12));

    [Theory]
    [InlineData(0UL, 0UL, 0L)]
    [InlineData(0UL, 1UL, 1L)]
    [InlineData(999999UL, 1000000UL, 1L)]
    [InlineData(1000000UL, 1000000UL, 0L)]
    [InlineData(0UL, 60000000001UL, 60000L)]
    [InlineData(0UL, ulong.MaxValue - 1, 60000L)]
    [InlineData(ulong.MaxValue, ulong.MaxValue, -1L)]
    public void TimelineTimeoutNeverRoundsDownOrOverflows(ulong elapsedTicks, ulong timeout, long delay) =>
        Assert.Equal(delay, DirectVulkanCapabilityPolicy.TimelineDelayMilliseconds(elapsedTicks, 1_000_000_000, timeout));
}
