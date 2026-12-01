#pragma once

#include "aarch64/block_operands.h"

namespace fiberish::aarch64::detail {

enum class OperationId : uint8_t {
    Unsupported,
    Nop,
#define ARM_INTEGER(Name) Name,
#define ARM_BRANCH(Name, Form) Name,
#define ARM_MEMORY(Name, FallbackWidth) Name,
#define ARM_EXTRA(Name) Name,
#include "aarch64/operation_catalog.def"
#undef ARM_EXTRA
#undef ARM_MEMORY
#undef ARM_BRANCH
#undef ARM_INTEGER
};

enum class BranchForm : uint8_t { None, Direct, Conditional, Indirect };
struct BoundOperation {
    OperationId id = OperationId::Unsupported;
    BranchForm branch = BranchForm::None;
    bool may_exit = false;
    bool refetch = false;
};

inline BoundOperation BindRegisterOperation(const DecodedInstruction& op);
inline BoundOperation BindSystemOperation(const DecodedInstruction& op);

}  // namespace fiberish::aarch64::detail

#include "aarch64/operation_registers.h"
#include "aarch64/operation_system.h"

namespace fiberish::aarch64::detail {

inline BoundOperation BindOperation(const DecodedInstruction& op) {
    if (op.word == NopWord) return {OperationId::Nop};
    switch (op.kind) {
#define ARM_INTEGER(Name) \
    case Kind::Name:      \
        return {OperationId::Name};
#define ARM_BRANCH(Name, Form) \
    case Kind::Name:           \
        return {OperationId::Name, BranchForm::Form};
#define ARM_MEMORY(Name, FallbackWidth) \
    case Kind::Name:                    \
        return {OperationId::Name, BranchForm::None, true};
#define ARM_EXTRA(Name)
#include "aarch64/operation_catalog.def"
#undef ARM_EXTRA
#undef ARM_MEMORY
#undef ARM_BRANCH
#undef ARM_INTEGER
        case Kind::ScalarFloat:
        case Kind::Vector:
            return BindRegisterOperation(op);
        case Kind::System:
        case Kind::LoadStoreAtomic:
        case Kind::LoadStoreExclusive:
            return BindSystemOperation(op);
        default:
            return {};
    }
}

}  // namespace fiberish::aarch64::detail
