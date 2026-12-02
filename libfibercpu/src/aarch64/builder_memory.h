#pragma once

#include "aarch64/builder_common.h"

namespace fiberish::aarch64::detail {

constexpr bool HasBuilderMemory(Kind kind) {
    return kind == Kind::LoadStoreImmediate || kind == Kind::LoadStoreRegister || kind == Kind::LoadStorePair ||
           kind == Kind::LoadLiteral;
}

// The backend owns the transfer and its continuation: in particular, a probe
// miss must replay before any register or writeback side effects are visible.
template <Kind kind, class Builder>
FIBERCPU_FORCE_INLINE decltype(auto) BuildMemory(Builder& b) {
    static_assert(HasBuilderMemory(kind));
    return b.template memory<kind>();
}

}  // namespace fiberish::aarch64::detail
