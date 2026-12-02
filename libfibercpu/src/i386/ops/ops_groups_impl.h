#pragma once
// Instruction Groups & Misc
// Auto-generated from ops.cpp refactoring

#include <simde/x86/sse.h>

#include "i386/dispatch.h"
#include "i386/exec_utils.h"
#include "i386/ops.h"
#include "i386/ops/builder_data_native.h"
#include "i386/ops_helpers_template.h"
#include "state.h"

namespace fiberish {

// =========================================================================================
// Group 1: 0x80 (Eb,Ib), 0x81 (Ev,Iz), 0x82 (Eb,Ib - alias), 0x83 (Ev,Ib)
// =========================================================================================

enum class Group1Immediate { Byte, OperandWidth, SignExtendedByte };

template <typename T, Group1Immediate Immediate, FlagsSpec Flags, GroupOpSpec SubOp, RmOperandSpec Rm>
FORCE_INLINE LogicFlow OpGroup1_T_Internal(LogicFuncParams) {
    using namespace i386::builder;
    constexpr auto form = Rm == RmOperandSpec::Dynamic ? AddrModeSpec::Dynamic : AddrModeSpec::ModReg;
    const uint8_t rm = Rm >= RmOperandSpec::Reg0 && Rm <= RmOperandSpec::Reg7
                           ? uint8_t(Rm) - uint8_t(RmOperandSpec::Reg0)
                           : operand_modrm & 7;
    const uint8_t bound_modrm = (operand_modrm & 0xf8) | rm;
    NativeAluBuilder<T, Flags != FlagsSpec::Dead, form, true> builder{state,       op,  utlb,       gpr,
                                                                      flags_cache, imm, bound_modrm};
    const auto left = builder.template Read<AluOperand::Rm, AluInput::Destination>();
    if (!left) return builder.ReadFailed();
    T right = static_cast<T>(imm);
    if constexpr (Immediate == Group1Immediate::SignExtendedByte) right = static_cast<T>(static_cast<int8_t>(imm));
    return VisitBinaryAlu(GroupOperation<SubOp>(operand_modrm), FinishNativeRmAlu{builder, *left, right},
                          LogicFlow::ExitOnCurrentEIP);
}

template <Group1Immediate Immediate, FlagsSpec Flags = FlagsSpec::Dynamic, GroupOpSpec SubOp = GroupOpSpec::Dynamic,
          OpsizeSpec Size = OpsizeSpec::Dynamic, RmOperandSpec Rm = RmOperandSpec::Dynamic,
          class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpGroup1_Internal(LogicFuncParams, const Operands& operands = {}) {
    if constexpr (Immediate == Group1Immediate::Byte) {
        static_assert(Size == OpsizeSpec::Dynamic);
        return OpGroup1_T_Internal<uint8_t, Immediate, Flags, SubOp, Rm>(LogicPassParams);
    } else {
        if (OperandIs16<Size>(op, operands))
            return OpGroup1_T_Internal<uint16_t, Immediate, Flags, SubOp, Rm>(LogicPassParams);
        return OpGroup1_T_Internal<uint32_t, Immediate, Flags, SubOp, Rm>(LogicPassParams);
    }
}

// =========================================================================================
// Group 3: 0xF6 (Eb), 0xF7 (Ev)
// =========================================================================================

template <typename T, bool UpdateFlags, GroupOpSpec SubOp = GroupOpSpec::Dynamic,
          AddrModeSpec Form = AddrModeSpec::Dynamic>
FORCE_INLINE LogicFlow OpGroup3_Ev_T_Internal(LogicFuncParams) {
    const ModRMRmwOperand<Form> operand(state, gpr, op, operand_modrm);
    const auto value = operand.template Read<T, OpOnTLBMiss::Restart>(state, gpr, op, utlb);
    if (!value) return LogicFlow::RestartMemoryOp;
    return Helper_Group3<T, UpdateFlags, SubOp>(state, gpr, op, operand_modrm, operand, flags_cache, *value, utlb, imm);
}

template <bool UpdateFlags, GroupOpSpec SubOp = GroupOpSpec::Dynamic>
FORCE_INLINE LogicFlow OpGroup3_Eb_Internal(LogicFuncParams) {
    return OpGroup3_Ev_T_Internal<uint8_t, UpdateFlags, SubOp>(LogicPassParams);
}

template <bool Byte, GroupOpSpec SubOp = GroupOpSpec::Dynamic, OpsizeSpec Size = OpsizeSpec::Dynamic,
          AddrModeSpec Form = AddrModeSpec::Dynamic, FlagsSpec Flags = FlagsSpec::Dynamic,
          class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpGroup3_Internal(LogicFuncParams, const Operands& operands = {}) {
    constexpr bool update_flags = Flags != FlagsSpec::Dead;
    if constexpr (Byte) {
        return OpGroup3_Ev_T_Internal<uint8_t, update_flags, SubOp, Form>(LogicPassParams);
    } else {
        if (OperandIs16<Size>(op, operands))
            return OpGroup3_Ev_T_Internal<uint16_t, update_flags, SubOp, Form>(LogicPassParams);
        return OpGroup3_Ev_T_Internal<uint32_t, update_flags, SubOp, Form>(LogicPassParams);
    }
}

// =========================================================================================
// Group 4: 0xFE (Eb) - INC/DEC
// =========================================================================================

template <bool UpdateFlags, GroupOpSpec FixedSubOp = GroupOpSpec::Dynamic>
FORCE_INLINE LogicFlow OpGroup4_Eb_Internal(LogicFuncParams) {
    // FE
    const ModRMRmwOperand<> operand(state, gpr, op, operand_modrm);
    const auto val_res = operand.Read<uint8_t, OpOnTLBMiss::Restart>(state, gpr, op, utlb);
    if (!val_res) return LogicFlow::RestartMemoryOp;
    return Helper_Group4<uint8_t, UpdateFlags, FixedSubOp>(state, gpr, op, operand_modrm, operand, flags_cache,
                                                           *val_res, utlb);
}

// =========================================================================================
// Group 5: 0xFF (Ev)
// =========================================================================================

template <typename T, bool UpdateFlags, GroupOpSpec FixedSubOp = GroupOpSpec::Dynamic>
FORCE_INLINE LogicFlow OpGroup5_Ev_T_Internal(LogicFuncParams) {
    if constexpr (FixedSubOp != GroupOpSpec::Ext0 && FixedSubOp != GroupOpSpec::Ext1) {
        namespace b = i386::builder;
        b::NativeIndirectControlBuilder builder{{state, gpr, op, utlb}, branch};
        const b::ModRmOperand source{operand_modrm};
        switch (GroupOperation<FixedSubOp>(operand_modrm)) {
            case 2:
                return b::BuildCallIndirect<T>(builder, source, [&] { return GetCallReturnEip(state, op); });
            case 4:
                return b::BuildJumpIndirect<T>(builder, source);
            case 6:
                return b::BuildPush<T>(builder, source);
        }
    }

    const ModRMRmwOperand<> operand(state, gpr, op, operand_modrm);
    const auto value = operand.Read<T, OpOnTLBMiss::BlockingRestartable>(state, gpr, op, utlb);
    if (!value) return LogicFlow::ExitOnCurrentEIP;
    return Helper_Group5<T, UpdateFlags, FixedSubOp>(state, gpr, op, operand_modrm, operand, flags_cache, *value, utlb);
}

template <typename T, bool UpdateFlags, GroupOpSpec FixedSubOp>
FORCE_INLINE LogicFlow OpGroup5_Ev_Control_Internal(LogicFuncParams) {
    static_assert(FixedSubOp == GroupOpSpec::Ext2 || FixedSubOp == GroupOpSpec::Ext4 ||
                  FixedSubOp == GroupOpSpec::Ext6);
    return OpGroup5_Ev_T_Internal<T, UpdateFlags, FixedSubOp>(LogicPassParams);
}

template <typename T, AddrModeSpec Form = AddrModeSpec::Dynamic, FlagsSpec Flags = FlagsSpec::Dynamic>
FORCE_INLINE LogicFlow OpXadd_T_Internal(LogicFuncParams) {
    const ModRMRmwOperand<Form> operand(state, gpr, op, operand_modrm);
    const auto destination = operand.template Read<T, OpOnTLBMiss::Restart>(state, gpr, op, utlb);
    if (!destination) return LogicFlow::RestartMemoryOp;

    const uint8_t reg = (operand_modrm >> 3) & 7;
    const T source = ReadRegGeneric<T>(state, gpr, reg);
    // Commit flags only after the write succeeds; the source can participate
    // in the destination address and must not be modified before that write.
    uint64_t updated_flags = flags_cache;
    const T result = AluAdd<T, Flags != FlagsSpec::Dead>(state, updated_flags, *destination, source);
    if (const auto flow = operand.WriteRmw(state, gpr, op, result, utlb); flow != LogicFlow::Continue) return flow;
    flags_cache = updated_flags;
    WriteRegGeneric<T>(state, gpr, reg, *destination);
    return LogicFlow::Continue;
}

template <bool Byte, OpsizeSpec Size = OpsizeSpec::Dynamic, AddrModeSpec Form = AddrModeSpec::Dynamic,
          FlagsSpec Flags = FlagsSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpXadd_Internal(LogicFuncParams, const Operands& operands = {}) {
    if constexpr (Byte) {
        return OpXadd_T_Internal<uint8_t, Form, Flags>(LogicPassParams);
    } else {
        if (OperandIs16<Size>(op, operands)) return OpXadd_T_Internal<uint16_t, Form, Flags>(LogicPassParams);
        return OpXadd_T_Internal<uint32_t, Form, Flags>(LogicPassParams);
    }
}

namespace op {

FORCE_INLINE LogicFlow OpGroup3_Ev_Generic(LogicFuncParams) { return OpGroup3_Internal<false>(LogicPassParams); }

template <class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpGroup5_Ev_Internal(LogicFuncParams, const Operands& operands = {}) {
    if (OperandIs16<OpsizeSpec::Dynamic>(op, operands)) return OpGroup5_Ev_T_Internal<uint16_t, true>(LogicPassParams);
    return OpGroup5_Ev_T_Internal<uint32_t, true>(LogicPassParams);
}

FORCE_INLINE LogicFlow OpGroup5_Ev_Generic(LogicFuncParams) { return OpGroup5_Ev_Internal(LogicPassParams); }

#define FIBERCPU_BIND_OPS_GROUPS_IMPL_0
#define FIBERCPU_BIND_GROUP1
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_GROUP1
#undef FIBERCPU_BIND_OPS_GROUPS_IMPL_0

// For Group 3 and 5, which use distinct templates without IsImm8

// Group 3
#define FIBERCPU_BIND_OPS_GROUPS_IMPL_MACRO_3
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_OPS_GROUPS_IMPL_MACRO_3

// Group 3 Eb

#define FIBERCPU_BIND_OPS_GROUPS_IMPL_MACRO_4
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_OPS_GROUPS_IMPL_MACRO_4

// Group 4 Eb

#define FIBERCPU_BIND_OPS_GROUPS_IMPL_MACRO_5
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_OPS_GROUPS_IMPL_MACRO_5

// Misc Ops (unchanged)
FORCE_INLINE LogicFlow OpPrefetch(LogicFuncParams) {
    // 0F 18 /r: PREFETCHh (T0, T1, T2, NTA)
    // These are hints for the processor about future memory access.
    // In our emulator, they are pure NOPs. They never fault even if address is invalid.
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpCdq(LogicFuncParams) {
    namespace b = i386::builder;
    b::NativeDataBuilder builder{state, gpr, op, utlb};
    if (OperandIs16<OpsizeSpec::Dynamic>(op)) return b::BuildSignFillAccumulator<uint16_t>(builder);
    return b::BuildSignFillAccumulator<uint32_t>(builder);
}

template <OpsizeSpec Size = OpsizeSpec::Dynamic, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpCwde_Internal(LogicFuncParams, const Operands& operands = {}) {
    namespace b = i386::builder;
    b::NativeDataBuilder builder{state, gpr, op, utlb};
    if (OperandIs16<Size>(op, operands)) return b::BuildSignExtendAccumulator<int8_t, uint16_t>(builder);
    return b::BuildSignExtendAccumulator<int16_t, uint32_t>(builder);
}

FORCE_INLINE LogicFlow OpCwde(LogicFuncParams) { return OpCwde_Internal<>(LogicPassParams); }

FORCE_INLINE LogicFlow OpUd2_Groups(LogicFuncParams) {
    state->fault_vector = 6;
    if (!gpr.WithCanonical(state, [&] { return state->hooks.on_invalid_opcode(state); })) {
        state->status = EmuStatus::Fault;
    }
    // Always exit to sync EIP to the start of this instruction.
    // If handled correctly by C#, status might be set to Yield or EIP changed.
    return LogicFlow::ExitOnCurrentEIP;
}

template <GroupOpSpec SubOp = GroupOpSpec::Dynamic>
FORCE_INLINE LogicFlow OpGroup9_Internal(LogicFuncParams) {
    const uint8_t sub = GroupOperation<SubOp>(operand_modrm);
    if (sub == 1) {  // CMPXCHG8B
        uint32_t addr = ComputeLinearAddress(state, gpr, op);
        auto mem_res = ReadMem<uint64_t, OpOnTLBMiss::Restart>(state, gpr, addr, utlb, op);
        if (!mem_res) return LogicFlow::RestartMemoryOp;  // Restart on read fail
        uint64_t mem_val = *mem_res;

        const uint64_t expected = (uint64_t{gpr.GetReg(state, EDX)} << 32) | gpr.GetReg(state, EAX);
        const bool equal = mem_val == expected;
        const uint64_t source = (uint64_t{gpr.GetReg(state, ECX)} << 32) | gpr.GetReg(state, EBX);
        // CMPXCHG8B performs a write cycle even when the comparison fails.
        if (!WriteMem<uint64_t, OpOnTLBMiss::BlockingRestartable>(state, gpr, addr, equal ? source : mem_val, utlb, op))
            return LogicFlow::ExitOnCurrentEIP;
        AssignZF(flags_cache, equal);
        if (!equal) {
            gpr.SetReg(state, EAX, static_cast<uint32_t>(mem_val));
            gpr.SetReg(state, EDX, static_cast<uint32_t>(mem_val >> 32));
        }
    } else {
        return OpUd2_Groups(LogicPassParams);
    }
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpGroup9(LogicFuncParams) { return OpGroup9_Internal<>(LogicPassParams); }

#define FIBERCPU_BIND_OPS_GROUPS_IMPL_2
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_OPS_GROUPS_IMPL_2

FORCE_INLINE LogicFlow OpXadd_Word(LogicFuncParams) { return OpXadd_Internal<false>(LogicPassParams); }

#define FIBERCPU_BIND_INTEGER_GROUPS
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_INTEGER_GROUPS

}  // namespace op

// =========================================================================================
// Registration
// =========================================================================================

}  // namespace fiberish
