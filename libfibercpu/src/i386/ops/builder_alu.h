#pragma once

#include <cstdint>

#include "i386/decoder.h"

namespace fiberish::i386::builder {

// The binary operations follow the legacy ALU opcode and Group 1 extension order.
enum class AluOperation : uint8_t { Add, Or, Adc, Sbb, And, Subtract, Xor, Compare, Test, Increment, Decrement };

enum class AluOperand : uint8_t { Rm, Register, Accumulator, Immediate, One };
enum class AluInput : uint8_t { Destination, Source };
enum class AluFlags : uint8_t { Add, Subtract, Logic, CarryAdd, CarrySubtract, Increment, Decrement };

template <AluOperation operation>
inline constexpr bool AluWrites = operation != AluOperation::Compare && operation != AluOperation::Test;

template <AluOperation operation>
inline constexpr auto AluFlagKind = [] {
    if constexpr (operation == AluOperation::Add) return AluFlags::Add;
    if constexpr (operation == AluOperation::Subtract || operation == AluOperation::Compare) return AluFlags::Subtract;
    if constexpr (operation == AluOperation::Adc) return AluFlags::CarryAdd;
    if constexpr (operation == AluOperation::Sbb) return AluFlags::CarrySubtract;
    if constexpr (operation == AluOperation::Increment) return AluFlags::Increment;
    if constexpr (operation == AluOperation::Decrement) return AluFlags::Decrement;
    return AluFlags::Logic;
}();

template <AluOperation operation>
inline constexpr bool AluConsumesCarry = operation == AluOperation::Adc || operation == AluOperation::Sbb;

template <AluOperation operation, AluOperand destination, class Builder, class Value>
FORCE_INLINE auto FinishAlu(Builder& builder, Value left, Value right) {
    if constexpr (destination == AluOperand::Rm && AluConsumesCarry<operation> &&
                  requires { builder.template CarryRmw<operation>(left, right); }) {
        // A native carry RMW can use a checked write target and an out-of-line slow path.
        return builder.template CarryRmw<operation>(left, right);
    } else {
        const auto result = builder.template Compute<operation>(left, right);
        if constexpr (AluWrites<operation>) {
            const auto status = builder.template Write<destination>(result);
            if (!builder.Succeeded(status)) return status;
        }
        // A faulting write leaves the old flags visible.
        return builder.template CommitFlags<operation>();
    }
}

template <AluOperation operation, AluOperand destination, AluOperand source, class Builder>
FORCE_INLINE auto BuildAlu(Builder& builder) {
    builder.template Begin<operation, destination, source>();
    if constexpr (source == AluOperand::Rm) {
        const auto right = builder.template Read<source, AluInput::Source>();
        if (!right) return builder.ReadFailed();
        const auto left = builder.template Read<destination, AluInput::Destination>();
        if (!left) return builder.ReadFailed();
        return FinishAlu<operation, destination>(builder, *left, *right);
    } else {
        const auto left = builder.template Read<destination, AluInput::Destination>();
        if (!left) return builder.ReadFailed();
        const auto right = builder.template Read<source, AluInput::Source>();
        if (!right) return builder.ReadFailed();
        return FinishAlu<operation, destination>(builder, *left, *right);
    }
}

template <class Visit, class Result>
FORCE_INLINE Result VisitBinaryAlu(uint8_t encoding, Visit&& visit, Result unsupported) {
    switch (static_cast<AluOperation>(encoding)) {
        case AluOperation::Add:
            return visit.template operator()<AluOperation::Add>();
        case AluOperation::Or:
            return visit.template operator()<AluOperation::Or>();
        case AluOperation::Adc:
            return visit.template operator()<AluOperation::Adc>();
        case AluOperation::Sbb:
            return visit.template operator()<AluOperation::Sbb>();
        case AluOperation::And:
            return visit.template operator()<AluOperation::And>();
        case AluOperation::Subtract:
            return visit.template operator()<AluOperation::Subtract>();
        case AluOperation::Xor:
            return visit.template operator()<AluOperation::Xor>();
        case AluOperation::Compare:
            return visit.template operator()<AluOperation::Compare>();
        default:
            return unsupported;
    }
}

}  // namespace fiberish::i386::builder
