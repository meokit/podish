#pragma once

#include <limits>

#include "common.h"
#include "i386/decoder.h"
#include "i386/exec_utils.h"
#include "i386/ops/builder_alu_native.h"
#include "i386/ops/builder_multiply_native.h"
#include "state.h"

namespace fiberish {

template <class T, bool update_flags, AddrModeSpec form>
struct NativeGroup3UnaryBuilder {
    EmuState* state;
    GprCache& gpr;
    DecodedOp* op;
    const ModRMRmwOperand<form>& operand;
    uint64_t& flags;
    mem::MicroTLB* utlb;
    uint64_t pending_flags;

    template <i386::builder::UnaryArithmetic operation>
    FORCE_INLINE T UnaryResult(T value) {
        if constexpr (operation == i386::builder::UnaryArithmetic::Complement)
            return static_cast<T>(~value);
        else
            return AluSub<T, update_flags>(state, pending_flags, T{0}, value);
    }

    FORCE_INLINE bool StoreUnaryResult(T value) {
        return operand.template Write<T, OpOnTLBMiss::BlockingRestartable>(state, gpr, op, value, utlb).has_value();
    }

    static bool UnaryStoreSucceeded(bool stored) { return stored; }
    FORCE_INLINE void CommitNegateFlags(T value, T) {
        if constexpr (update_flags) AssignCF(pending_flags, value != 0);
        flags = pending_flags;
    }
};

// Template Helper for Group 3 (MUL, DIV, TEST, NOT, NEG)
template <typename T, bool UpdateFlags, GroupOpSpec FixedSubOp, AddrModeSpec Form>
FORCE_INLINE LogicFlow Helper_Group3(EmuState* state, GprCache& gpr, DecodedOp* op, uint8_t operand_modrm,
                                     const ModRMRmwOperand<Form>& operand, uint64_t& flags_cache, T val,
                                     mem::MicroTLB* utlb, uint32_t imm) {
    const uint8_t subop = GroupOperation<FixedSubOp>(operand_modrm);

    switch (subop) {
        case 0:  // TEST imm
        case 1:  // TEST imm
        {
            using namespace i386::builder;
            NativeAluBuilder<T, UpdateFlags, Form, false> builder{state,       op,  utlb,         gpr,
                                                                  flags_cache, imm, operand_modrm};
            return FinishAlu<AluOperation::Test, AluOperand::Rm>(builder, val, static_cast<T>(imm));
        }
        case 2:
        case 3: {
            using namespace i386::builder;
            NativeGroup3UnaryBuilder<T, UpdateFlags, Form> builder{state,       gpr,  op,         operand,
                                                                   flags_cache, utlb, flags_cache};
            const bool stored = subop == 2 ? BuildUnaryArithmetic<UnaryArithmetic::Complement>(builder, val)
                                           : BuildUnaryArithmetic<UnaryArithmetic::Negate>(builder, val);
            return stored ? LogicFlow::Continue : LogicFlow::ExitOnCurrentEIP;
        }
        case 4:
        case 5: {
            using namespace i386::builder;
            auto left = ReadRegGeneric<T>(state, gpr, EAX);
            NativeMultiplyBuilder<T> builder{state, gpr, flags_cache, EAX};
            if (subop == 4)
                BuildMultiply<false, ProductTarget::AccumulatorPair>(builder, left, val, sizeof(T) * 8, UpdateFlags);
            else
                BuildMultiply<true, ProductTarget::AccumulatorPair>(builder, left, val, sizeof(T) * 8, UpdateFlags);
            break;
        }
        case 6:  // DIV (Unsigned)
        {
            if constexpr (sizeof(T) == 1) {  // AX / r/m8
                uint16_t ax = (uint16_t)gpr.GetReg(state, EAX) & 0xFFFF;
                if (val == 0) {
                    state->fault_vector = 0;  // #DE
                    if (!gpr.WithCanonical(state, [&] { return state->hooks.on_interrupt(state, 0); })) {
                        state->status = EmuStatus::Fault;
                    }
                    return LogicFlow::ExitOnCurrentEIP;
                }
                uint16_t q = ax / val;
                uint16_t r = ax % val;

                if (q > 0xFF) {
                    state->fault_vector = 0;  // #DE
                    if (!gpr.WithCanonical(state, [&] { return state->hooks.on_interrupt(state, 0); })) {
                        state->status = EmuStatus::Fault;
                    }
                    return LogicFlow::ExitOnCurrentEIP;
                }

                gpr.SetReg(state, EAX, (gpr.GetReg(state, EAX) & 0xFFFF0000) | (r << 8) | (q & 0xFF));
            } else if constexpr (sizeof(T) == 2) {  // DX:AX / r/m16
                uint32_t dx_ax =
                    ((uint32_t)(gpr.GetReg(state, EDX) & 0xFFFF) << 16) | (gpr.GetReg(state, EAX) & 0xFFFF);
                if (val == 0) {
                    state->fault_vector = 0;  // #DE
                    if (!gpr.WithCanonical(state, [&] { return state->hooks.on_interrupt(state, 0); })) {
                        state->status = EmuStatus::Fault;
                    }
                    return LogicFlow::ExitOnCurrentEIP;
                }
                uint32_t q = dx_ax / val;
                uint32_t r = dx_ax % val;

                if (q > 0xFFFF) {
                    state->fault_vector = 0;  // #DE
                    if (!gpr.WithCanonical(state, [&] { return state->hooks.on_interrupt(state, 0); })) {
                        state->status = EmuStatus::Fault;
                    }
                    return LogicFlow::ExitOnCurrentEIP;
                }

                gpr.SetReg(state, EAX, (gpr.GetReg(state, EAX) & 0xFFFF0000) | (q & 0xFFFF));
                gpr.SetReg(state, EDX, (gpr.GetReg(state, EDX) & 0xFFFF0000) | (r & 0xFFFF));
            } else {  // EDX:EAX / r/m32
                uint64_t edx_eax = ((uint64_t)gpr.GetReg(state, EDX) << 32) | gpr.GetReg(state, EAX);
                if (val == 0) {
                    state->fault_vector = 0;  // #DE
                    if (!gpr.WithCanonical(state, [&] { return state->hooks.on_interrupt(state, 0); })) {
                        state->status = EmuStatus::Fault;
                    }
                    return LogicFlow::ExitOnCurrentEIP;
                }
                uint64_t q = edx_eax / val;
                uint64_t r = edx_eax % val;

                if (q > 0xFFFFFFFF) {
                    state->fault_vector = 0;  // #DE
                    if (!gpr.WithCanonical(state, [&] { return state->hooks.on_interrupt(state, 0); })) {
                        state->status = EmuStatus::Fault;
                    }
                    return LogicFlow::ExitOnCurrentEIP;
                }

                gpr.SetReg(state, EAX, (uint32_t)q);
                gpr.SetReg(state, EDX, (uint32_t)r);
            }
            break;
        }
        case 7:  // IDIV (Signed)
        {
            if constexpr (sizeof(T) == 1) {  // AX / r/m8
                int16_t ax = (int16_t)(gpr.GetReg(state, EAX) & 0xFFFF);
                int8_t v = (int8_t)val;
                if (v == 0 || (ax == std::numeric_limits<int16_t>::min() && v == -1)) {
                    state->fault_vector = 0;  // #DE
                    if (!gpr.WithCanonical(state, [&] { return state->hooks.on_interrupt(state, 0); })) {
                        state->status = EmuStatus::Fault;
                    }
                    return LogicFlow::ExitOnCurrentEIP;
                }

                // Keep the promoted quotient wide until after the byte range
                // check; narrowing first could hide quotient overflow.
                int32_t q = static_cast<int32_t>(ax) / v;
                int32_t r = static_cast<int32_t>(ax) % v;

                if (q > 127 || q < -128) {
                    state->fault_vector = 0;  // #DE
                    if (!gpr.WithCanonical(state, [&] { return state->hooks.on_interrupt(state, 0); })) {
                        state->status = EmuStatus::Fault;
                    }
                    return LogicFlow::ExitOnCurrentEIP;
                }

                gpr.SetReg(state, EAX, (gpr.GetReg(state, EAX) & 0xFFFF0000) | ((uint8_t)r << 8) | ((uint8_t)q));
            } else if constexpr (sizeof(T) == 2) {  // DX:AX / r/m16
                int32_t dx_ax =
                    (int32_t)(((uint32_t)(gpr.GetReg(state, EDX) & 0xFFFF) << 16) | (gpr.GetReg(state, EAX) & 0xFFFF));
                int16_t v = (int16_t)val;
                // The host divide must not execute INT32_MIN / -1: guest
                // quotient overflow is #DE, not a host arithmetic exception.
                if (v == 0 || (dx_ax == std::numeric_limits<int32_t>::min() && v == -1)) {
                    state->fault_vector = 0;  // #DE
                    if (!gpr.WithCanonical(state, [&] { return state->hooks.on_interrupt(state, 0); })) {
                        state->status = EmuStatus::Fault;
                    }
                    return LogicFlow::ExitOnCurrentEIP;
                }
                int32_t q = dx_ax / v;
                int32_t r = dx_ax % v;

                if (q > 32767 || q < -32768) {
                    state->fault_vector = 0;  // #DE
                    if (!gpr.WithCanonical(state, [&] { return state->hooks.on_interrupt(state, 0); })) {
                        state->status = EmuStatus::Fault;
                    }
                    return LogicFlow::ExitOnCurrentEIP;
                }

                gpr.SetReg(state, EAX, (gpr.GetReg(state, EAX) & 0xFFFF0000) | (q & 0xFFFF));
                gpr.SetReg(state, EDX, (gpr.GetReg(state, EDX) & 0xFFFF0000) | (r & 0xFFFF));
            } else {  // EDX:EAX / r/m32
                // Assemble as an unsigned bitvector before interpreting the
                // signed dividend, avoiding overflow in a signed left shift.
                uint64_t bits = ((uint64_t)gpr.GetReg(state, EDX) << 32) | gpr.GetReg(state, EAX);
                int64_t edx_eax = static_cast<int64_t>(bits);
                int32_t v = (int32_t)val;
                // Guard both / and % before either host instruction can trap.
                // Return without committing EAX/EDX or advancing the guest EIP.
                if (v == 0 || (edx_eax == std::numeric_limits<int64_t>::min() && v == -1)) {
                    state->fault_vector = 0;  // #DE
                    if (!gpr.WithCanonical(state, [&] { return state->hooks.on_interrupt(state, 0); })) {
                        state->status = EmuStatus::Fault;
                    }
                    return LogicFlow::ExitOnCurrentEIP;
                }
                int64_t q = edx_eax / v;
                int64_t r = edx_eax % v;

                if (q > 2147483647LL || q < -2147483648LL) {
                    state->fault_vector = 0;  // #DE
                    if (!gpr.WithCanonical(state, [&] { return state->hooks.on_interrupt(state, 0); })) {
                        state->status = EmuStatus::Fault;
                    }
                    return LogicFlow::ExitOnCurrentEIP;
                }

                gpr.SetReg(state, EAX, (uint32_t)q);
                gpr.SetReg(state, EDX, (uint32_t)r);
            }
            break;
        }
        default:
            state->fault_vector = 6;
            if (!gpr.WithCanonical(state, [&] { return state->hooks.on_invalid_opcode(state); })) {
                state->status = EmuStatus::Fault;
            }
            return LogicFlow::ExitOnCurrentEIP;
    }
    return LogicFlow::Continue;
}

// Template Helper for Group 4 (INC, DEC)
template <typename T, bool UpdateFlags = true, GroupOpSpec FixedSubOp = GroupOpSpec::Dynamic>
FORCE_INLINE LogicFlow Helper_Group4(EmuState* state, GprCache& gpr, DecodedOp* op, uint8_t operand_modrm,
                                     const ModRMRmwOperand<>& operand, uint64_t& flags_cache, T val,
                                     mem::MicroTLB* utlb) {
    const uint8_t subop = GroupOperation<FixedSubOp>(operand_modrm);

    switch (subop) {
        case 0:    // INC
        case 1: {  // DEC
            using namespace i386::builder;
            NativeAluBuilder<T, UpdateFlags, AddrModeSpec::Dynamic, true, true> builder{state, op,          utlb,
                                                                                        gpr,   flags_cache, operand};
            const auto flow = subop == 1 ? FinishAlu<AluOperation::Decrement, AluOperand::Rm>(builder, val, T{1})
                                         : FinishAlu<AluOperation::Increment, AluOperand::Rm>(builder, val, T{1});
            if (flow != LogicFlow::Continue) return flow;
            break;
        }
        default:
            state->fault_vector = 6;
            if (!gpr.WithCanonical(state, [&] { return state->hooks.on_invalid_opcode(state); })) {
                state->status = EmuStatus::Fault;
            }
            return LogicFlow::ExitOnCurrentEIP;
    }
    return LogicFlow::Continue;
}

// Group 5 arithmetic (INC and DEC)
template <typename T, bool UpdateFlags = true, GroupOpSpec FixedSubOp = GroupOpSpec::Dynamic>
FORCE_INLINE LogicFlow Helper_Group5(EmuState* state, GprCache& gpr, DecodedOp* op, uint8_t operand_modrm,
                                     const ModRMRmwOperand<>& operand, uint64_t& flags_cache, T val,
                                     mem::MicroTLB* utlb) {
    const uint8_t subop = GroupOperation<FixedSubOp>(operand_modrm);

    switch (subop) {
        case 0:    // INC Ev
        case 1: {  // DEC Ev
            using namespace i386::builder;
            NativeAluBuilder<T, UpdateFlags, AddrModeSpec::Dynamic, true, true> builder{state, op,          utlb,
                                                                                        gpr,   flags_cache, operand};
            const auto flow = subop == 1 ? FinishAlu<AluOperation::Decrement, AluOperand::Rm>(builder, val, T{1})
                                         : FinishAlu<AluOperation::Increment, AluOperand::Rm>(builder, val, T{1});
            if (flow != LogicFlow::Continue) return flow;
            break;
        }
        default:
            state->fault_vector = 6;
            if (!gpr.WithCanonical(state, [&] { return state->hooks.on_invalid_opcode(state); })) {
                state->status = EmuStatus::Fault;
            }
            return LogicFlow::ExitOnCurrentEIP;
    }
    return LogicFlow::Continue;
}

}  // namespace fiberish
