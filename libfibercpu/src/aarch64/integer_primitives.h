#pragma once

#include <bit>

#include "aarch64/builder_primitives.h"
#include "aarch64/decoder.h"

namespace fiberish::aarch64::detail {

constexpr uint32_t Negative = 1u << 31;
constexpr uint32_t Zero = 1u << 30;
constexpr uint32_t Carry = 1u << 29;
constexpr uint32_t Overflow = 1u << 28;
constexpr uint32_t FlagMask = Negative | Zero | Carry | Overflow;

constexpr int64_t Signed(uint64_t value, unsigned width) {
    return std::bit_cast<int64_t>(SignExtend(value & Ones(width), width));
}

constexpr uint64_t Shift(uint64_t value, unsigned mode, unsigned amount, unsigned width) {
    switch (mode) {
        case 0:
            return (value << amount) & Ones(width);
        case 1:
            return value >> amount;
        case 2:
            return uint64_t(Signed(value, width) >> amount) & Ones(width);
        default:
            return RotateRight(value, amount, width);
    }
}

constexpr uint64_t Extend(uint64_t value, unsigned option, unsigned shift, unsigned width) {
    const auto size = 8u << (option & 3);
    value &= Ones(size);
    if (option & 4) value = SignExtend(value, size);
    return (value << shift) & Ones(width);
}

inline uint32_t NZ(uint64_t result, unsigned width) {
    return (result >> (width - 1) ? Negative : 0) | (result == 0 ? Zero : 0);
}

template <bool write_nzcv = true>
FIBERCPU_FORCE_INLINE uint64_t AddWithCarry(uint32_t& nzcv, uint64_t left, uint64_t right, unsigned width, bool carry,
                                            bool set_flags) {
    const auto result = (left + right + carry) & Ones(width);
    if constexpr (write_nzcv) {
        if (set_flags) {
            const auto sign = uint64_t{1} << (width - 1);
            const bool carry_out = result < left || (carry && result == left);
            const bool signed_overflow = ((left ^ result) & (right ^ result) & sign) != 0;
            nzcv = NZ(result, width) | (carry_out ? Carry : 0) | (signed_overflow ? Overflow : 0);
        }
    }
    return result;
}

#if defined(__aarch64__) && (defined(__GNUC__) || defined(__clang__)) && !defined(_MSC_VER)
// W writes zero-extend the machine result. Arithmetic consumes all inputs
// before writing its result, and MRS produces the separate flags output.
#define A64_NATIVE_FLAGS(instruction, width, right_constraint)       \
    asm(instruction " %" width "[result], %" width "[left], %" width \
                    "[right]\n\t"                                    \
                    "mrs %x[flags], nzcv"                            \
        : [result] "=r"(result), [flags] "=r"(flags)                 \
        : [left] "r"(left), [right] right_constraint(right)          \
        : "cc")

#define A64_NATIVE_CARRY_FLAGS(instruction, width)                                             \
    asm("msr nzcv, %x[flags]\n\t" instruction " %" width "[result], %" width "[left], %" width \
        "[right]\n\t"                                                                          \
        "mrs %x[flags], nzcv"                                                                  \
        : [result] "=r"(result), [flags] "+r"(flags)                                           \
        : [left] "r"(left), [right] "r"(right)                                                 \
        : "cc")

template <class Word, bool use_carry>
FIBERCPU_FORCE_INLINE Word NativeAddSubFlags(uint32_t& nzcv, Word left, Word right, bool subtract) {
    constexpr bool narrow = sizeof(Word) == sizeof(uint32_t);
    Word result;
    uint32_t flags;
    if constexpr (use_carry) {
        // MSR reads only bits 31:28. The high half of the input is immaterial.
        flags = nzcv;
        if (subtract) {
            if constexpr (narrow)
                A64_NATIVE_CARRY_FLAGS("sbcs", "w");
            else
                A64_NATIVE_CARRY_FLAGS("sbcs", "x");
        } else {
            if constexpr (narrow)
                A64_NATIVE_CARRY_FLAGS("adcs", "w");
            else
                A64_NATIVE_CARRY_FLAGS("adcs", "x");
        }
    } else if (subtract) {
        if constexpr (narrow)
            A64_NATIVE_FLAGS("subs", "w", "rI");
        else
            A64_NATIVE_FLAGS("subs", "x", "rI");
    } else {
        if constexpr (narrow)
            A64_NATIVE_FLAGS("adds", "w", "rI");
        else
            A64_NATIVE_FLAGS("adds", "x", "rI");
    }
    nzcv = flags;
    return result;
}

template <class Word>
FIBERCPU_FORCE_INLINE Word NativeAndFlags(uint32_t& nzcv, Word left, Word right) {
    Word result;
    uint32_t flags;
    if constexpr (sizeof(Word) == sizeof(uint32_t))
        A64_NATIVE_FLAGS("ands", "w", "r");
    else
        A64_NATIVE_FLAGS("ands", "x", "r");
    nzcv = flags;
    return result;
}

#undef A64_NATIVE_FLAGS
#undef A64_NATIVE_CARRY_FLAGS
#endif

template <bool use_carry, bool write_nzcv = true>
FIBERCPU_FORCE_INLINE uint64_t AddSub(uint32_t& nzcv, uint64_t left, uint64_t right, unsigned width, bool subtract,
                                      bool set_flags) {
#if defined(__aarch64__) && (defined(__GNUC__) || defined(__clang__)) && !defined(_MSC_VER)
    if constexpr (write_nzcv) {
        if (set_flags)
            return width == 32 ? NativeAddSubFlags<uint32_t, use_carry>(nzcv, left, right, subtract)
                               : NativeAddSubFlags<uint64_t, use_carry>(nzcv, left, right, subtract);
    }
#endif
    if (subtract) right ^= Ones(width);
    const bool carry = use_carry ? (nzcv & Carry) != 0 : subtract;
    return AddWithCarry<write_nzcv>(nzcv, left, right, width, carry, set_flags);
}

template <bool write_nzcv>
FIBERCPU_FORCE_INLINE uint64_t AndWithFlags(uint32_t& nzcv, uint64_t left, uint64_t right, unsigned width) {
    if constexpr (write_nzcv) {
#if defined(__aarch64__) && (defined(__GNUC__) || defined(__clang__)) && !defined(_MSC_VER)
        return width == 32 ? NativeAndFlags<uint32_t>(nzcv, left, right) : NativeAndFlags<uint64_t>(nzcv, left, right);
#else
        nzcv = NZ(left & right, width);
#endif
    }
    return left & right;
}

constexpr bool ConditionHolds(uint32_t flags, unsigned condition) {
    const bool negative = flags & Negative;
    const bool zero = flags & Zero;
    const bool carry = flags & Carry;
    const bool overflow = flags & Overflow;
    bool holds;
    switch (condition >> 1) {
        case 0:
            holds = zero;
            break;
        case 1:
            holds = carry;
            break;
        case 2:
            holds = negative;
            break;
        case 3:
            holds = overflow;
            break;
        case 4:
            holds = carry && !zero;
            break;
        case 5:
            holds = negative == overflow;
            break;
        case 6:
            holds = negative == overflow && !zero;
            break;
        default:
            return true;
    }
    return holds != bool(condition & 1);
}

FIBERCPU_FORCE_INLINE bool TestCondition(uint32_t flags, unsigned condition) {
    return ConditionHolds(flags, condition);
}

inline uint64_t ReverseBits(uint64_t value, unsigned width) {
    value = ((value & 0x5555555555555555ULL) << 1) | ((value >> 1) & 0x5555555555555555ULL);
    value = ((value & 0x3333333333333333ULL) << 2) | ((value >> 2) & 0x3333333333333333ULL);
    value = ((value & 0x0f0f0f0f0f0f0f0fULL) << 4) | ((value >> 4) & 0x0f0f0f0f0f0f0f0fULL);
    return width == 32 ? std::byteswap(uint32_t(value)) : std::byteswap(value);
}

inline uint64_t DataOneSource(uint64_t value, unsigned operation, unsigned width) {
    switch (operation) {
        case 0:
            return ReverseBits(value, width);
        case 1:
            return ((value & 0x00ff00ff00ff00ffULL) << 8) | ((value >> 8) & 0x00ff00ff00ff00ffULL);
        case 2:
            return uint64_t(std::byteswap(uint32_t(value))) | (uint64_t(std::byteswap(uint32_t(value >> 32))) << 32);
        case 3:
            return std::byteswap(value);
        case 4:
            return width == 32 ? std::countl_zero(uint32_t(value)) : std::countl_zero(value);
        default:
            if (value >> (width - 1)) value ^= Ones(width);
            return (width == 32 ? std::countl_zero(uint32_t(value)) : std::countl_zero(value)) - 1;
    }
}

FIBERCPU_FORCE_INLINE uint32_t Crc32(uint32_t accum, uint64_t value, unsigned operation) {
    const auto polynomial = (operation & 4) ? 0x82f63b78u : 0xedb88320u;
    const unsigned size = 8u << (operation & 3);
    for (unsigned bit = 0; bit < size; ++bit) {
        const bool reduce = (accum ^ value) & 1;
        accum = (accum >> 1) ^ (reduce ? polynomial : 0);
        value >>= 1;
    }
    return accum;
}

FIBERCPU_FORCE_INLINE uint64_t DataTwoSource(uint64_t left, uint64_t right, unsigned operation, unsigned width) {
    switch (operation) {
        case 2:
            return BuilderUDiv(left, right);
        case 3:
            return BuilderSDiv(SignExtend(left, width), SignExtend(right, width));
        case 8:
        case 9:
        case 10:
        case 11:
            return Shift(left, operation - 8, right & (width - 1), width);
        default:
            return Crc32(uint32_t(left), right, operation);
    }
}

constexpr StepResult Branch(uint64_t address) { return {Stop::Branch, Access::Execute, 0, address}; }

}  // namespace fiberish::aarch64::detail
