#pragma once

#include "aarch64/builder_control.h"

namespace fiberish::aarch64::detail {

constexpr bool HasBuilderInteger(Kind kind) {
    switch (kind) {
        case Kind::Address:
        case Kind::AddSubImmediate:
        case Kind::AddSubShifted:
        case Kind::AddSubExtended:
        case Kind::AddSubCarry:
        case Kind::LogicalImmediate:
        case Kind::LogicalShifted:
        case Kind::MoveWide:
        case Kind::Bitfield:
        case Kind::Extract:
        case Kind::ConditionalCompare:
        case Kind::ConditionalSelect:
        case Kind::Multiply:
        case Kind::DataOneSource:
        case Kind::DataTwoSource:
            return true;
        default:
            return false;
    }
}

template <class Builder>
FIBERCPU_FORCE_INLINE void BuildAddress(Builder& b) {
    b.write_gpr(b.operand(BuilderOperand::Rd), b.constant(0), b.bound_target());
}

template <bool UseCarry, bool DeadFlags, class Builder, class Value>
FIBERCPU_FORCE_INLINE auto BuildArithmetic(Builder& b, Value left, Value right, Value width, Value subtract,
                                           Value set_flags) {
    if constexpr (requires { b.template add_sub<UseCarry, !DeadFlags>(left, right, width, subtract, set_flags); }) {
        return b.template add_sub<UseCarry, !DeadFlags>(left, right, width, subtract, set_flags);
    } else {
        const auto c = [&](uint64_t value) { return b.constant(value); };
        const auto zero = c(0), one = c(1);
        const auto mask = b.select(b.eq(width, c(32)), c(0xffffffff), c(UINT64_MAX));
        const auto masked = [&](auto value) { return b.bit_and(value, mask); };
        const auto bit = [&](auto value, uint64_t shift) { return b.bit_and(b.lsr(value, c(shift)), one); };
        const auto adjusted = b.select(subtract, b.bit_xor(right, mask), right);
        const auto carry_in = [&] {
            if constexpr (UseCarry)
                return bit(b.read_nzcv(), 29);
            else
                return subtract;
        }();
        const auto result = [&] {
            if constexpr (UseCarry)
                return masked(b.add(b.add(left, adjusted), carry_in));
            else
                return masked(b.select(subtract, b.sub(left, right), b.add(left, right)));
        }();
        if constexpr (!DeadFlags) {
            const auto carry = [&] {
                if constexpr (UseCarry)
                    return b.bit_or(b.ult(result, left), b.bit_and(carry_in, b.eq(result, left)));
                else
                    return b.select(subtract, b.ule(right, left), b.ult(result, left));
            }();
            const auto sign = b.sub(width, one);
            const auto ov =
                b.bit_and(b.lsr(b.bit_and(b.bit_xor(left, result), b.bit_xor(adjusted, result)), sign), one);
            auto flags = b.bit_or(b.shl(b.lsr(result, sign), c(31)), b.shl(b.eq(result, zero), c(30)));
            flags = b.bit_or(flags, b.bit_or(b.shl(carry, c(29)), b.shl(ov, c(28))));
            b.write_nzcv(b.select(set_flags, flags, b.read_nzcv()));
        }
        return result;
    }
}

// Emitters build both values. The native interpreter can defer register reads
// and flag-setting instructions until it knows which value is needed.
template <class Builder, class Value, class Yes, class No>
FIBERCPU_FORCE_INLINE auto BuildSelectLazy(Builder& b, Value condition, const Yes& yes, const No& no) {
    if constexpr (requires { b.select_lazy(condition, yes, no); }) {
        return b.select_lazy(condition, yes, no);
    } else {
        const auto yes_value = yes();
        const auto no_value = no();
        return b.select(condition, yes_value, no_value);
    }
}

template <Kind kind, bool DeadFlags, class Builder>
    requires(!DeadFlags && requires(Builder& b) { b.template native_integer<kind>(); })
FIBERCPU_FORCE_INLINE decltype(auto) BuildInteger(Builder& b) {
    return b.template native_integer<kind>();
}

template <Kind kind, bool DeadFlags, class Builder>
FIBERCPU_FORCE_INLINE void BuildInteger(Builder& b) {
    using O = BuilderOperand;
    const auto c = [&](uint64_t x) { return b.constant(x); };
    const auto op = [&](O x) { return b.operand(x); };
    const auto width = op(O::Width), operation = op(O::Operation), mode = op(O::Mode), shift = op(O::Shift);
    const auto rd = op(O::Rd), rn = op(O::Rn), rm = op(O::Rm);
    const auto zero = c(0), one = c(1), all = c(~uint64_t{0});
    const auto is32 = b.eq(width, c(32));
    const auto mask = b.select(is32, c(0xffffffff), all);
    const auto masked = [&](auto v) { return b.bit_and(v, mask); };
    const auto bit = [&](auto v, uint64_t n) { return b.bit_and(b.lsr(v, c(n)), one); };
    const auto read = [&](auto reg, bool sp = false) { return masked(b.read_gpr(reg, c(sp))); };
    const auto write = [&](auto reg, auto v, auto sp) { b.write_gpr(reg, sp, masked(v)); };
    const auto sign_extend = [&](auto v, auto bits) {
        const auto amount = b.sub(c(64), bits);
        return b.asr(b.shl(v, amount), amount);
    };
    const auto shift_value = [&](auto v, auto m, auto n) {
        if constexpr (requires { b.shift(v, m, n, width); }) {
            return b.shift(v, m, n, width);
        } else {
            const auto left = masked(b.shl(v, n));
            const auto right = b.lsr(v, n);
            const auto arithmetic = masked(b.asr(sign_extend(v, width), n));
            const auto rotated = masked(b.bit_or(right, b.shl(v, b.sub(width, n))));
            const auto rot = b.select(b.eq(n, zero), v, rotated);
            return b.select(b.eq(m, zero), left,
                            b.select(b.eq(m, one), right, b.select(b.eq(m, c(2)), arithmetic, rot)));
        }
    };
    if constexpr (kind == Kind::Address) {
        BuildAddress(b);
    } else if constexpr (kind == Kind::AddSubImmediate || kind == Kind::AddSubShifted || kind == Kind::AddSubExtended ||
                         kind == Kind::AddSubCarry) {
        constexpr bool sp = kind == Kind::AddSubImmediate || kind == Kind::AddSubExtended;
        const auto left = read(rn, sp);
        auto right = op(O::Immediate);
        if constexpr (kind != Kind::AddSubImmediate) {
            right = read(rm);
            if constexpr (kind == Kind::AddSubShifted) right = shift_value(right, mode, shift);
            if constexpr (kind == Kind::AddSubExtended) {
                if constexpr (requires { b.extend(right, mode, shift, width); }) {
                    right = b.extend(right, mode, shift, width);
                } else {
                    const auto bits = b.shl(c(8), b.bit_and(mode, c(3)));
                    const auto amount = b.sub(c(64), bits);
                    const auto u = b.lsr(b.shl(right, amount), amount);
                    right = masked(b.shl(b.select(bit(mode, 2), sign_extend(right, bits), u), shift));
                }
            }
        }
        const auto subtract = bit(operation, 1), flags = bit(operation, 0);
        const auto result =
            BuildArithmetic<kind == Kind::AddSubCarry, DeadFlags>(b, left, right, width, subtract, flags);
        write(rd, result, sp ? b.bit_xor(flags, one) : zero);
    } else if constexpr (kind == Kind::LogicalImmediate || kind == Kind::LogicalShifted) {
        const auto left = read(rn);
        auto right = op(O::Immediate);
        if constexpr (kind == Kind::LogicalShifted) {
            right = shift_value(read(rm), mode, shift);
            right = b.select(bit(operation, 2), b.bit_xor(right, mask), right);
        }
        const auto logical = b.bit_and(operation, c(3));
        const auto result = [&] {
            if constexpr (requires { b.template logical<!DeadFlags>(left, right, logical, width); }) {
                return b.template logical<!DeadFlags>(left, right, logical, width);
            } else {
                const auto anded = b.bit_and(left, right);
                const auto value = b.select(b.eq(logical, one), b.bit_or(left, right),
                                            b.select(b.eq(logical, c(2)), b.bit_xor(left, right), anded));
                if constexpr (!DeadFlags) {
                    const auto sign = b.sub(width, one);
                    const auto flags = b.bit_or(b.shl(b.lsr(value, sign), c(31)), b.shl(b.eq(value, zero), c(30)));
                    b.write_nzcv(b.select(b.eq(logical, c(3)), flags, b.read_nzcv()));
                }
                return value;
            }
        }();
        write(rd, result, kind == Kind::LogicalImmediate ? b.ne(logical, c(3)) : zero);
    } else if constexpr (kind == Kind::MoveWide) {
        auto value = op(O::Immediate);
        value = b.select(b.eq(operation, zero), b.bit_not(value), value);
        const auto keep = b.bit_and(read(rd), b.bit_not(b.shl(c(0xffff), shift)));
        value = b.select(b.eq(operation, c(3)), b.bit_or(value, keep), value);
        write(rd, value, zero);
    } else if constexpr (kind == Kind::Bitfield) {
        const auto source = read(rn), imask = op(O::Immediate), tmask = op(O::Mask);
        if constexpr (requires { b.bitfield_shifts(source, rd, imask); }) {
            write(rd, b.bitfield_shifts(source, rd, imask), zero);
        } else {
            const auto rotated = shift_value(source, c(3), shift);
            const auto bottom = b.bit_and(rotated, imask);
            auto result = b.bit_and(bottom, tmask);
            result = b.select(b.bit_and(b.eq(operation, zero), b.bit_and(b.lsr(source, rm), one)),
                              b.bit_or(result, b.bit_not(tmask)), result);
            const auto merged = [&] {
                const auto dest = read(rd);
                return b.bit_or(b.bit_and(dest, b.bit_not(tmask)),
                                b.bit_and(b.bit_or(b.bit_and(dest, b.bit_not(imask)), bottom), tmask));
            };
            write(rd, BuildSelectLazy(b, b.eq(operation, one), merged, [&] { return result; }), zero);
        }
    } else if constexpr (kind == Kind::Extract) {
        const auto low = read(rm);
        if constexpr (requires { b.rotate_extract(low, shift); }) {
            write(rd, b.rotate_extract(low, shift), zero);
        } else {
            const auto combined = [&] { return b.bit_or(b.lsr(low, shift), b.shl(read(rn), b.sub(width, shift))); };
            write(rd, BuildSelectLazy(b, b.ne(shift, zero), combined, [&] { return low; }), zero);
        }
    } else if constexpr (kind == Kind::ConditionalSelect) {
        const auto otherwise = [&] {
            const auto no = read(rm);
            const auto inverted = b.select(bit(operation, 1), b.bit_not(no), no);
            return b.add(inverted, bit(operation, 0));
        };
        const auto take = BuildCondition(b, b.read_nzcv(), shift);
        const auto result = BuildSelectLazy(b, take, [&] { return read(rn); }, otherwise);
        write(rd, result, zero);
    } else if constexpr (kind == Kind::ConditionalCompare) {
        if constexpr (!DeadFlags) {
            const auto take = BuildCondition(b, b.read_nzcv(), shift);
            const auto compare = [&] {
                const auto right = BuildSelectLazy(b, mode, [&] { return rm; }, [&] { return read(rm); });
                BuildArithmetic<false, DeadFlags>(b, read(rn), right, width, b.ne(operation, zero), one);
                return b.read_nzcv();
            };
            b.write_nzcv(BuildSelectLazy(b, take, compare, [&] { return b.shl(op(O::Immediate), c(28)); }));
        }
    } else if constexpr (kind == Kind::DataOneSource) {
        const auto source = read(rn);
        if constexpr (requires { b.data_one_source(source, operation, width); }) {
            write(rd, b.data_one_source(source, operation, width), zero);
        } else {
            const auto swap = [&](auto value, uint64_t m, unsigned n) {
                return b.bit_or(b.shl(b.bit_and(value, c(m)), c(n)), b.bit_and(b.lsr(value, c(n)), c(m)));
            };
            auto reverse = swap(source, 0x5555555555555555ULL, 1);
            reverse = swap(reverse, 0x3333333333333333ULL, 2);
            reverse = swap(reverse, 0x0f0f0f0f0f0f0f0fULL, 4);
            const auto rev16 = swap(source, 0x00ff00ff00ff00ffULL, 8);
            const auto rev32 = swap(rev16, 0x0000ffff0000ffffULL, 16);
            const auto rev64 = swap(rev32, 0x00000000ffffffffULL, 32);
            reverse = swap(swap(swap(reverse, 0x00ff00ff00ff00ffULL, 8), 0x0000ffff0000ffffULL, 16),
                           0x00000000ffffffffULL, 32);
            reverse = b.select(is32, b.lsr(reverse, c(32)), reverse);
            const auto clz = b.sub(b.clz(source), b.select(is32, c(32), zero));
            const auto signed_source =
                b.select(b.bit_and(b.lsr(source, b.sub(width, one)), one), b.bit_xor(source, mask), source);
            const auto cls = b.sub(b.sub(b.clz(signed_source), b.select(is32, c(32), zero)), one);
            auto value = b.select(b.eq(operation, c(4)), clz, cls);
            value = b.select(b.eq(operation, c(3)), rev64, value);
            value = b.select(b.eq(operation, c(2)), rev32, value);
            value = b.select(b.eq(operation, one), rev16, value);
            value = b.select(b.eq(operation, zero), reverse, value);
            write(rd, value, zero);
        }
    } else if constexpr (kind == Kind::DataTwoSource) {
        const auto left = read(rn), right = read(rm);
        if constexpr (requires { b.data_two_source(left, right, operation, width); }) {
            // Keep the native operation in this scope so the interpreter's
            // constant width and opcode survive inlining (including on Wasm).
            // CRC instructions always write a 32-bit result, even for CRC32X.
            const auto result = b.data_two_source(left, right, operation, width);
            b.write_gpr(rd, zero, b.bit_and(result, b.select(b.ule(c(16), operation), c(0xffffffff), mask)));
        } else {
            const auto udiv = b.udiv(left, right);
            const auto sdiv = b.sdiv(sign_extend(left, width), sign_extend(right, width));
            const auto variable_shift = shift_value(left, b.sub(operation, c(8)), b.bit_and(right, b.sub(width, one)));
            auto crc = b.bit_and(left, c(0xffffffff));
            auto data = right;
            const auto polynomial = b.select(bit(operation, 2), c(0x82f63b78), c(0xedb88320));
            const auto size = b.shl(c(8), b.bit_and(operation, c(3)));
            for (unsigned i = 0; i < 64; ++i) {
                const auto reduce = b.bit_and(b.bit_xor(crc, data), one);
                const auto next = b.bit_xor(b.lsr(crc, one), b.select(reduce, polynomial, zero));
                crc = b.select(b.ult(c(i), size), next, crc);
                data = b.lsr(data, one);
            }
            const auto other =
                b.select(b.bit_and(b.ule(c(8), operation), b.ule(operation, c(11))), variable_shift, crc);
            const auto result = b.select(b.eq(operation, c(2)), udiv, b.select(b.eq(operation, c(3)), sdiv, other));
            b.write_gpr(rd, zero, b.bit_and(result, b.select(b.ule(c(16), operation), c(0xffffffff), mask)));
        }
    } else if constexpr (kind == Kind::Multiply) {
        const auto left = read(rn), right = read(rm);
        if constexpr (requires { b.multiply(left, right, operation, mode, width); }) {
            write(rd, b.multiply(left, right, operation, mode, width), zero);
        } else {
            const auto sl = sign_extend(left, c(32)), sr = sign_extend(right, c(32));
            auto product = b.mul(left, right);
            product = b.select(b.eq(operation, one), b.mul(sl, sr), product);
            product = b.select(b.eq(operation, c(5)),
                               b.mul(b.bit_and(left, c(0xffffffff)), b.bit_and(right, c(0xffffffff))), product);
            product = b.select(b.eq(operation, c(2)), b.smulh(left, right), product);
            product = b.select(b.eq(operation, c(6)), b.umulh(left, right), product);
            const auto accum = read(op(O::Ra));
            const auto sum = b.select(mode, b.sub(accum, product), b.add(accum, product));
            write(rd, b.select(b.bit_or(b.eq(operation, c(2)), b.eq(operation, c(6))), product, sum), zero);
        }
    }
}

}  // namespace fiberish::aarch64::detail
