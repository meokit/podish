#!/usr/bin/env python3
"""Compare the reviewed promoted wire sizes and sTypes to pinned LP64 headers.
Uses a C compiler only in this ABI audit; never in guest library generation.
"""
import argparse
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "graphics/bridge"))
from abi import VULKAN_INVENTORY, VULKAN_PROMOTED_STRUCTURES

p = argparse.ArgumentParser(description=__doc__)
p.add_argument("headers", type=Path)
p.add_argument("--cc", default="clang")
args = p.parse_args()
lines = ["#include <stddef.h>", "#include <vulkan/vulkan.h>", '_Static_assert(sizeof(void*) == 8, "LP64 required");']
for name, stype, size in VULKAN_PROMOTED_STRUCTURES:
    constant = VULKAN_INVENTORY["structures"][name]["members"][0]["values"]
    lines.extend([f'_Static_assert(sizeof({name}) == {size}, "{name} size");',
                  f'_Static_assert({constant} == {stype}, "{name} sType");',
                  f'_Static_assert(offsetof({name}, pNext) == 8, "{name} pNext");'])
for name, member, offset in [
    ("VkMemoryDedicatedRequirements", "prefersDedicatedAllocation", 16),
    ("VkMemoryDedicatedRequirements", "requiresDedicatedAllocation", 20),
    ("VkMemoryDedicatedAllocateInfo", "image", 16),
    ("VkMemoryDedicatedAllocateInfo", "buffer", 24),
    ("VkRenderingInfo", "flags", 16), ("VkRenderingInfo", "renderArea", 20),
    ("VkRenderingInfo", "layerCount", 36), ("VkRenderingInfo", "viewMask", 40),
    ("VkRenderingInfo", "colorAttachmentCount", 44), ("VkRenderingInfo", "pColorAttachments", 48),
    ("VkRenderingInfo", "pDepthAttachment", 56), ("VkRenderingInfo", "pStencilAttachment", 64),
    ("VkRenderingAttachmentInfo", "imageView", 16), ("VkRenderingAttachmentInfo", "imageLayout", 24),
    ("VkRenderingAttachmentInfo", "resolveMode", 28), ("VkRenderingAttachmentInfo", "resolveImageView", 32),
    ("VkRenderingAttachmentInfo", "resolveImageLayout", 40), ("VkRenderingAttachmentInfo", "loadOp", 44),
    ("VkRenderingAttachmentInfo", "storeOp", 48), ("VkRenderingAttachmentInfo", "clearValue", 52),
    ("VkPipelineRenderingCreateInfo", "viewMask", 16), ("VkPipelineRenderingCreateInfo", "colorAttachmentCount", 20),
    ("VkPipelineRenderingCreateInfo", "pColorAttachmentFormats", 24), ("VkPipelineRenderingCreateInfo", "depthAttachmentFormat", 32),
    ("VkPipelineRenderingCreateInfo", "stencilAttachmentFormat", 36),
    ("VkPhysicalDeviceDynamicRenderingFeatures", "dynamicRendering", 16),
    ("VkPhysicalDeviceDepthStencilResolveProperties", "supportedDepthResolveModes", 16),
    ("VkPhysicalDeviceDepthStencilResolveProperties", "supportedStencilResolveModes", 20),
    ("VkPhysicalDeviceDepthStencilResolveProperties", "independentResolveNone", 24),
    ("VkPhysicalDeviceDepthStencilResolveProperties", "independentResolve", 28),
    ("VkSubpassDescriptionDepthStencilResolve", "depthResolveMode", 16),
    ("VkSubpassDescriptionDepthStencilResolve", "stencilResolveMode", 20),
    ("VkSubpassDescriptionDepthStencilResolve", "pDepthStencilResolveAttachment", 24),
    ("VkPhysicalDevicePointClippingProperties", "pointClippingBehavior", 16),
    ("VkImageViewUsageCreateInfo", "usage", 16),
    ("VkAttachmentDescription2", "flags", 16), ("VkAttachmentDescription2", "finalLayout", 48),
    ("VkAttachmentReference2", "attachment", 16), ("VkAttachmentReference2", "aspectMask", 24),
    ("VkSubpassDescription2", "viewMask", 24), ("VkSubpassDescription2", "inputAttachmentCount", 28),
    ("VkSubpassDescription2", "colorAttachmentCount", 40), ("VkSubpassDescription2", "pColorAttachments", 48),
    ("VkSubpassDescription2", "pResolveAttachments", 56), ("VkSubpassDescription2", "pDepthStencilAttachment", 64),
    ("VkSubpassDescription2", "preserveAttachmentCount", 72),
    ("VkSubpassDependency2", "srcSubpass", 16), ("VkSubpassDependency2", "viewOffset", 44),
    ("VkRenderPassCreateInfo2", "attachmentCount", 20), ("VkRenderPassCreateInfo2", "pAttachments", 24),
    ("VkRenderPassCreateInfo2", "subpassCount", 32), ("VkRenderPassCreateInfo2", "pSubpasses", 40),
    ("VkRenderPassCreateInfo2", "dependencyCount", 48), ("VkRenderPassCreateInfo2", "pDependencies", 56),
    ("VkRenderPassCreateInfo2", "correlatedViewMaskCount", 64), ("VkRenderPassCreateInfo2", "pCorrelatedViewMasks", 72),
    ("VkSubpassBeginInfo", "contents", 16),
    ("VkPhysicalDeviceMultiviewFeatures", "multiview", 16),
    ("VkPhysicalDeviceMultiviewFeatures", "multiviewGeometryShader", 20),
    ("VkPhysicalDeviceMultiviewFeatures", "multiviewTessellationShader", 24),
    ("VkPhysicalDeviceMultiviewProperties", "maxMultiviewViewCount", 16),
    ("VkPhysicalDeviceMultiviewProperties", "maxMultiviewInstanceIndex", 20),
    ("VkRenderPassMultiviewCreateInfo", "subpassCount", 16),
    ("VkRenderPassMultiviewCreateInfo", "pViewMasks", 24),
    ("VkRenderPassMultiviewCreateInfo", "dependencyCount", 32),
    ("VkRenderPassMultiviewCreateInfo", "pViewOffsets", 40),
    ("VkRenderPassMultiviewCreateInfo", "correlationMaskCount", 48),
    ("VkRenderPassMultiviewCreateInfo", "pCorrelationMasks", 56),
    ("VkPhysicalDeviceTimelineSemaphoreFeatures", "timelineSemaphore", 16),
    ("VkPhysicalDeviceTimelineSemaphoreProperties", "maxTimelineSemaphoreValueDifference", 16),
    ("VkSemaphoreTypeCreateInfo", "semaphoreType", 16), ("VkSemaphoreTypeCreateInfo", "initialValue", 24),
    ("VkTimelineSemaphoreSubmitInfo", "waitSemaphoreValueCount", 16), ("VkTimelineSemaphoreSubmitInfo", "pWaitSemaphoreValues", 24),
    ("VkTimelineSemaphoreSubmitInfo", "signalSemaphoreValueCount", 32), ("VkTimelineSemaphoreSubmitInfo", "pSignalSemaphoreValues", 40),
    ("VkSemaphoreWaitInfo", "flags", 16), ("VkSemaphoreWaitInfo", "semaphoreCount", 20),
    ("VkSemaphoreWaitInfo", "pSemaphores", 24), ("VkSemaphoreWaitInfo", "pValues", 32),
    ("VkSemaphoreSignalInfo", "semaphore", 16), ("VkSemaphoreSignalInfo", "value", 24),
    ("VkPhysicalDeviceSynchronization2Features", "synchronization2", 16),
    ("VkDependencyInfo", "dependencyFlags", 16), ("VkDependencyInfo", "memoryBarrierCount", 20),
    ("VkDependencyInfo", "pMemoryBarriers", 24), ("VkDependencyInfo", "bufferMemoryBarrierCount", 32),
    ("VkDependencyInfo", "pBufferMemoryBarriers", 40), ("VkDependencyInfo", "imageMemoryBarrierCount", 48),
    ("VkDependencyInfo", "pImageMemoryBarriers", 56),
    ("VkMemoryBarrier2", "srcStageMask", 16), ("VkMemoryBarrier2", "srcAccessMask", 24),
    ("VkMemoryBarrier2", "dstStageMask", 32), ("VkMemoryBarrier2", "dstAccessMask", 40),
    ("VkBufferMemoryBarrier2", "srcQueueFamilyIndex", 48), ("VkBufferMemoryBarrier2", "dstQueueFamilyIndex", 52),
    ("VkBufferMemoryBarrier2", "buffer", 56), ("VkBufferMemoryBarrier2", "offset", 64),
    ("VkBufferMemoryBarrier2", "size", 72), ("VkImageMemoryBarrier2", "oldLayout", 48),
    ("VkImageMemoryBarrier2", "newLayout", 52), ("VkImageMemoryBarrier2", "srcQueueFamilyIndex", 56),
    ("VkImageMemoryBarrier2", "dstQueueFamilyIndex", 60), ("VkImageMemoryBarrier2", "image", 64),
    ("VkImageMemoryBarrier2", "subresourceRange", 72), ("VkSubmitInfo2", "flags", 16),
    ("VkSubmitInfo2", "waitSemaphoreInfoCount", 20), ("VkSubmitInfo2", "pWaitSemaphoreInfos", 24),
    ("VkSubmitInfo2", "commandBufferInfoCount", 32), ("VkSubmitInfo2", "pCommandBufferInfos", 40),
    ("VkSubmitInfo2", "signalSemaphoreInfoCount", 48), ("VkSubmitInfo2", "pSignalSemaphoreInfos", 56),
    ("VkSemaphoreSubmitInfo", "semaphore", 16), ("VkSemaphoreSubmitInfo", "value", 24),
    ("VkSemaphoreSubmitInfo", "stageMask", 32), ("VkSemaphoreSubmitInfo", "deviceIndex", 40),
    ("VkCommandBufferSubmitInfo", "commandBuffer", 16), ("VkCommandBufferSubmitInfo", "deviceMask", 24),
    ("VkPhysicalDeviceMaintenance3Properties", "maxPerSetDescriptors", 16),
    ("VkPhysicalDeviceMaintenance3Properties", "maxMemoryAllocationSize", 24),
    ("VkDescriptorSetLayoutSupport", "supported", 16),
    ("VkCopyBufferInfo2", "srcBuffer", 16), ("VkCopyBufferInfo2", "dstBuffer", 24),
    ("VkCopyBufferInfo2", "regionCount", 32), ("VkCopyBufferInfo2", "pRegions", 40),
    ("VkCopyImageInfo2", "srcImage", 16), ("VkCopyImageInfo2", "srcImageLayout", 24),
    ("VkCopyImageInfo2", "dstImage", 32), ("VkCopyImageInfo2", "dstImageLayout", 40),
    ("VkCopyImageInfo2", "regionCount", 44), ("VkCopyImageInfo2", "pRegions", 48),
    ("VkCopyBufferToImageInfo2", "srcBuffer", 16), ("VkCopyBufferToImageInfo2", "dstImage", 24),
    ("VkCopyBufferToImageInfo2", "dstImageLayout", 32), ("VkCopyBufferToImageInfo2", "regionCount", 36),
    ("VkCopyBufferToImageInfo2", "pRegions", 40), ("VkCopyImageToBufferInfo2", "srcImage", 16),
    ("VkCopyImageToBufferInfo2", "srcImageLayout", 24), ("VkCopyImageToBufferInfo2", "dstBuffer", 32),
    ("VkCopyImageToBufferInfo2", "regionCount", 40), ("VkCopyImageToBufferInfo2", "pRegions", 48),
    ("VkBlitImageInfo2", "filter", 56),
    ("VkBufferCopy2", "srcOffset", 16), ("VkBufferCopy2", "size", 32),
    ("VkImageCopy2", "srcSubresource", 16), ("VkImageCopy2", "extent", 72),
    ("VkImageResolve2", "srcSubresource", 16), ("VkImageResolve2", "extent", 72),
    ("VkBufferImageCopy2", "bufferOffset", 16), ("VkBufferImageCopy2", "imageExtent", 60),
    ("VkImageBlit2", "srcSubresource", 16), ("VkImageBlit2", "dstOffsets", 72),
    ("VkPhysicalDeviceProperties", "limits.maxImageDimension2D", 300),
    ("VkPhysicalDeviceProperties", "limits.maxImageArrayLayers", 312),
    ("VkPhysicalDeviceProperties", "limits.maxPushConstantsSize", 328),
    ("VkPhysicalDeviceProperties", "limits.maxMemoryAllocationCount", 332),
    ("VkPhysicalDeviceProperties", "limits.maxBoundDescriptorSets", 360),
    ("VkPhysicalDeviceProperties", "limits.maxViewports", 572),
    ("VkPhysicalDeviceProperties", "limits.maxViewportDimensions[0]", 576),
    ("VkPhysicalDeviceProperties", "limits.maxViewportDimensions[1]", 580),
    ("VkPhysicalDeviceProperties", "limits.maxFramebufferWidth", 660),
    ("VkPhysicalDeviceProperties", "limits.maxFramebufferHeight", 664),
    ("VkPhysicalDeviceProperties", "limits.maxFramebufferLayers", 668),
    ("VkPhysicalDeviceProperties", "limits.maxColorAttachments", 688),
    ("VkPhysicalDeviceFeatures2", "features", 16), ("VkPhysicalDeviceProperties2", "properties", 16),
    ("VkPhysicalDeviceMemoryProperties2", "memoryProperties", 16), ("VkQueueFamilyProperties2", "queueFamilyProperties", 16),
    ("VkFormatProperties2", "formatProperties", 16), ("VkImageFormatProperties2", "imageFormatProperties", 16),
    ("VkPhysicalDeviceImageFormatInfo2", "format", 16), ("VkPhysicalDeviceImageFormatInfo2", "flags", 32),
    ("VkPhysicalDeviceSparseImageFormatInfo2", "samples", 24), ("VkPhysicalDeviceSparseImageFormatInfo2", "tiling", 32),
    ("VkMemoryRequirements2", "memoryRequirements", 16), ("VkBufferMemoryRequirementsInfo2", "buffer", 16),
    ("VkImageMemoryRequirementsInfo2", "image", 16), ("VkImageSparseMemoryRequirementsInfo2", "image", 16),
    ("VkBindBufferMemoryInfo", "buffer", 16), ("VkBindBufferMemoryInfo", "memory", 24),
    ("VkBindBufferMemoryInfo", "memoryOffset", 32), ("VkBindImageMemoryInfo", "image", 16),
    ("VkBindImageMemoryInfo", "memory", 24), ("VkBindImageMemoryInfo", "memoryOffset", 32),
    ("VkMemoryMapInfo", "flags", 16), ("VkMemoryMapInfo", "memory", 24), ("VkMemoryMapInfo", "offset", 32),
    ("VkMemoryMapInfo", "size", 40), ("VkMemoryUnmapInfo", "memory", 24),
    ("VkPhysicalDeviceDriverProperties", "driverID", 16), ("VkPhysicalDeviceDriverProperties", "driverName", 20),
    ("VkPhysicalDeviceDriverProperties", "driverInfo", 276)]:
    lines.append(f'_Static_assert(offsetof({name}, {member}) == {offset}, "{name}.{member}");')
with tempfile.TemporaryDirectory() as d:
    source = Path(d) / "abi.c"
    source.write_text("\n".join(lines))
    subprocess.run([args.cc, "-std=c11", "-Wall", "-Werror", "-fsyntax-only", "-I", str(args.headers), str(source)], check=True)
print(f"PASS: {len(VULKAN_PROMOTED_STRUCTURES)} promoted LP64 structure layouts and sTypes")
