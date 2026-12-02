#pragma once
// SSE/SSE2 Type Conversions
// Auto-generated from ops.cpp refactoring

#include <simde/x86/sse.h>

#include <cstring>

#include "i386/dispatch.h"
#include "i386/exec_utils.h"
#include "i386/ops.h"
#include "i386/ops/builder_vector_native.h"
#include "state.h"

namespace fiberish {
namespace op {

// Conversions must use the guest's RC/DAZ and explicitly accumulate guest flags.
// Host casts/SIMDe conversions otherwise inherit host rounding, can invoke C++
// out-of-range conversion UB, and never update Context::mxcsr. Work from IEEE bits
// so even an SNaN is classified without performing a host floating-point operation.
template <int FractionBits, int ExponentBits>
FORCE_INLINE uint32_t SseFloatBitsToInt32(uint64_t bits, uint32_t mxcsr, bool truncate, uint32_t& exceptions) {
    constexpr uint64_t fraction_mask = (uint64_t{1} << FractionBits) - 1;
    constexpr uint32_t exponent_mask = (uint32_t{1} << ExponentBits) - 1;
    constexpr int bias = (1 << (ExponentBits - 1)) - 1;
    const bool negative = ((bits >> (FractionBits + ExponentBits)) & 1) != 0;
    const uint32_t exponent = static_cast<uint32_t>(bits >> FractionBits) & exponent_mask;
    uint64_t significand = bits & fraction_mask;
    if (exponent == exponent_mask) {
        exceptions |= 1;  // IE: any NaN or infinity is invalid for integer conversion.
        return 0x80000000u;
    }
    if (exponent == 0 && (significand == 0 || (mxcsr & 0x40))) return 0;  // Zero or DAZ.
    const int power = (exponent == 0 ? 1 : static_cast<int>(exponent)) - bias;
    if (power > 31) {
        exceptions |= 1;
        return 0x80000000u;
    }
    if (exponent != 0) significand |= uint64_t{1} << FractionBits;
    uint64_t magnitude;
    bool inexact = false, above_half = false, exactly_half = false;
    if (power >= FractionBits) {
        magnitude = significand << (power - FractionBits);
    } else {
        const int shift = FractionBits - power;
        if (shift >= 64) {
            magnitude = 0;
            inexact = significand != 0;
        } else {
            magnitude = significand >> shift;
            const uint64_t remainder = significand & ((uint64_t{1} << shift) - 1);
            const uint64_t halfway = uint64_t{1} << (shift - 1);
            inexact = remainder != 0;
            above_half = remainder > halfway;
            exactly_half = remainder == halfway;
        }
    }
    const uint32_t rounding = truncate ? 3 : ((mxcsr >> 13) & 3);
    const bool increment = rounding == 0   ? (above_half || (exactly_half && (magnitude & 1)))
                           : rounding == 1 ? (inexact && negative)
                           : rounding == 2 ? (inexact && !negative)
                                           : false;
    magnitude += increment;
    if (magnitude > (negative ? 0x80000000ull : 0x7FFFFFFFull)) {
        // An invalid conversion does not additionally report precision for this lane.
        exceptions |= 1;
        return 0x80000000u;
    }
    if (inexact) exceptions |= 0x20;  // PE, including nonzero subnormals when DAZ is clear.
    const uint32_t result = static_cast<uint32_t>(magnitude);
    return negative ? 0u - result : result;
}

FORCE_INLINE uint32_t SseInt32ToSingleBits(uint32_t bits, uint32_t mxcsr, uint32_t& exceptions) {
    const bool negative = (bits >> 31) != 0;
    const uint32_t magnitude = negative ? 0u - bits : bits;
    if (magnitude == 0) return 0;
    int power = 0;
    for (uint32_t scan = magnitude; scan > 1; scan >>= 1) ++power;
    uint32_t significand;
    if (power <= 23) {
        significand = magnitude << (23 - power);
    } else {
        const int shift = power - 23;
        significand = magnitude >> shift;
        const uint32_t remainder = magnitude & ((1u << shift) - 1);
        const uint32_t halfway = 1u << (shift - 1);
        const uint32_t rounding = (mxcsr >> 13) & 3;
        const bool increment = rounding == 0   ? (remainder > halfway || (remainder == halfway && (significand & 1)))
                               : rounding == 1 ? (remainder != 0 && negative)
                               : rounding == 2 ? (remainder != 0 && !negative)
                                               : false;
        if (remainder != 0) exceptions |= 0x20;
        significand += increment;
        if (significand == (1u << 24)) {
            significand >>= 1;
            ++power;
        }
    }
    return (negative ? 0x80000000u : 0) | (static_cast<uint32_t>(power + 127) << 23) | (significand & 0x7FFFFF);
}

FORCE_INLINE bool SseCommitConversionExceptions(EmuState* state, GprCache& gpr, uint32_t exceptions) {
    const uint32_t masks = (state->ctx.mxcsr >> 7) & 0x3F;
    // Unmasked invalid has priority over precision from other packed lanes.
    if ((exceptions & 1) && !(masks & 1)) exceptions &= ~0x20u;
    state->ctx.mxcsr |= exceptions;
    if ((exceptions & ~masks) == 0) return true;
    state->fault_vector = 19;  // #XM: do not commit any destination lane/register.
    if (!gpr.WithCanonical(state, [&] { return state->hooks.on_interrupt(state, 19); }))
        state->status = EmuStatus::Fault;
    return false;
}

struct NativeSseConversionBuilder : i386::builder::NativeVectorBuilder {
    FORCE_INLINE auto ReadConversionDword() const {
        return ReadModRM<uint32_t, OpOnTLBMiss::Restart>(state, gpr, op, modrm, utlb);
    }

    template <i386::builder::VectorForm form>
    FORCE_INLINE LogicFlow ConvertIntToVectorScalar(uint32_t value) const {
        if constexpr (form == i386::builder::VectorForm::ScalarF64) {
            const auto destination = simde_mm_castps_pd(ReadVectorReg(VectorReg()));
            return WriteVectorReg(VectorReg(), simde_mm_castpd_ps(simde_mm_cvtsi32_sd(destination, int32_t(value))));
        } else {
            uint32_t exceptions = 0;
            const auto result = SseInt32ToSingleBits(value, state->ctx.mxcsr, exceptions);
            if (!SseCommitConversionExceptions(state, gpr, exceptions)) return LogicFlow::ExitOnCurrentEIP;
            std::memcpy(&state->ctx.xmm[VectorReg()], &result, sizeof(result));
            return LogicFlow::Continue;
        }
    }

    template <i386::builder::VectorForm form, bool truncate>
    FORCE_INLINE LogicFlow ConvertVectorScalarToInt(simde__m128 source) const {
        uint32_t exceptions = 0;
        uint32_t result;
        if constexpr (form == i386::builder::VectorForm::ScalarF64) {
            uint64_t bits;
            std::memcpy(&bits, &source, sizeof(bits));
            result = SseFloatBitsToInt32<52, 11>(bits, state->ctx.mxcsr, truncate, exceptions);
        } else {
            uint32_t bits;
            std::memcpy(&bits, &source, sizeof(bits));
            result = SseFloatBitsToInt32<23, 8>(bits, state->ctx.mxcsr, truncate, exceptions);
        }
        if (!SseCommitConversionExceptions(state, gpr, exceptions)) return LogicFlow::ExitOnCurrentEIP;
        return WriteVectorGpr(VectorReg(), result);
    }
};

FORCE_INLINE LogicFlow InvalidSseConversion(EmuState* state, GprCache& gpr) {
    state->fault_vector = 6;
    if (!gpr.WithCanonical(state, [&] { return state->hooks.on_invalid_opcode(state); }))
        state->status = EmuStatus::Fault;
    return LogicFlow::ExitOnCurrentEIP;
}

template <class Operands>
FORCE_INLINE LogicFlow OpCvt_2AWithOperands(LogicFuncParams, const Operands& operands) {
    using i386::builder::VectorForm;
    NativeSseConversionBuilder builder{{state, gpr, op, utlb, operand_modrm}};
    const auto prefixes = operands.ReadPrefixes(op).flags;
    if (prefixes.repne) return i386::builder::BuildIntToVectorScalar<VectorForm::ScalarF64>(builder);
    if (prefixes.rep) return i386::builder::BuildIntToVectorScalar<VectorForm::ScalarF32>(builder);
    // The original opcode path attempts the integer read before reporting #UD.
    if (!builder.ReadConversionDword()) return builder.RestartVectorRead();
    return InvalidSseConversion(state, gpr);
}

FORCE_INLINE LogicFlow OpCvt_2A(LogicFuncParams) {
    return OpCvt_2AWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <bool Truncate, class Operands = OperandSpec::Dynamic>
FORCE_INLINE LogicFlow OpCvtScalarToInt32(LogicFuncParams, const Operands& operands = {}) {
    using i386::builder::VectorForm;
    NativeSseConversionBuilder builder{{state, gpr, op, utlb, operand_modrm}};
    const auto prefixes = operands.ReadPrefixes(op).flags;
    if (prefixes.repne) return i386::builder::BuildVectorScalarToInt<VectorForm::ScalarF64, Truncate>(builder);
    if (prefixes.rep) return i386::builder::BuildVectorScalarToInt<VectorForm::ScalarF32, Truncate>(builder);
    return InvalidSseConversion(state, gpr);
}

#define FIBERCPU_BIND_OPS_SSE_CVT_IMPL_0
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_OPS_SSE_CVT_IMPL_0

template <class Operands>
FORCE_INLINE LogicFlow OpCvt_5AWithOperands(LogicFuncParams, const Operands& operands) {
    using i386::builder::VectorConversion;
    i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
    const auto prefixes = operands.ReadPrefixes(op).flags;
    if (prefixes.opsize) return i386::builder::BuildVectorConvert<VectorConversion::PackedDoubleToSingle>(builder);
    if (prefixes.repne) return i386::builder::BuildVectorConvert<VectorConversion::ScalarDoubleToSingle>(builder);
    if (prefixes.rep) return i386::builder::BuildVectorConvert<VectorConversion::ScalarSingleToDouble>(builder);
    return i386::builder::BuildVectorConvert<VectorConversion::PackedSingleToDouble>(builder);
}

FORCE_INLINE LogicFlow OpCvt_5A(LogicFuncParams) {
    return OpCvt_5AWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpCvt_5BWithOperands(LogicFuncParams, const Operands& operands) {
    // 0F 5B: CVTDQ2PS / CVTPS2DQ (66) / CVTTPS2DQ (F3)
    uint8_t reg = (operand_modrm >> 3) & 7;
    simde__m128* dest_ptr = &state->ctx.xmm[reg];
    auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
    if (!src_res) return LogicFlow::RestartMemoryOp;
    simde__m128 src = *src_res;

    uint32_t input[4], result[4], exceptions = 0;
    std::memcpy(input, &src, sizeof(input));
    if (operands.ReadPrefixes(op).flags.opsize || operands.ReadPrefixes(op).flags.rep) {
        // 66: CVTPS2DQ; F3: CVTTPS2DQ. Accumulate before committing any lane.
        for (int lane = 0; lane < 4; ++lane)
            result[lane] = SseFloatBitsToInt32<23, 8>(input[lane], state->ctx.mxcsr,
                                                      !operands.ReadPrefixes(op).flags.opsize, exceptions);
    } else {
        // 0F: CVTDQ2PS
        for (int lane = 0; lane < 4; ++lane)
            result[lane] = SseInt32ToSingleBits(input[lane], state->ctx.mxcsr, exceptions);
    }
    if (!SseCommitConversionExceptions(state, gpr, exceptions)) return LogicFlow::ExitOnCurrentEIP;
    std::memcpy(dest_ptr, result, sizeof(result));
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpCvt_5B(LogicFuncParams) {
    return OpCvt_5BWithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

template <class Operands>
FORCE_INLINE LogicFlow OpCvt_E6WithOperands(LogicFuncParams, const Operands& operands) {
    // 0F E6: CVTPD2DQ (F2) / CVTDQ2PD (F3) / CVTTPD2DQ (66)
    uint8_t reg = (operand_modrm >> 3) & 7;
    simde__m128* dest_ptr = &state->ctx.xmm[reg];

    if (operands.ReadPrefixes(op).flags.opsize) {
        // 66: CVTTPD2DQ (Truncate xmm/m128 -> xmm)
        auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
        if (!src_res) return LogicFlow::RestartMemoryOp;
        uint64_t input[2];
        uint32_t result[4] = {}, exceptions = 0;
        std::memcpy(input, &*src_res, sizeof(input));
        for (int lane = 0; lane < 2; ++lane)
            result[lane] = SseFloatBitsToInt32<52, 11>(input[lane], state->ctx.mxcsr, true, exceptions);
        if (!SseCommitConversionExceptions(state, gpr, exceptions)) return LogicFlow::ExitOnCurrentEIP;
        std::memcpy(dest_ptr, result, sizeof(result));

    } else if (operands.ReadPrefixes(op).flags.rep) {
        i386::builder::NativeVectorBuilder builder{state, gpr, op, utlb, operand_modrm};
        return i386::builder::BuildVectorConvert<i386::builder::VectorConversion::DwordsToPackedDouble>(builder);

    } else if (operands.ReadPrefixes(op).flags.repne) {
        // F2: CVTPD2DQ (xmm/m128 -> xmm)
        auto src_res = ReadModRM<simde__m128, OpOnTLBMiss::Restart, 16>(state, gpr, op, operand_modrm, utlb);
        if (!src_res) return LogicFlow::RestartMemoryOp;
        uint64_t input[2];
        uint32_t result[4] = {}, exceptions = 0;
        std::memcpy(input, &*src_res, sizeof(input));
        for (int lane = 0; lane < 2; ++lane)
            result[lane] = SseFloatBitsToInt32<52, 11>(input[lane], state->ctx.mxcsr, false, exceptions);
        if (!SseCommitConversionExceptions(state, gpr, exceptions)) return LogicFlow::ExitOnCurrentEIP;
        std::memcpy(dest_ptr, result, sizeof(result));
    } else {
        state->fault_vector = 6;
        if (!gpr.WithCanonical(state, [&] { return state->hooks.on_invalid_opcode(state); })) {
            state->status = EmuStatus::Fault;
        }
        return LogicFlow::ExitOnCurrentEIP;
    }
    return LogicFlow::Continue;
}

FORCE_INLINE LogicFlow OpCvt_E6(LogicFuncParams) {
    return OpCvt_E6WithOperands(LogicPassParams, OperandSpec::Dynamic{});
}

#define FIBERCPU_BIND_VECTOR_SSE_CVT
#include "instruction_kernel_bindings.inc"
#undef FIBERCPU_BIND_VECTOR_SSE_CVT

}  // namespace op

}  // namespace fiberish
