// Internal browser transport helper. Resolve the bounds from ANGLE's actual
// bound element buffer, including its native index-range cache/readback.
#include "libANGLE/Buffer.h"
#include "libANGLE/Context.h"
#include "libANGLE/VertexArray.h"
#include "libGLESv2/global_state.h"

extern "C" int podish_angle_webgpu_index_range(GLenum type, uint32_t offset, int count, uint32_t* maximum) {
    gl::Context* context = gl::GetValidGlobalContext();
    if (!context || !maximum || count <= 0)
        return -1;
    gl::DrawElementsType packed;
    uint32_t size;
    switch (type) {
    case GL_UNSIGNED_BYTE:
        packed = gl::DrawElementsType::UnsignedByte;
        size = 1;
        break;
    case GL_UNSIGNED_SHORT:
        packed = gl::DrawElementsType::UnsignedShort;
        size = 2;
        break;
    case GL_UNSIGNED_INT:
        packed = gl::DrawElementsType::UnsignedInt;
        size = 4;
        break;
    default:
        return -1;
    }
    auto* buffer = context->getState().getVertexArray()->getElementArrayBuffer();
    if (!buffer || buffer->isMapped() || buffer->getSize() < 0 || offset % size ||
        uint64_t(offset) + uint64_t(count) * size > uint64_t(buffer->getSize()))
        return -1;
    gl::IndexRange range;
    if (buffer->getIndexRange(context, packed, offset, count, context->getState().isPrimitiveRestartEnabled(),
                              &range) != angle::Result::Continue)
        return -1;
    // ES2 draws have no primitive restart, so a positive count is nonempty.
    if (range.isEmpty())
        return -1;
    *maximum = range.end();
    return 0;
}
