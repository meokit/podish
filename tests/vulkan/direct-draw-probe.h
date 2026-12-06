// Real native Vulkan graphics pipeline: shaders execute on the host driver.
#include "shaders/triangle-spirv.h"
#include "shaders/validation-spirv.h"
_Static_assert(sizeof(VkPipelineCacheCreateInfo) == 40, "LP64 pipeline cache");
_Static_assert(sizeof(VkSamplerCreateInfo) == 80, "LP64 sampler");
_Static_assert(sizeof(VkShaderModuleCreateInfo) == 40, "LP64 shader");
_Static_assert(sizeof(VkImageViewCreateInfo) == 80, "LP64 view");
_Static_assert(sizeof(VkRenderPassCreateInfo) == 64, "LP64 pass");
_Static_assert(sizeof(VkSubpassDescription) == 72, "LP64 subpass");
_Static_assert(sizeof(VkAttachmentDescription) == 36, "LP64 attachment");
_Static_assert(sizeof(VkFramebufferCreateInfo) == 64, "LP64 framebuffer");
_Static_assert(sizeof(VkPipelineLayoutCreateInfo) == 48, "LP64 layout");
_Static_assert(sizeof(VkGraphicsPipelineCreateInfo) == 144, "LP64 graphics pipeline");
_Static_assert(sizeof(VkPipelineShaderStageCreateInfo) == 48, "LP64 stage");
_Static_assert(sizeof(VkPipelineVertexInputStateCreateInfo) == 48, "LP64 vertex input");
_Static_assert(sizeof(VkPipelineInputAssemblyStateCreateInfo) == 32, "LP64 assembly");
_Static_assert(sizeof(VkPipelineViewportStateCreateInfo) == 48, "LP64 viewport state");
_Static_assert(sizeof(VkPipelineRasterizationStateCreateInfo) == 64, "LP64 raster");
_Static_assert(sizeof(VkPipelineMultisampleStateCreateInfo) == 48, "LP64 multisample");
_Static_assert(sizeof(VkPipelineColorBlendStateCreateInfo) == 56, "LP64 blend");
_Static_assert(sizeof(VkPipelineColorBlendAttachmentState) == 32, "LP64 blend attachment");
_Static_assert(sizeof(VkRenderPassBeginInfo) == 64, "LP64 render begin");

static int run_draw(PFN_vkGetDeviceProcAddr deviceGet, VkDevice device, VkQueue queue, VkCommandBuffer command,
                    VkImage image, uint32_t side, struct resource* readback, void* map, unsigned seed,
                    VkDevice foreignDevice, int mode, const struct api* api, const VkPhysicalDeviceMemoryProperties* mp,
                    VkDeviceSize atom, VkImage resolveTarget) {
    int alternative = mode & 1, uniform = mode == 2 || mode == 3 || mode == 6;
    int vertexInput = (mode >= 4 && mode <= 6) || mode == 9, indexed = (mode >= 5 && mode <= 6) || mode == 9;
    int blendMode = mode == 12;
    int dynamic = mode == 7, indirect = mode == 8 || mode == 9, push = mode == 10;
    unsigned channel = push ? 1 : uniform ? (alternative ? 0 : 1) : (alternative ? 1 : 0);
    LOAD(vkCreateImageView);
    LOAD(vkDestroyImageView);
    LOAD(vkDestroyImage);
    LOAD(vkCreateShaderModule);
    LOAD(vkDestroyShaderModule);
    LOAD(vkCreateRenderPass);
    LOAD(vkDestroyRenderPass);
    LOAD(vkCreateFramebuffer);
    LOAD(vkDestroyFramebuffer);
    LOAD(vkCreatePipelineLayout);
    LOAD(vkDestroyPipelineLayout);
    LOAD(vkCreateGraphicsPipelines);
    LOAD(vkCreatePipelineCache);
    LOAD(vkDestroyPipelineCache);
    LOAD(vkGetPipelineCacheData);
    LOAD(vkMergePipelineCaches);
    LOAD(vkCreateSampler);
    LOAD(vkDestroySampler);
    LOAD(vkGetRenderAreaGranularity);
    LOAD(vkDestroyPipeline);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkResetCommandBuffer);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdBeginRenderPass);
    LOAD(vkCmdEndRenderPass);
    LOAD(vkCmdBindPipeline);
    LOAD(vkCmdDraw);
    LOAD(vkCmdBindVertexBuffers);
    LOAD(vkCmdBindIndexBuffer);
    LOAD(vkCmdDrawIndexed);
    LOAD(vkCmdDrawIndirect);
    LOAD(vkCmdDrawIndexedIndirect);
    LOAD(vkCmdSetViewport);
    LOAD(vkCmdSetScissor);
    LOAD(vkCmdSetLineWidth);
    LOAD(vkCmdSetBlendConstants);
    LOAD(vkCmdClearAttachments);
    LOAD(vkCmdResolveImage);
    LOAD(vkCmdPushConstants);
    LOAD(vkCreateQueryPool);
    LOAD(vkDestroyQueryPool);
    LOAD(vkGetQueryPoolResults);
    LOAD(vkCmdResetQueryPool);
    LOAD(vkCmdBeginQuery);
    LOAD(vkCmdEndQuery);
    LOAD(vkCmdCopyQueryPoolResults);
    LOAD(vkCmdCopyImageToBuffer);
    LOAD(vkQueueSubmit);
    LOAD(vkInvalidateMappedMemoryRanges);
    LOAD(vkFlushMappedMemoryRanges);
    LOAD(vkMapMemory);
    LOAD(vkUnmapMemory);
    LOAD(vkCreateDescriptorSetLayout);
    LOAD(vkDestroyDescriptorSetLayout);
    LOAD(vkCreateDescriptorPool);
    LOAD(vkDestroyDescriptorPool);
    LOAD(vkAllocateDescriptorSets);
    LOAD(vkUpdateDescriptorSets);
    LOAD(vkCmdBindDescriptorSets);
#ifdef PODISH_VK_SHADER_DISABLED
    VkShaderModuleCreateInfo disabled = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                         .codeSize = sizeof(triangle_vert),
                                         .pCode = triangle_vert};
    VkShaderModule noShader = VK_NULL_HANDLE;
    CHECK(vkCreateShaderModule(device, &disabled, NULL, &noShader) == VK_ERROR_FEATURE_NOT_PRESENT && !noShader);
    if (seed == 0)
        line("PASS: absent or incompatible trusted validator fails closed; image/transfer still usable");
    return 0;
#endif
    VkImageSubresourceRange range = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    VkImageViewCreateInfo vi = {.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO,
                                .image = image,
                                .viewType = VK_IMAGE_VIEW_TYPE_2D,
                                .format = VK_FORMAT_R8G8B8A8_UNORM,
                                .subresourceRange = range};
    VkImageView view = VK_NULL_HANDLE;
    vi.viewType = VK_IMAGE_VIEW_TYPE_CUBE;
    CHECK(vkCreateImageView(device, &vi, NULL, &view) != VK_SUCCESS && !view);
    vi.viewType = VK_IMAGE_VIEW_TYPE_2D;
    if (foreignDevice)
        CHECK(vkCreateImageView(foreignDevice, &vi, NULL, &view) != VK_SUCCESS && !view);
    CHECK(vkCreateImageView(device, &vi, NULL, &view) == VK_SUCCESS && view);
    vkDestroyImage(device, image, NULL); // view keeps image alive in restricted lifetime policy

    VkShaderModuleCreateInfo sm = {.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO,
                                   .codeSize = sizeof(triangle_vert),
                                   .pCode = triangle_vert};
    VkShaderModule vertex = VK_NULL_HANDLE, fragment = VK_NULL_HANDLE;
    if (!alternative) {
        uint32_t bad[sizeof(triangle_vert) / 4];
        for (unsigned i = 0; i < sizeof(bad) / 4; ++i)
            bad[i] = triangle_vert[i];
        bad[0] ^= 1;
        sm.pCode = bad;
        CHECK(vkCreateShaderModule(device, &sm, NULL, &vertex) == VK_ERROR_INITIALIZATION_FAILED && !vertex);
        bad[0] ^= 1;
        bad[5] = 0; // valid header, malformed instruction: official validator rejects
        CHECK(vkCreateShaderModule(device, &sm, NULL, &vertex) == VK_ERROR_INITIALIZATION_FAILED && !vertex);
        // Individually validated, legal SPIR-V but incompatible with the current pipeline.
        struct unsupported_shader {
            const uint32_t* code;
            size_t size;
        } unsupported[] = {{unsupported_vertex_format_vert, sizeof(unsupported_vertex_format_vert)},
                           {unsupported_uniform_array_frag, sizeof(unsupported_uniform_array_frag)},
                           {unsupported_private_index_frag, sizeof(unsupported_private_index_frag)},
                           {unsupported_float64_frag, sizeof(unsupported_float64_frag)},
                           {unsupported_location_frag, sizeof(unsupported_location_frag)},
                           {unsupported_point_size_vert, sizeof(unsupported_point_size_vert)}};
        for (unsigned i = 0; i < sizeof(unsupported) / sizeof(unsupported[0]); ++i) {
            sm.pCode = unsupported[i].code;
            sm.codeSize = unsupported[i].size;
            CHECK(vkCreateShaderModule(device, &sm, NULL, &vertex) == VK_ERROR_FEATURE_NOT_PRESENT && !vertex);
        }
        if (seed == 0)
            line("PASS: malformed SPIR-V rejected; legal "
                 "vertex-format/uniform-array/unbounded-index/Float64/color-location/point-size "
                 "modules unsupported");
    }
    sm.pCode = vertexInput ? vertex_input_vert : alternative ? triangle_alt_vert : triangle_vert;
    sm.codeSize = vertexInput   ? sizeof(vertex_input_vert)
                  : alternative ? sizeof(triangle_alt_vert)
                                : sizeof(triangle_vert);
    sm.pNext = (const void*)(uintptr_t)1;
    CHECK(vkCreateShaderModule(device, &sm, NULL, &vertex) != VK_SUCCESS && !vertex);
    sm.pNext = NULL;
    const uint32_t* validCode = sm.pCode;
    sm.pCode = (const uint32_t*)(uintptr_t)1;
    CHECK(vkCreateShaderModule(device, &sm, NULL, &vertex) != VK_SUCCESS && !vertex);
    sm.pCode = (const uint32_t*)(uintptr_t)4;
    CHECK(vkCreateShaderModule(device, &sm, NULL, &vertex) != VK_SUCCESS && !vertex);
    sm.pCode = validCode;
    CHECK(vkCreateShaderModule(device, &sm, NULL, (VkShaderModule*)(uintptr_t)1) != VK_SUCCESS);
    CHECK(vkCreateShaderModule(device, &sm, NULL, &vertex) == VK_SUCCESS && vertex);
    sm.codeSize = push      ? sizeof(push_color_frag)
                  : uniform ? (alternative ? sizeof(uniform_alt_frag) : sizeof(uniform_color_frag))
                            : (alternative ? sizeof(triangle_alt_frag) : sizeof(triangle_frag));
    sm.pCode = push      ? push_color_frag
               : uniform ? (alternative ? uniform_alt_frag : uniform_color_frag)
                         : (alternative ? triangle_alt_frag : triangle_frag);
    CHECK(vkCreateShaderModule(device, &sm, NULL, &fragment) == VK_SUCCESS && fragment);

    VkAttachmentDescription att = {.format = VK_FORMAT_R8G8B8A8_UNORM,
                                   .samples = resolveTarget ? VK_SAMPLE_COUNT_4_BIT : VK_SAMPLE_COUNT_1_BIT,
                                   .loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR,
                                   .storeOp = VK_ATTACHMENT_STORE_OP_STORE,
                                   .stencilLoadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE,
                                   .stencilStoreOp = VK_ATTACHMENT_STORE_OP_DONT_CARE,
                                   .initialLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                   .finalLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkAttachmentReference ref = {0, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL};
    VkSubpassDescription sub = {
        .pipelineBindPoint = VK_PIPELINE_BIND_POINT_GRAPHICS, .colorAttachmentCount = 1, .pColorAttachments = &ref};
    VkRenderPassCreateInfo rpci = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_CREATE_INFO,
                                   .attachmentCount = 1,
                                   .pAttachments = &att,
                                   .subpassCount = 1,
                                   .pSubpasses = &sub};
    VkRenderPass pass = VK_NULL_HANDLE;
    CHECK(vkCreateRenderPass(device, &rpci, NULL, &pass) == VK_SUCCESS && pass);
    VkExtent2D granularity = {0};
    vkGetRenderAreaGranularity(device, pass, &granularity);
    CHECK(granularity.width && granularity.height);
    if (foreignDevice) {
        VkExtent2D other = {0};
        vkGetRenderAreaGranularity(foreignDevice, pass, &other);
        CHECK(!other.width && !other.height);
    }
    VkFramebufferCreateInfo fbci = {.sType = VK_STRUCTURE_TYPE_FRAMEBUFFER_CREATE_INFO,
                                    .renderPass = pass,
                                    .attachmentCount = 1,
                                    .pAttachments = &view,
                                    .width = side,
                                    .height = side,
                                    .layers = 1};
    VkFramebuffer frame = VK_NULL_HANDLE;
    fbci.width++;
    CHECK(vkCreateFramebuffer(device, &fbci, NULL, &frame) != VK_SUCCESS && !frame);
    fbci.width--;
    CHECK(vkCreateFramebuffer(device, &fbci, NULL, &frame) == VK_SUCCESS && frame);
    vkDestroyImageView(device, view, NULL);  // framebuffer keeps view alive
    vkDestroyRenderPass(device, pass, NULL); // framebuffer keeps pass alive
    VkPipelineLayoutCreateInfo lci = {.sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
    VkPushConstantRange pr = {VK_SHADER_STAGE_FRAGMENT_BIT, 0, 16};
    float pushColor[4] = {0, 1, 0, 1};
    if (push) {
        lci.pushConstantRangeCount = 1;
        lci.pPushConstantRanges = &pr;
    }
    VkPipelineLayout layout = VK_NULL_HANDLE;
    struct resource uniformBuffer = {0};
    void* uniformMap = NULL;
    VkDescriptorSetLayout setLayout = 0;
    VkDescriptorPool descriptorPool = 0;
    VkDescriptorSet descriptorSet = 0;
    VkDescriptorBufferInfo uniformInfo = {0};
    VkWriteDescriptorSet uniformWrite = {0};
    if (uniform) {
        CHECK(make_resource_usage(api, device, mp, atom, 1, VK_BUFFER_USAGE_UNIFORM_BUFFER_BIT, &uniformBuffer) == 0);
        CHECK(vkMapMemory(device, uniformBuffer.memory, 0, VK_WHOLE_SIZE, 0, &uniformMap) == VK_SUCCESS);
        float* color = (float*)((unsigned char*)uniformMap + uniformBuffer.bindOffset);
        for (unsigned i = 0; i < 8; ++i)
            color[i] = 0;
        color[channel] = 1;
        color[3] = 1;
        for (unsigned i = 4; i < 8; ++i)
            color[i] = 1;
        if (!(uniformBuffer.flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange mapped = whole_range(&uniformBuffer);
            CHECK(vkFlushMappedMemoryRanges(device, 1, &mapped) == VK_SUCCESS);
        }
        VkDescriptorSetLayoutBinding b = {.binding = alternative ? 3 : 0,
                                          .descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER,
                                          .descriptorCount = 1,
                                          .stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT};
        VkDescriptorSetLayoutCreateInfo dli = {
            .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, .bindingCount = 1, .pBindings = &b};
        CHECK(vkCreateDescriptorSetLayout(device, &dli, NULL, &setLayout) == VK_SUCCESS);
        VkDescriptorPoolSize ps = {VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER, 1};
        VkDescriptorPoolCreateInfo dpi = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO,
                                          .maxSets = 1,
                                          .poolSizeCount = 1,
                                          .pPoolSizes = &ps};
        CHECK(vkCreateDescriptorPool(device, &dpi, NULL, &descriptorPool) == VK_SUCCESS);
        VkDescriptorSetAllocateInfo ai = {.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO,
                                          .descriptorPool = descriptorPool,
                                          .descriptorSetCount = 1,
                                          .pSetLayouts = &setLayout};
        CHECK(vkAllocateDescriptorSets(device, &ai, &descriptorSet) == VK_SUCCESS);
        uniformInfo = (VkDescriptorBufferInfo){uniformBuffer.buffer, 0, 4}; // too short for shader
        uniformWrite = (VkWriteDescriptorSet){.sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
                                              .dstSet = descriptorSet,
                                              .dstBinding = b.binding,
                                              .descriptorCount = 1,
                                              .descriptorType = VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER,
                                              .pBufferInfo = &uniformInfo};
        vkUpdateDescriptorSets(device, 1, &uniformWrite, 0, NULL);
        lci.setLayoutCount = 1;
        lci.pSetLayouts = &setLayout;
    }
    CHECK(vkCreatePipelineLayout(device, &lci, NULL, &layout) == VK_SUCCESS && layout);

    const char* vertexEntry = !vertexInput && alternative ? "vertexAlt" : "main";
    const char* fragmentEntry = !uniform && alternative ? "fragmentAlt" : "main";
    VkPipelineShaderStageCreateInfo stages[2] = {{.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_VERTEX_BIT,
                                                  .module = vertex,
                                                  .pName = vertexEntry},
                                                 {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_FRAGMENT_BIT,
                                                  .module = fragment,
                                                  .pName = fragmentEntry}};
    VkPipelineVertexInputStateCreateInfo vsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    struct resource vertexBuffer = {0}, indexBuffer = {0}, indirectBuffer = {0};
    void* vertexMap = NULL;
    void* indexMap = NULL;
    VkDeviceSize vertexOffset = 16, indexOffset = 8;
    VkIndexType indexType = mode == 5 || mode == 9 ? VK_INDEX_TYPE_UINT16 : VK_INDEX_TYPE_UINT32;
    uint32_t firstIndex = indirect ? 0 : 1;
    void* indirectMap = NULL;
    VkDeviceSize argOffset = 16;
    uint32_t* arguments = NULL;
    if (indirect) {
        CHECK(make_resource_usage(api, device, mp, atom, 1, VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT, &indirectBuffer) == 0);
        CHECK(indirectBuffer.flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
        CHECK(vkMapMemory(device, indirectBuffer.memory, 0, VK_WHOLE_SIZE, 0, &indirectMap) == VK_SUCCESS);
        arguments = (uint32_t*)((unsigned char*)indirectMap + indirectBuffer.bindOffset + argOffset);
        arguments[0] = 3;
        arguments[1] = 1;
        arguments[2] = 0;
        arguments[3] = 0;
        arguments[4] = 0;
    }
    VkVertexInputBindingDescription bindDesc = {0, 16, VK_VERTEX_INPUT_RATE_VERTEX};
    VkVertexInputAttributeDescription attrDesc = {0, 0, VK_FORMAT_R32G32_SFLOAT, 4};
    if (vertexInput) {
        CHECK(make_resource_usage(api, device, mp, atom, 1, VK_BUFFER_USAGE_VERTEX_BUFFER_BIT, &vertexBuffer) == 0);
        CHECK(vkMapMemory(device, vertexBuffer.memory, 0, VK_WHOLE_SIZE, 0, &vertexMap) == VK_SUCCESS);
        float edge = alternative ? 0.5f : 0.75f;
        float coords[3][2] = {{-edge, -edge}, {edge, -edge}, {0, edge}};
        for (unsigned i = 0; i < 3; ++i) {
            unsigned slot = indexed ? (i + 2) % 3 : i;
            float* p = (float*)((unsigned char*)vertexMap + vertexBuffer.bindOffset + vertexOffset + slot * 16 + 4);
            p[0] = coords[i][0];
            p[1] = coords[i][1];
        }
        if (!(vertexBuffer.flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange mapped = whole_range(&vertexBuffer);
            CHECK(vkFlushMappedMemoryRanges(device, 1, &mapped) == VK_SUCCESS);
        }
        vsi.vertexBindingDescriptionCount = 1;
        vsi.pVertexBindingDescriptions = &bindDesc;
        vsi.vertexAttributeDescriptionCount = 1;
        vsi.pVertexAttributeDescriptions = &attrDesc;
        if (indexed) {
            CHECK(make_resource_usage(api, device, mp, atom, 1, VK_BUFFER_USAGE_INDEX_BUFFER_BIT, &indexBuffer) == 0);
            CHECK(indexBuffer.flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
            CHECK(vkMapMemory(device, indexBuffer.memory, 0, VK_WHOLE_SIZE, 0, &indexMap) == VK_SUCCESS);
            // Occupy a nonzero firstIndex as well as nonzero buffer and allocation offsets.
            if (indexType == VK_INDEX_TYPE_UINT16) {
                uint16_t* p = (uint16_t*)((unsigned char*)indexMap + indexBuffer.bindOffset + indexOffset);
                p[firstIndex] = 2;
                p[firstIndex + 1] = 0;
                p[firstIndex + 2] = 1;
            } else {
                uint32_t* p = (uint32_t*)((unsigned char*)indexMap + indexBuffer.bindOffset + indexOffset);
                p[firstIndex] = 2;
                p[firstIndex + 1] = 0;
                p[firstIndex + 2] = 1;
            }
        }
    }
    VkPipelineInputAssemblyStateCreateInfo asi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
                                                  .topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST};
    VkViewport viewport = {.width = (float)side, .height = (float)side, .maxDepth = 1.0f};
    VkRect2D scissor = {.extent = {side, side}};
    VkPipelineViewportStateCreateInfo vpi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
                                             .viewportCount = 1,
                                             .pViewports = &viewport,
                                             .scissorCount = 1,
                                             .pScissors = &scissor};
    VkDynamicState dynamicStates[3] = {VK_DYNAMIC_STATE_VIEWPORT, VK_DYNAMIC_STATE_SCISSOR,
                                       VK_DYNAMIC_STATE_LINE_WIDTH};
    VkPipelineDynamicStateCreateInfo dsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_DYNAMIC_STATE_CREATE_INFO,
                                            .dynamicStateCount = 3,
                                            .pDynamicStates = dynamicStates};
    VkViewport dynamicViewport = {.x = 8, .y = 8, .width = 16, .height = 16, .maxDepth = 1};
    VkRect2D dynamicScissor = {.extent = {16, 32}};
    if (dynamic) {
        vpi.pViewports = NULL;
        vpi.pScissors = NULL;
    }
    VkPipelineRasterizationStateCreateInfo rsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO,
                                                  .polygonMode = VK_POLYGON_MODE_FILL,
                                                  .cullMode = VK_CULL_MODE_NONE,
                                                  .frontFace = VK_FRONT_FACE_COUNTER_CLOCKWISE,
                                                  .lineWidth = 1.0f};
    VkPipelineMultisampleStateCreateInfo msi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
                                                .rasterizationSamples = att.samples};
    VkPipelineColorBlendAttachmentState cba = {.colorWriteMask = 0xf};
    VkPipelineColorBlendStateCreateInfo cbi = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO, .attachmentCount = 1, .pAttachments = &cba};
    VkGraphicsPipelineCreateInfo gpi = {.sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO,
                                        .stageCount = 2,
                                        .pStages = stages,
                                        .pVertexInputState = &vsi,
                                        .pInputAssemblyState = &asi,
                                        .pViewportState = &vpi,
                                        .pRasterizationState = &rsi,
                                        .pMultisampleState = &msi,
                                        .pColorBlendState = &cbi,
                                        .layout = layout,
                                        .renderPass = pass,
                                        .basePipelineIndex = -1};
    VkDynamicState blendState = VK_DYNAMIC_STATE_BLEND_CONSTANTS;
    if (blendMode) {
        dsi.dynamicStateCount = 1;
        dsi.pDynamicStates = &blendState;
        cba.blendEnable = VK_TRUE;
        cba.srcColorBlendFactor = VK_BLEND_FACTOR_CONSTANT_COLOR;
        cba.dstColorBlendFactor = VK_BLEND_FACTOR_ONE_MINUS_CONSTANT_COLOR;
        cba.srcAlphaBlendFactor = VK_BLEND_FACTOR_ONE;
    }
    if (dynamic || blendMode)
        gpi.pDynamicState = &dsi;
    VkPipeline pipeline = VK_NULL_HANDLE;
    if (dynamic) {
        dynamicStates[2] = VK_DYNAMIC_STATE_DEPTH_BOUNDS;
        CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &pipeline) != VK_SUCCESS && !pipeline);
        dynamicStates[2] = VK_DYNAMIC_STATE_LINE_WIDTH;
    }
    if (uniform || push) {
        VkPipelineLayoutCreateInfo empty = {.sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO};
        VkPipelineLayout incompatible = 0;
        CHECK(vkCreatePipelineLayout(device, &empty, NULL, &incompatible) == VK_SUCCESS);
        gpi.layout = incompatible;
        CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &pipeline) != VK_SUCCESS && !pipeline);
        gpi.layout = layout;
        vkDestroyPipelineLayout(device, incompatible, NULL);
    }
    stages[0].module = fragment;
    CHECK(vkCreateGraphicsPipelines(device, VK_NULL_HANDLE, 1, &gpi, NULL, &pipeline) != VK_SUCCESS && !pipeline);
    stages[0].module = vertex;
    rsi.lineWidth = 2.0f;
    CHECK(vkCreateGraphicsPipelines(device, VK_NULL_HANDLE, 1, &gpi, NULL, &pipeline) != VK_SUCCESS && !pipeline);
    rsi.lineWidth = 1.0f;
    rsi.pNext = (const void*)(uintptr_t)1;
    CHECK(vkCreateGraphicsPipelines(device, VK_NULL_HANDLE, 1, &gpi, NULL, &pipeline) != VK_SUCCESS && !pipeline);
    rsi.pNext = NULL;
    stages[0].pName = (const char*)(uintptr_t)1;
    CHECK(vkCreateGraphicsPipelines(device, VK_NULL_HANDLE, 1, &gpi, NULL, &pipeline) != VK_SUCCESS && !pipeline);
    stages[0].pName = !vertexInput && alternative ? "main" : "wrong";
    CHECK(vkCreateGraphicsPipelines(device, VK_NULL_HANDLE, 1, &gpi, NULL, &pipeline) != VK_SUCCESS && !pipeline);
    stages[0].pName = vertexEntry;
    if (vertexInput) {
        attrDesc.format = VK_FORMAT_R32G32B32_SFLOAT;
        CHECK(vkCreateGraphicsPipelines(device, 0, 1, &gpi, NULL, &pipeline) != VK_SUCCESS && !pipeline);
        attrDesc.format = VK_FORMAT_R32G32_SFLOAT;
    }
    VkPipelineCacheCreateInfo cacheInfo = {.sType = VK_STRUCTURE_TYPE_PIPELINE_CACHE_CREATE_INFO};
    VkPipelineCache caches[2] = {0};
    cacheInfo.initialDataSize = 8;
    cacheInfo.pInitialData = (const void*)(uintptr_t)1;
    CHECK(vkCreatePipelineCache(device, &cacheInfo, NULL, &caches[0]) < 0);
    cacheInfo.initialDataSize = 0;
    cacheInfo.pInitialData = NULL;
    CHECK(vkCreatePipelineCache(device, &cacheInfo, NULL, (VkPipelineCache*)(uintptr_t)1) < 0);
    CHECK(vkCreatePipelineCache(device, &cacheInfo, NULL, &caches[0]) == VK_SUCCESS && caches[0]);
    CHECK(vkCreatePipelineCache(device, &cacheInfo, NULL, &caches[1]) == VK_SUCCESS && caches[1]);
    if (foreignDevice) {
        size_t size = 0;
        CHECK(vkGetPipelineCacheData(foreignDevice, caches[0], &size, NULL) < 0);
        CHECK(vkCreateGraphicsPipelines(device, (VkPipelineCache)pass, 1, &gpi, NULL, &pipeline) < 0);
    }
    CHECK(vkCreateGraphicsPipelines(device, caches[0], 1, &gpi, NULL, &pipeline) == VK_SUCCESS && pipeline);
    CHECK(vkMergePipelineCaches(device, caches[1], 1, &caches[0]) == VK_SUCCESS);
    CHECK(vkMergePipelineCaches(device, caches[1], 1, &caches[1]) < 0);
    VkPipelineCache duplicate[2] = {caches[0], caches[0]};
    CHECK(vkMergePipelineCaches(device, caches[1], 2, duplicate) < 0);
    size_t cacheSize = 0;
    CHECK(vkGetPipelineCacheData(device, caches[1], &cacheSize, NULL) == VK_SUCCESS);
    CHECK(cacheSize >= sizeof(VkPipelineCacheHeaderVersionOne) && cacheSize <= 1024 * 1024);
    // Test bounded caller storage and the native artifact header. Independent
    // test-only Bionic allocation; production never imports the opaque blob.
    extern void* malloc(size_t);
    extern void free(void*);
    unsigned char* blob = malloc(cacheSize);
    CHECK(blob);
    size_t tiny = 1;
    CHECK(vkGetPipelineCacheData(device, caches[1], &tiny, blob) == VK_INCOMPLETE && tiny <= 1);
    CHECK(vkGetPipelineCacheData(device, caches[1], &cacheSize, blob) == VK_SUCCESS);
    VkPipelineCacheHeaderVersionOne* header = (VkPipelineCacheHeaderVersionOne*)blob;
    CHECK(header->headerVersion == VK_PIPELINE_CACHE_HEADER_VERSION_ONE);
    CHECK(header->headerSize >= sizeof(*header) && header->headerSize <= cacheSize);
    free(blob);
    vkDestroyPipelineCache(device, caches[0], NULL); // pipeline independent of cache
    vkDestroyPipelineCache(device, caches[0], NULL);
    CHECK(vkGetPipelineCacheData(device, caches[0], &cacheSize, NULL) < 0);
    vkDestroyPipelineCache(device, caches[1], NULL);
    VkSamplerCreateInfo samplerInfo = {.sType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO,
                                       .magFilter = VK_FILTER_LINEAR,
                                       .minFilter = VK_FILTER_LINEAR,
                                       .mipmapMode = VK_SAMPLER_MIPMAP_MODE_LINEAR,
                                       .addressModeU = VK_SAMPLER_ADDRESS_MODE_REPEAT,
                                       .addressModeV = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                                       .addressModeW = VK_SAMPLER_ADDRESS_MODE_CLAMP_TO_EDGE,
                                       .maxLod = 4};
    VkSampler sampler = 0;
    samplerInfo.anisotropyEnable = VK_TRUE;
    CHECK(vkCreateSampler(device, &samplerInfo, NULL, &sampler) < 0);
    samplerInfo.anisotropyEnable = VK_FALSE;
    samplerInfo.pNext = (const void*)(uintptr_t)1;
    CHECK(vkCreateSampler(device, &samplerInfo, NULL, &sampler) < 0);
    samplerInfo.pNext = NULL;
    CHECK(vkCreateSampler(device, &samplerInfo, NULL, &sampler) == VK_SUCCESS && sampler);
    vkDestroyPipelineCache(device, (VkPipelineCache)sampler, NULL);
    if (foreignDevice)
        vkDestroySampler(foreignDevice, sampler, NULL);
    vkDestroySampler(device, sampler, NULL);
    vkDestroySampler(device, sampler, NULL);
    if (seed == 0 && !alternative)
        line("PASS: native pipeline cache creation/use/merge/header export and sampler/granularity");

    vkDestroyShaderModule(device, vertex, NULL); // legal after native pipeline creation
    vkDestroyShaderModule(device, fragment, NULL);
    vkDestroyPipelineLayout(device, layout, NULL); // conservatively retain while pipeline exists

    VkCommandBufferBeginInfo begin = {.sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    VkImageMemoryBarrier barrier = {.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER,
                                    .srcAccessMask = VK_ACCESS_TRANSFER_READ_BIT,
                                    .dstAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT,
                                    .oldLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                                    .newLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                                    .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                    .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                                    .image = image,
                                    .subresourceRange = range};
    VkClearValue clear = {.color = {.float32 = {0.0f, 0.0f, 1.0f, 1.0f}}};
    VkRenderPassBeginInfo rpbi = {.sType = VK_STRUCTURE_TYPE_RENDER_PASS_BEGIN_INFO,
                                  .renderPass = pass,
                                  .framebuffer = frame,
                                  .renderArea = {.extent = {side, side}},
                                  .clearValueCount = 1,
                                  .pClearValues = &clear};
    VkQueryPool occlusion = 0;
    struct resource queryBuffer = {0};
    void* queryMap = NULL;
    uint64_t* queryWords = NULL;
    const uint64_t sentinel = UINT64_C(0x1122334455667788);
    const VkQueryResultFlags queryFlags = VK_QUERY_RESULT_64_BIT | VK_QUERY_RESULT_WITH_AVAILABILITY_BIT;
    if (mode == 0) {
        VkQueryPoolCreateInfo qi = {
            .sType = VK_STRUCTURE_TYPE_QUERY_POOL_CREATE_INFO, .queryType = VK_QUERY_TYPE_OCCLUSION, .queryCount = 3};
        CHECK(vkCreateQueryPool(device, &qi, NULL, &occlusion) == VK_SUCCESS && occlusion);
        CHECK(make_resource_usage(api, device, mp, atom, 1, VK_BUFFER_USAGE_TRANSFER_DST_BIT, &queryBuffer) == 0);
        CHECK(vkMapMemory(device, queryBuffer.memory, 0, VK_WHOLE_SIZE, 0, &queryMap) == VK_SUCCESS);
        queryWords = (uint64_t*)((unsigned char*)queryMap + queryBuffer.bindOffset);
        for (unsigned i = 0; i < Bytes / 8; ++i)
            queryWords[i] = sentinel;
        if (!(queryBuffer.flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange mapped = whole_range(&queryBuffer);
            CHECK(vkFlushMappedMemoryRanges(device, 1, &mapped) == VK_SUCCESS);
        }
        VkSubmitInfo bad = {
            .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &command};
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdResetQueryPool(command, occlusion, 0, 3);
        vkCmdCopyQueryPoolResults(command, occlusion, 2, 1, queryBuffer.buffer, 128, 0,
                                  queryFlags | VK_QUERY_RESULT_WAIT_BIT);
        CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
        CHECK(vkQueueSubmit(queue, 1, &bad, 0) != VK_SUCCESS); // WAIT on a query not written yet
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0,
                             0, NULL, 0, NULL, 1, &barrier);
        vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBeginQuery(command, occlusion, 0, 0); // never reset
        vkCmdEndQuery(command, occlusion, 0);
        vkCmdEndRenderPass(command);
        CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
        CHECK(vkQueueSubmit(queue, 1, &bad, 0) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdResetQueryPool(command, occlusion, 0, 3);
        vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0,
                             0, NULL, 0, NULL, 1, &barrier);
        vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBeginQuery(command, occlusion, 0, VK_QUERY_CONTROL_PRECISE_BIT); // feature disabled
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdResetQueryPool(command, occlusion, 0, 3);
        vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0,
                             0, NULL, 0, NULL, 1, &barrier);
        vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBeginQuery(command, occlusion, 0, 0);
        vkCmdEndRenderPass(command); // active query cannot leave producing subpass
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    }
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0, 0,
                         NULL, 0, NULL, 1, &barrier);
    vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
    vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
    vkCmdDraw(command, 4, 1, 0, 0); // unsupported vertex index must never reach shader
    vkCmdEndRenderPass(command);
    CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    if (uniform) {
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0,
                             0, NULL, 0, NULL, 1, &barrier);
        vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
        if (vertexInput)
            vkCmdBindVertexBuffers(command, 0, 1, &vertexBuffer.buffer, &vertexOffset);
        vkCmdDraw(command, 3, 1, 0, 0); // missing set
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0,
                             0, NULL, 0, NULL, 1, &barrier);
        vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
        vkCmdBindDescriptorSets(command, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, 1, &descriptorSet, 0, NULL);
        if (vertexInput)
            vkCmdBindVertexBuffers(command, 0, 1, &vertexBuffer.buffer, &vertexOffset);
        vkCmdDraw(command, 3, 1, 0, 0); // range too small
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        uniformInfo.range = alternative ? 32 : 16;
        vkUpdateDescriptorSets(device, 1, &uniformWrite, 0, NULL);
    }
    if (vertexInput) {
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0,
                             0, NULL, 0, NULL, 1, &barrier);
        vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
        if (uniform)
            vkCmdBindDescriptorSets(command, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, 1, &descriptorSet, 0, NULL);
        vkCmdDraw(command, 3, 1, 0, 0); // missing vertex buffer
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    }
    if (indexed) {
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdBindVertexBuffers(command, 0, 1, &vertexBuffer.buffer, &vertexOffset);
        vkCmdBindIndexBuffer(command, indexBuffer.buffer, indexOffset, indexType);
        vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0,
                             0, NULL, 0, NULL, 1, &barrier);
        vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
        if (uniform)
            vkCmdBindDescriptorSets(command, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, 1, &descriptorSet, 0, NULL);
        vkCmdDrawIndexed(command, 3, 1, firstIndex, 0, 0);
        vkCmdEndRenderPass(command);
        CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
        if (indexType == VK_INDEX_TYPE_UINT16)
            ((uint16_t*)((unsigned char*)indexMap + indexBuffer.bindOffset + indexOffset))[firstIndex] = UINT16_MAX;
        else
            ((uint32_t*)((unsigned char*)indexMap + indexBuffer.bindOffset + indexOffset))[firstIndex] = UINT16_MAX;
        VkSubmitInfo bad = {
            .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &command};
        CHECK(vkQueueSubmit(queue, 1, &bad, 0) != VK_SUCCESS); // actual mapped index too high at submit
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        if (indexType == VK_INDEX_TYPE_UINT16)
            ((uint16_t*)((unsigned char*)indexMap + indexBuffer.bindOffset + indexOffset))[firstIndex] = 2;
        else
            ((uint32_t*)((unsigned char*)indexMap + indexBuffer.bindOffset + indexOffset))[firstIndex] = 2;
    }
    if (indirect) {
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        if (vertexInput)
            vkCmdBindVertexBuffers(command, 0, 1, &vertexBuffer.buffer, &vertexOffset);
        if (indexed)
            vkCmdBindIndexBuffer(command, indexBuffer.buffer, indexOffset, indexType);
        vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0,
                             0, NULL, 0, NULL, 1, &barrier);
        vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
        if (indexed)
            vkCmdDrawIndexedIndirect(command, indirectBuffer.buffer, argOffset, 1,
                                     sizeof(VkDrawIndexedIndirectCommand));
        else
            vkCmdDrawIndirect(command, indirectBuffer.buffer, argOffset, 1, sizeof(VkDrawIndirectCommand));
        vkCmdEndRenderPass(command);
        CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
        arguments[indexed ? 4 : 0] = indexed ? 1 : 4; // invalid firstInstance or vertex count, changed at submit
        VkSubmitInfo bad = {
            .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &command};
        CHECK(vkQueueSubmit(queue, 1, &bad, 0) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        arguments[indexed ? 4 : 0] = indexed ? 0 : 3;
    }
    if (dynamic) {
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdSetLineWidth(command, 2.0f);
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdSetViewport(command, 0, 1, (const VkViewport*)(uintptr_t)1);
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0,
                             0, NULL, 0, NULL, 1, &barrier);
        vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
        vkCmdDraw(command, 3, 1, 0, 0); // dynamic state absent
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    }
    if (resolveTarget) {
        VkImageResolve bad = {.srcSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                              .dstSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                              .extent = {side, side, 1}};
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdResolveImage(command, resolveTarget, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, image,
                          VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &bad); // reversed sample counts
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdResolveImage(command, image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, resolveTarget,
                          VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, (const VkImageResolve*)(uintptr_t)1);
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    }
    if (blendMode) {
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdSetBlendConstants(command, (const float*)(uintptr_t)1);
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0,
                             0, NULL, 0, NULL, 1, &barrier);
        vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
        VkClearAttachment bad = {.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT};
        VkClearRect badRect = {.rect = {.extent = {side + 1, side}}, .layerCount = 1};
        vkCmdClearAttachments(command, 1, &bad, 1, &badRect);
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    }
    if (push) {
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdPushConstants(command, layout, VK_SHADER_STAGE_COMPUTE_BIT, 0, 16, pushColor);
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdPushConstants(command, layout, VK_SHADER_STAGE_FRAGMENT_BIT, 0, 16, (void*)(uintptr_t)1);
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdPushConstants(command, layout, VK_SHADER_STAGE_FRAGMENT_BIT, 4, 16, pushColor);
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdPushConstants(command, layout, VK_SHADER_STAGE_FRAGMENT_BIT, 0, 4, pushColor);
        vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0,
                             0, NULL, 0, NULL, 1, &barrier);
        vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
        vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
        vkCmdDraw(command, 3, 1, 0, 0); // incomplete push range
        CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    }
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    if (occlusion)
        vkCmdResetQueryPool(command, occlusion, 0, 3);
    if (push) {
        vkCmdPushConstants(command, layout, VK_SHADER_STAGE_FRAGMENT_BIT, 0, sizeof(pushColor), pushColor);
        pushColor[1] = 0; // native recording must capture prior green
    }
    if (dynamic) {
        vkCmdSetViewport(command, 0, 1, &dynamicViewport);
        vkCmdSetScissor(command, 0, 1, &dynamicScissor);
        vkCmdSetLineWidth(command, 1.0f);
    }
    if (vertexInput)
        vkCmdBindVertexBuffers(command, 0, 1, &vertexBuffer.buffer, &vertexOffset);
    if (indexed)
        vkCmdBindIndexBuffer(command, indexBuffer.buffer, indexOffset, indexType);
    vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0, 0,
                         NULL, 0, NULL, 1, &barrier);
    vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
    vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
    if (uniform)
        vkCmdBindDescriptorSets(command, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, 1, &descriptorSet, 0, NULL);
    if (blendMode) {
        float constant[4] = {1, 0, 0, 1};
        vkCmdSetBlendConstants(command, constant);
        constant[0] = 0; // snapshot must capture the original value
    }
    if (occlusion)
        vkCmdBeginQuery(command, occlusion, 0, 0);
    if (indirect) {
        if (indexed)
            vkCmdDrawIndexedIndirect(command, indirectBuffer.buffer, argOffset, 1,
                                     sizeof(VkDrawIndexedIndirectCommand));
        else
            vkCmdDrawIndirect(command, indirectBuffer.buffer, argOffset, 1, 0); // ignored stride for one draw
    } else if (indexed)
        vkCmdDrawIndexed(command, 3, 1, firstIndex, 0, 0);
    else
        vkCmdDraw(command, 3, 1, 0, 0);
    if (blendMode) {
        VkClearAttachment clearRect = {.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT,
                                       .colorAttachment = 0,
                                       .clearValue = {.color = {.float32 = {0, 1, 0, 1}}}};
        VkClearRect rect = {.rect = {.extent = {4, 4}}, .layerCount = 1};
        vkCmdClearAttachments(command, 1, &clearRect, 1, &rect);
    }
    if (occlusion) {
        vkCmdEndQuery(command, occlusion, 0);
        vkCmdBeginQuery(command, occlusion, 1, 0);
        vkCmdEndQuery(command, occlusion, 1); // no draw, no samples
    }
    vkCmdEndRenderPass(command);
    if (occlusion) {
        vkCmdCopyQueryPoolResults(command, occlusion, 0, 2, queryBuffer.buffer, 64, 24,
                                  queryFlags | VK_QUERY_RESULT_WAIT_BIT);
    }
    barrier.oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
    barrier.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    barrier.srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
    barrier.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0,
                         NULL, 0, NULL, 1, &barrier);
    if (resolveTarget) {
        transfer_transition(vkCmdPipelineBarrier, command, resolveTarget, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                            VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL);
        VkImageResolve region = {.srcSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                                 .dstSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                                 .extent = {side, side, 1}};
        vkCmdResolveImage(command, image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, resolveTarget,
                          VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &region);
        transfer_transition(vkCmdPipelineBarrier, command, resolveTarget, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
                            VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL);
    }
    VkBufferImageCopy copy = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, .imageExtent = {side, side, 1}};
    vkCmdCopyImageToBuffer(command, resolveTarget ? resolveTarget : image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                           readback->buffer, 1, &copy);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    VkSubmitInfo submit = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &command};
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    if (occlusion) {
        if (!(queryBuffer.flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange mapped = whole_range(&queryBuffer);
            CHECK(vkInvalidateMappedMemoryRanges(device, 1, &mapped) == VK_SUCCESS);
        }
        uint64_t host[4] = {0};
        CHECK(vkGetQueryPoolResults(device, occlusion, 0, 2, sizeof(host), host, 16,
                                    queryFlags | VK_QUERY_RESULT_WAIT_BIT) == VK_SUCCESS);
        CHECK(host[0] > 0 && host[1] != 0 && host[2] == 0 && host[3] != 0);
        CHECK(queryWords[8] == host[0] && queryWords[9] == host[1] && queryWords[10] == sentinel &&
              queryWords[11] == host[2] && queryWords[12] == host[3] && queryWords[13] == sentinel);
        CHECK(queryWords[16] == sentinel && queryWords[17] == sentinel && queryWords[18] == sentinel);
        uint64_t unavailable[2] = {sentinel, sentinel};
        CHECK(vkGetQueryPoolResults(device, occlusion, 2, 1, sizeof(unavailable), unavailable, 16, queryFlags) ==
              VK_NOT_READY);
        CHECK(unavailable[0] == sentinel && unavailable[1] == 0);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdCopyQueryPoolResults(command, occlusion, 2, 1, queryBuffer.buffer, 128, 0, queryFlags);
        CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) != VK_SUCCESS); // unavailable copy outside supported portable domain
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdCopyQueryPoolResults(command, occlusion, 0, 1, queryBuffer.buffer, 128, 0, queryFlags);
        vkCmdCopyQueryPoolResults(command, occlusion, 0, 2, queryBuffer.buffer, 160, 8,
                                  VK_QUERY_RESULT_WITH_AVAILABILITY_BIT);
        CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
        CHECK(vkQueueSubmit(queue, 1, &submit, 0) == VK_SUCCESS); // prior completed result, real no-WAIT copy
        if (!(queryBuffer.flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange mapped = whole_range(&queryBuffer);
            CHECK(vkInvalidateMappedMemoryRanges(device, 1, &mapped) == VK_SUCCESS);
        }
        CHECK(queryWords[16] == host[0] && queryWords[17] == host[1] && queryWords[18] == sentinel);
        uint32_t* narrow = (uint32_t*)((unsigned char*)queryWords + 160);
        CHECK(narrow[0] == (uint32_t)host[0] && narrow[1] != 0 && narrow[2] == 0 && narrow[3] != 0);
        line("PASS: real native imprecise occlusion query, drawn/empty samples, GPU-copy results and "
             "availability/padding");
        if (seed != 4) {
            vkDestroyQueryPool(device, occlusion, NULL);
            CHECK(vkQueueSubmit(queue, 1, &submit, 0) != VK_SUCCESS);
            vkDestroyQueryPool(device, occlusion, NULL);
            vkUnmapMemory(device, queryBuffer.memory);
            api->destroyBuffer(device, queryBuffer.buffer, NULL);
            api->freeMemory(device, queryBuffer.memory, NULL);
        } else {
            // The last recording is query-copy only (not a pipeline user).
            // Keep query objects live for owner teardown, but reset this
            // command before the later graphics lifetime assertion.
            CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        }
    }
    if (!(readback->flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange mapped = whole_range(readback);
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &mapped) == VK_SUCCESS);
    }
    const unsigned char* pixels = (const unsigned char*)map + readback->bindOffset;
    unsigned colored = 0, blue = 0, partial = 0;
    unsigned other = 1 - channel;
    int low = dynamic ? 12 : alternative ? 8 : 4, high = (int)side - low;
    for (unsigned i = 0; i < side * side; ++i) {
        const unsigned char* px = pixels + i * 4;
        if (blendMode && i % side < 4 && i / side < 4) {
            CHECK(px[0] == 0 && px[1] == 255 && px[2] == 0 && px[3] == 255);
            continue;
        }
        CHECK(px[other] == 0 && px[3] == 255);
        int isColored = px[channel] == 255 && px[2] == (blendMode ? 255 : 0);
        int isBlue = px[channel] == 0 && px[2] == 255;
        if (resolveTarget && !isColored && !isBlue) {
            CHECK(px[channel] > 0 && px[channel] < 255 && px[2] > 0 && px[2] < 255 &&
                  (unsigned)px[channel] + px[2] >= 254 && (unsigned)px[channel] + px[2] <= 256);
            int x2 = (int)(2 * (i % side) + 1), y2 = (int)(2 * (i / side) + 1);
            int left = y2 + 2 * low, right = 4 * high + 2 * low - y2;
            CHECK(y2 >= 2 * low - 2 && y2 <= 2 * high + 2 && 2 * x2 >= left - 4 && 2 * x2 <= right + 4);
            CHECK(y2 < 2 * low + 2 || y2 > 2 * high - 2 || 2 * x2 <= left + 4 || 2 * x2 >= right - 4);
            ++partial;
            continue;
        }
        CHECK(isColored || isBlue);
        colored += (unsigned)isColored;
        blue += (unsigned)isBlue;
        if (dynamic && i % side >= 16) {
            CHECK(isBlue);
            continue;
        }
        int x2 = (int)(2 * (i % side) + 1), y2 = (int)(2 * (i / side) + 1);
        int left = y2 + 2 * low, right = 4 * high + 2 * low - y2;
        if (y2 >= 2 * low + 2 && y2 <= 2 * high - 2 && 2 * x2 > left + 4 && 2 * x2 < right - 4)
            CHECK(isColored);
        if (y2 < 2 * low - 2 || y2 > 2 * high + 2 || 2 * x2 < left - 4 || 2 * x2 > right + 4)
            CHECK(isBlue);
    }
    if (resolveTarget) {
        CHECK(colored > 200 && colored < 288 && partial > 0 && blue > 600 && colored + blue + partial == side * side);
        line("PASS: native 4x MSAA triangle and vkCmdResolveImage with real partially covered edge pixels");
    } else
        CHECK(colored == (dynamic       ? 16u
                          : alternative ? 128u
                                        : 288u) &&
              colored + blue + (blendMode ? 16u : 0u) == side * side);
    CHECK(pixels[channel] == 0 && pixels[2] == (blendMode ? 0 : 255));
    const unsigned char* center = pixels + 4 * ((side / 2) * side + side / 2);
    if (dynamic) {
        CHECK(center[channel] == 0 && center[2] == 255);
        const unsigned char* inside = pixels + 4 * (15 * side + 15);
        CHECK(inside[channel] == 255 && inside[2] == 0);
    } else
        CHECK(center[channel] == 255 && center[2] == (blendMode ? 255 : 0));
    if (uniform) {
        // Coherent mapped bytes may change between submissions without
        // descriptor update or re-recording. Real shader must see new color.
        float* color = (float*)((unsigned char*)uniformMap + uniformBuffer.bindOffset);
        color[channel] = 0;
        color[other] = 1;
        if (!(uniformBuffer.flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange mapped = whole_range(&uniformBuffer);
            CHECK(vkFlushMappedMemoryRanges(device, 1, &mapped) == VK_SUCCESS);
        }
        CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
        if (!(readback->flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
            VkMappedMemoryRange mapped = whole_range(readback);
            CHECK(vkInvalidateMappedMemoryRanges(device, 1, &mapped) == VK_SUCCESS);
        }
        CHECK(center[channel] == 0 && center[other] == 255 && center[2] == 0);
        unsigned changed = 0;
        for (unsigned i = 0; i < side * side; ++i) {
            const unsigned char* px = pixels + 4 * i;
            CHECK(px[channel] == 0 && px[3] == 255);
            int isChanged = px[other] == 255 && px[2] == 0;
            CHECK(isChanged || (px[other] == 0 && px[2] == 255));
            changed += (unsigned)isChanged;
        }
        CHECK(changed == colored);
        // Descriptor mutation invalidates the previously executable command.
        vkUpdateDescriptorSets(device, 1, &uniformWrite, 0, NULL);
        CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) != VK_SUCCESS);
        line(alternative ? "PASS: real uniform shader binding 3, two vec4 members, 128 red then green pixels"
                         : "PASS: real uniform shader binding 0, mapped data, 288 green then red pixels");
    } else if (!vertexInput && !dynamic && !indirect && !push && !blendMode && !resolveTarget && seed == 0) {
        if (alternative)
            line("PASS: alternate SPIR-V vertexAlt/fragmentAlt draw; 128 green, 896 blue pixels (geometry checked)");
        else
            line("PASS: original SPIR-V main/main draw; 288 red, 736 blue pixels (geometry checked)");
    }
    if (blendMode)
        line("PASS: real dynamic blend constants, 288 magenta, 720 blue and 16 attachment-clear green pixels");
    if (push)
        line("PASS: real fragment push constants, 288 green pixels and captured recording bytes");
    if (dynamic)
        line("PASS: real dynamic viewport/scissor, clipping to 16 green pixels, FP line width 1");
    if (indirect)
        line(indexed ? "PASS: real indexed indirect GPU draw, checked args and indices, 128 green pixels"
                     : "PASS: real indirect GPU draw, checked args, 288 red pixels");
    if (vertexInput && !indirect) {
        if (!indexed)
            line("PASS: real vertex-buffer draw, nonzero binding offset and stride, 288 red pixels");
        else if (indexType == VK_INDEX_TYPE_UINT16)
            line("PASS: real uint16 indexed draw, validated submit snapshot, 128 green pixels");
        else
            line("PASS: real uint32 indexed draw and uniform descriptor, 288 pixels, checked index snapshot");
    }
    if (seed == 4 && mode == 6)
        return 0;
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyPipeline(device, pipeline, NULL);
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) != VK_SUCCESS);
    vkDestroyPipelineLayout(device, layout, NULL);
    if (uniform) {
        vkDestroyDescriptorPool(device, descriptorPool, NULL);
        vkDestroyDescriptorSetLayout(device, setLayout, NULL);
        vkUnmapMemory(device, uniformBuffer.memory);
        api->destroyBuffer(device, uniformBuffer.buffer, NULL);
        api->freeMemory(device, uniformBuffer.memory, NULL);
    }
    if (vertexInput) {
        // Binding by itself records a native buffer reference even without a
        // draw. Destruction must invalidate this executable command too.
        CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
        CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
        vkCmdBindVertexBuffers(command, 0, 1, &vertexBuffer.buffer, &vertexOffset);
        CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
        vkUnmapMemory(device, vertexBuffer.memory);
        api->destroyBuffer(device, vertexBuffer.buffer, NULL);
        CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) != VK_SUCCESS);
        api->freeMemory(device, vertexBuffer.memory, NULL);
        if (indexed) {
            CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
            CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
            vkCmdBindIndexBuffer(command, indexBuffer.buffer, indexOffset, indexType);
            CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
            vkUnmapMemory(device, indexBuffer.memory);
            api->destroyBuffer(device, indexBuffer.buffer, NULL);
            CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) != VK_SUCCESS);
            api->freeMemory(device, indexBuffer.memory, NULL);
        }
    }
    if (indirect) {
        vkUnmapMemory(device, indirectBuffer.memory);
        api->destroyBuffer(device, indirectBuffer.buffer, NULL);
        api->freeMemory(device, indirectBuffer.memory, NULL);
    }
    vkDestroyFramebuffer(device, frame, NULL);
    vkDestroyRenderPass(device, pass, NULL);
    vkDestroyImageView(device, view, NULL);
    return 0;
}
