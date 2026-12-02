#pragma once
// SSE/SSE2 Data Movement
// Auto-generated from ops.cpp refactoring

#include <simde/x86/sse3.h>

#include "i386/dispatch.h"
#include "i386/exec_utils.h"
#include "i386/ops.h"
#include "i386/ops/builder_vector_native.h"
#include "state.h"

namespace fiberish {
namespace op {

FORCE_INLINE bool CheckAlignedSseMemoryOperand(EmuState* state, GprCache& gpr, const DecodedOp* op,
                                               uint8_t operand_modrm, uint32_t alignment) {
    if (((operand_modrm >> 6) & 3) == 3) {
        return true;
    }

    const uint32_t addr = ComputeLinearAddress(state, gpr, op);
    if ((addr & (alignment - 1)) == 0) {
        return true;
    }

    state->status = EmuStatus::Fault;
    state->fault_vector = 13;  // #GP
    return false;
}

template <class Operands>
FORCE_INLINE LogicFlow OpMov_Sse_LoadWithOperands(LogicFuncParams, const Operands& operands) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    using i386::builder::VectorForm;
    const auto prefixes = operands.ReadPrefixes(op).flags;
    if (prefixes.repne) return i386::builder::BuildVectorLoad<VectorForm::ScalarF64, false>(builder);
    if (prefixes.rep) return i386::builder::BuildVectorLoad<VectorForm::ScalarF32, false>(builder);
    return i386::builder::BuildVectorLoad<VectorForm::Bits, false>(builder);
}

FORCE_INLINE LogicFlow OpMov_Sse_Load(LogicFuncParams) {
    return OpMov_Sse_LoadWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpMov_Sse_StoreWithOperands(LogicFuncParams, const Operands& operands) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    using i386::builder::VectorForm;
    const auto prefixes = operands.ReadPrefixes(op).flags;
    if (prefixes.repne) return i386::builder::BuildVectorStore<VectorForm::ScalarF64, false>(builder);
    if (prefixes.rep) return i386::builder::BuildVectorStore<VectorForm::ScalarF32, false>(builder);
    return i386::builder::BuildVectorStore<VectorForm::Bits, false>(builder);
}

FORCE_INLINE LogicFlow OpMov_Sse_Store(LogicFuncParams) {
    return OpMov_Sse_StoreWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

FORCE_INLINE LogicFlow OpMovd_Load(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorMovdLoad(builder);
}

FORCE_INLINE LogicFlow OpMovq_Load(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorMovqLoad(builder);
}

template <class Operands>
FORCE_INLINE LogicFlow OpMovd_StoreWithOperands(LogicFuncParams, const Operands& operands) {
    if (operands.ReadPrefixes(op).flags.rep) return OpMovq_Load(LogicPassParams);
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorMovdStore(builder);
}

FORCE_INLINE LogicFlow OpMovd_Store(LogicFuncParams) {
    return OpMovd_StoreWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

FORCE_INLINE LogicFlow OpMovq_Store(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorMovqStore(builder);
}

FORCE_INLINE LogicFlow OpMovq2dq(LogicFuncParams) {
    // F3 0F D6: MOVQ2DQ xmm, mm
    uint8_t mm_reg = operand_modrm & 7;
    uint8_t xmm_reg = (operand_modrm >> 3) & 7;

    uint64_t mm_val = state->ctx.fpu_regs[mm_reg].signif;

    uint64_t* xmm_ptr = (uint64_t*)&state->ctx.xmm[xmm_reg];
    xmm_ptr[0] = mm_val;
    xmm_ptr[1] = 0;  // Zero upper bits

    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpMovdq2q(LogicFuncParams) {
    // F2 0F D6: MOVDQ2Q mm, xmm
    uint8_t xmm_reg = operand_modrm & 7;
    uint8_t mm_reg = (operand_modrm >> 3) & 7;

    uint64_t xmm_low = ((uint64_t*)&state->ctx.xmm[xmm_reg])[0];

    state->ctx.fpu_regs[mm_reg].signif = xmm_low;
    // Update FPU state as it's an MMX write
    state->ctx.fpu_top = 0;
    state->ctx.fpu_tw &= ~(3 << (mm_reg * 2));

    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpMovdqa_Load(LogicFuncParams) {
    if (!CheckAlignedSseMemoryOperand(state, gpr, op, operand_modrm, 16)) {
        return LogicFlow::ExitOnCurrentEIP;
    }
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorLoad<i386::builder::VectorForm::Bits, false>(builder);
}

FORCE_INLINE LogicFlow OpMovdqa_Store(LogicFuncParams) {
    if (!CheckAlignedSseMemoryOperand(state, gpr, op, operand_modrm, 16)) {
        return LogicFlow::ExitOnCurrentEIP;
    }
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorStore<i386::builder::VectorForm::Bits, false>(builder);
}

FORCE_INLINE LogicFlow OpMovdqu_Load(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorLoad<i386::builder::VectorForm::Bits, false>(builder);
}

FORCE_INLINE LogicFlow OpMovdqu_Store(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorStore<i386::builder::VectorForm::Bits, false>(builder);
}

FORCE_INLINE LogicFlow OpMovhpd_Load(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorHalfLoad<1, true>(builder);
}

FORCE_INLINE LogicFlow OpMovhpd_Store(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorHalfStore<1>(builder);
}

FORCE_INLINE LogicFlow OpMovhps_Load(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorHalfLoad<1, true>(builder);
}

FORCE_INLINE LogicFlow OpMovhps_Store(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorHalfStore<1>(builder);
}

FORCE_INLINE LogicFlow OpMovhlps_Reg(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorHalfLoad<0>(builder);
}

FORCE_INLINE LogicFlow OpMovlhps_Reg(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorHalfLoad<1>(builder);
}

FORCE_INLINE LogicFlow OpMovlpd_Load(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorHalfLoad<0, true>(builder);
}

FORCE_INLINE LogicFlow OpMovlpd_Store(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorHalfStore<0>(builder);
}

FORCE_INLINE LogicFlow OpMovlps_Load(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorHalfLoad<0, true>(builder);
}

FORCE_INLINE LogicFlow OpMovlps_Store(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorHalfStore<0>(builder);
}

template <class Operands>
FORCE_INLINE LogicFlow OpDup_Sse_Lo(LogicFuncParams, const Operands& operands) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    using i386::builder::VectorDuplicate;
    if (operands.ReadPrefixes(op).flags.repne)
        return i386::builder::BuildVectorDuplicate<VectorDuplicate::LowDouble>(builder);
    return i386::builder::BuildVectorDuplicate<VectorDuplicate::LowSingle>(builder);
}

template <class Operands>
FORCE_INLINE LogicFlow OpDup_Sse_Hi(LogicFuncParams, const Operands& operands) {
    if (!operands.ReadPrefixes(op).flags.rep) return LogicFlow::Continue;
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorDuplicate<i386::builder::VectorDuplicate::HighSingle>(builder);
}

template <class Operands>
FORCE_INLINE LogicFlow OpMovmsk_UnifiedWithOperands(LogicFuncParams, const Operands& operands) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    if (operands.ReadPrefixes(op).flags.opsize) return i386::builder::BuildVectorSignMask<8>(builder);
    return i386::builder::BuildVectorSignMask<4>(builder);
}

FORCE_INLINE LogicFlow OpMovmsk_Unified(LogicFuncParams) {
    return OpMovmsk_UnifiedWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

FORCE_INLINE LogicFlow OpMovnt_Sse(LogicFuncParams) {
    // 0F 2B: MOVNTPS / MOVNTPD (66)
    uint8_t reg = (operand_modrm >> 3) & 7;
    simde__m128 src = state->ctx.xmm[reg];
    if (!WriteModRM<simde__m128, OpOnTLBMiss::RetryRestartable, 16>(state, gpr, op, operand_modrm, src, utlb))
        return LogicFlow::RetryMemoryOp;
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpMovntdq(LogicFuncParams) {
    // 66 0F E7: MOVNTDQ
    uint8_t reg = (operand_modrm >> 3) & 7;
    simde__m128 val = state->ctx.xmm[reg];
    if (!WriteModRM<simde__m128, OpOnTLBMiss::RetryRestartable, 16>(state, gpr, op, operand_modrm, val, utlb))
        return LogicFlow::RetryMemoryOp;
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpMovnti(LogicFuncParams) {
    // 0F C3: MOVNTI m32, r32
    uint8_t reg = (operand_modrm >> 3) & 7;
    uint32_t r_val = gpr.GetReg(state, reg);
    uint32_t addr = ComputeLinearAddress(state, gpr, op);
    if (!WriteMem<uint32_t, OpOnTLBMiss::RetryRestartable>(state, gpr, addr, r_val, utlb, op))
        return LogicFlow::RetryMemoryOp;
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpMaskmovdqu(LogicFuncParams) {
    // 66 0F F7: MASKMOVDQU xmm1, xmm2
    // Complex Block: fail_on_tlb_miss = false
    if (DeferI386MultipleStores(state)) return LogicFlow::ExitOnCurrentEIP;
    simde__m128i val = simde_mm_castps_si128(state->ctx.xmm[(operand_modrm >> 3) & 7]);
    simde__m128i mask = simde_mm_castps_si128(state->ctx.xmm[operand_modrm & 7]);

    uint32_t addr = gpr.GetReg(state, fiberish::EDI);

    alignas(16) uint8_t v[16], m[16];
    std::memcpy(v, &val, 16);
    std::memcpy(m, &mask, 16);

    for (int i = 0; i < 16; ++i) {
        if (m[i] & 0x80) {
            // Blocking write
            // Returns std::unexpected on fatal fault
            if (!WriteMem<uint8_t, OpOnTLBMiss::BlockingRestartable>(state, gpr, addr + i, v[i], utlb, op)) {
                return LogicFlow::ExitOnCurrentEIP;
            }
        }
    }
    return LogicFlow::Continue;
}

// Groups for 0F 6F/7F etc.
FORCE_INLINE LogicFlow OpGroup_Mov6F(LogicFuncParams) {
    if (GetPrefixes(op).flags.opsize) {  // 66: MOVDQA
        return OpMovdqa_Load(LogicPassParams);
    } else if (GetPrefixes(op).flags.rep) {  // F3: MOVDQU
        return OpMovdqu_Load(LogicPassParams);
    } else {  // None: MOVQ
        return OpMovq_Load(LogicPassParams);
    }
}

FORCE_INLINE LogicFlow OpGroup_Mov7F(LogicFuncParams) {
    if (GetPrefixes(op).flags.opsize) {  // 66: MOVDQA
        return OpMovdqa_Store(LogicPassParams);
    } else if (GetPrefixes(op).flags.rep) {  // F3: MOVDQU
        return OpMovdqu_Store(LogicPassParams);
    } else {  // None: MOVQ
        return OpMovq_Store(LogicPassParams);
    }
}

template <class Operands>
FORCE_INLINE LogicFlow OpGroup_Mov12WithOperands(LogicFuncParams, const Operands& operands) {
    if (operands.ReadPrefixes(op).flags.opsize) {  // 66: MOVLPD (Load)
        return OpMovlpd_Load(LogicPassParams);
    } else if (operands.ReadPrefixes(op).flags.rep) {  // F3: MOVSLDUP
        return OpDup_Sse_Lo(LogicPassParams, operands);
    } else if (operands.ReadPrefixes(op).flags.repne) {  // F2: MOVDDUP
        return OpDup_Sse_Lo(LogicPassParams, operands);
    } else if ((operand_modrm >> 6) == 3) {  // None + reg/reg: MOVHLPS
        return OpMovhlps_Reg(LogicPassParams);
    } else {  // None: MOVLPS (Load)
        return OpMovlps_Load(LogicPassParams);
    }
}

FORCE_INLINE LogicFlow OpGroup_Mov12(LogicFuncParams) {
    return OpGroup_Mov12WithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpGroup_Mov13WithOperands(LogicFuncParams, const Operands& operands) {
    if (operands.ReadPrefixes(op).flags.opsize) {  // 66: MOVLPD (Store)
        return OpMovlpd_Store(LogicPassParams);
    } else {  // None: MOVLPS (Store)
        return OpMovlps_Store(LogicPassParams);
    }
}

FORCE_INLINE LogicFlow OpGroup_Mov13(LogicFuncParams) {
    return OpGroup_Mov13WithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpGroup_Mov16WithOperands(LogicFuncParams, const Operands& operands) {
    if (operands.ReadPrefixes(op).flags.opsize) {  // 66: MOVHPD (Load)
        return OpMovhpd_Load(LogicPassParams);
    } else if (operands.ReadPrefixes(op).flags.rep) {  // F3: MOVSHDUP
        return OpDup_Sse_Hi(LogicPassParams, operands);
    } else if ((operand_modrm >> 6) == 3) {  // None + reg/reg: MOVLHPS
        return OpMovlhps_Reg(LogicPassParams);
    } else {  // None: MOVHPS (Load)
        return OpMovhps_Load(LogicPassParams);
    }
}

FORCE_INLINE LogicFlow OpGroup_Mov16(LogicFuncParams) {
    return OpGroup_Mov16WithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpGroup_Mov17WithOperands(LogicFuncParams, const Operands& operands) {
    if (operands.ReadPrefixes(op).flags.opsize) {  // 66: MOVHPD (Store)
        return OpMovhpd_Store(LogicPassParams);
    } else {  // None: MOVHPS (Store)
        return OpMovhps_Store(LogicPassParams);
    }
}

FORCE_INLINE LogicFlow OpGroup_Mov17(LogicFuncParams) {
    return OpGroup_Mov17WithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

#define FIBERCPU_BIND_VECTOR_SSE_MOV
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_VECTOR_SSE_MOV

}  // namespace op

}  // namespace fiberish
