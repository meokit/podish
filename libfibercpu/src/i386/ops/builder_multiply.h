#pragma once

#include "i386/ops/builder_common.h"

namespace fiberish::i386::builder {

enum class ProductTarget { Register, AccumulatorPair };

template <bool sign, ProductTarget target, class Builder, class Left, class Right>
FORCE_INLINE void BuildMultiply(Builder& b, Left lhs, Right rhs, unsigned width, bool update_flags) {
    const bool full_product = target == ProductTarget::AccumulatorPair || update_flags;
    const auto result = b.template MultiplyWide<sign>(lhs, rhs, width, full_product);
    const auto low = b.MultiplyLow(result);
    if constexpr (target == ProductTarget::AccumulatorPair) {
        if (width == 8) {
            b.WriteProductLow(16, low);  // AL × source writes AX.
        } else {
            b.WriteProductLow(width, low);
            b.WriteProductHigh(width, b.MultiplyHigh(result, width));
        }
    } else {
        b.WriteProductLow(width, low);
    }
    if (update_flags) b.template SetMultiplyOverflow<sign>(result, low, width);
}

enum class UnaryArithmetic { Complement, Negate };

template <UnaryArithmetic operation, class Builder, class Value>
FORCE_INLINE auto BuildUnaryArithmetic(Builder& b, Value value) {
    const auto result = b.template UnaryResult<operation>(value);
    const auto status = b.StoreUnaryResult(result);
    if constexpr (operation == UnaryArithmetic::Negate) {
        if (b.UnaryStoreSucceeded(status)) b.CommitNegateFlags(value, result);
    }
    return status;
}

}  // namespace fiberish::i386::builder
