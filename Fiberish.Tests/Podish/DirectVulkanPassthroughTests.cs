#if FIBER_GUEST_AARCH64
using Podish.Core.Graphics;
using Xunit;
using G = Podish.Core.Graphics.PassthroughVulkanGenerated;

namespace Fiberish.Tests.Podish;

public sealed class DirectVulkanPassthroughTests
{
    [Fact]
    public void RecycledSlotCannotResolvePreviousGeneration()
    {
        var table = new DirectVulkanHandleTable<object>();
        var first = new object(); var second = new object();
        ulong a = table.Add(first);
        Assert.Same(first, table.Find(a));
        Assert.Null(table.Find(0));
        Assert.False(table.Remove(a, second));
        Assert.True(table.Remove(a, first));
        ulong b = table.Add(second);
        Assert.Equal((uint)a, (uint)b);
        Assert.NotEqual(a >> 32, b >> 32);
        Assert.Null(table.Find(a));
        Assert.False(table.Remove(a, first));
        Assert.Same(second, table.Find(b));
    }

    [Fact]
    public void ParallelHandleInsertsAndRetirementAreIndependent()
    {
        var table = new DirectVulkanHandleTable<object>();
        Parallel.For(0, 4096, _ =>
        {
            var obj = new object(); ulong id = table.Add(obj);
            Assert.Same(obj, table.Find(id));
            Assert.True(table.Remove(id, obj));
            Assert.Null(table.Find(id));
        });
    }

    [Theory]
    [InlineData("sparseBinding", true)]
    [InlineData("sparseResidencyImage3D", true)]
    [InlineData("protectedMemory", true)]
    [InlineData("bufferDeviceAddressCaptureReplay", true)]
    [InlineData("hostImageCopy", true)]
    [InlineData("multiViewport", false)]
    [InlineData("robustBufferAccess", false)]
    [InlineData("dynamicRendering", false)]
    [InlineData("timelineSemaphore", false)]
    [InlineData("bufferDeviceAddress", false)]
    public void OnlyUnbridgedFeaturesAreMasked(string name, bool masked) =>
        Assert.Equal(masked, DirectVulkanDevice.MaskedFeature(name));

    [Fact]
    public void ApiCeilingNeverFabricatesPatchOrMinor()
    {
        uint v13 = (1u << 22) | (3u << 12) | 354;
        uint v14 = (1u << 22) | (4u << 12) | 354;
        uint ceiling = (1u << 22) | (2u << 12) | 4095;
        Assert.Equal(v13, DirectVulkanDevice.CapApi(v13, v14));
        Assert.Equal(ceiling & ~4095u, DirectVulkanDevice.CapApi(v14, ceiling));
    }

    [Fact]
    public void ExtensionClosureRemovesBlacklistedAndUnsatisfiedDependencies()
    {
        var host = new Dictionary<string, uint>
        {
            ["VK_KHR_surface"] = 25,
            ["VK_KHR_swapchain"] = 70,
            ["VK_EXT_external_memory_host"] = 1,
            ["VK_KHR_dynamic_rendering"] = 1,
            ["VK_KHR_dynamic_rendering_local_read"] = 1,
            ["VK_KHR_synchronization2"] = 1
        };
        uint v10 = 1u << 22, v13 = v10 | (3u << 12);
        var unavailable = DirectVulkanDevice.FilterExtensions(host, "device", v10);
        Assert.DoesNotContain("VK_KHR_dynamic_rendering", unavailable.Keys);
        Assert.DoesNotContain("VK_KHR_dynamic_rendering_local_read", unavailable.Keys);
        var available = DirectVulkanDevice.FilterExtensions(host, "device", v13);
        Assert.Contains("VK_KHR_dynamic_rendering", available.Keys);
        Assert.Contains("VK_KHR_dynamic_rendering_local_read", available.Keys);
        Assert.Contains("VK_KHR_synchronization2", available.Keys);
        Assert.DoesNotContain("VK_KHR_swapchain", available.Keys);
        Assert.DoesNotContain("VK_EXT_external_memory_host", available.Keys);
        Assert.True(G.DependenciesSatisfied("(A+B),C", name => name == "C"));
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(0, true, true)]
    [InlineData(1, false, true)]
    public void DeviceExtensionDependenciesUseNegotiatedInstanceApi(int minor, bool properties2, bool expected)
    {
        const string ext = "VK_KHR_push_descriptor";
        var host = new Dictionary<string, uint> { [ext] = 2, ["VK_KHR_copy_commands2"] = 1 };
        uint instance = (1u << 22) | ((uint)minor << 12);
        uint physical = (1u << 22) | (4u << 12) | 354;
        var enabled = new HashSet<string>(StringComparer.Ordinal);
        if (properties2) enabled.Add("VK_KHR_get_physical_device_properties2");
        var advertised = DirectVulkanDevice.FilterDeviceExtensions(host, instance, physical, enabled);
        Assert.Equal(expected, advertised.ContainsKey(ext));
        Assert.Equal(expected, advertised.ContainsKey("VK_KHR_copy_commands2"));
        // A newer instance also cannot promote a dependency on an older physical device.
        Assert.Empty(DirectVulkanDevice.FilterDeviceExtensions(host, physical, 1u << 22, new HashSet<string>()));
    }

    [Theory]
    [InlineData("vkCmdPushDescriptorSet", false)]
    [InlineData("vkCmdPushDescriptorSet2", false)]
    [InlineData("vkUpdateDescriptorSets", true)]
    public void OnlyPushDescriptorsIgnoreDestinationSet(string command, bool expected)
    {
        var fields = new DirectVulkanDevice.DescriptorFieldSelection();
        Assert.Equal(expected, fields.IsActive(command, "VkWriteDescriptorSet", "dstSet", 2));
    }

    [Fact]
    public void DescriptorTypeIsScopedToImageInfoArrayAndResetOnLeavingWrite()
    {
        var fields = new DirectVulkanDevice.DescriptorFieldSelection();
        const string command = "vkUpdateDescriptorSets";
        Assert.True(fields.IsActive(command, "VkWriteDescriptorSet", "pImageInfo", 2));
        for (int i = 0; i < 2; i++)
        {
            Assert.False(fields.IsActive(command, "VkDescriptorImageInfo", "sampler"));
            Assert.True(fields.IsActive(command, "VkDescriptorImageInfo", "imageView"));
            fields.EndAggregate("VkDescriptorImageInfo"); // do not reset midway through an array
        }
        Assert.False(fields.IsActive(command, "VkWriteDescriptorSet", "pBufferInfo", 2));
        Assert.True(fields.IsActive(command, "VkDescriptorImageInfo", "sampler"));
        Assert.True(fields.IsActive(command, "VkWriteDescriptorSet", "pImageInfo", 0));
        Assert.False(fields.IsActive(command, "VkDescriptorImageInfo", "imageView"));
        fields.EndAggregate("VkWriteDescriptorSet");
        Assert.True(fields.IsActive(command, "VkDescriptorImageInfo", "imageView"));
        Assert.True(fields.IsActive(command, "VkWriteDescriptorSet", "pImageInfo", 2));
        Assert.True(fields.IsActive(command, "VkCopyDescriptorSet", "dstSet"));
        Assert.True(fields.IsActive(command, "VkDescriptorImageInfo", "sampler"));
    }

    [Fact]
    public void PNextCycleDepthAndOutputUnknownAreHandledWithoutGuestLinkWrites()
    {
        int known = G.Layout("VkPhysicalDeviceSynchronization2Features").SType!.Value;
        var headers = new Dictionary<ulong, (int, ulong)> { [1] = (known, 2), [2] = (-42, 3), [3] = (known, 0) };
        var chain = G.WalkChain(1, true, p => headers[p], _ => true);
        Assert.Equal(new ulong[] { 1, 3 }, chain.Select(n => n.Guest));
        Assert.Equal((known, 2ul), headers[1]);
        Assert.Equal((-42, 3ul), headers[2]);
        Assert.Throws<NotSupportedException>(() => G.WalkChain(1, false, p => headers[p], _ => true));
        Assert.Throws<NotSupportedException>(() => G.WalkChain(1, false, p => headers[p], _ => false));
        headers[3] = (known, 1);
        Assert.Throws<InvalidOperationException>(() => G.WalkChain(1, true, p => headers[p], _ => true));
        Assert.Throws<InvalidOperationException>(() => G.WalkChain(1, true, p => (known, p + 1), _ => true));
    }
}
#endif
