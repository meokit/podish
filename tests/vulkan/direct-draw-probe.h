// Real native Vulkan graphics pipeline: shaders execute on the host driver.
#include "shaders/triangle-spirv.h"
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
                    VkDevice foreignDevice) {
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
    LOAD(vkDestroyPipeline);
    LOAD(vkBeginCommandBuffer);
    LOAD(vkEndCommandBuffer);
    LOAD(vkResetCommandBuffer);
    LOAD(vkCmdPipelineBarrier);
    LOAD(vkCmdBeginRenderPass);
    LOAD(vkCmdEndRenderPass);
    LOAD(vkCmdBindPipeline);
    LOAD(vkCmdDraw);
    LOAD(vkCmdCopyImageToBuffer);
    LOAD(vkQueueSubmit);
    LOAD(vkInvalidateMappedMemoryRanges);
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
    uint32_t bad[sizeof(triangle_vert) / 4];
    for (unsigned i = 0; i < sizeof(bad) / 4; ++i)
        bad[i] = triangle_vert[i];
    bad[0] ^= 1;
    sm.pCode = bad;
    CHECK(vkCreateShaderModule(device, &sm, NULL, &vertex) == VK_ERROR_FEATURE_NOT_PRESENT && !vertex);
    sm.pCode = triangle_vert;
    sm.pNext = (const void*)(uintptr_t)1;
    CHECK(vkCreateShaderModule(device, &sm, NULL, &vertex) != VK_SUCCESS && !vertex);
    sm.pNext = NULL;
    CHECK(vkCreateShaderModule(device, &sm, NULL, (VkShaderModule*)(uintptr_t)1) != VK_SUCCESS);
    CHECK(vkCreateShaderModule(device, &sm, NULL, &vertex) == VK_SUCCESS && vertex);
    sm.codeSize = sizeof(triangle_frag);
    sm.pCode = triangle_frag;
    CHECK(vkCreateShaderModule(device, &sm, NULL, &fragment) == VK_SUCCESS && fragment);

    VkAttachmentDescription att = {.format = VK_FORMAT_R8G8B8A8_UNORM,
                                   .samples = VK_SAMPLE_COUNT_1_BIT,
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
    VkPipelineLayout layout = VK_NULL_HANDLE;
    CHECK(vkCreatePipelineLayout(device, &lci, NULL, &layout) == VK_SUCCESS && layout);

    VkPipelineShaderStageCreateInfo stages[2] = {{.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_VERTEX_BIT,
                                                  .module = vertex,
                                                  .pName = "main"},
                                                 {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                                                  .stage = VK_SHADER_STAGE_FRAGMENT_BIT,
                                                  .module = fragment,
                                                  .pName = "main"}};
    VkPipelineVertexInputStateCreateInfo vsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    VkPipelineInputAssemblyStateCreateInfo asi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
                                                  .topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST};
    VkViewport viewport = {.width = (float)side, .height = (float)side, .maxDepth = 1.0f};
    VkRect2D scissor = {.extent = {side, side}};
    VkPipelineViewportStateCreateInfo vpi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO,
                                             .viewportCount = 1,
                                             .pViewports = &viewport,
                                             .scissorCount = 1,
                                             .pScissors = &scissor};
    VkPipelineRasterizationStateCreateInfo rsi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO,
                                                  .polygonMode = VK_POLYGON_MODE_FILL,
                                                  .cullMode = VK_CULL_MODE_NONE,
                                                  .frontFace = VK_FRONT_FACE_COUNTER_CLOCKWISE,
                                                  .lineWidth = 1.0f};
    VkPipelineMultisampleStateCreateInfo msi = {.sType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO,
                                                .rasterizationSamples = VK_SAMPLE_COUNT_1_BIT};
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
    VkPipeline pipeline = VK_NULL_HANDLE;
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
    stages[0].pName = "main";
    CHECK(vkCreateGraphicsPipelines(device, VK_NULL_HANDLE, 1, &gpi, NULL, &pipeline) == VK_SUCCESS && pipeline);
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
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0, 0,
                         NULL, 0, NULL, 1, &barrier);
    vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
    vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
    vkCmdDraw(command, 4, 1, 0, 0); // unsupported vertex index must never reach shader
    vkCmdEndRenderPass(command);
    CHECK(vkEndCommandBuffer(command) != VK_SUCCESS);
    CHECK(vkResetCommandBuffer(command, 0) == VK_SUCCESS);
    CHECK(vkBeginCommandBuffer(command, &begin) == VK_SUCCESS);
    vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, 0, 0,
                         NULL, 0, NULL, 1, &barrier);
    vkCmdBeginRenderPass(command, &rpbi, VK_SUBPASS_CONTENTS_INLINE);
    vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
    vkCmdDraw(command, 3, 1, 0, 0);
    vkCmdEndRenderPass(command);
    barrier.oldLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL;
    barrier.newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    barrier.srcAccessMask = VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT;
    barrier.dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, 0,
                         NULL, 0, NULL, 1, &barrier);
    VkBufferImageCopy copy = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1}, .imageExtent = {side, side, 1}};
    vkCmdCopyImageToBuffer(command, image, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, readback->buffer, 1, &copy);
    CHECK(vkEndCommandBuffer(command) == VK_SUCCESS);
    VkSubmitInfo submit = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &command};
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) == VK_SUCCESS);
    if (!(readback->flags & VK_MEMORY_PROPERTY_HOST_COHERENT_BIT)) {
        VkMappedMemoryRange mapped = whole_range(readback);
        CHECK(vkInvalidateMappedMemoryRanges(device, 1, &mapped) == VK_SUCCESS);
    }
    const unsigned char* pixels = (const unsigned char*)map + readback->bindOffset;
    unsigned red = 0, blue = 0;
    for (unsigned i = 0; i < side * side; ++i) {
        const unsigned char* px = pixels + i * 4;
        CHECK(px[1] == 0 && px[3] == 255);
        int isRed = px[0] == 255 && px[2] == 0;
        int isBlue = px[0] == 0 && px[2] == 255;
        CHECK(isRed || isBlue);
        red += (unsigned)isRed;
        blue += (unsigned)isBlue;
        // Pixel-center geometry for vertices (4,4), (28,4), (16,28).
        // Exclude a one-pixel tolerance near the three edges.
        int x2 = (int)(2 * (i % side) + 1), y2 = (int)(2 * (i / side) + 1);
        if (y2 >= 10 && y2 <= 54 && 2 * x2 > y2 + 12 && 2 * x2 < 116 - y2)
            CHECK(isRed);
        if (y2 < 6 || y2 > 58 || 2 * x2 < y2 + 4 || 2 * x2 > 124 - y2)
            CHECK(isBlue);
    }
    CHECK(red >= 250 && red <= 325 && red + blue == side * side);
    CHECK(pixels[0] == 0 && pixels[2] == 255);
    const unsigned char* center = pixels + 4 * ((side / 2) * side + side / 2);
    CHECK(center[0] == 255 && center[2] == 0);
    if (seed == 0) {
        char counts[] = "GPU triangle pixels: red=0000 blue=0000";
        for (unsigned i = 0, r = red, b = blue; i < 4; ++i, r /= 10, b /= 10) {
            counts[28 - i] = (char)('0' + r % 10);
            counts[38 - i] = (char)('0' + b % 10);
        }
        line(counts);
        line("PASS: real GPU triangle draw; red center, blue background, all 1024 pixels classified and geometry "
             "checked");
    }
    if (seed == 4)
        return 0;
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyPipeline(device, pipeline, NULL);
    CHECK(vkQueueSubmit(queue, 1, &submit, VK_NULL_HANDLE) != VK_SUCCESS);
    vkDestroyPipelineLayout(device, layout, NULL);
    vkDestroyFramebuffer(device, frame, NULL);
    vkDestroyRenderPass(device, pass, NULL);
    vkDestroyImageView(device, view, NULL);
    return 0;
}
