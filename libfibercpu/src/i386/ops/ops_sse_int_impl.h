#pragma once
// SSE2 Integer Operations
// Auto-generated from ops.cpp refactoring

#include <simde/x86/sse2.h>

#include <cstring>

#include "i386/dispatch.h"
#include "i386/exec_utils.h"
#include "i386/ops.h"
#include "i386/ops/builder_vector_native.h"
#include "state.h"

namespace fiberish {

namespace op {

FORCE_INLINE simde__m128i MakeShiftCount128(uint8_t imm8) { return simde_mm_cvtsi32_si128(static_cast<int32_t>(imm8)); }

// NEON variable shifts use signed counts; clamp the unsigned x86 low qword
// before SIMDe can negate/narrow it (notably for bit 63 set).
FORCE_INLINE simde__m128i ClampShiftCount128(simde__m128i count) {
    uint64_t low;
    std::memcpy(&low, &count, sizeof(low));
    return simde_mm_cvtsi32_si128(static_cast<int32_t>(low > 64 ? 64 : low));
}

// Shifts
template <bool IsGroup>
FORCE_INLINE LogicFlow OpPsllw_Sse_Internal(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    if constexpr (!IsGroup) {  // PSLLW xmm, xmm/m128
        simde__m128i count;
        auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
        if (!src_res) return LogicFlow::RestartMemoryOp;
        count = ClampShiftCount128(simde_mm_castps_si128(*src_res));
        simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
        state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_sll_epi16(dst, count));
        return LogicFlow::Continue;
    }

    reg = operand_modrm & 7;  // Group 0F 71 /6 uses ModRM.rm as destination
    alignas(16) uint16_t lanes[8];
    std::memcpy(lanes, &state->ctx.xmm[reg], sizeof(lanes));
    if (imm > 15) {
        std::memset(lanes, 0, sizeof(lanes));
    } else {
        for (auto& lane : lanes) {
            lane = static_cast<uint16_t>(lane << imm);
        }
    }
    std::memcpy(&state->ctx.xmm[reg], lanes, sizeof(lanes));
    return LogicFlow::Continue;
}

template <bool IsGroup>
FORCE_INLINE LogicFlow OpPslld_Sse_Internal(LogicFuncParams) {
    uint8_t dst_idx;
    simde__m128i count;
    if constexpr (IsGroup) {  // Group 13
        dst_idx = operand_modrm & 7;
        count = MakeShiftCount128(imm);
    } else {  // 0F F2
        dst_idx = (operand_modrm >> 3) & 7;
        auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
        if (!src_res) return LogicFlow::RestartMemoryOp;
        count = ClampShiftCount128(simde_mm_castps_si128(*src_res));
    }
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[dst_idx]);
    state->ctx.xmm[dst_idx] = simde_mm_castsi128_ps(simde_mm_sll_epi32(dst, count));
    return LogicFlow::Continue;
}

template <bool IsGroup>
FORCE_INLINE LogicFlow OpPsllq_Sse_Internal(LogicFuncParams) {
    uint8_t dst_idx;
    simde__m128i count;
    if constexpr (IsGroup) {  // Group 14 /6
        dst_idx = operand_modrm & 7;
        count = MakeShiftCount128(imm);
    } else {  // 0F F3
        dst_idx = (operand_modrm >> 3) & 7;
        auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
        if (!src_res) return LogicFlow::RestartMemoryOp;
        count = ClampShiftCount128(simde_mm_castps_si128(*src_res));
    }
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[dst_idx]);
    state->ctx.xmm[dst_idx] = simde_mm_castsi128_ps(simde_mm_sll_epi64(dst, count));
    return LogicFlow::Continue;
}

template <bool IsGroup>
FORCE_INLINE LogicFlow OpPsraw_Sse_Internal(LogicFuncParams) {
    uint8_t dst_idx;
    simde__m128i count;
    if constexpr (IsGroup) {  // Group 12 /4
        dst_idx = operand_modrm & 7;
        count = MakeShiftCount128(imm);
    } else {  // 0F E1
        dst_idx = (operand_modrm >> 3) & 7;
        auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
        if (!src_res) return LogicFlow::RestartMemoryOp;
        count = ClampShiftCount128(simde_mm_castps_si128(*src_res));
    }
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[dst_idx]);
    state->ctx.xmm[dst_idx] = simde_mm_castsi128_ps(simde_mm_sra_epi16(dst, count));
    return LogicFlow::Continue;
}

template <bool IsGroup>
FORCE_INLINE LogicFlow OpPsrad_Sse_Internal(LogicFuncParams) {
    uint8_t dst_idx;
    simde__m128i count;
    if constexpr (IsGroup) {  // Group 13 /4
        dst_idx = operand_modrm & 7;
        count = MakeShiftCount128(imm);
    } else {  // 0F E2
        dst_idx = (operand_modrm >> 3) & 7;
        auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
        if (!src_res) return LogicFlow::RestartMemoryOp;
        count = ClampShiftCount128(simde_mm_castps_si128(*src_res));
    }
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[dst_idx]);
    state->ctx.xmm[dst_idx] = simde_mm_castsi128_ps(simde_mm_sra_epi32(dst, count));
    return LogicFlow::Continue;
}

template <bool IsGroup>
FORCE_INLINE LogicFlow OpPsrlw_Sse_Internal(LogicFuncParams) {
    uint8_t dst_idx;
    simde__m128i count;
    if constexpr (IsGroup) {  // Group 12 /2
        dst_idx = operand_modrm & 7;
        count = MakeShiftCount128(imm);
    } else {  // 0F D1
        dst_idx = (operand_modrm >> 3) & 7;
        auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
        if (!src_res) return LogicFlow::RestartMemoryOp;
        count = ClampShiftCount128(simde_mm_castps_si128(*src_res));
    }
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[dst_idx]);
    state->ctx.xmm[dst_idx] = simde_mm_castsi128_ps(simde_mm_srl_epi16(dst, count));
    return LogicFlow::Continue;
}

template <bool IsGroup>
FORCE_INLINE LogicFlow OpPsrld_Sse_Internal(LogicFuncParams) {
    uint8_t dst_idx;
    simde__m128i count;
    if constexpr (IsGroup) {  // Group 13 /2
        dst_idx = operand_modrm & 7;
        count = MakeShiftCount128(imm);
    } else {  // 0F D2
        dst_idx = (operand_modrm >> 3) & 7;
        auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
        if (!src_res) return LogicFlow::RestartMemoryOp;
        count = ClampShiftCount128(simde_mm_castps_si128(*src_res));
    }
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[dst_idx]);
    state->ctx.xmm[dst_idx] = simde_mm_castsi128_ps(simde_mm_srl_epi32(dst, count));
    return LogicFlow::Continue;
}

template <bool IsGroup>
FORCE_INLINE LogicFlow OpPsrlq_Sse_Internal(LogicFuncParams) {
    uint8_t dst_idx;
    simde__m128i count;
    if constexpr (IsGroup) {  // Group 14 /2
        dst_idx = operand_modrm & 7;
        count = MakeShiftCount128(imm);
    } else {  // 0F D3
        dst_idx = (operand_modrm >> 3) & 7;
        auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
        if (!src_res) return LogicFlow::RestartMemoryOp;
        count = ClampShiftCount128(simde_mm_castps_si128(*src_res));
    }
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[dst_idx]);
    state->ctx.xmm[dst_idx] = simde_mm_castsi128_ps(simde_mm_srl_epi64(dst, count));
    return LogicFlow::Continue;
}

// Logical
FORCE_INLINE LogicFlow OpPand_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::And, i386::builder::VectorForm::Bits>(builder);
}

FORCE_INLINE LogicFlow OpPandn_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::AndNot, i386::builder::VectorForm::Bits>(
        builder);
}

FORCE_INLINE LogicFlow OpPor_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::Or, i386::builder::VectorForm::Bits>(builder);
}

FORCE_INLINE LogicFlow OpPxor_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::Xor, i386::builder::VectorForm::Bits>(builder);
}

// Arithmetic
FORCE_INLINE LogicFlow OpPaddb_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::Add, i386::builder::VectorForm::I8>(builder);
}

FORCE_INLINE LogicFlow OpPaddw_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::Add, i386::builder::VectorForm::I16>(builder);
}

FORCE_INLINE LogicFlow OpPaddd_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::Add, i386::builder::VectorForm::I32>(builder);
}

FORCE_INLINE LogicFlow OpPaddq_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::Add, i386::builder::VectorForm::I64>(builder);
}

FORCE_INLINE LogicFlow OpPsubb_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::Subtract, i386::builder::VectorForm::I8>(
        builder);
}

FORCE_INLINE LogicFlow OpPsubw_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::Subtract, i386::builder::VectorForm::I16>(
        builder);
}

FORCE_INLINE LogicFlow OpPsubd_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::Subtract, i386::builder::VectorForm::I32>(
        builder);
}

FORCE_INLINE LogicFlow OpPsubq_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::Subtract, i386::builder::VectorForm::I64>(
        builder);
}

FORCE_INLINE LogicFlow OpPmuludq_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_mul_epu32(dst, src));
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpPmaddwd_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_madd_epi16(dst, src));
    return LogicFlow::Continue;
}

// Saturated Arithmetic
FORCE_INLINE LogicFlow OpPaddusb_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_adds_epu8(dst, src));
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpPaddusw_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_adds_epu16(dst, src));
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpPaddsb_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_adds_epi8(dst, src));
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpPaddsw_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_adds_epi16(dst, src));
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpPsubusb_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_subs_epu8(dst, src));
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpPsubusw_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_subs_epu16(dst, src));
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpPsubsb_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_subs_epi8(dst, src));
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpPsubsw_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_subs_epi16(dst, src));
    return LogicFlow::Continue;
}

// Multiplications
FORCE_INLINE LogicFlow OpPmullw_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_mullo_epi16(dst, src));
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpPmulhw_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_mulhi_epi16(dst, src));
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpPmulhuw_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_mulhi_epu16(dst, src));
    return LogicFlow::Continue;
}

// Average
FORCE_INLINE LogicFlow OpPavgb_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_avg_epu8(dst, src));
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpPavgw_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_avg_epu16(dst, src));
    return LogicFlow::Continue;
}

// Sum of Absolute Differences
FORCE_INLINE LogicFlow OpPsadbw_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_sad_epu8(dst, src));
    return LogicFlow::Continue;
}

// Comparison
FORCE_INLINE LogicFlow OpPcmpeqb_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::Equal, i386::builder::VectorForm::I8>(builder);
}

FORCE_INLINE LogicFlow OpPcmpeqw_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::Equal, i386::builder::VectorForm::I16>(
        builder);
}

FORCE_INLINE LogicFlow OpPcmpeqd_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::Equal, i386::builder::VectorForm::I32>(
        builder);
}

FORCE_INLINE LogicFlow OpPcmpgtb_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::GreaterSigned, i386::builder::VectorForm::I8>(
        builder);
}

FORCE_INLINE LogicFlow OpPcmpgtw_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::GreaterSigned, i386::builder::VectorForm::I16>(
        builder);
}

FORCE_INLINE LogicFlow OpPcmpgtd_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::GreaterSigned, i386::builder::VectorForm::I32>(
        builder);
}

// Max/Min
FORCE_INLINE LogicFlow OpPmaxub_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::Max, i386::builder::VectorForm::I8>(builder);
}

FORCE_INLINE LogicFlow OpPminub_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::Min, i386::builder::VectorForm::I8>(builder);
}

FORCE_INLINE LogicFlow OpPmaxsw_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_max_epi16(dst, src));
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpPminsw_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_min_epi16(dst, src));
    return LogicFlow::Continue;
}

#define FIBERCPU_BIND_OPS_SSE_INT_IMPL_0
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_OPS_SSE_INT_IMPL_0

FORCE_INLINE LogicFlow OpPslldq_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorByteShift<true>(builder, uint8_t(imm));
}

FORCE_INLINE LogicFlow OpPsrldq_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorByteShift<false>(builder, uint8_t(imm));
}

// Shuffle/Pack/Unpack
FORCE_INLINE LogicFlow OpPshufd_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorShuffle<i386::builder::VectorShuffle::Dwords>(builder, uint8_t(imm));
}

FORCE_INLINE LogicFlow OpPshufhw_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorShuffle<i386::builder::VectorShuffle::HighWords>(builder, uint8_t(imm));
}

FORCE_INLINE LogicFlow OpPshuflw_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorShuffle<i386::builder::VectorShuffle::LowWords>(builder, uint8_t(imm));
}

FORCE_INLINE LogicFlow OpPunpckhbw_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::UnpackHigh, i386::builder::VectorForm::I8>(
        builder);
}

FORCE_INLINE LogicFlow OpPunpckhwd_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::UnpackHigh, i386::builder::VectorForm::I16>(
        builder);
}

FORCE_INLINE LogicFlow OpPunpckhdq_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::UnpackHigh, i386::builder::VectorForm::I32>(
        builder);
}

FORCE_INLINE LogicFlow OpPunpckhqdq_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::UnpackHigh, i386::builder::VectorForm::I64>(
        builder);
}

FORCE_INLINE LogicFlow OpPunpcklbw_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::UnpackLow, i386::builder::VectorForm::I8>(
        builder);
}

FORCE_INLINE LogicFlow OpPunpcklwd_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::UnpackLow, i386::builder::VectorForm::I16>(
        builder);
}

FORCE_INLINE LogicFlow OpPunpckldq_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::UnpackLow, i386::builder::VectorForm::I32>(
        builder);
}

FORCE_INLINE LogicFlow OpPunpcklqdq_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorBinary<i386::builder::VectorBinary::UnpackLow, i386::builder::VectorForm::I64>(
        builder);
}

FORCE_INLINE LogicFlow OpPacksswb_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_packs_epi16(dst, src));
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpPackssdw_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_packs_epi32(dst, src));
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpPackuswb_Sse(LogicFuncParams) {
    uint8_t reg = (operand_modrm >> 3) & 7;
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    simde__m128i src = simde_mm_castps_si128(*src_res);
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(simde_mm_packus_epi16(dst, src));
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpPextrw_Sse(LogicFuncParams) {
    // PEXTRW reg32, xmm, imm8 (0F C5)
    uint8_t reg = (operand_modrm >> 3) & 7;
    uint8_t rm = operand_modrm & 7;
    simde__m128i src = simde_mm_castps_si128(state->ctx.xmm[rm]);
    uint8_t imm_u8 = (uint8_t)imm & 7;

    uint16_t val = 0;
    switch (imm_u8) {
        case 0:
            val = simde_mm_extract_epi16(src, 0);
            break;
        case 1:
            val = simde_mm_extract_epi16(src, 1);
            break;
        case 2:
            val = simde_mm_extract_epi16(src, 2);
            break;
        case 3:
            val = simde_mm_extract_epi16(src, 3);
            break;
        case 4:
            val = simde_mm_extract_epi16(src, 4);
            break;
        case 5:
            val = simde_mm_extract_epi16(src, 5);
            break;
        case 6:
            val = simde_mm_extract_epi16(src, 6);
            break;
        case 7:
            val = simde_mm_extract_epi16(src, 7);
            break;
    }
    gpr.SetReg(state, reg, (uint32_t)val);
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpPinsrw_Sse(LogicFuncParams) {
    // PINSRW xmm, r32/m16, imm8 (0F C4)
    uint8_t reg = (operand_modrm >> 3) & 7;
    uint8_t imm_u8 = (uint8_t)imm & 7;

    int val;  // simde expects int
    if (operand_modrm >= 0xC0) {
        val = (int)(uint16_t)gpr.GetReg(state, operand_modrm & 7);
    } else {
        uint32_t addr = ComputeLinearAddress(state, gpr, op);
        auto val_res = ReadMem<uint16_t, OpOnTLBMiss::Restart>(state, gpr, addr, utlb, op);
        if (!val_res) return LogicFlow::RestartMemoryOp;
        val = (int)*val_res;
    }

    simde__m128i dst = simde_mm_castps_si128(state->ctx.xmm[reg]);
    switch (imm_u8) {
        case 0:
            dst = simde_mm_insert_epi16(dst, val, 0);
            break;
        case 1:
            dst = simde_mm_insert_epi16(dst, val, 1);
            break;
        case 2:
            dst = simde_mm_insert_epi16(dst, val, 2);
            break;
        case 3:
            dst = simde_mm_insert_epi16(dst, val, 3);
            break;
        case 4:
            dst = simde_mm_insert_epi16(dst, val, 4);
            break;
        case 5:
            dst = simde_mm_insert_epi16(dst, val, 5);
            break;
        case 6:
            dst = simde_mm_insert_epi16(dst, val, 6);
            break;
        case 7:
            dst = simde_mm_insert_epi16(dst, val, 7);
            break;
    }
    state->ctx.xmm[reg] = simde_mm_castsi128_ps(dst);
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpPmovmskb_Sse(LogicFuncParams) {
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    return i386::builder::BuildVectorSignMask<1>(builder);
}

template <class Operands>
FORCE_INLINE LogicFlow OpGroup_PshufWithOperands(LogicFuncParams, const Operands& operands) {
    // 0F 70
    if (operands.ReadPrefixes(op).flags.opsize) {  // 66: PSHUFD
        return OpPshufd_Sse(LogicPassParams);
    } else if (operands.ReadPrefixes(op).flags.repne) {  // F2: PSHUFLW
        return OpPshuflw_Sse(LogicPassParams);
    } else if (operands.ReadPrefixes(op).flags.rep) {  // F3: PSHUFHW
        return OpPshufhw_Sse(LogicPassParams);
    } else {
        // PSHUFW (MMX) - Not implemented
        // OpUd2(state, op);
        if (state->status == EmuStatus::Fault) return LogicFlow::ExitOnCurrentEIP;
        return LogicFlow::Continue;
    }
}

FORCE_INLINE LogicFlow OpGroup_Pshuf(LogicFuncParams) {
    return OpGroup_PshufWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

FORCE_INLINE LogicFlow OpGroup_Sse_Shift_Imm_W(LogicFuncParams) {
    // 0F 71 /r
    uint8_t sub = (operand_modrm >> 3) & 7;
    switch (sub) {
        case 2:
            return OpPsrlw_Sse_Internal<true>(LogicPassParams);
        case 4:
            return OpPsraw_Sse_Internal<true>(LogicPassParams);
        case 6:
            return OpPsllw_Sse_Internal<true>(LogicPassParams);
        default:
            return LogicFlow::Continue;  // #UD
    }
}

FORCE_INLINE LogicFlow OpGroup_Sse_Shift_Imm_D(LogicFuncParams) {
    // 0F 72 /r
    uint8_t sub = (operand_modrm >> 3) & 7;
    switch (sub) {
        case 2:
            return OpPsrld_Sse_Internal<true>(LogicPassParams);
        case 4:
            return OpPsrad_Sse_Internal<true>(LogicPassParams);
        case 6:
            return OpPslld_Sse_Internal<true>(LogicPassParams);
        default:
            return LogicFlow::Continue;
    }
}

FORCE_INLINE LogicFlow OpGroup_Sse_Shift_Imm_Q(LogicFuncParams) {
    // 0F 73 /r
    uint8_t sub = (operand_modrm >> 3) & 7;
    switch (sub) {
        case 2:
            return OpPsrlq_Sse_Internal<true>(LogicPassParams);
        case 3:
            return OpPsrldq_Sse(LogicPassParams);
        case 6:
            return OpPsllq_Sse_Internal<true>(LogicPassParams);
        case 7:
            return OpPslldq_Sse(LogicPassParams);
        default:
            return LogicFlow::Continue;
    }
}

#define FIBERCPU_BIND_VECTOR_SSE_INT
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_VECTOR_SSE_INT

}  // namespace op

}  // namespace fiberish
