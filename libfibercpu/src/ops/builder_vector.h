#pragma once

#include <array>
#include <cstdint>

#include "builder_common.h"

namespace fiberish::i386::builder {

enum class VectorForm { Bits, I8, I16, I32, I64, PackedF32, PackedF64, ScalarF32, ScalarF64 };
enum class VectorBinary {
    Add,
    Subtract,
    Multiply,
    Divide,
    Min,
    Max,
    And,
    AndNot,
    Or,
    Xor,
    Equal,
    GreaterSigned,
    UnpackLow,
    UnpackHigh
};
enum class VectorShuffle { Float32, Float64, Dwords, LowWords, HighWords };
enum class VectorDuplicate { LowDouble, LowSingle, HighSingle };
enum class VectorConversion {
    PackedSingleToDouble,
    PackedDoubleToSingle,
    ScalarSingleToDouble,
    ScalarDoubleToSingle,
    DwordsToPackedDouble
};

template <VectorForm form>
inline constexpr bool ScalarVector = form == VectorForm::ScalarF32 || form == VectorForm::ScalarF64;

template <VectorBinary operation, VectorForm form, class Builder>
FORCE_INLINE auto BuildVectorBinary(Builder& builder) {
    auto source = builder.template ReadVectorSource<form, true>();
    if (!source) return builder.RestartVectorRead();
    const auto destination = builder.ReadVectorReg(builder.VectorReg());
    if constexpr (operation == VectorBinary::Min &&
                  (ScalarVector<form> || form == VectorForm::PackedF32 || form == VectorForm::PackedF64)) {
        // MIN and MAX select the source on ties (including signed zeros)
        // and unordered comparisons, independently for each active lane.
        return builder.WriteVectorReg(builder.VectorReg(),
                                      builder.template SelectOrderedVector<form, true>(destination, *source));
    } else if constexpr (operation == VectorBinary::Max &&
                         (ScalarVector<form> || form == VectorForm::PackedF32 || form == VectorForm::PackedF64)) {
        return builder.WriteVectorReg(builder.VectorReg(),
                                      builder.template SelectOrderedVector<form, false>(destination, *source));
    } else {
        return builder.WriteVectorReg(builder.VectorReg(),
                                      builder.template ComputeVectorBinary<operation, form>(destination, *source));
    }
}

template <VectorForm form, class Builder>
FORCE_INLINE auto BuildVectorSquareRoot(Builder& builder) {
    auto source = builder.template ReadVectorSource<form, true>();
    if (!source) return builder.RestartVectorRead();
    if constexpr (ScalarVector<form>) {
        const auto destination = builder.ReadVectorReg(builder.VectorReg());
        return builder.WriteVectorReg(builder.VectorReg(),
                                      builder.template ScalarVectorSquareRoot<form>(destination, *source));
    } else {
        return builder.WriteVectorReg(builder.VectorReg(), builder.template PackedVectorSquareRoot<form>(*source));
    }
}

// Prefix-bearing FP opcodes use the same operand widths and lane semantics in
// both backends. Some interpreter opcodes historically give 66 priority over a
// simultaneous F2/F3; preserve their behavior for ambiguous encodings.
template <bool packed_first = false, class Build>
FORCE_INLINE auto BuildVectorFpForm(bool p66, bool pf3, bool pf2, Build&& build) {
    if constexpr (packed_first) {
        if (p66) return build.template operator()<VectorForm::PackedF64>();
    }
    if (pf2) return build.template operator()<VectorForm::ScalarF64>();
    if (pf3) return build.template operator()<VectorForm::ScalarF32>();
    if (p66) return build.template operator()<VectorForm::PackedF64>();
    return build.template operator()<VectorForm::PackedF32>();
}

template <VectorForm form, bool aligned, class Builder>
FORCE_INLINE auto BuildVectorLoad(Builder& builder) {
    auto source = builder.template ReadVectorSource<form, aligned, true>();
    if (!source) return builder.RestartVectorRead();
    if constexpr (ScalarVector<form>) {
        // A scalar memory load clears the high lanes. Register moves keep them.
        if (!builder.VectorSourceIsMemory())
            return builder.WriteVectorReg(
                builder.VectorReg(),
                builder.template MoveLowVector<form>(builder.ReadVectorReg(builder.VectorReg()), *source));
    }
    return builder.WriteVectorReg(builder.VectorReg(), *source);
}

template <VectorForm form, bool aligned, class Builder>
FORCE_INLINE auto BuildVectorStore(Builder& builder) {
    const auto value = builder.ReadVectorReg(builder.VectorReg());
    if (builder.VectorSourceIsMemory()) return builder.template WriteVectorMemory<form, aligned>(value);
    if constexpr (ScalarVector<form>) {
        return builder.WriteVectorReg(
            builder.VectorRm(), builder.template MoveLowVector<form>(builder.ReadVectorReg(builder.VectorRm()), value));
    } else {
        return builder.WriteVectorReg(builder.VectorRm(), value);
    }
}

template <VectorShuffle shape>
inline constexpr unsigned ShuffleLaneBytes =
    shape == VectorShuffle::Float64                                           ? 8
    : (shape == VectorShuffle::LowWords || shape == VectorShuffle::HighWords) ? 2
                                                                              : 4;

template <VectorShuffle shape>
constexpr auto ShuffleLanes(uint8_t immediate) {
    constexpr auto lanes_per_vector = 16 / ShuffleLaneBytes<shape>;
    std::array<uint8_t, lanes_per_vector> lanes{};
    if constexpr (shape == VectorShuffle::Float64) {
        lanes[0] = immediate & 1;
        lanes[1] = 2 + ((immediate >> 1) & 1);
    } else if constexpr (shape == VectorShuffle::Float32 || shape == VectorShuffle::Dwords) {
        for (unsigned i = 0; i < lanes_per_vector; ++i) {
            const unsigned input = shape == VectorShuffle::Float32 && i >= 2 ? lanes_per_vector : 0;
            lanes[i] = uint8_t(input + ((immediate >> (2 * i)) & 3));
        }
    } else {
        constexpr unsigned offset = shape == VectorShuffle::HighWords ? 4 : 0;
        for (unsigned i = 0; i < lanes_per_vector; ++i) lanes[i] = uint8_t(i);
        for (unsigned i = 0; i < 4; ++i) lanes[offset + i] = uint8_t(offset + ((immediate >> (2 * i)) & 3));
    }
    return lanes;
}

template <VectorShuffle shape, class Builder>
FORCE_INLINE auto BuildVectorShuffle(Builder& builder, uint8_t immediate) {
    auto source = builder.template ReadVectorSource<VectorForm::Bits, true>();
    if (!source) return builder.RestartVectorRead();
    const auto left = [&]() FIBERCPU_BUILDER_INLINE {
        if constexpr (shape == VectorShuffle::Float32 || shape == VectorShuffle::Float64)
            return builder.ReadVectorReg(builder.VectorReg());
        else
            return *source;
    }();
    return builder.WriteVectorReg(builder.VectorReg(), builder.template ShuffleVector<ShuffleLaneBytes<shape>>(
                                                           left, *source, ShuffleLanes<shape>(immediate)));
}

template <bool left, class Builder>
FORCE_INLINE auto BuildVectorByteShift(Builder& builder, uint8_t count) {
    if (count == 0) return builder.FinishVector();
    const auto zero = builder.ZeroVector();
    if (count >= 16) return builder.WriteVectorReg(builder.VectorRm(), zero);
    std::array<uint8_t, 16> lanes{};
    for (int i = 0; i < 16; ++i) {
        const int input = left ? i - count : i + count;
        lanes[i] = uint8_t(input >= 0 && input < 16 ? input : 16);
    }
    return builder.WriteVectorReg(
        builder.VectorRm(), builder.template ShuffleVector<1>(builder.ReadVectorReg(builder.VectorRm()), zero, lanes));
}

template <unsigned lane_bytes, class Builder>
FORCE_INLINE auto BuildVectorSignMask(Builder& builder) {
    const auto source = builder.ReadVectorReg(builder.VectorRm());
    return builder.WriteVectorGpr(builder.VectorReg(), builder.template VectorSignMask<lane_bytes>(source));
}

template <unsigned destination_half, bool memory_only = false, class Builder>
FORCE_INLINE auto BuildVectorHalfLoad(Builder& builder) {
    const auto destination = builder.ReadVectorReg(builder.VectorReg());
    if (memory_only || builder.VectorSourceIsMemory()) {
        auto result = builder.template ReadVectorHalf<destination_half>(destination);
        if (!result) return builder.RestartVectorRead();
        return builder.WriteVectorReg(builder.VectorReg(), *result);
    }
    return builder.WriteVectorReg(builder.VectorReg(),
                                  builder.template MoveVectorHalf<destination_half, 1 - destination_half>(
                                      destination, builder.ReadVectorReg(builder.VectorRm())));
}

template <unsigned source_half, class Builder>
FORCE_INLINE auto BuildVectorHalfStore(Builder& builder) {
    return builder.template WriteVectorHalf<source_half>(builder.ReadVectorReg(builder.VectorReg()));
}

template <VectorDuplicate shape, class Builder>
FORCE_INLINE auto BuildVectorDuplicate(Builder& builder) {
    if constexpr (shape == VectorDuplicate::LowDouble) {
        if (builder.VectorSourceIsMemory()) {
            auto result = builder.ReadSplatDouble();
            if (!result) return builder.RestartVectorRead();
            return builder.WriteVectorReg(builder.VectorReg(), *result);
        }
    }
    auto source = builder.template ReadVectorSource<VectorForm::Bits, false>();
    if (!source) return builder.RestartVectorRead();
    return builder.WriteVectorReg(builder.VectorReg(), builder.template DuplicateVector<shape>(*source));
}

template <class Builder>
FORCE_INLINE auto BuildVectorMovdLoad(Builder& builder) {
    auto result = builder.ReadDwordZero();
    if (!result) return builder.RestartVectorRead();
    return builder.WriteVectorReg(builder.VectorReg(), *result);
}

template <class Builder>
FORCE_INLINE auto BuildVectorMovdStore(Builder& builder) {
    const auto value = builder.ReadVectorReg(builder.VectorReg());
    if (builder.VectorSourceIsMemory()) return builder.template WriteVectorMemory<VectorForm::ScalarF32, false>(value);
    return builder.WriteVectorGpr(builder.VectorRm(), builder.LowVectorDword(value));
}

template <class Builder>
FORCE_INLINE auto BuildVectorMovqLoad(Builder& builder) {
    auto source = builder.template ReadVectorSource<VectorForm::ScalarF64, false, true>();
    if (!source) return builder.RestartVectorRead();
    if (builder.VectorSourceIsMemory()) return builder.WriteVectorReg(builder.VectorReg(), *source);
    return builder.WriteVectorReg(builder.VectorReg(), builder.ZeroVectorHigh(*source));
}

template <class Builder>
FORCE_INLINE auto BuildVectorMovqStore(Builder& builder) {
    const auto value = builder.ReadVectorReg(builder.VectorReg());
    if (builder.VectorSourceIsMemory()) return builder.template WriteVectorMemory<VectorForm::ScalarF64, false>(value);
    return builder.WriteVectorReg(builder.VectorRm(), builder.ZeroVectorHigh(value));
}

template <VectorConversion conversion, class Builder>
FORCE_INLINE auto BuildVectorConvert(Builder& builder) {
    if constexpr (conversion == VectorConversion::ScalarSingleToDouble ||
                  conversion == VectorConversion::ScalarDoubleToSingle) {
        constexpr auto input =
            conversion == VectorConversion::ScalarSingleToDouble ? VectorForm::ScalarF32 : VectorForm::ScalarF64;
        auto source = builder.template ReadVectorSource<input, false>();
        if (!source) return builder.RestartVectorRead();
        const auto destination = builder.ReadVectorReg(builder.VectorReg());
        return builder.WriteVectorReg(builder.VectorReg(),
                                      builder.template ConvertVectorScalar<conversion>(destination, *source));
    } else {
        const auto source = [&]() FIBERCPU_BUILDER_INLINE {
            if constexpr (conversion == VectorConversion::PackedDoubleToSingle)
                return builder.template ReadVectorSource<VectorForm::PackedF64, true>();
            else
                return builder.ReadVectorLow64();
        }();
        if (!source) return builder.RestartVectorRead();
        return builder.WriteVectorReg(builder.VectorReg(), builder.template ConvertVectorPacked<conversion>(*source));
    }
}

template <VectorForm form, class Builder>
FORCE_INLINE auto BuildIntToVectorScalar(Builder& builder) {
    auto source = builder.ReadConversionDword();
    if (!source) return builder.RestartVectorRead();
    return builder.template ConvertIntToVectorScalar<form>(*source);
}

template <VectorForm form, bool truncate, class Builder>
FORCE_INLINE auto BuildVectorScalarToInt(Builder& builder) {
    auto source = builder.template ReadVectorSource<form, false>();
    if (!source) return builder.RestartVectorRead();
    return builder.template ConvertVectorScalarToInt<form, truncate>(*source);
}

template <VectorForm form, class Builder>
FORCE_INLINE auto BuildVectorScalarCompare(Builder& builder) {
    builder.BeforeVectorCompare();
    auto source = builder.template ReadVectorSource<form, false>();
    if (!source) return builder.RestartVectorRead();
    if (!builder.VectorCompareFlagsLive()) return builder.FinishVector();
    const auto destination = builder.ReadVectorReg(builder.VectorReg());
    return builder.template CompareVectorScalars<form>(destination, *source);
}

}  // namespace fiberish::i386::builder
