#pragma once

#include "../exec_utils.h"
#include "builder_multiply.h"

namespace fiberish::i386::builder {

template <class T>
struct NativeMultiplyBuilder {
    EmuState* state;
    GprCache& gpr;
    uint64_t& flags;
    uint8_t destination;

    template <bool sign>
    static FORCE_INLINE auto MultiplyWide(T lhs, T rhs, unsigned, bool) {
        using Operand = std::conditional_t<sign, std::make_signed_t<T>, T>;
        using SignedWide = std::conditional_t<sizeof(T) == 4, int64_t, int32_t>;
        using Wide = std::conditional_t<sign, SignedWide, std::make_unsigned_t<SignedWide>>;
        return static_cast<Wide>(static_cast<Operand>(lhs)) * static_cast<Wide>(static_cast<Operand>(rhs));
    }

    static FORCE_INLINE uint32_t MultiplyLow(auto result) { return static_cast<uint32_t>(result); }
    static FORCE_INLINE uint32_t MultiplyHigh(auto result, unsigned) {
        using Unsigned = std::make_unsigned_t<decltype(result)>;
        return static_cast<uint32_t>(static_cast<Unsigned>(result) >> (sizeof(T) * 8));
    }

    FORCE_INLINE void WriteProductLow(unsigned, uint32_t value) {
        if constexpr (sizeof(T) == 1)
            WriteRegGeneric<uint16_t>(state, gpr, destination, static_cast<uint16_t>(value));
        else
            WriteRegGeneric<T>(state, gpr, destination, static_cast<T>(value));
    }

    FORCE_INLINE void WriteProductHigh(unsigned, uint32_t value) {
        WriteRegGeneric<T>(state, gpr, EDX, static_cast<T>(value));
    }

    template <bool sign>
    FORCE_INLINE void SetMultiplyOverflow(auto result, uint32_t low, unsigned width) {
        const bool overflow = [&]() FIBERCPU_BUILDER_INLINE {
            if constexpr (sign)
                return result != static_cast<std::make_signed_t<T>>(static_cast<T>(low));
            else
                return MultiplyHigh(result, width) != 0;
        }();
        if (overflow)
            SetFlagBits(flags, CF_MASK | OF_MASK);
        else
            ClearFlagBits(flags, CF_MASK | OF_MASK);
    }
};

}  // namespace fiberish::i386::builder
