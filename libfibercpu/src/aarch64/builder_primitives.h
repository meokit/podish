#pragma once

#include <bit>
#include <cstdint>

namespace fiberish::aarch64::detail {

constexpr uint64_t BuilderUDiv(uint64_t a, uint64_t b) { return b ? a / b : 0; }

constexpr uint64_t BuilderSDiv(uint64_t a, uint64_t b) {
    if (!b) return 0;
    if (a == (uint64_t{1} << 63) && b == UINT64_MAX) return a;
    return uint64_t(std::bit_cast<int64_t>(a) / std::bit_cast<int64_t>(b));
}

constexpr uint64_t BuilderUMulHigh(uint64_t a, uint64_t b) {
#if defined(__SIZEOF_INT128__)
    return uint64_t((__uint128_t{a} * __uint128_t{b}) >> 64);
#else
    const auto products_low = uint64_t(uint32_t(a)) * uint32_t(b);
    const auto middle_left = (a >> 32) * uint32_t(b) + (products_low >> 32);
    const auto middle_right = uint64_t(uint32_t(a)) * (b >> 32) + uint32_t(middle_left);
    return (a >> 32) * (b >> 32) + (middle_left >> 32) + (middle_right >> 32);
#endif
}

constexpr uint64_t BuilderSMulHigh(uint64_t a, uint64_t b) {
#if defined(__SIZEOF_INT128__)
    const auto product = __int128_t(std::bit_cast<int64_t>(a)) * std::bit_cast<int64_t>(b);
    return uint64_t(__uint128_t(product) >> 64);
#else
    return BuilderUMulHigh(a, b) - ((a >> 63) ? b : 0) - ((b >> 63) ? a : 0);
#endif
}

}  // namespace fiberish::aarch64::detail
