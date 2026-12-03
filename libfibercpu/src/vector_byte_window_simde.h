#pragma once

#include <simde/arm/neon/add.h>
#include <simde/arm/neon/combine.h>
#include <simde/arm/neon/dup_n.h>
#include <simde/arm/neon/get_low.h>
#include <simde/arm/neon/qtbl.h>
#include <array>
#include <bit>
#include <cstdint>

#include "compiler.h"

namespace fiberish {

// Extract a window from the concatenated low bytes of both inputs. The
// caller validates offset < 2 * bytes. Bytes beyond the input and inactive
// result bytes are zero.
template <unsigned bytes, class Vector>
FIBERCPU_FORCE_INLINE Vector SimdeVectorByteWindow(Vector first, Vector second, unsigned offset) {
    static_assert((bytes == 8 || bytes == 16) && sizeof(Vector) == 16);
    constexpr std::array<uint8_t, 16> positions{0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15};
    const auto left = std::bit_cast<simde_uint8x16_t>(first);
    const auto right = std::bit_cast<simde_uint8x16_t>(second);
    const auto indices = simde_vaddq_u8(std::bit_cast<simde_uint8x16_t>(positions), simde_vdupq_n_u8(uint8_t(offset)));
    if constexpr (bytes == 16) {
        const simde_uint8x16x2_t input{{left, right}};
        return std::bit_cast<Vector>(simde_vqtbl2q_u8(input, indices));
    } else {
        const auto input = simde_vcombine_u8(simde_vget_low_u8(left), simde_vget_low_u8(right));
        const auto result = simde_vqtbl1_u8(input, simde_vget_low_u8(indices));
        return std::bit_cast<Vector>(simde_vcombine_u8(result, simde_vdup_n_u8(0)));
    }
}

}  // namespace fiberish
