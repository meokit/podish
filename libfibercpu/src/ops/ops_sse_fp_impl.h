#pragma once
// SSE/SSE2 Floating Point Operations
// Auto-generated from ops.cpp refactoring

#include <simde/x86/sse.h>

#include "../dispatch.h"
#include "../exec_utils.h"
#include "../ops.h"
#include "../state.h"
#include "builder_vector_native.h"

namespace fiberish {

FORCE_INLINE simde__m128d Helper_CmpPD(simde__m128d a, simde__m128d b, uint8_t pred) {
    switch (pred & 7) {
        case 0:
            return simde_mm_cmpeq_pd(a, b);
        case 1:
            return simde_mm_cmplt_pd(a, b);
        case 2:
            return simde_mm_cmple_pd(a, b);
        case 3:
            return simde_mm_cmpunord_pd(a, b);
        case 4:
            return simde_mm_cmpneq_pd(a, b);
        case 5:
            return simde_mm_cmpnlt_pd(a, b);
        case 6:
            return simde_mm_cmpnle_pd(a, b);
        case 7:
            return simde_mm_cmpord_pd(a, b);
    }
    return a;
}

FORCE_INLINE simde__m128d Helper_CmpSD(simde__m128d a, simde__m128d b, uint8_t pred) {
    switch (pred & 7) {
        case 0:
            return simde_mm_cmpeq_sd(a, b);
        case 1:
            return simde_mm_cmplt_sd(a, b);
        case 2:
            return simde_mm_cmple_sd(a, b);
        case 3:
            return simde_mm_cmpunord_sd(a, b);
        case 4:
            return simde_mm_cmpneq_sd(a, b);
        case 5:
            return simde_mm_cmpnlt_sd(a, b);
        case 6:
            return simde_mm_cmpnle_sd(a, b);
        case 7:
            return simde_mm_cmpord_sd(a, b);
    }
    return a;
}

FORCE_INLINE simde__m128 Helper_CmpPS(simde__m128 a, simde__m128 b, uint8_t pred) {
    switch (pred & 7) {
        case 0:
            return simde_mm_cmpeq_ps(a, b);
        case 1:
            return simde_mm_cmplt_ps(a, b);
        case 2:
            return simde_mm_cmple_ps(a, b);
        case 3:
            return simde_mm_cmpunord_ps(a, b);
        case 4:
            return simde_mm_cmpneq_ps(a, b);
        case 5:
            return simde_mm_cmpnlt_ps(a, b);
        case 6:
            return simde_mm_cmpnle_ps(a, b);
        case 7:
            return simde_mm_cmpord_ps(a, b);
    }
    return a;
}

FORCE_INLINE simde__m128 Helper_CmpSS(simde__m128 a, simde__m128 b, uint8_t pred) {
    switch (pred & 7) {
        case 0:
            return simde_mm_cmpeq_ss(a, b);
        case 1:
            return simde_mm_cmplt_ss(a, b);
        case 2:
            return simde_mm_cmple_ss(a, b);
        case 3:
            return simde_mm_cmpunord_ss(a, b);
        case 4:
            return simde_mm_cmpneq_ss(a, b);
        case 5:
            return simde_mm_cmpnlt_ss(a, b);
        case 6:
            return simde_mm_cmpnle_ss(a, b);
        case 7:
            return simde_mm_cmpord_ss(a, b);
    }
    return a;
}

namespace op {

template <i386::builder::VectorBinary operation, bool packed_first, class Operands>
FORCE_INLINE LogicFlow BuildNativeVectorFpBinary(LogicFuncParams, const Operands& operands) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    const auto prefixes = operands.ReadPrefixes(op).flags;
    return i386::builder::BuildVectorFpForm<packed_first>(
        prefixes.opsize, prefixes.rep, prefixes.repne, [&]<i386::builder::VectorForm form>() FIBERCPU_BUILDER_INLINE {
            return i386::builder::BuildVectorBinary<operation, form>(builder);
        });
}

template <bool IsMin, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpMaxMin_Sse_Impl(LogicFuncParams, const Operands& operands = {}) {
    constexpr auto operation = IsMin ? i386::builder::VectorBinary::Min : i386::builder::VectorBinary::Max;
    return BuildNativeVectorFpBinary<operation, false>(LogicPassParams, operands);
}

template <class Operands>
FORCE_INLINE LogicFlow OpAdd_SseWithOperands(LogicFuncParams, const Operands& operands) {
    return BuildNativeVectorFpBinary<i386::builder::VectorBinary::Add, true>(LogicPassParams, operands);
}

FORCE_INLINE LogicFlow OpAdd_Sse(LogicFuncParams) {
    return OpAdd_SseWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpSub_SseWithOperands(LogicFuncParams, const Operands& operands) {
    return BuildNativeVectorFpBinary<i386::builder::VectorBinary::Subtract, true>(LogicPassParams, operands);
}

FORCE_INLINE LogicFlow OpSub_Sse(LogicFuncParams) {
    return OpSub_SseWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpMul_SseWithOperands(LogicFuncParams, const Operands& operands) {
    return BuildNativeVectorFpBinary<i386::builder::VectorBinary::Multiply, true>(LogicPassParams, operands);
}

FORCE_INLINE LogicFlow OpMul_Sse(LogicFuncParams) {
    return OpMul_SseWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpDiv_SseWithOperands(LogicFuncParams, const Operands& operands) {
    return BuildNativeVectorFpBinary<i386::builder::VectorBinary::Divide, true>(LogicPassParams, operands);
}

FORCE_INLINE LogicFlow OpDiv_Sse(LogicFuncParams) {
    return OpDiv_SseWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpAnd_SseWithOperands(LogicFuncParams, const Operands& operands) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::And, i386::builder::VectorForm::Bits>(builder);
}

FORCE_INLINE LogicFlow OpAnd_Sse(LogicFuncParams) {
    return OpAnd_SseWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpAndn_SseWithOperands(LogicFuncParams, const Operands& operands) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::AndNot, i386::builder::VectorForm::Bits>(
        builder);
}

FORCE_INLINE LogicFlow OpAndn_Sse(LogicFuncParams) {
    return OpAndn_SseWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpOr_SseWithOperands(LogicFuncParams, const Operands& operands) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::Or, i386::builder::VectorForm::Bits>(builder);
}

FORCE_INLINE LogicFlow OpOr_Sse(LogicFuncParams) {
    return OpOr_SseWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpXor_SseWithOperands(LogicFuncParams, const Operands& operands) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::Xor, i386::builder::VectorForm::Bits>(builder);
}

FORCE_INLINE LogicFlow OpXor_Sse(LogicFuncParams) {
    return OpXor_SseWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpCmp_SseWithOperands(LogicFuncParams, const Operands& operands) {
    uint8_t pred = (uint8_t)imm;
    uint8_t reg = (operand_modrm >> 3) & 7;
    simde__m128* dest_ptr = &state->ctx.xmm[reg];

    if (operands.ReadPrefixes(op).flags.opsize) {
        // 66 0F C2: CMPPD
        simde__m128d dest_pd = simde_mm_castps_pd(*dest_ptr);
        auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
        if (!src_res) return LogicFlow::RestartMemoryOp;
        simde__m128d src_pd = simde_mm_castps_pd(*src_res);

        simde__m128d res = Helper_CmpPD(dest_pd, src_pd, pred);
        *dest_ptr = simde_mm_castpd_ps(res);

    } else if (operands.ReadPrefixes(op).flags.repne) {
        // F2 0F C2: CMPSD
        simde__m128d dest_pd = simde_mm_castps_pd(*dest_ptr);
        simde__m128d src_pd;

        if ((operand_modrm >> 6) == 3) {
            src_pd = simde_mm_castps_pd(state->ctx.xmm[operand_modrm & 7]);
        } else {
            uint32_t addr = ComputeLinearAddress(state, gpr, op);
            auto val_res = ReadMem<uint64_t, OpOnTLBMiss::Restart>(state, gpr, addr, utlb, op);
            if (!val_res) return LogicFlow::RestartMemoryOp;
            src_pd = simde_mm_set_sd(*(double*)&(*val_res));
        }

        simde__m128d res = Helper_CmpSD(dest_pd, src_pd, pred);
        *dest_ptr = simde_mm_castpd_ps(res);

    } else if (operands.ReadPrefixes(op).flags.rep) {
        // F3 0F C2: CMPSS
        simde__m128 src;
        if ((operand_modrm >> 6) == 3) {
            src = state->ctx.xmm[operand_modrm & 7];
        } else {
            uint32_t addr = ComputeLinearAddress(state, gpr, op);
            auto val_res = ReadMem<uint32_t, OpOnTLBMiss::Restart>(state, gpr, addr, utlb, op);
            if (!val_res) return LogicFlow::RestartMemoryOp;
            src = simde_mm_set_ss(*(float*)&(*val_res));
        }
        *dest_ptr = Helper_CmpSS(*dest_ptr, src, pred);

    } else {
        // 0F C2: CMPPS
        auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
        if (!src_res) return LogicFlow::RestartMemoryOp;
        *dest_ptr = Helper_CmpPS(*dest_ptr, *src_res, pred);
    }
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpCmp_Sse(LogicFuncParams) {
    return OpCmp_SseWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

#define FIBERCPU_BIND_OPS_SSE_FP_IMPL_0
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_OPS_SSE_FP_IMPL_0

FORCE_INLINE LogicFlow OpMovAp_Load(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorLoad<i386::builder::VectorForm::Bits, true>(builder);
}

FORCE_INLINE LogicFlow OpMovAp_Store(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorStore<i386::builder::VectorForm::Bits, true>(builder);
}

template <class Operands>
FORCE_INLINE LogicFlow OpSqrt_SseWithOperands(LogicFuncParams, const Operands& operands) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    const auto prefixes = operands.ReadPrefixes(op).flags;
    return i386::builder::BuildVectorFpForm(prefixes.opsize, prefixes.rep, prefixes.repne,
                                            [&]<i386::builder::VectorForm form>() FIBERCPU_BUILDER_INLINE {
                                                return i386::builder::BuildVectorSquareRoot<form>(builder);
                                            });
}

FORCE_INLINE LogicFlow OpSqrt_Sse(LogicFuncParams) {
    return OpSqrt_SseWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

struct NativeSseCompareBuilder : i386::builder::NativeVectorBuilder {
    uint64_t& flags;

    FORCE_INLINE void BeforeVectorCompare() const {}
    FORCE_INLINE bool VectorCompareFlagsLive() const { return true; }

    template <i386::builder::VectorForm form>
    FORCE_INLINE LogicFlow CompareVectorScalars(simde__m128 destination, simde__m128 source) const {
        const auto low = [](simde__m128 value) {
            if constexpr (form == i386::builder::VectorForm::ScalarF64)
                return simde_mm_cvtsd_f64(simde_mm_castps_pd(value));
            else
                return simde_mm_cvtss_f32(value);
        };
        const auto left = low(destination);
        const auto right = low(source);
        uint32_t updated = GetFlags32(flags) & ~ARITHMETIC_FLAGS_MASK;
        if (std::isnan(left) || std::isnan(right))
            updated |= ZF_MASK | PF_MASK | CF_MASK;
        else if (left < right)
            updated |= CF_MASK;
        else if (left == right)
            updated |= ZF_MASK;
        SetFlags32AndSyncParityState(flags, updated);
        return LogicFlow::Continue;
    }
};

template <class Operands>
FORCE_INLINE LogicFlow OpUcomis_UnifiedWithOperands(LogicFuncParams, const Operands& operands) {
    using i386::builder::VectorForm;
    NativeSseCompareBuilder builder{{state, gpr, op, utlb, operand_modrm}, flags_cache};
    if (operands.ReadPrefixes(op).flags.opsize)
        return i386::builder::BuildVectorScalarCompare<VectorForm::ScalarF64>(builder);
    return i386::builder::BuildVectorScalarCompare<VectorForm::ScalarF32>(builder);
}

FORCE_INLINE LogicFlow OpUcomis_Unified(LogicFuncParams) {
    return OpUcomis_UnifiedWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

FORCE_INLINE LogicFlow OpComis_Unified(LogicFuncParams) {
    // 0F 2F: COMISS / COMISD
    return OpUcomis_Unified(LogicPassParams);
}

template <class Operands>
FORCE_INLINE LogicFlow OpRcp_SseWithOperands(LogicFuncParams, const Operands& operands) {
    // 0F 53: RCPPS / RCPSS
    uint8_t reg = (operand_modrm >> 3) & 7;
    if (operands.ReadPrefixes(op).flags.rep) {  // F3: RCPSS
        simde__m128 dst = state->ctx.xmm[reg];
        simde__m128 src;
        if ((operand_modrm >> 6) == 3) {
            src = state->ctx.xmm[operand_modrm & 7];
        } else {
            uint32_t addr = ComputeLinearAddress(state, gpr, op);
            auto val_res = ReadMem<uint32_t, OpOnTLBMiss::Restart>(state, gpr, addr, utlb, op);
            if (!val_res) return LogicFlow::RestartMemoryOp;
            src = simde_mm_set_ss(*(float*)&(*val_res));
        }
        state->ctx.xmm[reg] = simde_mm_move_ss(dst, simde_mm_rcp_ss(src));
    } else {  // RCPPS
        auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
        if (!src_res) return LogicFlow::RestartMemoryOp;
        state->ctx.xmm[reg] = simde_mm_rcp_ps(*src_res);
    }
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpRcp_Sse(LogicFuncParams) {
    return OpRcp_SseWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpRsqrt_SseWithOperands(LogicFuncParams, const Operands& operands) {
    // 0F 52: RSQRTPS / RSQRTSS
    uint8_t reg = (operand_modrm >> 3) & 7;
    if (operands.ReadPrefixes(op).flags.rep) {  // F3: RSQRTSS
        simde__m128 dst = state->ctx.xmm[reg];
        simde__m128 src;
        if ((operand_modrm >> 6) == 3) {
            src = state->ctx.xmm[operand_modrm & 7];
        } else {
            uint32_t addr = ComputeLinearAddress(state, gpr, op);
            auto val_res = ReadMem<uint32_t, OpOnTLBMiss::Restart>(state, gpr, addr, utlb, op);
            if (!val_res) return LogicFlow::RestartMemoryOp;
            src = simde_mm_set_ss(*(float*)&(*val_res));
        }
        state->ctx.xmm[reg] = simde_mm_move_ss(dst, simde_mm_rsqrt_ss(src));
    } else {  // RSQRTPS
        auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
        if (!src_res) return LogicFlow::RestartMemoryOp;
        state->ctx.xmm[reg] = simde_mm_rsqrt_ps(*src_res);
    }
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpRsqrt_Sse(LogicFuncParams) {
    return OpRsqrt_SseWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpShuf_UnifiedWithOperands(LogicFuncParams, const Operands& operands) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    using i386::builder::VectorShuffle;
    if (operands.ReadPrefixes(op).flags.opsize)
        return i386::builder::BuildVectorShuffle<VectorShuffle::Float64>(builder, uint8_t(imm));
    return i386::builder::BuildVectorShuffle<VectorShuffle::Float32>(builder, uint8_t(imm));
}

FORCE_INLINE LogicFlow OpShuf_Unified(LogicFuncParams) {
    return OpShuf_UnifiedWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpUnpckl_UnifiedWithOperands(LogicFuncParams, const Operands& operands) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    constexpr auto operation = i386::builder::VectorBinary::UnpackLow;
    if (operands.ReadPrefixes(op).flags.opsize)
        return i386::builder::BuildVectorBinary<operation, i386::builder::VectorForm::PackedF64>(builder);
    return i386::builder::BuildVectorBinary<operation, i386::builder::VectorForm::PackedF32>(builder);
}

FORCE_INLINE LogicFlow OpUnpckl_Unified(LogicFuncParams) {
    return OpUnpckl_UnifiedWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpUnpckh_UnifiedWithOperands(LogicFuncParams, const Operands& operands) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    constexpr auto operation = i386::builder::VectorBinary::UnpackHigh;
    if (operands.ReadPrefixes(op).flags.opsize)
        return i386::builder::BuildVectorBinary<operation, i386::builder::VectorForm::PackedF64>(builder);
    return i386::builder::BuildVectorBinary<operation, i386::builder::VectorForm::PackedF32>(builder);
}

FORCE_INLINE LogicFlow OpUnpckh_Unified(LogicFuncParams) {
    return OpUnpckh_UnifiedWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

#define FIBERCPU_BIND_VECTOR_SSE_FP
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_VECTOR_SSE_FP

}  // namespace op

}  // namespace fiberish
