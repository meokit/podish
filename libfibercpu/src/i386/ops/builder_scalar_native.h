#pragma once

#include <bit>
#include <cstdint>

#include "i386/ops/builder_shift.h"

namespace fiberish::i386::builder {

struct NativeScalarBuilder {
    static constexpr uint32_t U32(uint32_t value) { return value; }
    static constexpr uint32_t And(uint32_t a, uint32_t b) { return a & b; }
    static constexpr uint32_t Or(uint32_t a, uint32_t b) { return a | b; }
    static constexpr uint32_t Xor(uint32_t a, uint32_t b) { return a ^ b; }
    static constexpr uint32_t Sub(uint32_t a, uint32_t b) { return a - b; }
    static constexpr uint32_t Shl(uint32_t value, uint32_t count) { return value << (count & 31); }
    static constexpr uint32_t Shr(uint32_t value, uint32_t count) { return value >> (count & 31); }
    static constexpr uint32_t Sar(uint32_t value, uint32_t count) {
        return static_cast<uint32_t>(std::bit_cast<int32_t>(value) >> (count & 31));
    }
    static constexpr uint32_t Truncate(uint32_t value, unsigned width) { return value & ShiftMask(width); }
    static constexpr uint32_t SignExtend(uint32_t value, unsigned width) {
        const auto sign = uint32_t{1} << (width - 1);
        return (value ^ sign) - sign;
    }
    static constexpr bool LessEqual(uint32_t left, uint32_t right) { return left <= right; }
    static constexpr uint32_t Choose(bool condition, uint32_t yes, uint32_t no) { return condition ? yes : no; }
    static constexpr uint32_t RotateLeft(uint32_t value, uint32_t count, uint32_t complement, unsigned width) {
        if (width == 32) return std::rotl(value, static_cast<int>(count));
        return Truncate(Shl(value, count) | Shr(value, complement), width);
    }
    static constexpr uint32_t RotateRight(uint32_t value, uint32_t count, uint32_t complement, unsigned width) {
        if (width == 32) return std::rotr(value, static_cast<int>(count));
        return Truncate(Shr(value, count) | Shl(value, complement), width);
    }
};

}  // namespace fiberish::i386::builder
