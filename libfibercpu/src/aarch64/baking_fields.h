#pragma once

#include "aarch64/aarch64.h"

namespace fiberish::aarch64 {

constexpr bool IsBakedTransfer(Kind kind) {
    switch (kind) {
#define A64_BAKED_TRANSFER(kind) case Kind::kind:
#include "aarch64/baking_fields.def"
#undef A64_BAKED_TRANSFER
        return true;
        default:
            return false;
    }
}

// Clear only the scalar immediate fields carried by the runtime operand slots.
constexpr uint32_t PartialImmediateMask(const DecodedInstruction& op) {
#define A64_BAKED_PARTIAL(encoding, kind_name, selector, value, immediate) \
    if (op.kind == Kind::kind_name && (op.word & selector) == value) return immediate;
#include "aarch64/baking_fields.def"
#undef A64_BAKED_PARTIAL
    return 0;
}

namespace detail {

constexpr uint32_t BakedPcRelativeMask(Kind kind) {
    switch (kind) {
#define A64_BAKED_PC_RELATIVE(kind, immediate) \
    case Kind::kind:                           \
        return immediate;
#include "aarch64/baking_fields.def"
#undef A64_BAKED_PC_RELATIVE
        default:
            return 0;
    }
}

}  // namespace detail
}  // namespace fiberish::aarch64
