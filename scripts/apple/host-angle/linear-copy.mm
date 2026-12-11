// Trusted native Host GL ABI. This file is built into ANGLE's libGLESv2,
// never into a guest library. Use ANGLE's current draw surface and existing
// Metal queue without creating a second GL context or modifying GL state.
#import <Metal/Metal.h>

#include <unistd.h>

#include "common/apple/ObjCPtr.h"
#include "libANGLE/Config.h"
#include "libANGLE/Surface.h"
#include "libANGLE/Texture.h"
#include "libANGLE/renderer/metal/TextureMtl.h"
#include "libANGLE/renderer/metal/RenderTargetMtl.h"
#include "libANGLE/renderer/metal/ContextMtl.h"
#include "libANGLE/renderer/metal/DisplayMtl.h"
#include "libANGLE/renderer/metal/SurfaceMtl.h"
#include "libGLESv2/global_state.h"

namespace
{
struct Pipeline
{
    angle::ObjCPtr<id<MTLComputePipelineState>> state;
    angle::ObjCPtr<id<MTLDevice>> device;
};

struct Import
{
    angle::ObjCPtr<id<MTLBuffer>> buffer;
    std::shared_ptr<Pipeline> pipeline;
    bool uncertain = false;
    angle::ObjCPtr<id<MTLCommandBuffer>> pending = {};
};

// EGL window-system draw storage needs a bottom-first to top-first scanout
// conversion. An EGLImage texture, however, aliases native buffer rows:
// GL texture row zero already corresponds to native buffer row zero, so
// preserve that order for image publication (including TexSubImage2D).
// One GPU pass performs the selected conversion directly into imported pages.
static const char kSource[] = R"(
#include <metal_stdlib>
using namespace metal;
kernel void present_copy(texture2d<float, access::read> source [[texture(0)]],
                         device uint *target [[buffer(0)]],
                         constant uint &pitch [[buffer(1)]],
                         constant uint &layout [[buffer(2)]],
                         constant uint &flip [[buffer(3)]],
                         uint2 pos [[thread_position_in_grid]]) {
    uint width = source.get_width(), height = source.get_height();
    if (pos.x >= width || pos.y >= height) return;
    float4 rgba = source.read(uint2(pos.x, flip ? height - 1 - pos.y : pos.y));
    uint4 b = uint4(round(clamp(rgba, 0.0f, 1.0f) * 255.0f));
    uint order = layout == 2 ? (b.b << 16) | (b.g << 8) | b.r : (b.r << 16) | (b.g << 8) | b.b;
    target[pos.y * pitch + pos.x] = ((layout ? b.a : 255u) << 24) | order;
}
)";

std::mutex pipelineMutex;
std::shared_ptr<Pipeline> cachedPipeline;

std::shared_ptr<Pipeline> getPipeline(id<MTLDevice> device)
{
    std::lock_guard<std::mutex> lock(pipelineMutex);
    auto pipeline = cachedPipeline;
    if (pipeline && pipeline->device.get() == device)
        return pipeline;
    auto library = angle::adoptObjCPtr([device newLibraryWithSource:[NSString stringWithUTF8String:kSource] options:nil error:nullptr]);
    if (!library)
        return nullptr;
    auto fn = angle::adoptObjCPtr([library.get() newFunctionWithName:@"present_copy"]);
    if (!fn)
        return nullptr;
    auto state = angle::adoptObjCPtr([device newComputePipelineStateWithFunction:fn.get() error:nullptr]);
    if (!state)
        return nullptr;
    pipeline = std::make_shared<Pipeline>();
    pipeline->device = device;
    pipeline->state = std::move(state);
    cachedPipeline = pipeline;
    return pipeline;
}

gl::Context *currentMetal()
{
    auto *context = egl::GetCurrentThread()->getContext();
    if (!context || context->isContextLost() ||
        context->getDisplay()->getAttributeMap().get(EGL_PLATFORM_ANGLE_TYPE_ANGLE, 0) !=
            EGL_PLATFORM_ANGLE_TYPE_METAL_ANGLE)
        return nullptr;
    return context;
}
}  // namespace

#define PODISH_EXPORT extern "C" __attribute__((visibility("default")))

PODISH_EXPORT uint64_t podish_angle_linear_alignment(void *nativeDisplay)
{
    // Called only with the initialized, host-owned EGLDisplay.
    auto *display = static_cast<egl::Display *>(nativeDisplay);
    if (!display ||
        display->getAttributeMap().get(EGL_PLATFORM_ANGLE_TYPE_ANGLE, 0) !=
            EGL_PLATFORM_ANGLE_TYPE_METAL_ANGLE ||
        !rx::mtl::GetImpl(display)->getMetalDevice().hasUnifiedMemory)
        return 0;
    return static_cast<uint64_t>(getpagesize());
}

// The same compute pass can write alpha-preserving RGBA directly.
PODISH_EXPORT uint32_t podish_angle_linear_android_format(void *nativeDisplay, void *)
{
    return podish_angle_linear_alignment(nativeDisplay) ? 1 : 0;
}

PODISH_EXPORT void podish_angle_reset_linear_cache()
{
    std::lock_guard<std::mutex> lock(pipelineMutex);
    cachedPipeline.reset();
}

PODISH_EXPORT void *podish_angle_import_draw_linear(void *pointer, uint64_t size)
{
    @autoreleasepool
    {
        auto *context = currentMetal();
        if (!context || !pointer || !size || size > (32u << 20) ||
            (reinterpret_cast<uintptr_t>(pointer) % getpagesize()) || (size % getpagesize()))
            return nullptr;
        auto device = rx::mtl::GetImpl(context)->getDisplay()->getMetalDevice();
        // Shared coherent memory is an actual requirement, not a fallback.
        if (!device.hasUnifiedMemory)
            return nullptr;
        auto buffer = angle::adoptObjCPtr([device newBufferWithBytesNoCopy:pointer
                                                                  length:size
                                                                 options:MTLResourceStorageModeShared
                                                             deallocator:nil]);
        if (!buffer || buffer.get().contents != pointer)
            return nullptr;
        auto pipeline = getPipeline(device);
        if (!pipeline)
            return nullptr;
        return new Import{std::move(buffer), std::move(pipeline)};
    }
}

PODISH_EXPORT int podish_angle_destroy_draw_linear(void *opaque)
{
    auto *import = static_cast<Import *>(opaque);
    if (!import || import->uncertain)
        return -1;
    delete import;
    return 0;
}

static int submitTextureLinear(Import *import, gl::Context *context, const rx::mtl::TextureRef &source,
                             uint32_t width, uint32_t height, uint32_t pitch, uint32_t *format,
                             rx::SurfaceMtl *drawSurface = nullptr)
{
    @autoreleasepool
    {
        if (!import || import->uncertain || import->pending || !context || !format || !width || !height ||
            pitch % 4 || uint64_t(pitch) < uint64_t(width) * 4 ||
            uint64_t(pitch) * height > import->buffer.get().length)
            return -1;
        uint32_t requested = *format ? *format : 0x34325258;
        if (requested != 0x34325258 && requested != 0x34325241 && requested != 0x34324241)
            return -2;
        auto *metal = rx::mtl::GetImpl(context);
        auto *display = metal->getDisplay();
        if (import->pipeline->device.get() != display->getMetalDevice())
            return -1;
        if (!source && drawSurface)
        {
            // OffscreenSurfaceMtl allocates its default attachment lazily.
            // A legal first swap may precede any default-framebuffer draw
            // (e.g. while the app is rendering into a private FBO). Obtain
            // the actual attachment without changing the guest GL binding.
            rx::FramebufferAttachmentRenderTarget *target = nullptr;
            if (drawSurface->getAttachmentRenderTarget(context, GL_BACK, gl::ImageIndex::Make2D(0),
                                                       0, &target) != angle::Result::Continue ||
                !target || !source)
                return -1;
            // The newly allocated, untouched color contents are undefined
            // by EGL. Initialize them on the real ANGLE queue, rather than
            // publishing uninitialized GPU storage or claiming a fake frame.
            rx::mtl::RenderPassDesc pass;
            pass.rasterSampleCount = source->samples();
            pass.numColorAttachments = 1;
            static_cast<rx::RenderTargetMtl *>(target)->toRenderPassAttachmentDesc(&pass.colorAttachments[0]);
            pass.colorAttachments[0].loadAction = MTLLoadActionClear;
            pass.colorAttachments[0].clearColor = MTLClearColorMake(0, 0, 0, 0);
            auto *encoder = metal->getRenderPassCommandEncoder(pass);
            encoder->setStoreAction(MTLStoreActionStore);
        }
        if (!source || source->widthAt0() != width || source->heightAt0() != height ||
            source->samples() != 1)
            return -1;
        auto texture = source->get();
        if (texture.pixelFormat != MTLPixelFormatRGBA8Unorm &&
            texture.pixelFormat != MTLPixelFormatBGRA8Unorm)
            return -1;
        // End and commit ANGLE's current command buffer. Submit the compute
        // pass to the SAME Metal queue. Queue ordering preserves texture
        // accesses; the retained native command owns resources until retirement.
        metal->flushCommandBuffer(rx::mtl::NoWait);
        id<MTLCommandBuffer> command = [display->cmdQueue().get() commandBuffer];
        if (!command)
            return -1;
        id<MTLComputeCommandEncoder> encoder = [command computeCommandEncoder];
        if (!encoder)
            return -1;
        [encoder setComputePipelineState:import->pipeline->state.get()];
        [encoder setTexture:texture atIndex:0];
        [encoder setBuffer:import->buffer.get() offset:0 atIndex:0];
        uint32_t words = pitch / 4;
        [encoder setBytes:&words length:sizeof(words) atIndex:1];
        uint32_t layout = requested == 0x34324241 ? 2 : requested == 0x34325241 ? 1 : 0;
        [encoder setBytes:&layout length:sizeof(layout) atIndex:2];
        uint32_t flip = drawSurface ? 1 : 0;
        [encoder setBytes:&flip length:sizeof(flip) atIndex:3];
        [encoder dispatchThreads:MTLSizeMake(width, height, 1)
           threadsPerThreadgroup:MTLSizeMake(8, 8, 1)];
        [encoder endEncoding];
        import->uncertain = true;
        import->pending = command;
        [command commit];
        *format = requested;
        return 0;
    }
}

// Trusted import owner calls this off the display thread. No ANGLE
// context is accessed here; only the retained Metal command buffer.
PODISH_EXPORT int podish_angle_wait_linear(void *opaque)
{
    @autoreleasepool
    {
        auto *import = static_cast<Import *>(opaque);
        if (!import || !import->pending)
            return -1;
        auto command = import->pending.get();
        [command waitUntilCompleted];
        MTLCommandBufferStatus status = command.status;
        import->uncertain = status != MTLCommandBufferStatusCompleted &&
                            status != MTLCommandBufferStatusError;
        if (import->uncertain)
            return -1;
        import->pending = nil;
        return status == MTLCommandBufferStatusCompleted ? 0 : -2;
    }
}

// Poll ABI: 1=pending, 0=retired success, -2=retired failure,
// -1=unknown/invalid. A pending observation never changes import state.
PODISH_EXPORT int podish_angle_poll_linear(void *opaque)
{
    @autoreleasepool
    {
        auto *import = static_cast<Import *>(opaque);
        if (!import || !import->pending)
            return -1;
        auto status = import->pending.get().status;
        if (status != MTLCommandBufferStatusCompleted && status != MTLCommandBufferStatusError)
            return 1;
        import->uncertain = false;
        import->pending = nil;
        return status == MTLCommandBufferStatusCompleted ? 0 : -2;
    }
}

PODISH_EXPORT int podish_angle_submit_draw_linear(void *opaque, uint32_t width, uint32_t height,
                                                uint32_t pitch, uint32_t *format)
{
    auto *context = currentMetal();
    if (!context)
        return -1;
    auto *surface = context->getCurrentDrawSurface();
    if (!surface || surface->getType() != EGL_PBUFFER_BIT || surface->getConfig()->samples != 0)
        return -1;
    const auto size = surface->getSize();
    if (size.width <= 0 || size.height <= 0 || uint32_t(size.width) != width ||
        uint32_t(size.height) != height)
        return -1;
    auto *surfaceMtl = static_cast<rx::SurfaceMtl *>(surface->getImplementation());
    return submitTextureLinear(static_cast<Import *>(opaque), context, surfaceMtl->getColorTexture(),
                             width, height, pitch, format, surfaceMtl);
}

PODISH_EXPORT int podish_angle_copy_draw_linear(void *opaque, uint32_t width, uint32_t height,
                                                uint32_t pitch, uint32_t *format)
{
    int submitted = podish_angle_submit_draw_linear(opaque, width, height, pitch, format);
    if (submitted != 0)
        return submitted;
    return podish_angle_wait_linear(opaque);
}

// A fence for ordinary GL commands (no shared backing copy). The empty
// command buffer follows ANGLE's flushed commands on the same Metal queue.
PODISH_EXPORT void *podish_angle_submit_fence()
{
    @autoreleasepool
    {
        auto *context = currentMetal();
        if (!context)
            return nullptr;
        auto *metal = rx::mtl::GetImpl(context);
        metal->flushCommandBuffer(rx::mtl::NoWait);
        id<MTLCommandBuffer> command = [metal->getDisplay()->cmdQueue().get() commandBuffer];
        if (!command)
            return nullptr;
        auto *fence = new angle::ObjCPtr<id<MTLCommandBuffer>>(command);
        [command commit];
        return fence;
    }
}

PODISH_EXPORT int podish_angle_wait_fence(void *opaque)
{
    @autoreleasepool
    {
        auto *fence = static_cast<angle::ObjCPtr<id<MTLCommandBuffer>> *>(opaque);
        if (!fence)
            return -1;
        [fence->get() waitUntilCompleted];
        auto status = fence->get().status;
        if (status != MTLCommandBufferStatusCompleted && status != MTLCommandBufferStatusError)
            return -1;
        delete fence;
        return status == MTLCommandBufferStatusCompleted ? 0 : -2;
    }
}

// Retain the actual optimal texture storage, not a guest GLuint token.
PODISH_EXPORT int podish_angle_poll_fence(void *opaque)
{
    @autoreleasepool
    {
        auto *fence = static_cast<angle::ObjCPtr<id<MTLCommandBuffer>> *>(opaque);
        if (!fence)
            return -1;
        auto status = fence->get().status;
        if (status != MTLCommandBufferStatusCompleted && status != MTLCommandBufferStatusError)
            return 1;
        delete fence;
        return status == MTLCommandBufferStatusCompleted ? 0 : -2;
    }
}

// EGLImage siblings and pending FBO publication can outlive the source
// texture name. The native ref is independent of guest object names.
struct WriteSource
{
    rx::mtl::TextureRef texture;
};

PODISH_EXPORT void *podish_angle_capture_write_texture(uint32_t name, uint32_t width, uint32_t height)
{
    @autoreleasepool
    {
        auto *context = currentMetal();
        if (!context || !name)
            return nullptr;
        auto *texture = context->getTexture(gl::TextureID{name});
        if (!texture || texture->getType() != gl::TextureType::_2D)
            return nullptr;
        auto *impl = static_cast<rx::TextureMtl *>(texture->getImplementation());
        rx::FramebufferAttachmentRenderTarget *attachment = nullptr;
        if (impl->getAttachmentRenderTarget(context, GL_COLOR_ATTACHMENT0, gl::ImageIndex::Make2D(0),
                                             0, &attachment) != angle::Result::Continue || !attachment)
            return nullptr;
        auto source = static_cast<rx::RenderTargetMtl *>(attachment)->getTexture();
        if (!source || source->widthAt0() != width || source->heightAt0() != height || source->samples() != 1)
            return nullptr;
        return new WriteSource{std::move(source)};
    }
}

PODISH_EXPORT void *podish_angle_write_texture_client_buffer(void *opaque)
{
    auto *source = static_cast<WriteSource *>(opaque);
    return source ? (__bridge void *)source->texture->get() : nullptr;
}

PODISH_EXPORT void podish_angle_destroy_write_texture(void *opaque)
{
    delete static_cast<WriteSource *>(opaque);
}

PODISH_EXPORT int podish_angle_submit_write_linear(void *import, void *source, uint32_t width, uint32_t height,
                                                 uint32_t pitch, uint32_t *format)
{
    if (!source)
        return -1;
    return submitTextureLinear(static_cast<Import *>(import), currentMetal(),
                             static_cast<WriteSource *>(source)->texture, width, height, pitch, format);
}

PODISH_EXPORT int podish_angle_copy_write_linear(void *import, void *source, uint32_t width, uint32_t height,
                                                 uint32_t pitch, uint32_t *format)
{
    int submitted = podish_angle_submit_write_linear(import, source, width, height, pitch, format);
    if (submitted != 0)
        return submitted;
    return podish_angle_wait_linear(import);
}

// Read-only native import. Lifetime is independent from publication reads:
// the C# owner holds mapped pages until every image sibling and GPU access
// retires. Merely keeping this texture alive does not reserve a read epoch.
PODISH_EXPORT uint32_t podish_angle_linear_read_formats(void *nativeDisplay)
{
    if (!podish_angle_linear_alignment(nativeDisplay))
        return 0;
    auto device = rx::mtl::GetImpl(static_cast<egl::Display *>(nativeDisplay))->getMetalDevice();
    uint32_t formats = 0;
    auto rgba = [device minimumLinearTextureAlignmentForPixelFormat:MTLPixelFormatRGBA8Unorm];
    auto bgra = [device minimumLinearTextureAlignmentForPixelFormat:MTLPixelFormatBGRA8Unorm];
    if (rgba && 256 % rgba == 0) formats |= (1u << 1) | (1u << 2);
    if (bgra && 256 % bgra == 0) formats |= 1u << 5;
    return formats;
}

PODISH_EXPORT void *podish_angle_import_read_linear(void *nativeDisplay, void *pointer, uint64_t size,
                                                    uint32_t width, uint32_t height,
                                                    uint32_t pitch, uint32_t format)
{
    @autoreleasepool
    {
        if (!podish_angle_linear_alignment(nativeDisplay) || !pointer ||
            reinterpret_cast<uintptr_t>(pointer) % getpagesize() || !size || size % getpagesize() ||
            size > (32u << 20) || !width || !height || width > 4096 || height > 4096 ||
            uint64_t(width) * 4 > pitch || uint64_t(pitch) * height > size)
            return nullptr;
        MTLPixelFormat pixelFormat;
        switch (format)
        {
            case 0x34325241: pixelFormat = MTLPixelFormatBGRA8Unorm; break;
            case 0x34324241: case 0x34324258: pixelFormat = MTLPixelFormatRGBA8Unorm; break;
            default: return nullptr;
        }
        auto device = rx::mtl::GetImpl(static_cast<egl::Display *>(nativeDisplay))->getMetalDevice();
        if (pitch % [device minimumLinearTextureAlignmentForPixelFormat:pixelFormat])
            return nullptr;
        auto buffer = angle::adoptObjCPtr([device newBufferWithBytesNoCopy:pointer
                                                                  length:size
                                                                 options:MTLResourceStorageModeShared
                                                             deallocator:nil]);
        if (!buffer || buffer.get().contents != pointer)
            return nullptr;
        MTLTextureDescriptor *descriptor =
            [MTLTextureDescriptor texture2DDescriptorWithPixelFormat:pixelFormat width:width height:height mipmapped:NO];
        descriptor.storageMode = MTLStorageModeShared;
        descriptor.usage = MTLTextureUsageShaderRead;
        if (format == 0x34324258)
            descriptor.swizzle = MTLTextureSwizzleChannelsMake(MTLTextureSwizzleRed, MTLTextureSwizzleGreen,
                                                               MTLTextureSwizzleBlue, MTLTextureSwizzleOne);
        id<MTLTexture> texture = [buffer.get() newTextureWithDescriptor:descriptor offset:0 bytesPerRow:pitch];
        if (!texture)
            return nullptr;
        // newTexture owns its backing MTLBuffer. Transfer the +1 native
        // texture reference to the caller (released only after GPU retirement).
        return (__bridge void *)texture;
    }
}

PODISH_EXPORT void podish_angle_destroy_read_linear(void *texture)
{
    [(__bridge id<MTLTexture>)texture release];
}

// Actual queue retirement of an alias-sampling batch. A lost context or
// failed native wait cannot authorize release of the shared reader epoch.
PODISH_EXPORT int podish_angle_finish_read_linear()
{
    auto *context = currentMetal();
    if (!context)
        return -1;
    auto *metal = rx::mtl::GetImpl(context);
    return metal->finishCommandBuffer() == angle::Result::Continue && !context->isContextLost() ? 0 : -1;
}
