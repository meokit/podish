#pragma once
// Arithmetic & Logic
// Auto-generated from ops.cpp refactoring

#include <simde/x86/sse.h>

#include "i386/dispatch.h"
#include "i386/exec_utils.h"
#include "i386/ops.h"
#include "i386/ops/builder_alu_native.h"
#include "state.h"

namespace fiberish {

using i386::builder::AluOperand;
using i386::builder::AluOperation;
using i386::builder::RunNativeAlu;

template <FlagsSpec Flags = FlagsSpec::Dynamic, AddrModeSpec AddrMode = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow OpAdd_EbGb_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Add, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          AddrModeSpec AddrMode = AddrModeSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpAdd_EvGv_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Add, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                            AddrMode>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Add, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, AddrModeSpec AddrMode = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow OpAdd_GbEb_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Add, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          AddrModeSpec AddrMode = AddrModeSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpAdd_GvEv_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Add, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                            AddrMode>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Add, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, AddrModeSpec AddrMode = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow OpAdc_EbGb_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Adc, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          AddrModeSpec AddrMode = AddrModeSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpAdc_EvGv_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Adc, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                            AddrMode>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Adc, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, AddrModeSpec AddrMode = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow OpAdc_GbEb_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Adc, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          AddrModeSpec AddrMode = AddrModeSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpAdc_GvEv_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Adc, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                            AddrMode>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Adc, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          AddrModeSpec AddrMode = AddrModeSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpSub_EvGv_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Subtract, AluOperand::Rm, AluOperand::Register,
                            Flags != FlagsSpec::Dead, AddrMode>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Subtract, AluOperand::Rm, AluOperand::Register,
                        Flags != FlagsSpec::Dead, AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, AddrModeSpec AddrMode = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow OpAnd_EbGb_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::And, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          AddrModeSpec AddrMode = AddrModeSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpAnd_EvGv_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::And, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                            AddrMode>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::And, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, AddrModeSpec AddrMode = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow OpAnd_GbEb_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::And, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          AddrModeSpec AddrMode = AddrModeSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpAnd_GvEv_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::And, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                            AddrMode>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::And, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          AddrModeSpec AddrMode = AddrModeSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpOr_EvGv_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Or, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                            AddrMode>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Or, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          AddrModeSpec AddrMode = AddrModeSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpXor_EvGv_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Xor, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                            AddrMode>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Xor, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          RmOperandSpec FixedReg = RmOperandSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpInc_Reg_Internal(LogicFuncParams, const Operands& operands = {}) {
    const uint8_t reg = FixedReg == RmOperandSpec::Dynamic
                            ? operand_modrm & 7
                            : static_cast<uint8_t>(FixedReg) - static_cast<uint8_t>(RmOperandSpec::Reg0);
    using namespace i386::builder;
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Increment, AluOperand::Rm, AluOperand::One,
                            Flags != FlagsSpec::Dead, AddrModeSpec::ModReg>(state, op, utlb, imm, reg, branch,
                                                                            flags_cache, gpr);
    return RunNativeAlu<uint32_t, AluOperation::Increment, AluOperand::Rm, AluOperand::One, Flags != FlagsSpec::Dead,
                        AddrModeSpec::ModReg>(state, op, utlb, imm, reg, branch, flags_cache, gpr);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          RmOperandSpec FixedReg = RmOperandSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpDec_Reg_Internal(LogicFuncParams, const Operands& operands = {}) {
    const uint8_t reg = FixedReg == RmOperandSpec::Dynamic
                            ? operand_modrm & 7
                            : static_cast<uint8_t>(FixedReg) - static_cast<uint8_t>(RmOperandSpec::Reg0);
    using namespace i386::builder;
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Decrement, AluOperand::Rm, AluOperand::One,
                            Flags != FlagsSpec::Dead, AddrModeSpec::ModReg>(state, op, utlb, imm, reg, branch,
                                                                            flags_cache, gpr);
    return RunNativeAlu<uint32_t, AluOperation::Decrement, AluOperand::Rm, AluOperand::One, Flags != FlagsSpec::Dead,
                        AddrModeSpec::ModReg>(state, op, utlb, imm, reg, branch, flags_cache, gpr);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic>
FORCE_INLINE LogicFlow OpAdd_AlImm_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Add, AluOperand::Accumulator, AluOperand::Immediate,
                        Flags != FlagsSpec::Dead>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpAdd_EaxImm_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Add, AluOperand::Accumulator, AluOperand::Immediate,
                            Flags != FlagsSpec::Dead>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Add, AluOperand::Accumulator, AluOperand::Immediate,
                        Flags != FlagsSpec::Dead>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, AddrModeSpec AddrMode = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow OpOr_EbGb_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Or, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, AddrModeSpec AddrMode = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow OpOr_GbEb_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Or, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          AddrModeSpec AddrMode = AddrModeSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpOr_GvEv_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Or, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                            AddrMode>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Or, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic>
FORCE_INLINE LogicFlow OpOr_AlImm_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Or, AluOperand::Accumulator, AluOperand::Immediate,
                        Flags != FlagsSpec::Dead>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpOr_EaxImm_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Or, AluOperand::Accumulator, AluOperand::Immediate,
                            Flags != FlagsSpec::Dead>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Or, AluOperand::Accumulator, AluOperand::Immediate,
                        Flags != FlagsSpec::Dead>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic>
FORCE_INLINE LogicFlow OpAdc_AlImm_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Adc, AluOperand::Accumulator, AluOperand::Immediate,
                        Flags != FlagsSpec::Dead>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpAdc_EaxImm_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Adc, AluOperand::Accumulator, AluOperand::Immediate,
                            Flags != FlagsSpec::Dead>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Adc, AluOperand::Accumulator, AluOperand::Immediate,
                        Flags != FlagsSpec::Dead>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, AddrModeSpec AddrMode = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow OpSbb_EbGb_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Sbb, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          AddrModeSpec AddrMode = AddrModeSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpSbb_EvGv_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Sbb, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                            AddrMode>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Sbb, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, AddrModeSpec AddrMode = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow OpSbb_GbEb_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Sbb, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          AddrModeSpec AddrMode = AddrModeSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpSbb_GvEv_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Sbb, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                            AddrMode>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Sbb, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic>
FORCE_INLINE LogicFlow OpSbb_AlImm_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Sbb, AluOperand::Accumulator, AluOperand::Immediate,
                        Flags != FlagsSpec::Dead>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpSbb_EaxImm_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Sbb, AluOperand::Accumulator, AluOperand::Immediate,
                            Flags != FlagsSpec::Dead>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Sbb, AluOperand::Accumulator, AluOperand::Immediate,
                        Flags != FlagsSpec::Dead>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic>
FORCE_INLINE LogicFlow OpAnd_AlImm_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::And, AluOperand::Accumulator, AluOperand::Immediate,
                        Flags != FlagsSpec::Dead>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpAnd_EaxImm_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::And, AluOperand::Accumulator, AluOperand::Immediate,
                            Flags != FlagsSpec::Dead>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::And, AluOperand::Accumulator, AluOperand::Immediate,
                        Flags != FlagsSpec::Dead>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, AddrModeSpec AddrMode = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow OpSub_EbGb_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Subtract, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, AddrModeSpec AddrMode = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow OpSub_GbEb_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Subtract, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          AddrModeSpec AddrMode = AddrModeSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpSub_GvEv_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Subtract, AluOperand::Register, AluOperand::Rm,
                            Flags != FlagsSpec::Dead, AddrMode>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Subtract, AluOperand::Register, AluOperand::Rm,
                        Flags != FlagsSpec::Dead, AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic>
FORCE_INLINE LogicFlow OpSub_AlImm_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Subtract, AluOperand::Accumulator, AluOperand::Immediate,
                        Flags != FlagsSpec::Dead>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpSub_EaxImm_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Subtract, AluOperand::Accumulator, AluOperand::Immediate,
                            Flags != FlagsSpec::Dead>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Subtract, AluOperand::Accumulator, AluOperand::Immediate,
                        Flags != FlagsSpec::Dead>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, AddrModeSpec AddrMode = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow OpXor_EbGb_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Xor, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, AddrModeSpec AddrMode = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow OpXor_GbEb_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Xor, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          AddrModeSpec AddrMode = AddrModeSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpXor_GvEv_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Xor, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                            AddrMode>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Xor, AluOperand::Register, AluOperand::Rm, Flags != FlagsSpec::Dead,
                        AddrMode>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic>
FORCE_INLINE LogicFlow OpXor_AlImm_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Xor, AluOperand::Accumulator, AluOperand::Immediate,
                        Flags != FlagsSpec::Dead>(LogicPassParams);
}

template <FlagsSpec Flags = FlagsSpec::Dynamic, OpsizeSpec Opsize = OpsizeSpec::Dynamic,
          class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpXor_EaxImm_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<Opsize>(op, operands))
        return RunNativeAlu<uint16_t, AluOperation::Xor, AluOperand::Accumulator, AluOperand::Immediate,
                            Flags != FlagsSpec::Dead>(LogicPassParams);
    return RunNativeAlu<uint32_t, AluOperation::Xor, AluOperand::Accumulator, AluOperand::Immediate,
                        Flags != FlagsSpec::Dead>(LogicPassParams);
}

enum class AccumulatorTest { Compare, Bitwise };

template <typename T, AccumulatorTest Test, FlagsSpec Flags>
FORCE_INLINE LogicFlow OpTestAccumulatorValue(LogicFuncParams) {
    constexpr auto operation = Test == AccumulatorTest::Compare ? AluOperation::Compare : AluOperation::Test;
    return RunNativeAlu<T, operation, AluOperand::Accumulator, AluOperand::Immediate, Flags != FlagsSpec::Dead>(
        LogicPassParams);
}

template <AccumulatorTest Test, bool Byte, OpsizeSpec Size = OpsizeSpec::Dynamic, FlagsSpec Flags = FlagsSpec::Dynamic,
          class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpTestAccumulator_Internal(LogicFuncParams, const Operands& operands = {}) {
    if constexpr (Byte) {
        return OpTestAccumulatorValue<uint8_t, Test, Flags>(LogicPassParams);
    } else {
        if (OperandIs16<Size>(op, operands)) return OpTestAccumulatorValue<uint16_t, Test, Flags>(LogicPassParams);
        return OpTestAccumulatorValue<uint32_t, Test, Flags>(LogicPassParams);
    }
}

template <AddrModeSpec Form = AddrModeSpec::Dynamic, FlagsSpec Flags = FlagsSpec::Dynamic>
FORCE_INLINE LogicFlow OpTest_EbGb_Internal(LogicFuncParams) {
    return RunNativeAlu<uint8_t, AluOperation::Test, AluOperand::Rm, AluOperand::Register, Flags != FlagsSpec::Dead,
                        Form>(LogicPassParams);
}

namespace op {

// Wrappers for Add
#define FIBERCPU_BIND_OPS_ALU_IMPL_0
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_OPS_ALU_IMPL_0

// Wrappers for Adc
// Keep register-only ADC/SBB independent of memory slow-path calls and their
// register-allocation/stack-frame requirements. Selected once during decoding.
template <CarryRmwKind Kind, bool IsByte, bool UpdateFlags>
FORCE_INLINE LogicFlow OpCarryRmw_ModReg_Internal(LogicFuncParams) {
    constexpr auto operation = Kind == CarryRmwKind::Adc ? AluOperation::Adc : AluOperation::Sbb;
    if constexpr (IsByte) {
        return RunNativeAlu<uint8_t, operation, AluOperand::Rm, AluOperand::Register, UpdateFlags,
                            AddrModeSpec::ModReg>(LogicPassParams);
    } else {
        if (GetPrefixes(op).flags.opsize)
            return RunNativeAlu<uint16_t, operation, AluOperand::Rm, AluOperand::Register, UpdateFlags,
                                AddrModeSpec::ModReg>(LogicPassParams);
        return RunNativeAlu<uint32_t, operation, AluOperand::Rm, AluOperand::Register, UpdateFlags,
                            AddrModeSpec::ModReg>(LogicPassParams);
    }
}

#define FIBERCPU_BIND_OPS_ALU_IMPL_1
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_OPS_ALU_IMPL_1

FORCE_INLINE LogicFlow OpCmp_AlImm(LogicFuncParams) {
    return OpTestAccumulator_Internal<AccumulatorTest::Compare, true>(LogicPassParams);
}

FORCE_INLINE LogicFlow OpCmp_EaxImm(LogicFuncParams) {
    return OpTestAccumulator_Internal<AccumulatorTest::Compare, false>(LogicPassParams);
}

FORCE_INLINE LogicFlow OpTest_EbGb(LogicFuncParams) { return OpTest_EbGb_Internal<>(LogicPassParams); }

FORCE_INLINE LogicFlow OpTest_AlImm(LogicFuncParams) {
    return OpTestAccumulator_Internal<AccumulatorTest::Bitwise, true>(LogicPassParams);
}

FORCE_INLINE LogicFlow OpTest_EaxImm(LogicFuncParams) {
    return OpTestAccumulator_Internal<AccumulatorTest::Bitwise, false>(LogicPassParams);
}

}  // namespace op

// ------------------------------------------------------------------------------------------------
// BCD / ASCII Operations
// ------------------------------------------------------------------------------------------------

template <typename T>
FORCE_INLINE void UpdateResultFlags(T res, uint32_t& flags) {
    if (res == 0) flags |= ZF_MASK;
    if ((res >> (sizeof(T) * 8 - 1)) & 1) flags |= SF_MASK;
    if (CalcPflag(res & 0xFF)) flags |= PF_MASK;
}

namespace op {

FORCE_INLINE LogicFlow OpDaa(LogicFuncParams) {
    // 27: DAA
    // Decimal Adjust AL after Addition
    uint8_t al = gpr.GetReg8(state, EAX);
    uint32_t flags = GetFlags32(flags_cache);
    bool cf = (flags & CF_MASK);
    bool af = (flags & AF_MASK);
    bool new_cf = cf;
    bool new_af = false;

    if ((al & 0x0F) > 9 || af) {
        al += 6;
        new_af = true;
    }

    if (al > 0x9F || cf) {
        al += 0x60;
        new_cf = true;
    }

    // Update flags
    flags &= ~(CF_MASK | AF_MASK | SF_MASK | ZF_MASK | PF_MASK);
    if (new_cf) flags |= CF_MASK;
    if (new_af) flags |= AF_MASK;
    UpdateResultFlags<uint8_t>(al, flags);  // Updates SF, ZF, PF

    gpr.SetReg8(state, EAX, al);
    SetFlags32AndSyncParityState(flags_cache, flags);
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpDas(LogicFuncParams) {
    // 2F: DAS
    // Decimal Adjust AL after Subtraction
    uint8_t al = gpr.GetReg8(state, EAX);
    uint32_t flags = GetFlags32(flags_cache);
    bool cf = (flags & CF_MASK);
    bool af = (flags & AF_MASK);
    bool new_cf = cf;
    bool new_af = false;

    // Logic from Intel Manual:
    // IF (AL AND 0Fh) > 9 OR AF = 1 THEN
    //   AL = AL - 6;
    //   AF = 1;
    // ELSE AF = 0; FI;
    // IF (old_AL > 99h) OR CF = 1 THEN
    //   AL = AL - 60h;
    //   CF = 1;
    // ELSE CF = 0; FI;

    uint8_t old_al = al;

    if ((al & 0x0F) > 9 || af) {
        al -= 6;
        new_af = true;
    }

    if (old_al > 0x99 || cf) {
        al -= 0x60;
        new_cf = true;
    }

    // Update flags
    flags &= ~(CF_MASK | AF_MASK | SF_MASK | ZF_MASK | PF_MASK);
    if (new_cf) flags |= CF_MASK;
    if (new_af) flags |= AF_MASK;
    UpdateResultFlags<uint8_t>(al, flags);

    gpr.SetReg8(state, EAX, al);
    SetFlags32AndSyncParityState(flags_cache, flags);
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpAaa(LogicFuncParams) {
    // 37: AAA
    // ASCII Adjust after Addition
    uint8_t al = gpr.GetReg8(state, EAX);
    uint8_t ah = gpr.GetReg8(state, EAX + 1);  // Not exactly +1 but high byte
    ah = (gpr.GetReg(state, EAX) >> 8) & 0xFF;

    uint32_t flags = GetFlags32(flags_cache);
    bool af = (flags & AF_MASK);
    bool new_af = false;
    bool new_cf = false;

    if ((al & 0x0F) > 9 || af) {
        // The adjustment is 16-bit AX arithmetic: an AL carry must also
        // propagate into AH in addition to the explicit AH increment.
        const uint16_t adjusted = static_cast<uint16_t>(gpr.GetReg(state, EAX) + 0x106);
        al = static_cast<uint8_t>(adjusted);
        ah = static_cast<uint8_t>(adjusted >> 8);
        new_af = true;
        new_cf = true;
    }

    al &= 0x0F;

    // Update flags: AF and CF are set to same value. Others undefined, but we leave them?
    // Manual says: SF, ZF, PF, OF are undefined. We won't touch them or clear them.
    flags &= ~(CF_MASK | AF_MASK);
    if (new_cf) flags |= CF_MASK;
    if (new_af) flags |= AF_MASK;

    // Update Regs
    uint32_t eax = gpr.GetReg(state, EAX);
    eax &= 0xFFFF0000;
    eax |= (uint16_t)((ah << 8) | al);
    gpr.SetReg(state, EAX, eax);

    SetFlags32AndSyncParityState(flags_cache, flags);
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpAas(LogicFuncParams) {
    // 3F: AAS
    // ASCII Adjust after Subtraction
    uint8_t al = gpr.GetReg8(state, EAX);
    uint8_t ah = (gpr.GetReg(state, EAX) >> 8) & 0xFF;

    uint32_t flags = GetFlags32(flags_cache);
    bool af = (flags & AF_MASK);
    bool new_af = false;
    bool new_cf = false;

    if ((al & 0x0F) > 9 || af) {
        // Preserve the borrow from AX-6 before subtracting the extra 0x100.
        const uint16_t adjusted = static_cast<uint16_t>(gpr.GetReg(state, EAX) - 0x106);
        al = static_cast<uint8_t>(adjusted);
        ah = static_cast<uint8_t>(adjusted >> 8);
        new_af = true;
        new_cf = true;
    }

    al &= 0x0F;

    flags &= ~(CF_MASK | AF_MASK);
    if (new_cf) flags |= CF_MASK;
    if (new_af) flags |= AF_MASK;

    uint32_t eax = gpr.GetReg(state, EAX);
    eax &= 0xFFFF0000;
    eax |= (uint16_t)((ah << 8) | al);
    gpr.SetReg(state, EAX, eax);

    SetFlags32AndSyncParityState(flags_cache, flags);
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpSalc(LogicFuncParams) {
    // Legacy SALC is accepted by the 32-bit compatibility model. It preserves
    // every flag and every register bit except AL.
    gpr.SetReg8(state, EAX, ReadCF(flags_cache) ? 0xFF : 0);
    return LogicFlow::Continue;
}

template <AddrModeSpec Form = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow OpArpl_Internal(LogicFuncParams) {
    // ARPL operates only on selector RPL bits; no descriptor lookup is needed.
    // Delay ZF and destination changes until the memory operation can complete.
    const ModRMRmwOperand<Form> operand(state, gpr, op, operand_modrm);
    const auto destination = operand.template Read<uint16_t, OpOnTLBMiss::BlockingRestartable>(state, gpr, op, utlb);
    if (!destination) return LogicFlow::ExitOnCurrentEIP;
    const uint16_t source = static_cast<uint16_t>(gpr.GetReg(state, (operand_modrm >> 3) & 7));
    const bool adjusted = (*destination & 3) < (source & 3);
    if (adjusted) {
        const uint16_t result = static_cast<uint16_t>((*destination & ~3u) | (source & 3));
        if (!operand.template Write<uint16_t, OpOnTLBMiss::BlockingRestartable>(state, gpr, op, result, utlb))
            return LogicFlow::ExitOnCurrentEIP;
    }
    AssignZF(flags_cache, adjusted);
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpArpl(LogicFuncParams) { return OpArpl_Internal<>(LogicPassParams); }

FORCE_INLINE LogicFlow OpAam(LogicFuncParams) {
    // D4 ib: AAM imm8
    uint8_t al = gpr.GetReg8(state, EAX);
    uint8_t base = (uint8_t)imm;
    if (base == 0) {
        // Divide by zero
        state->status = EmuStatus::Fault;
        state->fault_vector = 0;             // #DE
        return LogicFlow::ExitOnCurrentEIP;  // Handled by loop
    }

    uint8_t ah = al / base;
    uint8_t new_al = al % base;

    uint32_t eax = gpr.GetReg(state, EAX);
    eax &= 0xFFFF0000;
    eax |= (uint16_t)((ah << 8) | new_al);
    gpr.SetReg(state, EAX, eax);

    // SF, ZF, PF are modified based on AL logic (result in AL?)
    // Manual says: The flags SF, ZF, and PF are set according to the resulting binary value in the AL register.
    // OF, AF, CF undefined.
    uint32_t flags = GetFlags32(flags_cache);
    flags &= ~(SF_MASK | ZF_MASK | PF_MASK);
    UpdateResultFlags<uint8_t>(new_al, flags);
    SetFlags32AndSyncParityState(flags_cache, flags);

    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpAad(LogicFuncParams) {
    // D5 ib: AAD imm8
    uint8_t al = gpr.GetReg8(state, EAX);
    uint8_t ah = (gpr.GetReg(state, EAX) >> 8) & 0xFF;
    uint8_t base = (uint8_t)imm;

    uint8_t temp_al = (uint8_t)(al + (ah * base));
    uint8_t temp_ah = 0;

    uint32_t eax = gpr.GetReg(state, EAX);
    eax &= 0xFFFF0000;
    eax |= (uint16_t)((temp_ah << 8) | temp_al);
    gpr.SetReg(state, EAX, eax);

    // SF, ZF, PF set according to AL
    uint32_t flags = GetFlags32(flags_cache);
    flags &= ~(SF_MASK | ZF_MASK | PF_MASK);
    UpdateResultFlags<uint8_t>(temp_al, flags);
    SetFlags32AndSyncParityState(flags_cache, flags);

    return LogicFlow::Continue;
}

#define FIBERCPU_BIND_INTEGER_ALU
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_INTEGER_ALU

}  // namespace op

}  // namespace fiberish
