#pragma once

#include "aarch64/builder_common.h"

namespace fiberish::aarch64::detail {

constexpr bool HasBuilderControl(Kind kind) { return kind >= Kind::BranchImmediate && kind <= Kind::TestBranch; }

// NZCV occupies the architectural high four bits. Conditions 14 and 15 are
// both unconditional, matching ConditionHolds and the existing decoder.
template <class Builder>
FIBERCPU_FORCE_INLINE auto BuildCondition(Builder& b, decltype(b.constant(0)) flags,
                                          decltype(b.constant(0)) condition) {
    if constexpr (requires { b.test_condition(flags, condition); }) {
        return b.test_condition(flags, condition);
    } else {
        const auto c = [&](uint64_t n) { return b.constant(n); };
        const auto bit = [&](unsigned n) { return b.bit_and(b.lsr(flags, c(n)), c(1)); };
        const auto n = bit(31), z = bit(30), carry = bit(29), v = bit(28);
        const auto group = b.lsr(condition, c(1));
        auto holds = b.select(b.eq(group, c(6)), b.bit_and(b.eq(n, v), b.bit_xor(z, c(1))), c(1));
        holds = b.select(b.eq(group, c(5)), b.eq(n, v), holds);
        holds = b.select(b.eq(group, c(4)), b.bit_and(carry, b.bit_xor(z, c(1))), holds);
        holds = b.select(b.eq(group, c(3)), v, holds);
        holds = b.select(b.eq(group, c(2)), n, holds);
        holds = b.select(b.eq(group, c(1)), carry, holds);
        holds = b.select(b.eq(group, c(0)), z, holds);
        return b.select(b.eq(group, c(7)), c(1), b.bit_xor(holds, b.bit_and(condition, c(1))));
    }
}

template <Kind kind, class Builder>
FIBERCPU_FORCE_INLINE decltype(auto) BuildControl(Builder& b) {
    static_assert(HasBuilderControl(kind));
    if constexpr (requires { b.template native_control<kind>(); }) {
        return b.template native_control<kind>();
    } else {
        const auto c = [&](uint64_t n) { return b.constant(n); };
        const auto operand = [&](BuilderOperand field) { return b.operand(field); };
        const auto zero = c(0);
        if constexpr (kind == Kind::BranchImmediate || kind == Kind::BranchRegister) {
            // Read the indirect target before writing X30, including BLR X30.
            const auto target = [&] {
                if constexpr (kind == Kind::BranchImmediate)
                    return b.bound_target();
                else
                    return b.read_gpr(operand(BuilderOperand::Rn), zero);
            }();
            const auto link = b.ne(operand(BuilderOperand::Operation), zero);
            if constexpr (requires { b.write_link(link); }) {
                b.write_link(link);
            } else {
                const auto old_lr = b.read_gpr(c(30), zero);
                b.write_gpr(c(30), zero, b.select(link, b.add(b.pc(), c(4)), old_lr));
            }
            b.branch(c(1), target);
        } else if constexpr (kind == Kind::BranchCondition) {
            b.branch(BuildCondition(b, b.read_nzcv(), operand(BuilderOperand::Shift)), b.bound_target());
        } else {
            auto value = b.read_gpr(operand(BuilderOperand::Rd), zero);
            if constexpr (kind == Kind::CompareBranch) {
                value = b.select(b.eq(operand(BuilderOperand::Width), c(32)), b.bit_and(value, c(0xffffffff)), value);
                const auto nonzero = b.ne(value, zero);
                b.branch(b.eq(nonzero, operand(BuilderOperand::Operation)), b.bound_target());
            } else {
                const auto bit = b.bit_and(b.lsr(value, operand(BuilderOperand::Shift)), c(1));
                b.branch(b.eq(bit, operand(BuilderOperand::Operation)), b.bound_target());
            }
        }
    }
}

}  // namespace fiberish::aarch64::detail
