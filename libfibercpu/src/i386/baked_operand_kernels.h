#pragma once

#include "i386/dispatch.h"

namespace fiberish::baked_operand {

// Use the same kernel expressions as the offline block cache.
#define FIBERCPU_BLOCK_CACHE_OP(Id, Name, Exact, Requirements, Extensions)  \
    template <class Policy>                                                 \
    FORCE_INLINE LogicFlow Name(LogicFuncParams) {                          \
        [[maybe_unused]] constexpr auto metadata = Policy::metadata;        \
        [[maybe_unused]] constexpr const auto& operands = Policy::operands; \
        return Exact;                                                       \
    }
#include "block_cache_operations.inc"
#undef FIBERCPU_BLOCK_CACHE_OP

}  // namespace fiberish::baked_operand
