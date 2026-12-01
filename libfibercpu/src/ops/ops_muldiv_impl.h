#pragma once

#include <type_traits>

#include "../dispatch.h"
#include "../exec_utils.h"
#include "../ops.h"
#include "builder_multiply_native.h"

namespace fiberish {

enum class ImulSource { Register, OperandWidthImmediate, SignedByteImmediate };

template <typename T, ImulSource Source, AddrModeSpec Form, FlagsSpec Flags>
FORCE_INLINE LogicFlow OpImul_T(LogicFuncParams) {
    using Signed = std::make_signed_t<T>;
    const uint8_t reg = (operand_modrm >> 3) & 7;
    const Signed lhs = [&]() FIBERCPU_BUILDER_INLINE -> Signed {
        if constexpr (Source == ImulSource::Register) return static_cast<Signed>(gpr.GetReg(state, reg));
        if constexpr (Source == ImulSource::SignedByteImmediate) return static_cast<int8_t>(imm);
        return static_cast<Signed>(imm);
    }();
    const auto rhs = ReadModRM<T, OpOnTLBMiss::Restart, 1, Form>(state, gpr, op, operand_modrm, utlb);
    if (!rhs) return LogicFlow::RestartMemoryOp;

    using namespace i386::builder;
    NativeMultiplyBuilder<T> builder{state, gpr, flags_cache, reg};
    BuildMultiply<true, ProductTarget::Register>(builder, static_cast<T>(lhs), *rhs, sizeof(T) * 8,
                                                 Flags != FlagsSpec::Dead);
    return LogicFlow::Continue;
}

template <ImulSource Source, OpsizeSpec Size = OpsizeSpec::Dynamic, AddrModeSpec Form = AddrModeSpec::Dynamic,
          FlagsSpec Flags = FlagsSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpImul_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Size>(op, operands)) return OpImul_T<uint16_t, Source, Form, Flags>(LogicPassParams);
    return OpImul_T<uint32_t, Source, Form, Flags>(LogicPassParams);
}

namespace op {

FORCE_INLINE LogicFlow OpImul_GvEv(LogicFuncParams) { return OpImul_Internal<ImulSource::Register>(LogicPassParams); }

FORCE_INLINE LogicFlow OpImul_GvEvIz(LogicFuncParams) {
    return OpImul_Internal<ImulSource::OperandWidthImmediate>(LogicPassParams);
}

FORCE_INLINE LogicFlow OpImul_GvEvIb(LogicFuncParams) {
    return OpImul_Internal<ImulSource::SignedByteImmediate>(LogicPassParams);
}

#define FIBERCPU_BIND_INTEGER_MULDIV
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_INTEGER_MULDIV

}  // namespace op
}  // namespace fiberish
