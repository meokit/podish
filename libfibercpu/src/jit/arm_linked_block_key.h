#pragma once

#include <array>
#include <cstdint>
#include <string_view>

#ifdef __EMSCRIPTEN__
// The Emscripten NEON shim includes C++ headers. Keep it out of xxHash's
// extern "C" block. Recipes fit in XXH3's short and midsize paths.
#define XXH_HAS_INCLUDE(header) 0
#endif
#define XXH_INLINE_ALL
#include <xxhash.h>
#undef XXH_INLINE_ALL
#ifdef __EMSCRIPTEN__
#undef XXH_HAS_INCLUDE
#endif

namespace fiberish::aarch64::detail::block_recipe {

using LinkedBlockKey = std::array<uint64_t, 3>;

constexpr uint64_t LinkedBlockTag(uint32_t word, unsigned count) { return (uint64_t{word} << 8) | count; }

inline LinkedBlockKey MakeLinkedBlockKey(uint64_t tag, std::string_view recipe) {
    const auto digest = XXH3_128bits(recipe.data(), recipe.size());
    return {tag, digest.high64, digest.low64};
}

}  // namespace fiberish::aarch64::detail::block_recipe
