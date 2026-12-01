#pragma once

#include <type_traits>

#include "../decoder.h"
#include "builder_common.h"

namespace fiberish::i386::builder {

struct RegisterOperand {
    uint8_t number;
};

struct ModRmOperand {
    uint8_t encoding;
};

struct ImmediateOperand {
    uint32_t bits;
};

struct MoffsOperand {
    uint32_t displacement;
    uint8_t segment;
};

template <class T, class Builder, class Source, class Destination>
FORCE_INLINE auto BuildMove(Builder& builder, Source src, Destination dst) {
    return builder.template WithValue<T>(
        src, [&](auto value) FIBERCPU_BUILDER_INLINE { return builder.template Write<T>(dst, value); });
}

template <class Source, class Destination, class Builder>
FORCE_INLINE auto BuildMoveExtend(Builder& builder, ModRmOperand src, RegisterOperand dst) {
    using ReadType = std::make_unsigned_t<Source>;
    return builder.template WithValue<ReadType>(src, [&](auto value) FIBERCPU_BUILDER_INLINE {
        return builder.template Write<Destination>(dst, builder.template Extend<Source, Destination>(value));
    });
}

template <class T, class Builder>
FORCE_INLINE auto BuildLea(Builder& builder, RegisterOperand dst) {
    return builder.template Write<T>(dst, builder.EffectiveAddress());
}

template <class T, class Builder, class Source>
FORCE_INLINE auto BuildPush(Builder& builder, Source src) {
    return builder.template WithValue<T>(
        src, [&](auto value) FIBERCPU_BUILDER_INLINE { return builder.template PushValue<T>(value); });
}

template <class T, class Builder>
FORCE_INLINE auto BuildPop(Builder& builder, RegisterOperand dst) {
    return builder.template WithPop<T>([&](auto value)
                                           FIBERCPU_BUILDER_INLINE { return builder.template Write<T>(dst, value); });
}

template <class T, bool SignExtendedByte, class Builder>
FORCE_INLINE auto BuildPushImmediate(Builder& builder, uint32_t bits) {
    if constexpr (SignExtendedByte) bits = uint32_t(int32_t(int8_t(bits)));
    return BuildPush<T>(builder, ImmediateOperand{bits});
}

template <class T, class Builder>
FORCE_INLINE auto BuildLeave(Builder& builder) {
    return builder.template WithFramePop<T>(
        [&](auto value) FIBERCPU_BUILDER_INLINE { return builder.template Write<T>(RegisterOperand{EBP}, value); });
}

template <class T, class Builder, class Target>
FORCE_INLINE auto BuildCallRelative(Builder& builder, uint32_t return_address, Target target) {
    return builder.Then(BuildPush<T>(builder, ImmediateOperand{return_address}),
                        [&]() FIBERCPU_BUILDER_INLINE { return builder.JumpRelative(static_cast<T>(target())); });
}

template <class T, class Builder, class ReturnAddress>
FORCE_INLINE auto BuildCallIndirect(Builder& builder, ModRmOperand src, ReturnAddress return_address) {
    return builder.template WithValue<T>(src, [&](auto target) FIBERCPU_BUILDER_INLINE {
        auto saved = builder.SaveBranchTarget(target);
        return builder.Then(BuildPush<T>(builder, ImmediateOperand{return_address()}),
                            [&]() FIBERCPU_BUILDER_INLINE { return builder.JumpIndirect(saved); });
    });
}

template <class T, class Builder>
FORCE_INLINE auto BuildJumpIndirect(Builder& builder, ModRmOperand src) {
    return builder.template WithValue<T>(
        src, [&](auto target) FIBERCPU_BUILDER_INLINE { return builder.JumpIndirect(target); });
}

template <class T, bool AdjustStack, class Builder>
FORCE_INLINE auto BuildReturn(Builder& builder, uint16_t adjustment) {
    return builder.template WithPop<T>(
        [&](auto target) FIBERCPU_BUILDER_INLINE { return builder.template ReturnTo<AdjustStack>(target); },
        AdjustStack ? adjustment : 0);
}

template <class Source, class Destination, class Builder>
FORCE_INLINE auto BuildSignExtendAccumulator(Builder& builder) {
    using ReadType = std::make_unsigned_t<Source>;
    return builder.template WithValue<ReadType>(RegisterOperand{EAX}, [&](auto value) FIBERCPU_BUILDER_INLINE {
        return builder.template Write<Destination>(RegisterOperand{EAX},
                                                   builder.template Extend<Source, Destination>(value));
    });
}

template <class T, class Builder>
FORCE_INLINE auto BuildSignFillAccumulator(Builder& builder) {
    return builder.template WithValue<T>(RegisterOperand{EAX}, [&](auto value) FIBERCPU_BUILDER_INLINE {
        return builder.template Write<T>(RegisterOperand{EDX}, builder.template SignMask<T>(value));
    });
}

template <class T, class Builder, class Destination>
FORCE_INLINE auto BuildExchange(Builder& builder, Destination rm, RegisterOperand reg) {
    return builder.template WithExchangeValue<T>(rm, [&](auto old_rm) FIBERCPU_BUILDER_INLINE {
        auto saved = builder.SaveExchangeValue(old_rm);
        return builder.template WithValue<T>(reg, [&](auto old_reg) FIBERCPU_BUILDER_INLINE {
            return builder.Then(builder.template WriteExchange<T>(rm, old_reg), [&]() FIBERCPU_BUILDER_INLINE {
                return builder.template Write<T>(reg, builder.RestoreExchangeValue(saved));
            });
        });
    });
}

template <class Builder, class Condition, class Target>
FORCE_INLINE auto BuildConditionalBranch(Builder& builder, Condition condition, Target target) {
    return builder.When(condition, [&]() FIBERCPU_BUILDER_INLINE { return builder.JumpRelative(target()); });
}

template <class T, class Builder, class Condition>
FORCE_INLINE auto BuildConditionalMove(Builder& builder, Condition condition, ModRmOperand src, RegisterOperand dst) {
    // A memory source is read and checked even if the condition is false.
    return builder.template WithValue<T>(
        src, [&](auto value) FIBERCPU_BUILDER_INLINE { return builder.template WriteIf<T>(condition, dst, value); });
}

template <class Builder, class Condition>
FORCE_INLINE auto BuildSetCondition(Builder& builder, Condition condition, ModRmOperand dst) {
    return builder.template Write<uint8_t>(dst, builder.ConditionValue(condition));
}

}  // namespace fiberish::i386::builder
