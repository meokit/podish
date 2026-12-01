#pragma once
// Comparison & Test
// Auto-generated specialization refactoring

#include <simde/x86/sse.h>

#include "i386/dispatch.h"
#include "i386/exec_utils.h"
#include "i386/ops.h"
#include "i386/ops/builder_alu_native.h"
#include "i386/ops/builder_data_native.h"
#include "state.h"

namespace fiberish {

// ============================================================================
// Specializations for OpCmp_EvGv (39: CMP r/m16/32, r16/32)
// ============================================================================

template <typename T, AddrModeSpec Form>
FORCE_INLINE MemResult<T> ReadCompareRm(EmuState* state, GprCache& gpr, DecodedOp* op, uint8_t operand_modrm,
                                        mem::MicroTLB* utlb) {
    if constexpr (Form == AddrModeSpec::ModReg) return ReadRegGeneric<T>(state, gpr, operand_modrm & 7);
    return ReadModRM<T, OpOnTLBMiss::Restart, 1, Form>(state, gpr, op, operand_modrm, utlb);
}

template <OpsizeSpec Size = OpsizeSpec::Dynamic, AddrModeSpec Form = AddrModeSpec::Dynamic,
          class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpCmp_EvGv_Internal(LogicFuncParams, const Operands& operands = {}) {
    using namespace i386::builder;
    if (OperandIs16<Size>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Compare, AluOperand::Rm, AluOperand::Register, true, Form>(
            LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Compare, AluOperand::Rm, AluOperand::Register, true, Form>(
        LogicPassParams);
}

// ============================================================================
// Specializations for OpCmp_GvEv (3B: CMP r16/32, r/m16/32)
// ============================================================================

template <OpsizeSpec Size = OpsizeSpec::Dynamic, AddrModeSpec Form = AddrModeSpec::Dynamic,
          class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpCmp_GvEv_Internal(LogicFuncParams, const Operands& operands = {}) {
    using namespace i386::builder;
    if (OperandIs16<Size>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Compare, AluOperand::Register, AluOperand::Rm, true, Form>(
            LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Compare, AluOperand::Register, AluOperand::Rm, true, Form>(
        LogicPassParams);
}

// ============================================================================
// Specializations for OpTest_EvGv (85: TEST r/m16/32, r16/32)
// ============================================================================

template <typename T, AddrModeSpec Form>
FORCE_INLINE MemResult<T> ReadTestModRM(LogicFuncParams) {
    const auto dest = ReadCompareRm<T, Form>(state, gpr, op, operand_modrm, utlb);
    if (!dest) return dest;
    const T src = ReadRegGeneric<T>(state, gpr, (operand_modrm >> 3) & 7);
    return static_cast<T>(*dest & src);
}

template <typename T, AddrModeSpec Form>
FORCE_INLINE LogicFlow OpTest_EvGvWidth(LogicFuncParams) {
    using namespace i386::builder;
    return RunNativeAlu<T, AluOperation::Test, AluOperand::Rm, AluOperand::Register, true, Form>(LogicPassParams);
}

template <OpsizeSpec Size = OpsizeSpec::Dynamic, AddrModeSpec Form = AddrModeSpec::Dynamic,
          class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpTest_EvGv_Internal(LogicFuncParams, const Operands& operands = {}) {
    // 85: TEST r/m16/32, r16/32
    if (OperandIs16<Size>(op, operands)) return OpTest_EvGvWidth<uint16_t, Form>(LogicPassParams);
    return OpTest_EvGvWidth<uint32_t, Form>(LogicPassParams);
}

template <class Policy>
using FusedOperandWidth = std::conditional_t<(Policy::prefixes & prefix::OPSIZE) != 0, uint16_t, uint32_t>;

template <class Policy, typename T>
FORCE_INLINE LogicFlow OpTestModRMDeferred(LogicFuncParams, LogicalResultFlags<T>& flags) {
    constexpr auto form = Policy::modrm >= 0xc0 ? AddrModeSpec::ModReg : AddrModeSpec::Memory;
    const auto result = ReadTestModRM<T, form>(LogicPassParams);
    if (!result) return LogicFlow::RestartMemoryOp;
    flags.result = *result;
    return LogicFlow::Continue;
}

template <typename T>
FORCE_INLINE LogicFlow OpTestAccumulatorDeferred(LogicFuncParams, LogicalResultFlags<T>& flags) {
    flags.result = static_cast<T>(ReadRegGeneric<T>(state, gpr, EAX) & T(imm));
    return LogicFlow::Continue;
}

template <class Policy, bool RmIsDestination, typename T>
FORCE_INLINE LogicFlow OpCompareModRMDeferred(LogicFuncParams, SubtractionResultFlags<T>& flags) {
    constexpr auto form = Policy::modrm >= 0xc0 ? AddrModeSpec::ModReg : AddrModeSpec::Memory;
    const auto rm = ReadCompareRm<T, form>(state, gpr, op, operand_modrm, utlb);
    if (!rm) return LogicFlow::RestartMemoryOp;
    const T reg = ReadRegGeneric<T>(state, gpr, (operand_modrm >> 3) & 7);
    if constexpr (RmIsDestination)
        flags = {*rm, reg};
    else
        flags = {reg, *rm};
    return LogicFlow::Continue;
}

template <class Policy, bool SignExtend, typename T>
FORCE_INLINE LogicFlow OpCompareImmediateDeferred(LogicFuncParams, SubtractionResultFlags<T>& flags) {
    static_assert(((Policy::modrm >> 3) & 7) == 7);
    constexpr auto form = Policy::modrm >= 0xc0 ? AddrModeSpec::ModReg : AddrModeSpec::Memory;
    const auto dest = ReadCompareRm<T, form>(state, gpr, op, operand_modrm, utlb);
    if (!dest) return LogicFlow::RestartMemoryOp;
    if constexpr (SignExtend)
        flags = {*dest, static_cast<T>(static_cast<int8_t>(imm))};
    else
        flags = {*dest, static_cast<T>(imm)};
    return LogicFlow::Continue;
}

template <typename T>
FORCE_INLINE LogicFlow OpCompareAccumulatorDeferred(LogicFuncParams, SubtractionResultFlags<T>& flags) {
    flags = {ReadRegGeneric<T>(state, gpr, EAX), static_cast<T>(imm)};
    return LogicFlow::Continue;
}

// ============================================================================
// Specializations for OpCmpxchg (0F B0/B1: CMPXCHG r/m, r)
// ============================================================================

template <typename T, AddrModeSpec Form, FlagsSpec Flags>
FORCE_INLINE LogicFlow OpCmpxchg_T(LogicFuncParams) {
    const ModRMRmwOperand<Form> operand(state, gpr, op, operand_modrm);
    const auto destination = operand.template Read<T, OpOnTLBMiss::Restart>(state, gpr, op, utlb);
    if (!destination) return LogicFlow::RestartMemoryOp;
    const T accumulator = ReadRegGeneric<T>(state, gpr, EAX);
    const T source = ReadRegGeneric<T>(state, gpr, (operand_modrm >> 3) & 7);
    const bool equal = accumulator == *destination;

    // The unequal case must still perform a write cycle. A failed write may
    // fault or invalidate the block, so publish flags and the accumulator last.
    if (!operand.template Write<T, OpOnTLBMiss::BlockingRestartable>(state, gpr, op, equal ? source : *destination,
                                                                     utlb))
        return LogicFlow::ExitOnCurrentEIP;
    AluSub<T, Flags != FlagsSpec::Dead>(state, flags_cache, accumulator, *destination);
    if (!equal) WriteRegGeneric<T>(state, gpr, EAX, *destination);
    return LogicFlow::Continue;
}

template <bool IsByte, OpsizeSpec Size = OpsizeSpec::Dynamic, AddrModeSpec Form = AddrModeSpec::Dynamic,
          FlagsSpec Flags = FlagsSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpCmpxchg_Internal(LogicFuncParams, const Operands& operands = {}) {
    if constexpr (IsByte) {
        return OpCmpxchg_T<uint8_t, Form, Flags>(LogicPassParams);
    } else {
        if (OperandIs16<Size>(op, operands)) return OpCmpxchg_T<uint16_t, Form, Flags>(LogicPassParams);
        return OpCmpxchg_T<uint32_t, Form, Flags>(LogicPassParams);
    }
}

template <uint8_t Cond, AddrModeSpec Form = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow OpSetcc_Internal(LogicFuncParams) {
    namespace b = i386::builder;
    b::NativeDataBuilder<Form> builder{state, gpr, op, utlb};
    return b::BuildSetCondition(builder, CheckCondition(flags_cache, Cond), {operand_modrm});
}

enum class ByteCompareDestination { Rm, Register };

template <ByteCompareDestination Destination, AddrModeSpec Form = AddrModeSpec::Dynamic,
          FlagsSpec Flags = FlagsSpec::Dynamic>
FORCE_INLINE LogicFlow OpCmp_Byte_Internal(LogicFuncParams) {
    using namespace i386::builder;
    if constexpr (Destination == ByteCompareDestination::Rm)
        return RunNativeAlu<uint8_t, AluOperation::Compare, AluOperand::Rm, AluOperand::Register,
                            Flags != FlagsSpec::Dead, Form>(LogicPassParams);
    return RunNativeAlu<uint8_t, AluOperation::Compare, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                        Form>(LogicPassParams);
}

namespace op {

using fiberish::OpCmp_EvGv_Internal;
using fiberish::OpCmp_GvEv_Internal;
using fiberish::OpTest_EvGv_Internal;

template <uint8_t FixedReg>
FORCE_INLINE LogicFlow OpCmp_EvGv_32_ModReg_SameReg_Internal(LogicFuncParams) {
    uint32_t value = gpr.GetReg(state, FixedReg);
    AluCmp<uint32_t>(state, flags_cache, value, value);
    return LogicFlow::Continue;
}

template <uint8_t FixedReg>
FORCE_INLINE LogicFlow OpTest_EvGv_32_ModReg_SameReg_Internal(LogicFuncParams) {
    uint32_t value = gpr.GetReg(state, FixedReg);
    AluAnd<uint32_t>(state, flags_cache, value, value);
    return LogicFlow::Continue;
}

#define FIBERCPU_BIND_OPS_COMPARE_IMPL_0
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_OPS_COMPARE_IMPL_0

// ============================================================================
// Non-size-specific functions (unchanged)
// ============================================================================

FORCE_INLINE LogicFlow OpCmp_EbGb(LogicFuncParams) {
    return OpCmp_Byte_Internal<ByteCompareDestination::Rm>(LogicPassParams);
}

FORCE_INLINE LogicFlow OpCmp_GbEb(LogicFuncParams) {
    return OpCmp_Byte_Internal<ByteCompareDestination::Register>(LogicPassParams);
}

#define FIBERCPU_BIND_OPS_COMPARE_IMPL_1
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_OPS_COMPARE_IMPL_1

#define FIBERCPU_BIND_INTEGER_COMPARE
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_INTEGER_COMPARE

}  // namespace op

}  // namespace fiberish
