#!/usr/bin/env python3
"""Query trusted native KosmicKrisp with the exact reviewed Vulkan registry.

Host-only diagnostic uses the pinned official C headers for ABI. Guest ELF
generation never invokes this probe or its compiler.
"""
import argparse
import json
from pathlib import Path
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[2]
REG = json.loads((ROOT / "graphics/bridge/vulkan_registry.json").read_text())


def fields(typ, expr, label):
    result = []
    for m in REG["structures"][typ]["members"]:
        n, t, d = m["name"], m["type"], m["declaration"]
        if n in ("sType", "pNext") or "*" in d:
            continue
        x = f"{expr}.{n}"
        key = f"{label}.{n}"
        if t == "char" and "[" in d:
            result.append(f'printf("{key}=%.*s\\n", (int)sizeof({x}), {x});')
        elif t == "VkConformanceVersion":
            result.append(f'printf("{key}=%u.%u.%u.%u\\n", {x}.major,{x}.minor,{x}.subminor,{x}.patch);')
        elif t in ("VkExtent2D", "VkExtent3D"):
            result.extend(fields(t, x, key))
        elif t in REG["structures"]:
            # Other nested structures are printed by their own query.
            continue
        elif "[" in d:
            cast, fmt = ("double", "%g") if t in ("float", "double") else ("unsigned long long", "%llu")
            result.append(f'for (size_t k=0;k<sizeof({x})/sizeof({x}[0]);k++) printf("{key}[%zu]={fmt}\\n", k, ({cast}){x}[k]);')
        else:
            cast, fmt = ("double", "%g") if t in ("float", "double") else ("unsigned long long", "%llu")
            result.append(f'printf("{key}={fmt}\\n", ({cast}){x});')
    return "\n".join(result)


def aggregate(kind):
    root, call = ("VkPhysicalDeviceFeatures2", "features") if kind == "Features" else ("VkPhysicalDeviceProperties2", "properties")
    code = [f"{root} aggregate{kind} = {{.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_{kind.upper()}_2}};"]
    for minor in (1, 2, 3, 4):
        typ = f"VkPhysicalDeviceVulkan1{minor}{kind}"
        stype = REG["structures"][typ]["members"][0]["values"]
        code.append(f"{typ} v{minor}{kind} = {{.sType = {stype}}};")
    # 1.1 aggregate structs themselves appear in 1.2; earlier devices need
    # individually available promoted structures.
    for minor in (4, 3, 2, 1):
        minimum = max(minor, 2)
        code.append(f"if (api >= VK_API_VERSION_1_{minimum}) {{ v{minor}{kind}.pNext = aggregate{kind}.pNext; aggregate{kind}.pNext = &v{minor}{kind}; }}")
    code.append(f"{call}(p, &aggregate{kind});")
    if kind == "Features":
        code.append(fields("VkPhysicalDeviceFeatures", "aggregateFeatures.features", "core10Features"))
    else:
        code.append(fields("VkPhysicalDeviceLimits", "aggregateProperties.properties.limits", "limits"))
    for minor in (1, 2, 3, 4):
        typ = f"VkPhysicalDeviceVulkan1{minor}{kind}"
        code.append(f'if (api >= VK_API_VERSION_1_{max(minor,2)}) {{ {fields(typ, f"v{minor}{kind}", f"core1{minor}{kind}")} }} else puts("core1{minor}{kind}=not queried (host API too low)");')
    return "\n".join(code)


def extension_nodes():
    # Query actual advertised extensions individually (not chained together
    # with their promoted aggregates). This captures lower-version host support.
    structs = {}
    for ext, details in REG["promoted"].items():
        for name in details["types"]:
            node = REG["structures"].get(name, {})
            if "alias" in node:
                name = node["alias"]
                node = REG["structures"].get(name, {})
            extends = node.get("extends", [])
            if "VkPhysicalDeviceFeatures2" in extends or "VkPhysicalDeviceProperties2" in extends:
                structs.setdefault(name, set()).add(ext)
    code = []
    for n, exts in sorted(structs.items()):
        node = REG["structures"][n]
        is_feature = "VkPhysicalDeviceFeatures2" in node["extends"]
        kind, call = ("FEATURES", "features") if is_feature else ("PROPERTIES", "properties")
        root = "VkPhysicalDeviceFeatures2" if is_feature else "VkPhysicalDeviceProperties2"
        cond = " || ".join(f'has_extension(exts, ecount, "{ext}")' for ext in sorted(exts))
        stype = node["members"][0]["values"]
        code.append(f'if ({cond}) {{ {n} value = {{.sType = {stype}}}; {root} query = {{.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_{kind}_2, .pNext = &value}}; {call}(p, &query); {fields(n, "value", n)} }}')
    return "\n".join(code)


def external_capabilities():
    return r'''
        PFN_vkGetPhysicalDeviceExternalBufferProperties eb =
            (PFN_vkGetPhysicalDeviceExternalBufferProperties)get(instance,"vkGetPhysicalDeviceExternalBufferProperties");
        PFN_vkGetPhysicalDeviceExternalFenceProperties ef =
            (PFN_vkGetPhysicalDeviceExternalFenceProperties)get(instance,"vkGetPhysicalDeviceExternalFenceProperties");
        PFN_vkGetPhysicalDeviceExternalSemaphoreProperties es =
            (PFN_vkGetPhysicalDeviceExternalSemaphoreProperties)get(instance,"vkGetPhysicalDeviceExternalSemaphoreProperties");
        PFN_vkGetPhysicalDeviceImageFormatProperties2 ei =
            (PFN_vkGetPhysicalDeviceImageFormatProperties2)get(instance,"vkGetPhysicalDeviceImageFormatProperties2");
        CHECK(eb && ef && es && ei);
        VkExternalMemoryHandleTypeFlagBits extMemoryTypes[] = {VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT,
            VK_EXTERNAL_MEMORY_HANDLE_TYPE_HOST_MAPPED_FOREIGN_MEMORY_BIT_EXT};
        for (unsigned j=0;j<2;j++) {
            if (j && !has_extension(exts, ecount, "VK_EXT_external_memory_host")) continue;
            VkPhysicalDeviceExternalBufferInfo in = {.sType=VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTERNAL_BUFFER_INFO,
                .usage=VK_BUFFER_USAGE_TRANSFER_SRC_BIT|VK_BUFFER_USAGE_TRANSFER_DST_BIT,.handleType=extMemoryTypes[j]};
            VkExternalBufferProperties out = {.sType=VK_STRUCTURE_TYPE_EXTERNAL_BUFFER_PROPERTIES};
            eb(p,&in,&out);
            printf("external.buffer.%u.features=%u\n", in.handleType, out.externalMemoryProperties.externalMemoryFeatures);
            printf("external.buffer.%u.exportFrom=%u\n", in.handleType, out.externalMemoryProperties.exportFromImportedHandleTypes);
            printf("external.buffer.%u.compatible=%u\n", in.handleType, out.externalMemoryProperties.compatibleHandleTypes);
        }
        VkPhysicalDeviceExternalFenceInfo fi={.sType=VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTERNAL_FENCE_INFO,
            .handleType=VK_EXTERNAL_FENCE_HANDLE_TYPE_SYNC_FD_BIT};
        VkExternalFenceProperties fo={.sType=VK_STRUCTURE_TYPE_EXTERNAL_FENCE_PROPERTIES};
        ef(p,&fi,&fo);
        printf("external.fence.syncfd.features=%u\n",fo.externalFenceFeatures);
        VkPhysicalDeviceExternalSemaphoreInfo si={.sType=VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTERNAL_SEMAPHORE_INFO,
            .handleType=VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_OPAQUE_FD_BIT};
        VkExternalSemaphoreProperties so={.sType=VK_STRUCTURE_TYPE_EXTERNAL_SEMAPHORE_PROPERTIES};
        es(p,&si,&so);
        printf("external.semaphore.opaquefd.features=%u\n",so.externalSemaphoreFeatures);
        VkPhysicalDeviceExternalImageFormatInfo ii={.sType=VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTERNAL_IMAGE_FORMAT_INFO,
            .handleType=VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT};
        VkPhysicalDeviceImageFormatInfo2 im={.sType=VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_IMAGE_FORMAT_INFO_2,
            .pNext=&ii,.format=VK_FORMAT_R8G8B8A8_UNORM,.type=VK_IMAGE_TYPE_2D,.tiling=VK_IMAGE_TILING_OPTIMAL,
            .usage=VK_IMAGE_USAGE_TRANSFER_DST_BIT};
        VkExternalImageFormatProperties eo={.sType=VK_STRUCTURE_TYPE_EXTERNAL_IMAGE_FORMAT_PROPERTIES};
        VkImageFormatProperties2 ip={.sType=VK_STRUCTURE_TYPE_IMAGE_FORMAT_PROPERTIES_2,.pNext=&eo};
        printf("external.image.opaquefd.result=%d\n", ei(p,&im,&ip));
'''

def generate():
    return r'''
#include <vulkan/vulkan.h>
#include <dlfcn.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#define CHECK(x) do { if (!(x)) { fprintf(stderr,"failed: %s\n", #x); return 1; } } while (0)
static int has_extension(VkExtensionProperties *exts, uint32_t n, const char *name) {
    for (uint32_t k=0;k<n;k++) if (!strcmp(exts[k].extensionName,name)) return 1;
    return 0;
}
int main(int argc,char **argv) {
    CHECK(argc==2);
    void *lib=dlopen(argv[1], RTLD_NOW | RTLD_LOCAL); CHECK(lib);
    PFN_vkGetInstanceProcAddr get=(PFN_vkGetInstanceProcAddr)dlsym(lib,"vk_icdGetInstanceProcAddr"); CHECK(get);
    PFN_vkEnumerateInstanceVersion version=(PFN_vkEnumerateInstanceVersion)get(0,"vkEnumerateInstanceVersion");
    uint32_t instanceApi=VK_API_VERSION_1_0; if(version) CHECK(version(&instanceApi)==VK_SUCCESS);
    printf("instanceApi=%u.%u.%u\n",VK_API_VERSION_MAJOR(instanceApi),VK_API_VERSION_MINOR(instanceApi),VK_API_VERSION_PATCH(instanceApi));
    PFN_vkEnumerateInstanceExtensionProperties ie=(PFN_vkEnumerateInstanceExtensionProperties)get(0,"vkEnumerateInstanceExtensionProperties");
    VkExtensionProperties iext[512]; uint32_t in=512;
    CHECK(ie && ie(NULL,&in,iext)==VK_SUCCESS);
    for(uint32_t i=0;i<in;i++) printf("instanceExtension %s %u\n",iext[i].extensionName,iext[i].specVersion);
    CHECK(instanceApi>=VK_API_VERSION_1_2);
    VkApplicationInfo app={.sType=VK_STRUCTURE_TYPE_APPLICATION_INFO,.apiVersion=instanceApi<VK_API_VERSION_1_4?instanceApi:VK_API_VERSION_1_4};
    VkInstanceCreateInfo ci={.sType=VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO,.pApplicationInfo=&app};
    VkInstance instance;
    PFN_vkCreateInstance create=(PFN_vkCreateInstance)get(0,"vkCreateInstance");
    CHECK(create && create(&ci,0,&instance)==VK_SUCCESS);
    PFN_vkEnumeratePhysicalDevices ep=(PFN_vkEnumeratePhysicalDevices)get(instance,"vkEnumeratePhysicalDevices");
    PFN_vkEnumerateDeviceExtensionProperties de=(PFN_vkEnumerateDeviceExtensionProperties)get(instance,"vkEnumerateDeviceExtensionProperties");
    PFN_vkGetPhysicalDeviceFeatures2 features=(PFN_vkGetPhysicalDeviceFeatures2)get(instance,"vkGetPhysicalDeviceFeatures2");
    PFN_vkGetPhysicalDeviceProperties2 properties=(PFN_vkGetPhysicalDeviceProperties2)get(instance,"vkGetPhysicalDeviceProperties2");
    PFN_vkGetPhysicalDeviceQueueFamilyProperties queues=(PFN_vkGetPhysicalDeviceQueueFamilyProperties)get(instance,"vkGetPhysicalDeviceQueueFamilyProperties");
    PFN_vkGetPhysicalDeviceMemoryProperties memory=(PFN_vkGetPhysicalDeviceMemoryProperties)get(instance,"vkGetPhysicalDeviceMemoryProperties");
    CHECK(ep && de && features && properties && queues && memory);
    VkPhysicalDevice physical[64]; uint32_t count=64;
    CHECK(ep(instance,&count,physical)==VK_SUCCESS && count);
    for(uint32_t i=0;i<count;i++) {
        VkPhysicalDevice p=physical[i];
        VkPhysicalDeviceDriverProperties driver={.sType=VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DRIVER_PROPERTIES};
        VkPhysicalDeviceProperties2 ident={.sType=VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2,.pNext=&driver};
        properties(p,&ident); CHECK(driver.driverID==VK_DRIVER_ID_MESA_KOSMICKRISP);
        uint32_t api=ident.properties.apiVersion;
        printf("physicalDevice=%u name=%s driverID=%u api=%u.%u.%u driver=%s info=%s\n",i,ident.properties.deviceName,driver.driverID,VK_API_VERSION_MAJOR(api),VK_API_VERSION_MINOR(api),VK_API_VERSION_PATCH(api),driver.driverName,driver.driverInfo);
        VkExtensionProperties exts[512]; uint32_t ecount=512;
        CHECK(de(p,NULL,&ecount,exts)==VK_SUCCESS);
        for(uint32_t j=0;j<ecount;j++) printf("deviceExtension %s %u\n",exts[j].extensionName,exts[j].specVersion);
        VkQueueFamilyProperties q[256]; uint32_t qcount=256; queues(p,&qcount,q);
        for(uint32_t j=0;j<qcount;j++) printf("queue[%u] flags=0x%x count=%u timestampBits=%u granularity=%u,%u,%u\n",j,q[j].queueFlags,q[j].queueCount,q[j].timestampValidBits,q[j].minImageTransferGranularity.width,q[j].minImageTransferGranularity.height,q[j].minImageTransferGranularity.depth);
        VkPhysicalDeviceMemoryProperties m; memory(p,&m);
        for(uint32_t j=0;j<m.memoryTypeCount;j++) printf("memoryType[%u] flags=0x%x heap=%u\n",j,m.memoryTypes[j].propertyFlags,m.memoryTypes[j].heapIndex);
        for(uint32_t j=0;j<m.memoryHeapCount;j++) printf("heap[%u] size=%llu flags=0x%x\n",j,(unsigned long long)m.memoryHeaps[j].size,m.memoryHeaps[j].flags);
''' + aggregate("Features") + "\n" + aggregate("Properties") + "\n" + extension_nodes() + "\n" + external_capabilities() + r'''
    }
    ((PFN_vkDestroyInstance)get(instance,"vkDestroyInstance"))(instance,NULL);
    dlclose(lib);
    return 0;
}
'''


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("driver", type=Path)
    parser.add_argument("headers", type=Path)
    parser.add_argument("--cc", default="clang")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as d:
        source, binary = Path(d) / "probe.c", Path(d) / "probe"
        source.write_text(generate())
        subprocess.run([args.cc, "-std=c11", "-O2", "-Wall", "-Wextra", "-Werror", "-I", str(args.headers), str(source), "-o", str(binary)], check=True)
        subprocess.run([str(binary), str(args.driver.resolve())], check=True)


if __name__ == "__main__":
    main()
