#pragma once

#include <cstdint>

#include "i386/ops/builder_common.h"

namespace fiberish::i386::builder {

enum class Shift { Rol, Ror, Rcl, Rcr, Shl, Shr, Sar };

template <Shift operation>
inline constexpr bool Rotate = operation == Shift::Rol || operation == Shift::Ror;

template <class Select>
FORCE_INLINE decltype(auto) SelectShift(unsigned extension, const Select& select) {
    switch (extension) {
        case 0:
            return select.template operator()<Shift::Rol>();
        case 1:
            return select.template operator()<Shift::Ror>();
        case 2:
            return select.template operator()<Shift::Rcl>();
        case 3:
            return select.template operator()<Shift::Rcr>();
        case 4:
        case 6:
            return select.template operator()<Shift::Shl>();
        case 5:
            return select.template operator()<Shift::Shr>();
        case 7:
            return select.template operator()<Shift::Sar>();
    }
    __builtin_unreachable();
}

constexpr uint32_t ShiftMask(unsigned width) { return UINT32_MAX >> (32 - width); }

template <class Builder, class Value>
FORCE_INLINE auto MaskShiftCount(const Builder& b, Value count) {
    return b.And(count, b.U32(31));
}

// Values are zero-extended to i32 and the count is masked to five bits.
template <Shift operation, class Builder, class Value, class Count>
FORCE_INLINE auto BuildShiftResult(const Builder& b, unsigned width, Value value, Count count) {
    if constexpr (operation == Shift::Shl) {
        return b.Truncate(b.Shl(value, count), width);
    } else if constexpr (operation == Shift::Shr) {
        return b.Shr(value, count);
    } else if constexpr (operation == Shift::Sar) {
        return b.Truncate(b.Sar(b.SignExtend(value, width), count), width);
    } else {
        static_assert(Rotate<operation>);
        const auto amount = b.And(count, b.U32(width - 1));
        const auto complement = b.Sub(b.U32(width), amount);
        if constexpr (operation == Shift::Rol)
            return b.RotateLeft(value, amount, complement, width);
        else
            return b.RotateRight(value, amount, complement, width);
    }
}

template <Shift operation, class Builder, class Value, class Count, class Result>
FORCE_INLINE auto BuildShiftCarry(const Builder& b, unsigned width, Value value, Count count, Result result) {
    if constexpr (operation == Shift::Rol) {
        return b.And(result, b.U32(1));
    } else if constexpr (operation == Shift::Ror) {
        return b.Shr(result, b.U32(width - 1));
    } else if constexpr (operation == Shift::Shl) {
        const auto bit = b.And(b.Shr(value, b.Sub(b.U32(width), count)), b.U32(1));
        return b.Choose(b.LessEqual(count, b.U32(width)), bit, b.U32(0));
    } else {
        auto index = b.Sub(count, b.U32(1));
        if constexpr (operation == Shift::Sar)
            return b.And(b.Sar(b.SignExtend(value, width), index), b.U32(1));
        else
            return b.And(b.Shr(value, index), b.U32(1));
    }
}

// The result is used for count one. Other counts clear OF for shifts and
// preserve it for rotates, as implemented by each backend's flag storage.
template <Shift operation, class Builder, class Value, class Result, class Carry>
FORCE_INLINE auto BuildShiftOverflow(const Builder& b, unsigned width, Value value, Result result, Carry carry) {
    if constexpr (operation == Shift::Rol || operation == Shift::Shl) {
        return b.Xor(b.Shr(result, b.U32(width - 1)), carry);
    } else if constexpr (operation == Shift::Ror) {
        return b.And(b.Xor(b.Shr(result, b.U32(width - 1)), b.Shr(result, b.U32(width - 2))), b.U32(1));
    } else if constexpr (operation == Shift::Shr) {
        return b.Shr(value, b.U32(width - 1));
    } else {
        return b.U32(0);
    }
}

template <class Builder, class Value>
FORCE_INLINE auto BuildByteSwap(const Builder& b, Value value) {
    const auto mask = b.U32(0x00ff00ff);
    const auto low = b.Shl(b.And(value, mask), b.U32(8));
    const auto high = b.And(b.Shr(value, b.U32(8)), mask);
    return b.RotateLeft(b.Or(low, high), b.U32(16), b.U32(16), 32);
}

}  // namespace fiberish::i386::builder
