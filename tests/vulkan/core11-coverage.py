#!/usr/bin/env python3
"""Deterministic registry coverage audit, not a Vulkan conformance assertion."""
import argparse
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'graphics/bridge'))
from abi import VULKAN, VULKAN_INVENTORY, VULKAN_PROMOTED_STRUCTURES, vulkan_canonical_name

CORE = VULKAN_INVENTORY['core']['1.1']
PROMOTED = {k: v for k, v in VULKAN_INVENTORY['promoted'].items()
            if v['promotionPath'][-1] == 'VK_VERSION_1_1'}
HOST = dict(line.split('=', 1) for line in
            (ROOT / 'tests/vulkan/capabilities/kosmickrisp-m5-max-mesa-26.2.7.txt').read_text().splitlines()
            if '=' in line and not line.startswith(('deviceExtension ', 'instanceExtension ')))
EXPORTED = {entry[0] for entry in VULKAN}
ABI = {name for name, _, _ in VULKAN_PROMOTED_STRUCTURES} | {"VkDescriptorUpdateTemplateEntry"}

# Explicit disposition for every core command, independent of symbol counts.
COMMANDS = {
    'version-only (returns 1.0)': ['vkEnumerateInstanceVersion'],
    'KHR bounded queries': ['vkGetPhysicalDeviceFeatures2', 'vkGetPhysicalDeviceProperties2',
        'vkGetPhysicalDeviceFormatProperties2', 'vkGetPhysicalDeviceImageFormatProperties2',
        'vkGetPhysicalDeviceMemoryProperties2', 'vkGetPhysicalDeviceQueueFamilyProperties2',
        'vkGetPhysicalDeviceSparseImageFormatProperties2'],
    'KHR native requirements / bind / trim': ['vkGetBufferMemoryRequirements2',
        'vkGetImageMemoryRequirements2', 'vkGetImageSparseMemoryRequirements2',
        'vkBindBufferMemory2', 'vkBindImageMemory2', 'vkTrimCommandPool',
        'vkGetDescriptorSetLayoutSupport'],
    'KHR actual singleton group enumeration': ['vkEnumeratePhysicalDeviceGroups'],
    'KHR actual singleton mask/DispatchBase; peer query has no legal singleton indices': ['vkCmdDispatchBase',
        'vkCmdSetDeviceMask', 'vkGetDeviceGroupPeerMemoryFeatures'],
    'KHR native descriptor template; bounded entries and typed snapshot': ['vkCreateDescriptorUpdateTemplate',
        'vkDestroyDescriptorUpdateTemplate', 'vkUpdateDescriptorSetWithTemplate'],
    'optional YCbCr feature disabled; core commands missing': ['vkCreateSamplerYcbcrConversion',
        'vkDestroySamplerYcbcrConversion'],
    'KHR actual native capability query, no guest generic handle interop': ['vkGetPhysicalDeviceExternalBufferProperties',
        'vkGetPhysicalDeviceExternalFenceProperties', 'vkGetPhysicalDeviceExternalSemaphoreProperties'],
    'native queue2 backend verified; core spelling remains gated': ['vkGetDeviceQueue2'],
}

# Status of all promoted groups. Extension advertising is NOT a promise of
# core completeness. The registry's extension extras are noted separately.
GROUPS = {
    'VK_KHR_16bit_storage': 'native-gated storageBuffer16BitAccess; flat bounded scalar/vector storage; other three bits disabled',
    'VK_KHR_bind_memory2': 'bounded batches; device-group/plane pNext absent',
    'VK_KHR_dedicated_allocation': 'native dedicated requirements and typed dedicated binding; ordinary owned resources',
    'VK_KHR_descriptor_update_template': 'native template, typed snapshot and lifetime; no push descriptors',
    'VK_KHR_device_group': 'native singleton mask, allocation/bind/submit/render chains, DispatchBase + DeviceIndex shader; no WSI/peer domain',
    'VK_KHR_device_group_creation': 'actual native singleton groups and group device-create chain; multi-device absent',
    'VK_KHR_external_fence': 'disabled: no guest native external handles',
    'VK_KHR_external_fence_capabilities': 'actual native query / virtual ID; no guest import/export',
    'VK_KHR_external_memory': 'disabled: private PGR1 is not generic external memory',
    'VK_KHR_external_memory_capabilities': 'actual buffer/image query / virtual ID; no guest import/export',
    'VK_KHR_external_semaphore': 'disabled: no guest native external handles',
    'VK_KHR_external_semaphore_capabilities': 'actual native query / virtual ID; no guest import/export',
    'VK_KHR_get_memory_requirements2': 'bounded native object queries; dedicated chain implemented, plane absent',
    'VK_KHR_get_physical_device_properties2': 'bounded core and selected chains including external ID; subgroup/protected absent',
    'VK_KHR_maintenance1': 'native trim, negative viewport, transfer queries; restricted limits',
    'VK_KHR_maintenance2': 'view usage + mixed depth/stencil; tessellation/input attachment absent',
    'VK_KHR_maintenance3': 'native layout query; limits below mandatory minima',
    'VK_KHR_multiview': 'six views and minimum instance index tested; limited shader/attachment domain',
    'VK_KHR_relaxed_block_layout': 'trusted Vulkan1.0 relaxed-block options / core1.1 env; actual bounded scalar/vector storage, uniform and push',
    'VK_KHR_sampler_ycbcr_conversion': 'disabled: multiplanar resource/sampling path absent',
    'VK_KHR_shader_draw_parameters': 'native-gated KHR extension, real bounded vertex builtins; core feature query remains gated',
    'VK_KHR_storage_buffer_storage_class': 'standard extension: SPIR-V 1.0 StorageBuffer + Block, bounded static descriptors',
    'VK_KHR_variable_pointers': 'disabled: validator/resource policy absent',
}
# Every promoted struct is classified by its owning group; remaining core
# structures are expressly classified here, not silently assumed supported.
EXTRA_TYPES = {
    'VkDeviceQueueInfo2': 'reviewed native queue2 identity and guest validation; core spelling gated',
    'VkDeviceQueueCreateFlagBits': 'protected memory disabled',
    'VkProtectedSubmitInfo': 'protected memory disabled',
    'VkPhysicalDeviceProtectedMemoryFeatures': 'protected memory disabled; query missing',
    'VkPhysicalDeviceProtectedMemoryProperties': 'protected memory disabled; query missing',
    'VkPhysicalDeviceSubgroupProperties': 'native subgroup query and single-invocation compute verified; guest core query gated',
    'VkSubgroupFeatureFlagBits': 'native basic compute subset; full guest domain missing',
    'VkSubgroupFeatureFlags': 'native basic compute subset; full guest domain missing',
    'VkPhysicalDeviceShaderDrawParametersFeatures': 'KHR extension implemented; core feature query remains gated',
    'VkPhysicalDeviceShaderDrawParameterFeatures': 'alias; core query remains gated',
    'VK_API_VERSION_1_1': 'not advertised',
}
# Enumerations/flags/struct spellings are canonicalized using the pinned registry.
def canonical_type(name):
    node = VULKAN_INVENTORY['structures'].get(name, {})
    return node.get('alias', name) if 'alias' in node else name.removesuffix('KHR')

# Fixed audited limits: inherited core 1.0 minima also gate 1.1. These are
# deliberate current production caps, not the native driver's values.
LIMITS = [
    ('limits.maxImageDimension2D', 4096, 2048, 'PhysicalProfile.ImageSide / framebuffer extent'),
    ('limits.maxImageDimensionCube', 4096, 512, 'PhysicalProfile.CubeSide / native cube-compatible query and six-face sampling'),
    ('limits.maxImageArrayLayers', 256, 256, 'PhysicalProfile.ArrayLayers'),
    ('limits.maxMemoryAllocationCount', 4096, 2048, 'PhysicalProfile.AllocationCount'),
    ('limits.maxBoundDescriptorSets', 4, 4, 'Query + CreateLayout'),
    ('limits.maxPerStageDescriptorUniformBuffers', 12, 72, 'native 12/24/72 compute, plus 36 vertex and 36 fragment ranges'),
    ('limits.maxDescriptorSetUniformBuffers', 72, 72, 'all 72 distinct ranges consumed in native compute and graphics'),
    ('limits.maxPerStageDescriptorSamplers', 16, 48, '48 combined static elements per graphics stage; 16 separate; scalar compute explicit LOD'),
    ('limits.maxDescriptorSetSamplers', 96, 96, '96 actual combined static elements across vertex and fragment'),
    ('limits.maxPerStageDescriptorSampledImages', 16, 48, '48 combined static elements per graphics stage; 16 separate; scalar compute explicit LOD'),
    ('limits.maxDescriptorSetSampledImages', 96, 96, '96 actual combined static elements across vertex and fragment'),
    ('limits.maxPerStageDescriptorStorageImages', 4, 4, 'four independent typed compute storage images, two read/two write'),
    ('limits.maxDescriptorSetStorageImages', 24, 4, 'four independent typed compute storage images, two read/two write'),
    ('limits.maxPerStageDescriptorInputAttachments', 4, 4, 'four independent native RGBA8 color inputs, RenderPass/RenderPass2'),
    ('limits.maxDescriptorSetInputAttachments', 4, 4, 'four independent scalar input descriptors; wider format/graph domain pending'),
    ('limits.maxPerStageDescriptorStorageBuffers', 4, 1025, 'layout cap 1025; 4/25/56 actual native compute descriptors; bounded graphics read-only'),
    ('limits.maxDescriptorSetStorageBuffers', 24, 1025, '1025 declared sparse-layout support; 56 distinctly consumed across sets; static/dynamic graphics read-only'),
    ('limits.maxPerStageResources', 128, 1025, '128 active compute resources (72 UBO + 56 SSBO); 1025 declared sparse-layout capacity'),
    ('limits.maxDescriptorSetUniformBuffersDynamic', 8, 8, 'PhysicalProfile.DynamicUniforms / ordered offset snapshots'),
    ('limits.maxDescriptorSetStorageBuffersDynamic', 4, 4, 'PhysicalProfile.DynamicStorages / typed compute readback'),
    ('limits.maxComputeSharedMemorySize', 16384, 1024, 'native 16x8 shared arrays and uniform workgroup barriers'),
    ('limits.maxComputeWorkGroupInvocations', 128, 128, 'ComputeDomain / native 16x8 workgroup; other shapes remain restricted'),
    ('limits.maxVertexInputAttributes', 16, 16, 'typed float vector inputs, native SFLOAT/normalized fetch'),
    ('limits.maxVertexInputBindings', 16, 16, 'per-binding vertex/instance owner and range validation'),
    ('limits.maxVertexInputAttributeOffset', 2047, 2047, 'bounded aligned native attribute offset'),
    ('limits.maxVertexInputBindingStride', 2048, 2048, 'bounded vertex/instance binding stride'),
    ('limits.maxVertexOutputComponents', 64, 64, 'native smooth/flat/noperspective float varying interface'),
    ('limits.maxFragmentInputComponents', 64, 64, 'native smooth/flat/noperspective float varying interface'),
    ('limits.maxDrawIndexedIndexValue', (1 << 24) - 1, 1023, 'validated coherent index snapshot and per-stream range'),
    ('limits.maxFramebufferWidth', 4096, 2048, 'PhysicalProfile.ImageSide / framebuffer extent'),
    ('limits.maxFramebufferHeight', 4096, 2048, 'PhysicalProfile.ImageSide / framebuffer extent'),
    ('limits.maxFramebufferLayers', 256, 256, 'ordinary layered framebuffer profile'),
    ('limits.maxColorAttachments', 4, 8, 'attachment profile'),
    ('limits.maxFragmentOutputAttachments', 4, 8, 'fragment output profile'),
    ('limits.maxPushConstantsSize', 128, 128, 'PhysicalProfile.PushBytes'),
    ('core11Properties.maxPerSetDescriptors', 1024, 1024, 'PhysicalProfile.DescriptorSlots'),
    ('core11Properties.maxMemoryAllocationSize', 1 << 30, 32 << 20, 'PhysicalProfile.AllocationBytes'),
    ('core11Properties.maxMultiviewViewCount', 6, 6, 'multiview negotiated'),
    ('core11Properties.maxMultiviewInstanceIndex', (1 << 27)-1, (1 << 27)-1, 'multiview negotiated'),
]

def matrix():
    rows = []
    explicit = {n: status for status, names in COMMANDS.items() for n in names}
    assert len(explicit) == sum(map(len, COMMANDS.values())) and set(explicit) == set(CORE['commands'])
    assert set(GROUPS) == set(PROMOTED)
    for name in CORE['commands']:
        aliases = sorted(n for n in EXPORTED if vulkan_canonical_name(n) == name and n != name)
        rows.append((name, name in EXPORTED, aliases, explicit[name]))
    types = {}
    for name, details in PROMOTED.items():
        for typ in details['types']:
            types.setdefault(canonical_type(typ), []).append(name)
    type_rows = []
    for name in CORE['types']:
        groups = types.get(canonical_type(name), [])
        disposition = ', '.join(groups) if groups else EXTRA_TYPES.get(name)
        assert disposition, f'Unclassified registry core 1.1 type: {name}'
        type_rows.append((name, canonical_type(name) in ABI, disposition))
    # Audit all aggregate 1.1 feature fields and registry's conditional requirements.
    features = []
    for name in VULKAN_INVENTORY['structures']['VkPhysicalDeviceVulkan11Features']['members']:
        field = name['name']
        if field in ('sType', 'pNext'):
            continue
        requirements = [req['depends'] or 'unconditional' for req in CORE['featureRequirements']
                        if any(f['name'] == field for f in req['features'])]
        features.append((field, HOST['core11Features.' + field], 'KHR ext only (gated)' if field == 'shaderDrawParameters' else '1 (gated)' if field in ('multiview', 'storageBuffer16BitAccess') else '0',
                         '; '.join(requirements) if requirements else 'optional'))
    return rows, type_rows, features

def render():
    commands, types, features = matrix()
    out = ['# Vulkan 1.1 coverage matrix', '',
        'Generated by `python3 tests/vulkan/core11-coverage.py`. This is an audit of the restricted profile, not a CTS result.',
        'Native measurements: checked-in KosmicKrisp M5 Max Mesa 26.2.7 capability snapshot. Runtime exposure is still capability-gated.',
        'Core advertising remains 1.0; inherited mandatory 1.0 limits/semantics also block a 1.1 claim.', '',
        '## All 28 new core commands', '', '| Core name | Core exported | Guest KHR alias exported | Semantics |', '|---|---|---|---|']
    out += [f'| {n} | {"yes" if c else "no"} | {", ".join(a) or "—"} | {s} |' for n,c,a,s in commands]
    out += ['', '## All promoted extension groups', '',
        '| Extension | Guest semantic status | Registry dependency | Registry extra commands outside core 1.1 |',
        '|---|---|---|---|']
    for n, group in PROMOTED.items():
        extras = [cmd for cmd in group['commands'] if vulkan_canonical_name(cmd) not in CORE['commands']]
        out.append(f'| {n} | {GROUPS[n]} | {group["depends"] or "—"} | {", ".join(extras) or "—"} |')
    out += ['', '## All registry core 1.1 types', '',
        'ABI-reviewed means listed in the generated LP64 audit; not complete pNext semantics. Group references use the preceding table.',
        '', '| Type | LP64 audit | Group / disposition |', '|---|---|---|']
    out += [f'| {n} | {"yes" if a else "—"} | {s} |' for n,a,s in types]
    out += ['', '## Feature requirements', '',
        'All features below are optional unless the pinned registry specifies an unconditional or conditional requirement.',
        'Inherited mandatory robustBufferAccess is now host-gated, genuinely enabled on request and GPU-tested in the bounded dedicated-buffer shader domain; general dynamic and vertex access remain restricted.',
        'IndependentBlend is host-gated and enabled only on guest request; distinct native attachment blend states are GPU-tested for all three render scope ABIs.',
        'SPIR-V 1.1–1.3 validator target and native compute subgroupElect, scalar subgroup builtins and bounded subgroup barriers are GPU/validator-tested; guest target remains SPIR-V 1.0 until core version promotion. Full subgroup basic stage/barrier/builtin and broader shader semantics remain blockers.',
        'Protected memory and YCbCr are optional; return explicit false and implement legal query/command domains before core promotion.',
        '', '| Field | Measured host | Guest policy | Registry requirement |', '|---|---|---|---|']
    out += [f'| {n} | {h} | {g} | {r} |' for n,h,g,r in features]
    out += ['', '## Known limiting minima (not exhaustive)', '',
        '| Limit | Core minimum | Host measured | Guest cap | Status | Implementation |', '|---|---:|---:|---:|---|---|']
    out += [f'| {n} | {m} | {HOST[n]} | {g} | {"PASS" if g>=m and int(HOST[n])>=m else "BLOCKER"} | {s} |' for n,m,g,s in LIMITS]
    out += ['', '## Complete native limit inventory and pending guest audit', '',
        'Every field in fixed-registry VkPhysicalDeviceLimits must have a disposition. '
        'Unknown minimum/implemented semantics remain blockers, even if the guest currently copies a native value.',
        '', '| Field | Host snapshot | Guest audit |', '|---|---:|---|']
    known = {n.removeprefix('limits.'): (m, g) for n, m, g, _ in LIMITS if n.startswith('limits.')}
    raster_audit = {
        'pointSizeRange': '1, 1: native unit point size, largePoints disabled',
        'lineWidthRange': '1, 1: native unit line width, wideLines disabled',
        'strictLines': 'native non-strict line behavior retained; unit line pixel domain verified',
        'maxComputeWorkGroupSize': 'reviewed 16,8,1 caps; only 1x1, 8x1, 4x4 and 16x8 shapes',
        'maxComputeWorkGroupCount': 'BLOCKER: direct dispatch bounded to 64 invocations for old profiles and 256 for 16x8; native limit retained for legacy singleton DispatchBase',
    }
    for member in VULKAN_INVENTORY['structures']['VkPhysicalDeviceLimits']['members']:
        field = member['name']
        values = [(k, v) for k, v in HOST.items() if k == 'limits.' + field or k.startswith('limits.' + field + '[')]
        assert values, f'Missing native measurement for {field}'
        measurements = ', '.join(v for _, v in values)
        audit = (f'minimum {known[field][0]}, implemented cap {known[field][1]}' if field in known
                 else raster_audit.get(field, 'UNVERIFIED: native value is not evidence of guest support'))
        out.append(f'| {field} | {measurements} | {audit} |')
    out += ['', '## Complete 1.1 aggregate property inventory', '',
        '| Field | Host snapshot | Guest disposition |', '|---|---:|---|']
    properties = {
        'deviceUUID': 'virtual device identity from actual native UUIDs; no LUID interoperability', 'driverUUID': 'virtual device identity from actual native UUIDs; no LUID interoperability',
        'deviceLUID': 'virtual device identity from actual native UUIDs; no LUID interoperability', 'deviceNodeMask': 'virtual device identity from actual native UUIDs; no LUID interoperability',
        'deviceLUIDValid': 'virtual device identity from actual native UUIDs; no LUID interoperability', 'subgroupSize': 'subgroup execution absent',
        'subgroupSupportedStages': 'subgroup execution absent', 'subgroupSupportedOperations': 'subgroup execution absent',
        'subgroupQuadOperationsInAllStages': 'subgroup execution absent',
        'pointClippingBehavior': 'actual maintenance2 property', 'maxMultiviewViewCount': '6, native gated',
        'maxMultiviewInstanceIndex': '2^27-1, native gated', 'protectedNoFault': 'protected memory disabled; query absent',
        'maxPerSetDescriptors': '1024: verified native cardinality, restricted descriptor types and shader semantics', 'maxMemoryAllocationSize': '32 MiB: mandatory minimum blocker',
    }
    fields = [m['name'] for m in VULKAN_INVENTORY['structures']['VkPhysicalDeviceVulkan11Properties']['members']
              if m['name'] not in ('sType', 'pNext')]
    assert set(fields) == set(properties)
    for field in fields:
        values = [v for k, v in HOST.items() if k == 'core11Properties.' + field
                  or k.startswith('core11Properties.' + field + '[')]
        assert values
        out.append(f'| {field} | {", ".join(values)} | {properties[field]} |')
    out += ['', '## Measured native external capability versus guest policy', '',
        'The native snapshot is an actual trusted ICD query, generated with probe-host-capabilities.py. '
        'The guest exposes the three standard query extensions but no generic external import/export.',
        '', '| Native query | Host | Guest result |', '|---|---:|---|']
    external = dict(line.split('=', 1) for line in
        (ROOT / 'tests/vulkan/capabilities/kosmickrisp-external-m5-max-mesa-26.2.7.txt').read_text().splitlines()
        if line.startswith('external.'))
    policy = {
        'external.buffer.1.features': '0', 'external.buffer.1.exportFrom': '0', 'external.buffer.1.compatible': '1 (self)',
        'external.buffer.256.features': '0', 'external.buffer.256.exportFrom': '0', 'external.buffer.256.compatible': '256 (self)',
        'external.fence.syncfd.features': '0', 'external.semaphore.opaquefd.features': '0',
        'external.image.opaquefd.result': '-11 (format not supported)',
    }
    assert set(external) == set(policy)
    out += [f'| {key} | {value} | {policy[key]} |' for key, value in external.items()]
    out += ['', 'Sources: [Feature requirements](https://docs.vulkan.org/spec/latest/chapters/features.html#features-requirements), '
        '[Core revisions](https://docs.vulkan.org/spec/latest/appendices/versions.html), '
        '[Limits](https://docs.vulkan.org/spec/latest/chapters/limits.html).',
        'Priority: dedicated allocation; descriptor templates; single-device group + queue2; external capability queries; shader/feature, resource/profile and minimum-limit audit. '
        'No version bump until all mandatory semantics and minimum limits are proven.']
    return '\n'.join(out) + '\n'

if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--check', action='store_true')
    args = parser.parse_args()
    result = render()
    path = ROOT / 'docs/direct-vulkan-core11-coverage.md'
    if args.check:
        assert path.read_text() == result, 'coverage matrix is stale; regenerate'
        print('PASS: 28 core commands, all 1.1 promoted groups/types/features and limits audit')
    else:
        path.write_text(result)
