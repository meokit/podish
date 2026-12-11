// Browser-only host transport entry. The source is an opaque call-scoped
// descriptor, never a pointer or a replacement for GLES validation.
#include "common/entry_points_enum_autogen.h"
#include "libANGLE/Buffer.h"
#include "libANGLE/Context.h"
#include "libANGLE/Context.inl.h"
#include "libANGLE/Display.h"
#include "libANGLE/Texture.h"
#include "libANGLE/entry_points_utils.h"
#include "libANGLE/renderer/BufferImpl.h"
#include "libANGLE/renderer/TextureImpl.h"
#include "libANGLE/renderer/wgpu/wgpu_utils.h"
#include "libANGLE/validationES2.h"
#include "libANGLE/validationES3.h"
#include "libGLESv2/global_state.h"

// 0: untouched, use the ordinary payload route. 1: GLES command completed,
// including a normal validation/GL error; never repeat the command.
extern "C" int podish_angle_webgpu_upload_2d(int isSubImage, GLenum target, GLint level, GLint internalformat,
                                             GLint xoffset, GLint yoffset, GLsizei width, GLsizei height, GLint border,
                                             GLenum format, GLenum type, uint32_t token, uint32_t length) {
#if defined(ANGLE_CAPTURE_ENABLED) && ANGLE_CAPTURE_ENABLED
    // The normal capture path needs the actual CPU bytes.
    return 0;
#else
    constexpr uint64_t kMaxBytes = 64 * 1024 * 1024;
    if ((isSubImage != 0 && isSubImage != 1) || !token || target != GL_TEXTURE_2D || format != GL_RGBA ||
        type != GL_UNSIGNED_BYTE || width <= 0 || height <= 0 || length < 4096 || length > kMaxBytes ||
        (!isSubImage && internalformat != GL_RGBA && internalformat != GL_RGBA8))
        return 0;
    const uint64_t rowBytes = static_cast<uint64_t>(width) * 4;
    const uint64_t byteSize = rowBytes * static_cast<uint64_t>(height);
    constexpr uint64_t alignment = rx::webgpu::kTextureRowSizeAlignment;
    const uint64_t pitch = ((rowBytes + alignment - 1) / alignment) * alignment;
    if (byteSize != length || pitch * static_cast<uint64_t>(height) > kMaxBytes)
        return 0;

    gl::Context* context = gl::GetValidGlobalContext();
    if (!context)
        return 0;
    ASSERT(!egl::Display::GetCurrentThreadUnlockedTailCall()->any());
    {
        SCOPED_SHARE_CONTEXT_LOCK(context);
        // Never change context/unpack/binding state to make a call eligible.
        if (context->getClientVersion() < gl::ES_2_0 || context->skipValidation() ||
            context->getState().getTargetBuffer(gl::BufferBinding::PixelUnpack) != nullptr)
            return 0;
        const auto& unpack = context->getState().getUnpackState();
        if (unpack.rowLength || unpack.skipRows || unpack.skipPixels || unpack.imageHeight || unpack.skipImages ||
            unpack.alignment <= 0 || rowBytes % unpack.alignment)
            return 0;
        constexpr auto packedTarget = gl::TextureTarget::_2D;
        const gl::Texture* texture = context->getTextureByTarget(packedTarget);
        if (!texture || !texture->getImplementation()->supportsExternalUpload())
            return 0;
        if (isSubImage) {
            // Inspect only in-range existing levels and keep other formats on
            // the original path. Normal GLES validation below checks offsets.
            if (level < 0 || level >= gl::IMPLEMENTATION_MAX_TEXTURE_LEVELS)
                return 0;
            const auto* info = texture->getFormat(packedTarget, level).info;
            if (!info || info->sizedInternalFormat != GL_RGBA8)
                return 0;
        }

        const auto entry = isSubImage ? angle::EntryPoint::GLTexSubImage2D : angle::EntryPoint::GLTexImage2D;
        // Run the normal ES2/ES3 validation, with explicit external data
        // presence and the checked full byte count. No synthetic CPU pointer.
        if (gl::ValidateExternalTexUpload2D(context, entry, packedTarget, level, isSubImage ? GL_NONE : internalformat,
                                            isSubImage != 0, xoffset, yoffset, width, height, border, format, type,
                                            length)) {
            const gl::ExternalUploadSource source{token, length};
            context->texExternalUpload2D(packedTarget, level, internalformat, isSubImage != 0, xoffset, yoffset, width,
                                         height, format, type, source);
        }
    }
    egl::Display::GetCurrentThreadUnlockedTailCall()->run(nullptr);
    return 1;
#endif
}

// Private host buffer source. 0: untouched fallback; 1: handled (including
// ordinary GL validation failure); 2: handled UnmapBuffer with GL_TRUE.
// The mapping pointer, when present, is only an identity check against the
// current native Buffer object. The data source is always an opaque token.
extern "C" int podish_angle_webgpu_upload_buffer(int operation, GLenum target, GLintptr offset, GLenum usage,
                                                 uint32_t token, uint32_t length, uint32_t mappingPointer,
                                                 uint32_t mappingLength) {
#if defined(ANGLE_CAPTURE_ENABLED) && ANGLE_CAPTURE_ENABLED
    return 0;
#else
    constexpr uint32_t kMaxBytes = 16 * 1024 * 1024;
    if (operation < 0 || operation > 3 || !token || length < 256 * 1024 || length > kMaxBytes || length % 4 ||
        offset < 0 ||
        (target != GL_ARRAY_BUFFER && target != GL_ELEMENT_ARRAY_BUFFER && target != GL_UNIFORM_BUFFER &&
         target != GL_PIXEL_UNPACK_BUFFER))
        return 0;
    gl::Context* context = gl::GetValidGlobalContext();
    if (!context)
        return 0;
    ASSERT(!egl::Display::GetCurrentThreadUnlockedTailCall()->any());
    int result = 1;
    {
        SCOPED_SHARE_CONTEXT_LOCK(context);
        if (context->getClientVersion() < gl::ES_2_0 || context->skipValidation())
            return 0;
        const auto packed = gl::PackParam<gl::BufferBinding>(target);
        if (!context->isValidBufferBinding(packed))
            return 0;
        gl::Buffer* buffer = context->getState().getTargetBuffer(packed);
        if (!buffer || !buffer->getImplementation()->supportsExternalBufferUpload())
            return 0;
        auto* impl = buffer->getImplementation();
        const gl::ExternalUploadSource source{token, length};

        if (operation <= 1) {
            // Mapped reallocations and persistent mappings retain their
            // ordinary native/managed teardown path.
            if (mappingPointer || mappingLength || buffer->isMapped() || (operation == 0 && offset != 0) ||
                (operation == 1 && !impl->canExternalBufferWrite(context, offset, length)))
                return 0;
            const auto packedUsage = gl::PackParam<gl::BufferUsage>(usage);
            // Both pinned validators ignore the CPU data pointer; the explicit
            // descriptor supplies data presence to the real Buffer state path.
            bool valid = operation == 0 ? gl::ValidateBufferData(context, angle::EntryPoint::GLBufferData, packed,
                                                                 length, nullptr, packedUsage)
                                        : gl::ValidateBufferSubData(context, angle::EntryPoint::GLBufferSubData, packed,
                                                                    offset, length, nullptr);
            if (valid)
                context->bufferExternalUpload(packed, operation == 1, offset, length, packedUsage, source);
        } else {
            if (context->getClientVersion() < gl::ES_3_0 || !buffer->isMapped() || !mappingPointer || !mappingLength ||
                reinterpret_cast<uintptr_t>(buffer->getMapPointer()) != mappingPointer ||
                buffer->getMapLength() != mappingLength || buffer->getMapOffset() < 0 ||
                static_cast<uint64_t>(buffer->getMapOffset()) + static_cast<uint64_t>(offset) > SIZE_MAX ||
                static_cast<uint64_t>(offset) > mappingLength || length > mappingLength - offset)
                return 0;
            const auto access = buffer->getAccessFlags();
            if (operation == 2) {
                if (offset != 0 || length != mappingLength ||
                    (access & (GL_MAP_WRITE_BIT | GL_MAP_FLUSH_EXPLICIT_BIT)) != GL_MAP_WRITE_BIT ||
                    !impl->canExternalBufferWrite(context, buffer->getMapOffset(), length))
                    return 0;
                if (gl::ValidateUnmapBuffer(context, angle::EntryPoint::GLUnmapBuffer, packed))
                    result = context->unmapExternalBuffer(packed, source) == GL_TRUE ? 2 : 1;
            } else {
                if ((access & (GL_MAP_WRITE_BIT | GL_MAP_FLUSH_EXPLICIT_BIT)) !=
                        (GL_MAP_WRITE_BIT | GL_MAP_FLUSH_EXPLICIT_BIT) ||
                    !impl->canExternalBufferWrite(context, buffer->getMapOffset() + offset, length))
                    return 0;
                if (gl::ValidateFlushMappedBufferRange(context, angle::EntryPoint::GLFlushMappedBufferRange, packed,
                                                       offset, length))
                    context->flushExternalBufferRange(packed, offset, length, source);
            }
        }
    }
    egl::Display::GetCurrentThreadUnlockedTailCall()->run(nullptr);
    return result;
#endif
}
