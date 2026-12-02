#pragma once

#include <type_traits>

#include "aarch64/builder_integer.h"
#include "aarch64/builder_primitives.h"
#include "aarch64/integer_primitives.h"

namespace fiberish::aarch64::detail {

enum class IntegerForm { Default, Uxtb, Uxtw, RotateRight, BitfieldShifts, InlineLogical64 };

template <class U, int operation>
FIBERCPU_FORCE_INLINE U BitfieldByShifts(U source, U dest, unsigned shifts) {
    const auto left = Field(shifts, 0, 6);
    const auto right = Field(shifts, 6, 6);
    const auto position = Field(shifts, 12, 6);
    if constexpr (operation == 0) {
        using Signed = std::make_signed_t<U>;
        return U(Signed(source << left) >> right) << position;
    } else {
        const U field = ((source << left) >> right) << position;
        if constexpr (operation == 1) return field | (dest & ~((~U{0} >> right) << position));
        return field;
    }
}

// Operand selection stays compile-time for baked instructions and specialized handlers.
template <unsigned fixed_width, int fixed_operation, int fixed_shift, IntegerForm form, class Registers>
struct NativeIntegerBuilder {
    const Registers& registers;
    const DecodedInstruction& op;
    uint64_t instruction_pc;
    uint64_t target;
    uint32_t& nzcv;
    StepResult result{};

    static FIBERCPU_FORCE_INLINE uint64_t constant(uint64_t value) { return value; }

    FIBERCPU_FORCE_INLINE uint64_t operand(BuilderOperand field) const {
        switch (field) {
            case BuilderOperand::Word:
                return op.word;
            case BuilderOperand::Immediate:
                return op.immediate;
            case BuilderOperand::Mask:
                return op.mask;
            case BuilderOperand::Width:
                return fixed_width ? fixed_width : op.width;
            case BuilderOperand::Operation:
                return fixed_operation < 0 ? op.operation : fixed_operation;
            case BuilderOperand::Mode:
                return op.mode;
            case BuilderOperand::Shift:
                return fixed_shift < 0 ? op.shift : fixed_shift;
            case BuilderOperand::Rd:
                return op.rd;
            case BuilderOperand::Rn:
                return op.rn;
            case BuilderOperand::Rm:
                return op.rm;
            case BuilderOperand::Ra:
                return op.ra;
        }
        return 0;
    }

    FIBERCPU_FORCE_INLINE uint64_t bound_target() const { return target; }

    FIBERCPU_FORCE_INLINE uint64_t read_gpr(unsigned reg, bool sp) const { return registers.Read(reg, 64, sp); }
    FIBERCPU_FORCE_INLINE void write_gpr(unsigned reg, bool sp, uint64_t value) const {
        registers.Write(reg, 64, value, sp);
    }

    FIBERCPU_FORCE_INLINE uint64_t read_nzcv() const { return nzcv; }
    FIBERCPU_FORCE_INLINE void write_nzcv(uint64_t flags) const { nzcv = uint32_t(flags); }
    static FIBERCPU_FORCE_INLINE bool test_condition(uint32_t flags, unsigned condition) {
        return TestCondition(flags, condition);
    }

    FIBERCPU_FORCE_INLINE void write_link(bool link) const {
        if (link) write_gpr(30, false, instruction_pc + 4);
    }

    FIBERCPU_FORCE_INLINE void branch(bool take, uint64_t address) {
        if (take) result = Branch(address);
    }

    static FIBERCPU_FORCE_INLINE uint64_t shift(uint64_t value, unsigned mode, unsigned amount, unsigned width) {
        return amount ? Shift(value, mode, amount, width) : value;
    }

    static FIBERCPU_FORCE_INLINE uint64_t extend(uint64_t value, unsigned mode, unsigned shift, unsigned width) {
        if constexpr (form == IntegerForm::Uxtb || form == IntegerForm::Uxtw) {
            static_assert(fixed_shift == 0);
            return form == IntegerForm::Uxtb ? uint8_t(value) : uint32_t(value);
        }
        return Extend(value, mode, shift, width);
    }

    FIBERCPU_FORCE_INLINE uint64_t bitfield_shifts(uint64_t source, unsigned rd, unsigned packed) const
        requires(form == IntegerForm::BitfieldShifts)
    {
        static_assert((fixed_width == 32 || fixed_width == 64) && fixed_operation >= 0 && fixed_operation <= 2);
        using Word = std::conditional_t<fixed_width == 32, uint32_t, uint64_t>;
        const Word dest = fixed_operation == 1 ? read_gpr(rd, false) : 0;
        return BitfieldByShifts<Word, fixed_operation>(Word(source), dest, packed);
    }

    static FIBERCPU_FORCE_INLINE uint64_t rotate_extract(uint64_t value, unsigned shift)
        requires(form == IntegerForm::RotateRight)
    {
        static_assert(fixed_width == 32 || fixed_width == 64);
        if constexpr (fixed_width == 32) return std::rotr(uint32_t(value), int(shift));
        return std::rotr(value, int(shift));
    }

    template <bool use_carry, bool write_flags>
    FIBERCPU_FORCE_INLINE uint64_t add_sub(uint64_t left, uint64_t right, unsigned width, bool subtract,
                                           bool set_flags) const {
        return AddSub<use_carry, write_flags>(nzcv, left, right, width, subtract, set_flags);
    }

    template <bool write_flags>
    FIBERCPU_FORCE_INLINE uint64_t logical(uint64_t left, uint64_t right, unsigned operation, unsigned width) const {
        switch (operation) {
            case 1:
                return left | right;
            case 2:
                return left ^ right;
            case 3:
                return AndWithFlags<write_flags>(nzcv, left, right, width);
            default:
                return left & right;
        }
    }

    static FIBERCPU_FORCE_INLINE uint64_t data_one_source(uint64_t value, unsigned operation, unsigned width) {
        return DataOneSource(value, operation, width);
    }

    static FIBERCPU_FORCE_INLINE uint64_t data_two_source(uint64_t left, uint64_t right, unsigned operation,
                                                          unsigned width) {
        return DataTwoSource(left, right, operation, width);
    }

    FIBERCPU_FORCE_INLINE uint64_t multiply(uint64_t left, uint64_t right, unsigned operation, bool subtract,
                                            unsigned width) const {
        if (operation == 2) return BuilderSMulHigh(left, right);
        if (operation == 6) return BuilderUMulHigh(left, right);
        uint64_t product;
        if (operation == 1)
            product = uint64_t(Signed(left, 32) * Signed(right, 32));
        else if (operation == 5)
            product = uint64_t(uint32_t(left)) * uint32_t(right);
        else
            product = left * right;
        const auto accum = registers.Read(op.ra, width);
        return subtract ? accum - product : accum + product;
    }

    template <class Yes, class No>
    static FIBERCPU_FORCE_INLINE uint64_t select_lazy(bool condition, const Yes& yes, const No& no) {
        return condition ? yes() : no();
    }

    static FIBERCPU_FORCE_INLINE uint64_t add(uint64_t a, uint64_t b) { return a + b; }
    static FIBERCPU_FORCE_INLINE uint64_t sub(uint64_t a, uint64_t b) { return a - b; }
    static FIBERCPU_FORCE_INLINE uint64_t bit_and(uint64_t a, uint64_t b) { return a & b; }
    static FIBERCPU_FORCE_INLINE uint64_t bit_or(uint64_t a, uint64_t b) { return a | b; }
    static FIBERCPU_FORCE_INLINE uint64_t bit_xor(uint64_t a, uint64_t b) { return a ^ b; }
    static FIBERCPU_FORCE_INLINE uint64_t bit_not(uint64_t a) { return ~a; }
    static FIBERCPU_FORCE_INLINE uint64_t eq(uint64_t a, uint64_t b) { return a == b; }
    static FIBERCPU_FORCE_INLINE uint64_t ne(uint64_t a, uint64_t b) { return a != b; }
    static FIBERCPU_FORCE_INLINE uint64_t ule(uint64_t a, uint64_t b) { return a <= b; }
    static FIBERCPU_FORCE_INLINE uint64_t shl(uint64_t a, uint64_t b) { return a << (b & 63); }
    static FIBERCPU_FORCE_INLINE uint64_t lsr(uint64_t a, uint64_t b) { return a >> (b & 63); }
    static FIBERCPU_FORCE_INLINE uint64_t asr(uint64_t a, uint64_t b) {
        return uint64_t(std::bit_cast<int64_t>(a) >> (b & 63));
    }
    static FIBERCPU_FORCE_INLINE uint64_t select(bool condition, uint64_t yes, uint64_t no) {
        return condition ? yes : no;
    }
};

}  // namespace fiberish::aarch64::detail
