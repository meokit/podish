#pragma once

#include <simde/x86/sse3.h>
#include <cstring>
#include <optional>
#include <type_traits>

#include "../exec_utils.h"
#include "builder_vector.h"

namespace fiberish::i386::builder {

struct NativeVectorBuilder {
    EmuState* state;
    GprCache& gpr;
    DecodedOp* op;
    mem::MicroTLB* utlb;
    uint8_t modrm;

    FORCE_INLINE uint8_t VectorReg() const { return (modrm >> 3) & 7; }
    FORCE_INLINE uint8_t VectorRm() const { return modrm & 7; }
    FORCE_INLINE bool VectorSourceIsMemory() const { return modrm < 0xC0; }

    FORCE_INLINE simde__m128 ReadVectorReg(uint8_t reg) const { return state->ctx.xmm[reg]; }

    FORCE_INLINE LogicFlow WriteVectorReg(uint8_t reg, simde__m128 value) const {
        state->ctx.xmm[reg] = value;
        return LogicFlow::Continue;
    }

    FORCE_INLINE LogicFlow RestartVectorRead() const { return LogicFlow::RestartMemoryOp; }
    FORCE_INLINE LogicFlow FinishVector() const { return LogicFlow::Continue; }

    static FORCE_INLINE simde__m128 ZeroVector() { return simde_mm_setzero_ps(); }

    template <unsigned lane_bytes>
    static FORCE_INLINE simde__m128 ShuffleVector(simde__m128 left, simde__m128 right,
                                                  const std::array<uint8_t, 16 / lane_bytes>& lanes) {
        using Lane = std::conditional_t<
            lane_bytes == 1, uint8_t,
            std::conditional_t<lane_bytes == 2, uint16_t, std::conditional_t<lane_bytes == 4, uint32_t, uint64_t>>>;
        constexpr size_t lanes_per_vector = 16 / lane_bytes;
        std::array<Lane, 2 * lanes_per_vector> source;
        std::memcpy(source.data(), &left, sizeof(left));
        std::memcpy(source.data() + lanes_per_vector, &right, sizeof(right));
        std::array<Lane, lanes_per_vector> result;
        for (size_t i = 0; i < lanes_per_vector; ++i) result[i] = source[lanes[i]];
        simde__m128 vector;
        std::memcpy(&vector, result.data(), sizeof(vector));
        return vector;
    }

    template <unsigned lane_bytes>
    static FORCE_INLINE uint32_t VectorSignMask(simde__m128 value) {
        if constexpr (lane_bytes == 1) return simde_mm_movemask_epi8(simde_mm_castps_si128(value));
        if constexpr (lane_bytes == 4) return simde_mm_movemask_ps(value);
        if constexpr (lane_bytes == 8) return simde_mm_movemask_pd(simde_mm_castps_pd(value));
    }

    FORCE_INLINE LogicFlow WriteVectorGpr(uint8_t reg, uint32_t value) const {
        gpr.SetReg(state, reg, value);
        return LogicFlow::Continue;
    }

    template <unsigned dest_half, unsigned source_half>
    static FORCE_INLINE simde__m128 MoveVectorHalf(simde__m128 destination, simde__m128 source) {
        if constexpr (dest_half == 1)
            return simde_mm_movelh_ps(destination, source);
        else if constexpr (source_half == 1)
            return simde_mm_movehl_ps(destination, source);
        else
            return MoveLowVector<VectorForm::ScalarF64>(destination, source);
    }

    template <unsigned half>
    FORCE_INLINE std::optional<simde__m128> ReadVectorHalf(simde__m128 destination) const {
        const auto addr = ComputeLinearAddress(state, gpr, op);
        const auto value = ReadMem<uint64_t, OpOnTLBMiss::Restart>(state, gpr, addr, utlb, op);
        if (!value) return std::nullopt;
        auto source = simde_mm_castsi128_ps(simde_mm_cvtsi64_si128(static_cast<int64_t>(*value)));
        return MoveVectorHalf<half, 0>(destination, source);
    }

    template <unsigned half>
    FORCE_INLINE LogicFlow WriteVectorHalf(simde__m128 source) const {
        uint64_t halves[2];
        std::memcpy(halves, &source, sizeof(source));
        const auto addr = ComputeLinearAddress(state, gpr, op);
        return WriteMem<uint64_t, OpOnTLBMiss::RetryRestartable>(state, gpr, addr, halves[half], utlb, op)
                   ? LogicFlow::Continue
                   : LogicFlow::RetryMemoryOp;
    }

    template <VectorDuplicate shape>
    static FORCE_INLINE simde__m128 DuplicateVector(simde__m128 source) {
        if constexpr (shape == VectorDuplicate::LowDouble)
            return simde_mm_castpd_ps(simde_mm_movedup_pd(simde_mm_castps_pd(source)));
        else if constexpr (shape == VectorDuplicate::LowSingle)
            return simde_mm_moveldup_ps(source);
        else
            return simde_mm_movehdup_ps(source);
    }

    FORCE_INLINE std::optional<simde__m128> ReadSplatDouble() const {
        auto source = ReadVectorSource<VectorForm::ScalarF64, false>();
        if (!source) return std::nullopt;
        return DuplicateVector<VectorDuplicate::LowDouble>(*source);
    }

    FORCE_INLINE std::optional<simde__m128> ReadDwordZero() const {
        auto value = ReadModRM<uint32_t, OpOnTLBMiss::Restart>(state, gpr, op, modrm, utlb);
        if (!value) return std::nullopt;
        return simde_mm_castsi128_ps(simde_mm_cvtsi32_si128(static_cast<int32_t>(*value)));
    }

    static FORCE_INLINE uint32_t LowVectorDword(simde__m128 source) {
        return static_cast<uint32_t>(simde_mm_cvtsi128_si32(simde_mm_castps_si128(source)));
    }

    static FORCE_INLINE simde__m128 ZeroVectorHigh(simde__m128 source) {
        return simde_mm_castsi128_ps(simde_mm_move_epi64(simde_mm_castps_si128(source)));
    }

    FORCE_INLINE std::optional<simde__m128> ReadVectorLow64() const {
        return ReadVectorSource<VectorForm::ScalarF64, false>();
    }

    template <VectorConversion conversion>
    static FORCE_INLINE simde__m128 ConvertVectorScalar(simde__m128 destination, simde__m128 source) {
        if constexpr (conversion == VectorConversion::ScalarSingleToDouble)
            return simde_mm_castpd_ps(simde_mm_cvtss_sd(simde_mm_castps_pd(destination), source));
        else
            return simde_mm_cvtsd_ss(destination, simde_mm_castps_pd(source));
    }

    template <VectorConversion conversion>
    static FORCE_INLINE simde__m128 ConvertVectorPacked(simde__m128 source) {
        if constexpr (conversion == VectorConversion::PackedDoubleToSingle)
            return simde_mm_cvtpd_ps(simde_mm_castps_pd(source));
        else if constexpr (conversion == VectorConversion::DwordsToPackedDouble)
            return simde_mm_castpd_ps(simde_mm_cvtepi32_pd(simde_mm_castps_si128(source)));
        else
            return simde_mm_castpd_ps(simde_mm_cvtps_pd(source));
    }

    template <VectorForm form, bool aligned, bool move = false>
    FORCE_INLINE std::optional<simde__m128> ReadVectorSource() const {
        if constexpr (ScalarVector<form>) {
            if (!VectorSourceIsMemory()) return ReadVectorReg(VectorRm());
            const uint32_t address = ComputeLinearAddress(state, gpr, op);
            if constexpr (form == VectorForm::ScalarF64) {
                const auto value = ReadMem<double, OpOnTLBMiss::Restart>(state, gpr, address, utlb, op);
                if (value) return simde_mm_castpd_ps(simde_mm_set_sd(*value));
            } else {
                const auto value = ReadMem<float, OpOnTLBMiss::Restart>(state, gpr, address, utlb, op);
                if (value) return simde_mm_set_ss(*value);
            }
        } else {
            const auto value =
                ReadModRM<simde__m128, OpOnTLBMiss::Restart, aligned ? 16 : 1>(state, gpr, op, modrm, utlb);
            if (value) return *value;
        }
        return std::nullopt;
    }

    template <VectorForm form>
    static FORCE_INLINE simde__m128 MoveLowVector(simde__m128 destination, simde__m128 source) {
        if constexpr (form == VectorForm::ScalarF64)
            return simde_mm_castpd_ps(simde_mm_move_sd(simde_mm_castps_pd(destination), simde_mm_castps_pd(source)));
        else
            return simde_mm_move_ss(destination, source);
    }

    template <VectorForm form, bool aligned>
    FORCE_INLINE LogicFlow WriteVectorMemory(simde__m128 value) const {
        const auto write = [&]() FIBERCPU_BUILDER_INLINE {
            if constexpr (ScalarVector<form>) {
                const auto addr = ComputeLinearAddress(state, gpr, op);
                if constexpr (form == VectorForm::ScalarF64) {
                    return WriteMem<double, OpOnTLBMiss::RetryRestartable>(
                        state, gpr, addr, simde_mm_cvtsd_f64(simde_mm_castps_pd(value)), utlb, op);
                } else {
                    return WriteMem<float, OpOnTLBMiss::RetryRestartable>(state, gpr, addr, simde_mm_cvtss_f32(value),
                                                                          utlb, op);
                }
            } else {
                return WriteModRM<simde__m128, OpOnTLBMiss::RetryRestartable, aligned ? 16 : 1>(state, gpr, op, modrm,
                                                                                                value, utlb);
            }
        };
        return write() ? LogicFlow::Continue : LogicFlow::RetryMemoryOp;
    }

    template <VectorForm form, bool is_min>
    static FORCE_INLINE simde__m128 SelectOrderedVector(simde__m128 destination, simde__m128 source) {
        if constexpr (form == VectorForm::ScalarF32) {
            const auto a = simde_mm_cvtss_f32(destination);
            const auto b = simde_mm_cvtss_f32(source);
            return simde_mm_move_ss(destination, simde_mm_set_ss((is_min ? a < b : a > b) ? a : b));
        } else if constexpr (form == VectorForm::ScalarF64) {
            const auto a = simde_mm_cvtsd_f64(simde_mm_castps_pd(destination));
            const auto b = simde_mm_cvtsd_f64(simde_mm_castps_pd(source));
            return simde_mm_castpd_ps(
                simde_mm_move_sd(simde_mm_castps_pd(destination), simde_mm_set_sd((is_min ? a < b : a > b) ? a : b)));
        } else if constexpr (form == VectorForm::PackedF64) {
            const auto a = simde_mm_castps_pd(destination);
            const auto b = simde_mm_castps_pd(source);
            const auto mask = is_min ? simde_mm_cmplt_pd(a, b) : simde_mm_cmpgt_pd(a, b);
            return simde_mm_castpd_ps(simde_mm_or_pd(simde_mm_and_pd(mask, a), simde_mm_andnot_pd(mask, b)));
        } else {
            return is_min ? simde_mm_min_ps(destination, source) : simde_mm_max_ps(destination, source);
        }
    }

    template <VectorForm form>
    static FORCE_INLINE simde__m128 ScalarVectorSquareRoot(simde__m128 destination, simde__m128 source) {
        if constexpr (form == VectorForm::ScalarF64)
            return simde_mm_castpd_ps(simde_mm_sqrt_sd(simde_mm_castps_pd(destination), simde_mm_castps_pd(source)));
        else
            return simde_mm_move_ss(destination, simde_mm_sqrt_ss(source));
    }

    template <VectorForm form>
    static FORCE_INLINE simde__m128 PackedVectorSquareRoot(simde__m128 source) {
        if constexpr (form == VectorForm::PackedF64)
            return simde_mm_castpd_ps(simde_mm_sqrt_pd(simde_mm_castps_pd(source)));
        else
            return simde_mm_sqrt_ps(source);
    }

    template <VectorBinary operation, VectorForm form>
    static FORCE_INLINE simde__m128 ComputeVectorBinary(simde__m128 destination, simde__m128 source) {
        if constexpr (form == VectorForm::Bits) {
            if constexpr (operation == VectorBinary::And) return simde_mm_and_ps(destination, source);
            if constexpr (operation == VectorBinary::AndNot) return simde_mm_andnot_ps(destination, source);
            if constexpr (operation == VectorBinary::Or) return simde_mm_or_ps(destination, source);
            if constexpr (operation == VectorBinary::Xor) return simde_mm_xor_ps(destination, source);
        } else if constexpr (form == VectorForm::PackedF32 || form == VectorForm::PackedF64 || ScalarVector<form>) {
#define FIBERCPU_NATIVE_FP(Op, Inst)                                                                   \
    if constexpr (operation == VectorBinary::Op) {                                                     \
        if constexpr (form == VectorForm::ScalarF64)                                                   \
            return simde_mm_castpd_ps(                                                                 \
                simde_mm_##Inst##_sd(simde_mm_castps_pd(destination), simde_mm_castps_pd(source)));    \
        if constexpr (form == VectorForm::PackedF64)                                                   \
            return simde_mm_castpd_ps(                                                                 \
                simde_mm_##Inst##_pd(simde_mm_castps_pd(destination), simde_mm_castps_pd(source)));    \
        if constexpr (form == VectorForm::ScalarF32) return simde_mm_##Inst##_ss(destination, source); \
        return simde_mm_##Inst##_ps(destination, source);                                              \
    }
            FIBERCPU_NATIVE_FP(Add, add)
            FIBERCPU_NATIVE_FP(Subtract, sub)
            FIBERCPU_NATIVE_FP(Multiply, mul)
            FIBERCPU_NATIVE_FP(Divide, div)
#undef FIBERCPU_NATIVE_FP
            if constexpr (operation == VectorBinary::UnpackLow) {
                if constexpr (form == VectorForm::PackedF64)
                    return simde_mm_castpd_ps(
                        simde_mm_unpacklo_pd(simde_mm_castps_pd(destination), simde_mm_castps_pd(source)));
                else
                    return simde_mm_unpacklo_ps(destination, source);
            }
            if constexpr (operation == VectorBinary::UnpackHigh) {
                if constexpr (form == VectorForm::PackedF64)
                    return simde_mm_castpd_ps(
                        simde_mm_unpackhi_pd(simde_mm_castps_pd(destination), simde_mm_castps_pd(source)));
                else
                    return simde_mm_unpackhi_ps(destination, source);
            }
        } else {
            const auto a = simde_mm_castps_si128(destination);
            const auto b = simde_mm_castps_si128(source);
#define FIBERCPU_NATIVE_INTEGER_LANE(Form, Op, Inst)                         \
    if constexpr (form == VectorForm::Form && operation == VectorBinary::Op) \
        return simde_mm_castsi128_ps(simde_mm_##Inst(a, b));
#define FIBERCPU_NATIVE_INTEGER_LANES(Op, Inst)         \
    FIBERCPU_NATIVE_INTEGER_LANE(I8, Op, Inst##_epi8)   \
    FIBERCPU_NATIVE_INTEGER_LANE(I16, Op, Inst##_epi16) \
    FIBERCPU_NATIVE_INTEGER_LANE(I32, Op, Inst##_epi32)
            FIBERCPU_NATIVE_INTEGER_LANES(Add, add)
            FIBERCPU_NATIVE_INTEGER_LANES(Subtract, sub)
            FIBERCPU_NATIVE_INTEGER_LANES(Equal, cmpeq)
            FIBERCPU_NATIVE_INTEGER_LANES(GreaterSigned, cmpgt)
            FIBERCPU_NATIVE_INTEGER_LANES(UnpackLow, unpacklo)
            FIBERCPU_NATIVE_INTEGER_LANES(UnpackHigh, unpackhi)
            FIBERCPU_NATIVE_INTEGER_LANE(I64, Add, add_epi64)
            FIBERCPU_NATIVE_INTEGER_LANE(I64, Subtract, sub_epi64)
            FIBERCPU_NATIVE_INTEGER_LANE(I64, UnpackLow, unpacklo_epi64)
            FIBERCPU_NATIVE_INTEGER_LANE(I64, UnpackHigh, unpackhi_epi64)
            FIBERCPU_NATIVE_INTEGER_LANE(I8, Min, min_epu8)
            FIBERCPU_NATIVE_INTEGER_LANE(I8, Max, max_epu8)
#undef FIBERCPU_NATIVE_INTEGER_LANES
#undef FIBERCPU_NATIVE_INTEGER_LANE
        }
    }
};

}  // namespace fiberish::i386::builder
