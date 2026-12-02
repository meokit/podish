#pragma once

#include <cassert>
#include <cstring>
#include <span>

#include "aarch64/builder_integer_native.h"

namespace fiberish::aarch64::detail {

static_assert(offsetof(State, sp) == offsetof(State, x) + 31 * sizeof(uint64_t));

inline uint64_t ReadRegister(const State& state, unsigned reg, unsigned width, bool use_sp = false) {
    assert(reg <= 31);
    if (!use_sp && reg == 31) return 0;
    // Index the state representation so X31 reaches SP without indexing
    // past the end of the X0-X30 array.
    const auto bytes = std::as_bytes(std::span{&state, 1});
    uint64_t value;
    std::memcpy(&value, bytes.data() + offsetof(State, x) + reg * sizeof(value), sizeof(value));
    return value & Ones(width);
}

inline void WriteRegister(State& state, unsigned reg, unsigned width, uint64_t value, bool use_sp = false) {
    assert(reg <= 31);
    if (!use_sp && reg == 31) return;
    value &= Ones(width);
    const auto bytes = std::as_writable_bytes(std::span{&state, 1});
    std::memcpy(bytes.data() + offsetof(State, x) + reg * sizeof(value), &value, sizeof(value));
}

struct ScalarRegisters {
    State& state;

    FIBERCPU_FORCE_INLINE uint64_t Read(unsigned reg, unsigned width, bool use_sp = false) const {
        return ReadRegister(state, reg, width, use_sp);
    }

    FIBERCPU_FORCE_INLINE void Write(unsigned reg, unsigned width, uint64_t value, bool use_sp = false) const {
        WriteRegister(state, reg, width, value, use_sp);
    }
};

// Hot kernels update the continuation arguments until dispatch publishes them.
struct HotRegisters {
    State& state;
#define A64_PIN_FIELD(reg, slot) uint64_t& pin_##slot;
    FIBERCPU_AARCH64_FOR_EACH_PIN(A64_PIN_FIELD)
#undef A64_PIN_FIELD

    FIBERCPU_FORCE_INLINE uint64_t Read(unsigned reg, unsigned width, bool use_sp = false) const {
#define A64_PIN_READ(id, slot) reg == id && (id != 31 || use_sp) ? pin_##slot:
        const auto value = FIBERCPU_AARCH64_FOR_EACH_PIN(A64_PIN_READ) ReadRegister(state, reg, 64, use_sp);
#undef A64_PIN_READ
        return value & Ones(width);
    }

    FIBERCPU_FORCE_INLINE void Write(unsigned reg, unsigned width, uint64_t value, bool use_sp = false) const {
#define A64_PIN_WRITE(id, slot)              \
    if (reg == id && (id != 31 || use_sp)) { \
        pin_##slot = value & Ones(width);    \
        return;                              \
    }
        FIBERCPU_AARCH64_FOR_EACH_PIN(A64_PIN_WRITE)
#undef A64_PIN_WRITE
        WriteRegister(state, reg, width, value, use_sp);
    }
};

constexpr bool WritesIntegerNZCV(const DecodedInstruction& op) {
    switch (op.kind) {
        case Kind::AddSubImmediate:
        case Kind::AddSubShifted:
        case Kind::AddSubExtended:
        case Kind::AddSubCarry:
            return (op.operation & 1) != 0;
        case Kind::LogicalImmediate:
        case Kind::LogicalShifted:
            return (op.operation & 3) == 3;
        case Kind::ConditionalCompare:
            return true;
        default:
            return false;
    }
}

constexpr bool IsConditionalBranch(Kind kind) { return kind >= Kind::BranchCondition && kind <= Kind::TestBranch; }

inline void BindBlockOperands(DecodedInstruction& op, uint64_t pc) {
    if (!HasBlockTarget(op.kind)) return;
    const auto base = op.kind == Kind::Address && op.operation ? pc & ~uint64_t{4095} : pc;
    op.target_pc = base + op.immediate;
}

template <Kind kind>
FIBERCPU_FORCE_INLINE uint64_t BlockTarget(const DecodedInstruction& op) {
    if constexpr (HasBlockTarget(kind)) return op.target_pc;
    return 0;
}

constexpr bool IsRotateImmediate(const DecodedInstruction& op) { return op.kind == Kind::Extract && op.rn == op.rm; }

constexpr unsigned PackBitfieldShifts(unsigned width, unsigned r, unsigned s) {
    // Align bit S to the top of the register, extract with a signed or
    // unsigned shift, then move a wrapping field to its insertion position.
    const bool wraps = s < r;
    const auto left = width - 1 - s;
    const auto right = left + (wraps ? 0 : r);
    const auto position = wraps ? width - r : 0;
    return left | (right << 6) | (position << 12);
}

template <Kind kind, unsigned fixed_width = 0, int fixed_operation = -1, int fixed_shift = -1, bool write_nzcv = true,
          bool bound_pc = false, IntegerForm form = IntegerForm::Default, class Registers>
FIBERCPU_FORCE_INLINE StepResult IntegerKernel(const Registers& registers, const DecodedInstruction& op, uint64_t pc,
                                               uint32_t& nzcv, uint64_t bound_target = 0) {
    static_assert(HasBuilderInteger(kind) || HasBuilderControl(kind));
    static_assert(form == IntegerForm::Default ||
                  (form == IntegerForm::InlineLogical64 && kind == Kind::LogicalImmediate && fixed_width == 64) ||
                  ((form == IntegerForm::Uxtb || form == IntegerForm::Uxtw) && kind == Kind::AddSubExtended) ||
                  (form == IntegerForm::RotateRight && kind == Kind::Extract) ||
                  (form == IntegerForm::BitfieldShifts && kind == Kind::Bitfield));
    if constexpr (HasBlockTarget(kind) && !bound_pc) {
        const auto base =
            kind == Kind::Address && (fixed_operation < 0 ? op.operation : fixed_operation) ? pc & ~uint64_t{4095} : pc;
        bound_target = base + op.immediate;
    }
    NativeIntegerBuilder<fixed_width, fixed_operation, fixed_shift, form, Registers> builder{registers, op, pc,
                                                                                             bound_target, nzcv};
    if constexpr (HasBuilderControl(kind))
        BuildControl<kind>(builder);
    else
        BuildInteger<kind, !write_nzcv>(builder);
    return builder.result;
}

template <Kind kind, unsigned fixed_width = 0, int fixed_operation = -1, int fixed_shift = -1, bool write_nzcv = true,
          IntegerForm form = IntegerForm::Default, bool TouchesPin = true>
FIBERCPU_FORCE_INLINE StepResult HotInteger(State& state, const DecodedInstruction& op, uint64_t pc,
                                            uint64_t bound_target, uint32_t& nzcv A64_HOT_PIN_REF) {
    if constexpr (TouchesPin) {
        const HotRegisters registers{state A64_HANDLER_PIN_ARGS};
        return IntegerKernel<kind, fixed_width, fixed_operation, fixed_shift, write_nzcv, true, form>(
            registers, op, pc, nzcv, bound_target);
    } else {
        return IntegerKernel<kind, fixed_width, fixed_operation, fixed_shift, write_nzcv, true, form>(
            ScalarRegisters{state}, op, pc, nzcv, bound_target);
    }
}

}  // namespace fiberish::aarch64::detail
