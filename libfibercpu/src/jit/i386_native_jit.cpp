#include "jit/i386_native_jit.h"

#include <array>
#include <cassert>
#include <cstddef>
#include <cstring>
#include <deque>
#include <memory>
#include <optional>
#include <type_traits>
#include <utility>
#include <vector>

#if defined(__x86_64__) || defined(_M_X64)
#include <asmjit/x86.h>
#else
#include <asmjit/a64.h>
#endif

#include "i386/dispatch.h"
#include "i386/ops/builder_alu.h"
#include "i386/ops/builder_data.h"
#include "i386/ops/builder_multiply.h"
#include "i386/ops/builder_shift.h"
#include "jit/block_recipe.h"
#include "jit/executable_arena.h"
#include "jit/native_jit_pool.h"
#include "runtime_options.h"

namespace fiberish {
namespace {

using namespace asmjit;

namespace b = i386::builder;

constexpr int32_t RegisterOffset(unsigned reg, unsigned width) {
    // The guest register encoding uses 4..7 for AH..BH in byte operations.
    const bool high_byte = width == 8 && reg >= 4;
    return int32_t(offsetof(EmuState, ctx) + offsetof(Context, regs) + sizeof(uint32_t) * (high_byte ? reg - 4 : reg) +
                   high_byte);
}

struct EmissionError : ErrorHandler {
    bool failed = false;
    void handle_error(Error, const char*, BaseEmitter*) override { failed = true; }
};

template <b::AluFlags kind>
constexpr bool Subtracts =
    kind == b::AluFlags::Subtract || kind == b::AluFlags::CarrySubtract || kind == b::AluFlags::Decrement;

template <b::AluFlags kind>
constexpr bool PreservesCarry = kind == b::AluFlags::Increment || kind == b::AluFlags::Decrement;

#if defined(__x86_64__) || defined(_M_X64)
namespace host = asmjit::x86;

struct HostAssembler {
    host::Assembler assembler;
    using Gp = host::Gp;
    static constexpr auto left = host::r8d;
    static constexpr auto right = host::r9d;
    static constexpr auto state = host::rdx;
    static constexpr auto flags = host::r11;
    static constexpr std::array shift_registers{left, right, host::r10d, host::eax, state.r32()};
    bool uses_lahf = false;

    explicit HostAssembler(CodeHolder& code) : assembler(&code) {
#if defined(_WIN32)
        assembler.mov(flags, host::rdx);
        assembler.mov(state, host::rcx);
#else
        assembler.mov(flags, host::rsi);
        assembler.mov(state, host::rdi);
#endif
    }

    void Return() {
        assembler.mov(host::rax, flags);
        assembler.ret();
    }

    bool Supported() const { return !uses_lahf || CpuInfo::host().features().x86().has_lahfsahf(); }

    static Gp Narrow(Gp reg, unsigned width) {
        if (width == 8) return reg.r8_lo();
        if (width == 16) return reg.r16();
        return reg.r32();
    }

    void Move(Gp dst, Gp src) {
        if (dst != src) assembler.mov(dst, src);
    }
    void Constant(Gp dst, uint32_t bits) { assembler.mov(dst, bits); }
    void Load(Gp dst, unsigned reg, unsigned width) {
        const auto offset = RegisterOffset(reg, width);
        if (width == 8)
            assembler.movzx(dst, host::byte_ptr(state, offset));
        else if (width == 16)
            assembler.movzx(dst, host::word_ptr(state, offset));
        else
            assembler.mov(dst, host::dword_ptr(state, offset));
    }
    void Store(Gp src, unsigned reg, unsigned width) {
        assembler.mov(host::ptr(state, RegisterOffset(reg, width), width / 8), Narrow(src, width));
    }
    void SignedExtend(Gp dst, Gp src, unsigned width) {
        if (width == 32)
            Move(dst, src);
        else
            assembler.movsx(dst, Narrow(src, width));
    }

    void AddressAdd(Gp dst, Gp index, unsigned scale) { assembler.lea(dst, host::ptr(dst.r64(), index.r64(), scale)); }
    void AddressAdd(Gp dst, uint32_t displacement) {
        if (displacement) assembler.add(dst, displacement);
    }

    template <b::AluOperation op>
    Gp Alu(Gp lhs, Gp rhs, unsigned width, bool) {
        if constexpr (b::AluConsumesCarry<op>) assembler.bt(flags, 0);
        const auto dst = Narrow(lhs, width);
        const auto src = Narrow(rhs, width);
        if constexpr (op == b::AluOperation::Add) assembler.add(dst, src);
        if constexpr (op == b::AluOperation::Or) assembler.or_(dst, src);
        if constexpr (op == b::AluOperation::Adc) assembler.adc(dst, src);
        if constexpr (op == b::AluOperation::Sbb) assembler.sbb(dst, src);
        if constexpr (op == b::AluOperation::And || op == b::AluOperation::Test) assembler.and_(dst, src);
        if constexpr (op == b::AluOperation::Subtract || op == b::AluOperation::Compare) assembler.sub(dst, src);
        if constexpr (op == b::AluOperation::Xor) assembler.xor_(dst, src);
        if constexpr (op == b::AluOperation::Increment) assembler.inc(dst);
        if constexpr (op == b::AluOperation::Decrement) assembler.dec(dst);
        return lhs;
    }

    void ClearFlags(uint64_t mask) {
        if (mask & FLAGS_CACHE_PF_STATE_MASK) {
            assembler.mov(host::rcx, imm(~mask));
            assembler.and_(flags, host::rcx);
        } else {
            assembler.and_(flags, imm(~mask));
        }
    }

    void AppendParity(Gp result) {
        assembler.movzx(host::ecx, result.r8_lo());
        assembler.shl(host::rcx, FLAGS_CACHE_PF_STATE_SHIFT);
        assembler.or_(flags, host::rcx);
    }

    template <b::AluFlags kind>
    void AluFlags(Gp result, unsigned) {
        constexpr bool logic = kind == b::AluFlags::Logic;
        constexpr bool keep_carry = PreservesCarry<kind>;
        constexpr uint32_t capture = SF_MASK | ZF_MASK | (logic ? 0 : AF_MASK) | (logic || keep_carry ? 0 : CF_MASK);
        if constexpr (!logic) assembler.seto(host::r10b);
        uses_lahf = true;
        assembler.lahf();
        assembler.movzx(host::eax, host::ah);
        assembler.and_(host::eax, capture);
        if constexpr (!logic) {
            assembler.movzx(host::r10d, host::r10b);
            assembler.shl(host::r10d, 11);
            assembler.or_(host::eax, host::r10d);
        }
        ClearFlags((ARITHMETIC_FLAGS_MASK & ~(keep_carry ? CF_MASK : 0)) | FLAGS_CACHE_PF_STATE_MASK);
        assembler.or_(flags, host::rax);
        AppendParity(result);
    }

    Gp Negate(Gp value, unsigned width, bool) {
        assembler.neg(Narrow(value, width));
        return value;
    }
    Gp Complement(Gp value) {
        assembler.not_(value);
        return value;
    }

    Gp Product(Gp lhs, Gp rhs, unsigned width, bool) {
        assembler.imul(Narrow(lhs, width), Narrow(rhs, width));
        return lhs;
    }
    void ProductFlags(Gp, unsigned) {
        assembler.seto(host::al);
        assembler.movzx(host::eax, host::al);
        assembler.imul(host::eax, host::eax, CF_MASK | OF_MASK);
        ClearFlags(CF_MASK | OF_MASK);
        assembler.or_(flags, host::rax);
    }

    // Borrow the state argument as a fifth shift temporary. All scratch
    // registers, including XMM0 and the dedicated CL count, are C ABI volatile.
    void BeginShift() { assembler.movq(host::xmm0, state); }
    void FinishShift(Gp result, unsigned reg, unsigned width) {
        Move(host::ecx, result);
        assembler.movq(state, host::xmm0);
        Store(host::ecx, reg, width);
    }
    void JumpIfNot(Gp value, unsigned immediate, Label target) {
        assembler.cmp(value, immediate);
        assembler.jne(target);
    }
    void JumpIfZero(Gp value, Label target) {
        assembler.test(value, value);
        assembler.jz(target);
    }
    void ShiftAnd(Gp dst, Gp lhs, uint32_t rhs) {
        Move(dst, lhs);
        assembler.and_(dst, rhs);
    }
    void ShiftSub(Gp dst, Gp lhs, uint32_t rhs) {
        Move(dst, lhs);
        assembler.sub(dst, rhs);
    }
    void ShiftReverseSub(Gp dst, uint32_t lhs, Gp rhs) {
        Move(dst, rhs);
        assembler.neg(dst);
        assembler.add(dst, lhs);
    }
    void ShiftXor(Gp dst, Gp lhs, Gp rhs) {
        Move(dst, lhs);
        assembler.xor_(dst, rhs);
    }
    template <b::Shift op, class Count>
    void ShiftBits(Gp dst, Gp src, Count count, unsigned width = 32) {
        Move(dst, src);
        const auto amount = [&] {
            if constexpr (std::is_same_v<Count, Gp>) {
                Move(host::ecx, count);
                return host::cl;
            } else {
                return count & 31;
            }
        }();
        if constexpr (op == b::Shift::Shl) assembler.shl(dst, amount);
        if constexpr (op == b::Shift::Shr) assembler.shr(dst, amount);
        if constexpr (op == b::Shift::Sar) assembler.sar(dst, amount);
        if constexpr (op == b::Shift::Rol) assembler.rol(Narrow(dst, width), amount);
        if constexpr (op == b::Shift::Ror) assembler.ror(Narrow(dst, width), amount);
    }
    void KeepIfBelowOrEqual(Gp dst, Gp value, unsigned limit) {
        assembler.cmp(value, limit);
        assembler.mov(host::ecx, 0);
        assembler.cmova(dst, host::ecx);
    }
    void AppendFlag(Gp bit, unsigned position) {
        Move(host::ecx, bit);
        if (position) assembler.shl(host::ecx, position);
        assembler.or_(flags, host::rcx);
    }
    void ShiftResultFlags(Gp result, unsigned width) {
        ClearFlags(ARITHMETIC_FLAGS_MASK | FLAGS_CACHE_PF_STATE_MASK);
        assembler.xor_(host::ecx, host::ecx);
        assembler.test(result, result);
        assembler.setz(host::cl);
        assembler.shl(host::ecx, 6);
        assembler.or_(flags, host::rcx);
        Move(host::ecx, result);
        assembler.shr(host::ecx, width - 8);
        assembler.and_(host::ecx, SF_MASK);
        assembler.or_(flags, host::rcx);
        AppendParity(result);
    }
};
#else
namespace host = asmjit::a64;

struct HostAssembler {
    host::Assembler assembler;
    using Gp = host::Gp;
    static constexpr auto left = host::w8;
    static constexpr auto right = host::w9;
    static constexpr auto state = host::x0;
    static constexpr auto flags = host::x1;
    static constexpr std::array shift_registers{left, right, host::w10, host::w11, host::w12, host::w13};

    explicit HostAssembler(CodeHolder& code) : assembler(&code) {}

    static constexpr bool Supported() { return true; }

    void Return() {
        assembler.mov(host::x0, flags);
        assembler.ret(host::x30);
    }
    void Move(Gp dst, Gp src) {
        if (dst != src) assembler.mov(dst, src);
    }
    void Constant(Gp dst, uint32_t bits) {
        assembler.movz(dst, bits & 0xffff);
        if (bits >> 16) assembler.movk(dst, bits >> 16, host::lsl(16));
    }
    void Load(Gp dst, unsigned reg, unsigned width) {
        const auto src = host::ptr(state, RegisterOffset(reg, width));
        if (width == 8)
            assembler.ldrb(dst, src);
        else if (width == 16)
            assembler.ldrh(dst, src);
        else
            assembler.ldr(dst, src);
    }
    void Store(Gp src, unsigned reg, unsigned width) {
        const auto dst = host::ptr(state, RegisterOffset(reg, width));
        if (width == 8)
            assembler.strb(src, dst);
        else if (width == 16)
            assembler.strh(src, dst);
        else
            assembler.str(src, dst);
    }
    void SignedExtend(Gp dst, Gp src, unsigned width) {
        if (width == 32)
            Move(dst, src);
        else
            assembler.sbfx(dst, src, 0, width);
    }

    void AddressAdd(Gp dst, Gp index, unsigned scale) { assembler.add(dst, dst, index, host::lsl(scale)); }
    void AddressAdd(Gp dst, uint32_t displacement) {
        if (!displacement) return;
        Constant(host::w10, displacement);
        assembler.add(dst, dst, host::w10);
    }

    template <b::AluOperation op>
    Gp Alu(Gp lhs, Gp rhs, unsigned width, bool update) {
        constexpr auto kind = b::AluFlagKind<op>;
        constexpr bool carry = b::AluConsumesCarry<op>;
        constexpr bool subtract = Subtracts<kind>;
        constexpr auto result = host::w10;
        if constexpr (kind == b::AluFlags::Logic) {
            if constexpr (op == b::AluOperation::And || op == b::AluOperation::Test) assembler.and_(result, lhs, rhs);
            if constexpr (op == b::AluOperation::Or) assembler.orr(result, lhs, rhs);
            if constexpr (op == b::AluOperation::Xor) assembler.eor(result, lhs, rhs);
        } else {
            const unsigned align = update ? 32 - width : 0;
            auto aligned_lhs = lhs;
            auto aligned_rhs = rhs;
            if (align) {
                aligned_lhs = host::w13;
                aligned_rhs = host::w14;
                assembler.lsl(aligned_lhs, lhs, align);
                assembler.lsl(aligned_rhs, rhs, align);
                // For narrow ADC, let the carry ripple through the padding
                // into the low guest bit. SBC's borrow already does this.
                if constexpr (carry && !subtract) assembler.orr(aligned_rhs, aligned_rhs, (uint32_t{1} << align) - 1);
            }
            if constexpr (carry) {
                assembler.and_(host::w11, flags.w(), CF_MASK);
                if constexpr (subtract) {
                    assembler.cmp(host::wzr, host::w11);
                    if (update)
                        assembler.sbcs(result, aligned_lhs, aligned_rhs);
                    else
                        assembler.sbc(result, aligned_lhs, aligned_rhs);
                } else {
                    assembler.cmp(host::w11, 1);
                    if (update)
                        assembler.adcs(result, aligned_lhs, aligned_rhs);
                    else
                        assembler.adc(result, aligned_lhs, aligned_rhs);
                }
            } else if constexpr (subtract) {
                if (update)
                    assembler.subs(result, aligned_lhs, aligned_rhs);
                else
                    assembler.sub(result, aligned_lhs, aligned_rhs);
            } else {
                if (update)
                    assembler.adds(result, aligned_lhs, aligned_rhs);
                else
                    assembler.add(result, aligned_lhs, aligned_rhs);
            }
            if (align) assembler.lsr(result, result, align);
        }
        return result;
    }

    void ClearFlags(uint64_t mask) {
        if (mask & FLAGS_CACHE_PF_STATE_MASK) {
            assembler.movz(host::x17, mask & 0xffff);
            assembler.movk(host::x17, mask >> 32, host::lsl(32));
            assembler.bic(flags, flags, host::x17);
        } else if (mask == (CF_MASK | OF_MASK)) {
            assembler.and_(flags, flags, ~uint64_t{CF_MASK});
            assembler.and_(flags, flags, ~uint64_t{OF_MASK});
        } else {
            assembler.and_(flags, flags, ~mask);
        }
    }

    void AppendParity(Gp result) {
        assembler.and_(host::w17, result, 0xff);
        assembler.orr(flags, flags, host::x17, host::lsl(FLAGS_CACHE_PF_STATE_SHIFT));
    }

    void AppendSignZero(Gp result, unsigned width) {
        assembler.tst(result, result);
        assembler.cset(host::w17, host::CondCode::kEQ);
        AppendFlag(host::w17, 6);
        assembler.ubfx(host::w17, result, width - 1, 1);
        AppendFlag(host::w17, 7);
    }

    template <b::AluFlags kind>
    void AluFlags(Gp result, unsigned width) {
        constexpr bool logic = kind == b::AluFlags::Logic;
        constexpr bool keep_carry = PreservesCarry<kind>;
        ClearFlags((ARITHMETIC_FLAGS_MASK & ~(keep_carry ? CF_MASK : 0)) | FLAGS_CACHE_PF_STATE_MASK);
        if constexpr (!logic) {
            if constexpr (!keep_carry) {
                assembler.cset(host::w11, Subtracts<kind> ? host::CondCode::kCC : host::CondCode::kCS);
                AppendFlag(host::w11, 0);
            }
            assembler.cset(host::w11, host::CondCode::kVS);
            AppendFlag(host::w11, 11);
            assembler.eor(host::w11, left, right);
            assembler.eor(host::w11, host::w11, result);
            assembler.and_(host::w11, host::w11, AF_MASK);
            AppendFlag(host::w11, 0);
        }
        AppendSignZero(result, width);
        AppendParity(result);
    }

    Gp Negate(Gp value, unsigned width, bool update) {
        Move(right, value);
        assembler.mov(left, host::wzr);
        return Alu<b::AluOperation::Subtract>(left, right, width, update);
    }
    Gp Complement(Gp value) {
        assembler.mvn(value, value);
        return value;
    }

    Gp Product(Gp lhs, Gp rhs, unsigned width, bool full) {
        if (full) {
            SignedExtend(lhs, lhs, width);
            SignedExtend(rhs, rhs, width);
            assembler.smull(host::x10, lhs, rhs);
        } else {
            assembler.mul(host::w10, lhs, rhs);
        }
        return host::w10;
    }
    void ProductFlags(Gp product, unsigned width) {
        assembler.sbfx(host::x11, product.x(), 0, width);
        assembler.cmp(product.x(), host::x11);
        assembler.cset(host::w11, host::CondCode::kNE);
        ClearFlags(CF_MASK | OF_MASK);
        AppendFlag(host::w11, 0);
        AppendFlag(host::w11, 11);
    }

    void BeginShift() {}
    void FinishShift(Gp result, unsigned reg, unsigned width) { Store(result, reg, width); }
    void JumpIfNot(Gp value, unsigned immediate, Label target) {
        assembler.cmp(value, immediate);
        assembler.b(host::CondCode::kNE, target);
    }
    void JumpIfZero(Gp value, Label target) { assembler.cbz(value, target); }
    void ShiftAnd(Gp dst, Gp lhs, uint32_t rhs) { assembler.and_(dst, lhs, rhs); }
    void ShiftSub(Gp dst, Gp lhs, uint32_t rhs) { assembler.sub(dst, lhs, rhs); }
    void ShiftReverseSub(Gp dst, uint32_t lhs, Gp rhs) {
        Constant(host::w17, lhs);
        assembler.sub(dst, host::w17, rhs);
    }
    void ShiftXor(Gp dst, Gp lhs, Gp rhs) { assembler.eor(dst, lhs, rhs); }
    template <b::Shift op, class Count>
    void ShiftBits(Gp dst, Gp src, Count count, unsigned width = 32) {
        if constexpr (op == b::Shift::Rol || op == b::Shift::Ror) {
            // Replicate a byte/word across the word so RORV wraps at its boundary.
            if (width < 32) {
                assembler.orr(host::w17, src, src, host::lsl(width));
                if (width == 8) assembler.orr(host::w17, host::w17, host::w17, host::lsl(16));
                src = host::w17;
            }
            if constexpr (std::is_same_v<Count, Gp>) {
                assembler.rorv(dst, src, count);
            } else {
                assembler.ror(dst, src, count & 31);
            }
            if (width < 32) assembler.and_(dst, dst, b::ShiftMask(width));
        } else if constexpr (std::is_same_v<Count, Gp>) {
            if constexpr (op == b::Shift::Shl) assembler.lslv(dst, src, count);
            if constexpr (op == b::Shift::Shr) assembler.lsrv(dst, src, count);
            if constexpr (op == b::Shift::Sar) assembler.asrv(dst, src, count);
        } else {
            if constexpr (op == b::Shift::Shl) assembler.lsl(dst, src, count & 31);
            if constexpr (op == b::Shift::Shr) assembler.lsr(dst, src, count & 31);
            if constexpr (op == b::Shift::Sar) assembler.asr(dst, src, count & 31);
        }
    }
    void KeepIfBelowOrEqual(Gp dst, Gp value, unsigned limit) {
        assembler.cmp(value, limit);
        assembler.csel(dst, dst, host::wzr, host::CondCode::kLS);
    }
    void AppendFlag(Gp bit, unsigned position) { assembler.orr(flags, flags, bit.x(), host::lsl(position)); }
    void ShiftResultFlags(Gp result, unsigned width) {
        ClearFlags(ARITHMETIC_FLAGS_MASK | FLAGS_CACHE_PF_STATE_MASK);
        AppendSignZero(result, width);
        AppendParity(result);
    }
};
#endif

// Shift formulas share intermediate values. Keep them in a small bank of
// volatile registers and reuse a temporary as soon as its last use consumes it.
class ShiftAssembler {
    using Gp = HostAssembler::Gp;
    HostAssembler& host_;
    mutable std::array<unsigned, HostAssembler::shift_registers.size()> uses_{};

public:
    class Value {
        friend ShiftAssembler;
        unsigned* uses_ = nullptr;
        uint32_t immediate_ = 0;
        Gp reg_{};

        explicit Value(uint32_t bits) : immediate_(bits) {}
        Value(Gp reg, unsigned& uses) : uses_(&uses), reg_(reg) { ++uses; }

    public:
        Value(const Value& other) : uses_(other.uses_), immediate_(other.immediate_), reg_(other.reg_) {
            if (uses_) ++*uses_;
        }
        Value(Value&& other) noexcept
            : uses_(std::exchange(other.uses_, nullptr)), immediate_(other.immediate_), reg_(other.reg_) {}
        Value& operator=(Value other) {
            std::swap(uses_, other.uses_);
            std::swap(immediate_, other.immediate_);
            std::swap(reg_, other.reg_);
            return *this;
        }
        ~Value() {
            if (uses_) --*uses_;
        }

        bool IsImmediate() const { return !uses_; }
        uint32_t Immediate() const { return immediate_; }
        Gp Reg() const { return reg_; }
    };

    explicit ShiftAssembler(HostAssembler& host) : host_(host) {}

    Value U32(uint32_t bits) const { return Value(bits); }

    Value Read(unsigned reg, unsigned width) const {
        auto result = Temporary();
        host_.Load(result.Reg(), reg, width);
        return result;
    }

    Value And(Value lhs, const Value& rhs) const {
        assert(rhs.IsImmediate());
        if (lhs.IsImmediate()) return U32(lhs.Immediate() & rhs.Immediate());
        const auto source = lhs.Reg();
        auto dst = TakeTemporary(lhs);
        host_.ShiftAnd(dst.Reg(), source, rhs.Immediate());
        return dst;
    }
    Value Sub(Value lhs, Value rhs) const {
        if (lhs.IsImmediate() && rhs.IsImmediate()) return U32(lhs.Immediate() - rhs.Immediate());
        if (lhs.IsImmediate()) {
            const auto source = rhs.Reg();
            auto dst = TakeTemporary(rhs);
            host_.ShiftReverseSub(dst.Reg(), lhs.Immediate(), source);
            return dst;
        }
        assert(rhs.IsImmediate());
        const auto source = lhs.Reg();
        auto dst = TakeTemporary(lhs);
        host_.ShiftSub(dst.Reg(), source, rhs.Immediate());
        return dst;
    }
    Value Xor(Value lhs, Value rhs) const {
        assert(!lhs.IsImmediate() && !rhs.IsImmediate());
        const auto source = lhs.Reg();
        auto dst = TakeTemporary(lhs);
        host_.ShiftXor(dst.Reg(), source, rhs.Reg());
        return dst;
    }
    Value Truncate(Value value, unsigned width) const {
        if (width == 32) return value;
        return And(std::move(value), U32(b::ShiftMask(width)));
    }
    Value SignExtend(Value value, unsigned width) const {
        if (width == 32) return value;
        const auto source = value.Reg();
        auto dst = TakeTemporary(value);
        host_.SignedExtend(dst.Reg(), source, width);
        return dst;
    }

    Value Shl(Value value, const Value& count) const { return Bits<b::Shift::Shl>(std::move(value), count); }
    Value Shr(Value value, const Value& count) const { return Bits<b::Shift::Shr>(std::move(value), count); }
    Value Sar(Value value, const Value& count) const { return Bits<b::Shift::Sar>(std::move(value), count); }

    Value RotateLeft(Value value, const Value& amount, const Value& complement, unsigned width) const {
#if defined(__x86_64__) || defined(_M_X64)
        return Bits<b::Shift::Rol>(std::move(value), amount, width);
#else
        return Bits<b::Shift::Ror>(std::move(value), complement, width);
#endif
    }
    Value RotateRight(Value value, const Value& amount, const Value&, unsigned width) const {
        return Bits<b::Shift::Ror>(std::move(value), amount, width);
    }

    struct Limit {
        Value value;
        uint32_t limit;
    };
    Limit LessEqual(Value value, const Value& limit) const {
        assert(limit.IsImmediate());
        return {std::move(value), limit.Immediate()};
    }
    Value Choose(const Limit& condition, Value yes, Value no) const {
        if (condition.value.IsImmediate()) return condition.value.Immediate() <= condition.limit ? yes : no;
        assert(no.IsImmediate() && no.Immediate() == 0);
        const auto source = yes.Reg();
        auto dst = TakeTemporary(yes);
        host_.Move(dst.Reg(), source);
        host_.KeepIfBelowOrEqual(dst.Reg(), condition.value.Reg(), condition.limit);
        return dst;
    }

    void AppendFlag(const Value& value, unsigned position) const {
        if (value.IsImmediate()) {
            assert(value.Immediate() == 0);
        } else {
            host_.AppendFlag(value.Reg(), position);
        }
    }

private:
    Value Temporary() const {
        for (size_t i = 0; i < uses_.size(); ++i)
            if (!uses_[i]) return Value(HostAssembler::shift_registers[i], uses_[i]);
        host_.assembler.report_error(Error::kInvalidState, "i386 shift scratch registers exhausted");
        return Value(HostAssembler::shift_registers.front(), uses_.front());
    }
    Value TakeTemporary(Value& input) const {
        if (input.uses_ && *input.uses_ == 1) return std::move(input);
        return Temporary();
    }

    template <b::Shift operation>
    Value Bits(Value value, const Value& count, unsigned width = 32) const {
        const auto source = value.Reg();
        auto result = TakeTemporary(value);
        if (count.IsImmediate())
            host_.template ShiftBits<operation>(result.Reg(), source, count.Immediate(), width);
        else
            host_.template ShiftBits<operation>(result.Reg(), source, count.Reg(), width);
        return result;
    }
};

class PrefixBuilder {
    using Gp = HostAssembler::Gp;
    static constexpr auto left = HostAssembler::left;
    static constexpr auto right = HostAssembler::right;

    HostAssembler& host_;
    const DecodedInstruction& op_;
    uint32_t immediate_;
    unsigned width_;
    bool update_flags_;
    Gp result_{};

    uint8_t Rm() const { return op_.modrm & 7; }
    uint8_t Reg() const { return (op_.modrm >> 3) & 7; }

    template <b::AluOperand operand>
    uint8_t Register() const {
        if constexpr (operand == b::AluOperand::Rm) return Rm();
        if constexpr (operand == b::AluOperand::Register) return Reg();
        return EAX;
    }
    static uint8_t Register(b::RegisterOperand operand) { return operand.number; }
    static uint8_t Register(b::ModRmOperand operand) { return operand.encoding & 7; }

    template <b::AluFlags kind>
    void EmitAluFlags(Gp result) {
        if (update_flags_) host_.AluFlags<kind>(result, width_);
    }

    template <b::AluOperation op>
    bool EmitPrimaryAlu(unsigned form) {
        using enum b::AluOperand;
        if (form <= 1) return b::BuildAlu<op, Rm, Register>(*this);
        if (form <= 3) return b::BuildAlu<op, Register, Rm>(*this);
        return b::BuildAlu<op, Accumulator, Immediate>(*this);
    }

    template <class T>
    bool EmitData(uint16_t opcode) {
        const b::RegisterOperand reg{Reg()}, acc{EAX};
        const b::ModRmOperand rm{op_.modrm};
        switch (opcode) {
            case 0x86:
            case 0x87:
                return b::BuildExchange<T>(*this, rm, reg);
            case 0x88:
            case 0x89:
                return b::BuildMove<T>(*this, reg, rm);
            case 0x8a:
            case 0x8b:
                return b::BuildMove<T>(*this, rm, reg);
            case 0x8d:
                return b::BuildLea<T>(*this, reg);
            case 0xc6:
            case 0xc7:
                return Reg() == 0 && b::BuildMove<T>(*this, b::ImmediateOperand{immediate_}, rm);
            case 0x1b6:
                return b::BuildMoveExtend<uint8_t, T>(*this, rm, reg);
            case 0x1b7:
                return b::BuildMoveExtend<uint16_t, T>(*this, rm, reg);
            case 0x1be:
                return b::BuildMoveExtend<int8_t, T>(*this, rm, reg);
            case 0x1bf:
                return b::BuildMoveExtend<int16_t, T>(*this, rm, reg);
        }
        if (opcode >= 0x91 && opcode <= 0x97) return b::BuildExchange<T>(*this, acc, {Rm()});
        if (opcode >= 0xb0 && opcode <= 0xbf)
            return b::BuildMove<T>(*this, b::ImmediateOperand{immediate_}, b::RegisterOperand{Rm()});
        return false;
    }

    template <b::Shift operation>
    void EmitShift(uint16_t opcode) {
        const ShiftAssembler shift(host_);
        const bool cl = opcode == 0xd2 || opcode == 0xd3;
        const auto count =
            b::MaskShiftCount(shift, cl ? shift.Read(ECX, 8) : shift.U32(opcode >= 0xd0 ? 1 : immediate_));
        if (!cl && count.Immediate() == 0) return;
        const auto done = cl ? host_.assembler.new_label() : Label{};
        if (cl) host_.JumpIfZero(count.Reg(), done);
        const auto value = shift.Read(Rm(), width_);
        host_.BeginShift();
        const auto result = b::BuildShiftResult<operation>(shift, width_, value, count);
        if (update_flags_) {
            if constexpr (b::Rotate<operation>)
                host_.ClearFlags(CF_MASK);
            else
                host_.ShiftResultFlags(result.Reg(), width_);

            auto carry = b::BuildShiftCarry<operation>(shift, width_, value, count, result);
            shift.AppendFlag(carry, 0);
            if constexpr (operation != b::Shift::Rol && operation != b::Shift::Shl) carry = shift.U32(0);

            if constexpr (operation != b::Shift::Sar) {
                if (cl || count.Immediate() == 1) {
                    const auto skip_overflow = cl ? host_.assembler.new_label() : Label{};
                    if (cl) host_.JumpIfNot(count.Reg(), 1, skip_overflow);
                    if constexpr (b::Rotate<operation>) host_.ClearFlags(OF_MASK);
                    shift.AppendFlag(b::BuildShiftOverflow<operation>(shift, width_, value, result, carry), 11);
                    if (cl) host_.assembler.bind(skip_overflow);
                }
            }
        }
        host_.FinishShift(result.Reg(), Rm(), width_);
        if (cl) host_.assembler.bind(done);
    }

public:
    PrefixBuilder(HostAssembler& host, const DecodedInstruction& op)
        : host_(host),
          op_(op),
          immediate_(GetImm(&op)),
          width_(op.prefixes.flags.opsize ? 16 : 32),
          update_flags_(!op.meta.flags.no_flags) {}

    bool Emit(uint16_t opcode) {
        if (op_.prefixes.flags.lock || HasMem(&op_) != (opcode == 0x8d)) return false;
        using enum b::AluOperand;
        using enum b::AluOperation;

        if (opcode <= 0x3d && (opcode & 7) <= 5) {
            const auto form = opcode & 7;
            if (!(form & 1)) width_ = 8;
            return b::VisitBinaryAlu(
                opcode >> 3, [&]<b::AluOperation operation> { return EmitPrimaryAlu<operation>(form); }, false);
        }
        if (opcode >= 0x40 && opcode <= 0x4f) {
            return opcode < 0x48 ? b::BuildAlu<Increment, Rm, One>(*this) : b::BuildAlu<Decrement, Rm, One>(*this);
        }
        if (opcode >= 0x80 && opcode <= 0x83) {
            if (!(opcode & 1)) width_ = 8;
            if (opcode == 0x83) immediate_ = uint32_t(int32_t(int8_t(immediate_)));
            return b::VisitBinaryAlu(
                Reg(), [&]<b::AluOperation operation> { return b::BuildAlu<operation, Rm, Immediate>(*this); }, false);
        }
        switch (opcode) {
            case 0x84:
            case 0x85:
                if (opcode == 0x84) width_ = 8;
                return b::BuildAlu<Test, Rm, Register>(*this);
            case 0xa8:
            case 0xa9:
                if (opcode == 0xa8) width_ = 8;
                return b::BuildAlu<Test, Accumulator, Immediate>(*this);
            case 0xf6:
            case 0xf7:
                if (opcode == 0xf6) width_ = 8;
                switch (Reg()) {
                    case 0:
                    case 1:
                        return b::BuildAlu<Test, Rm, Immediate>(*this);
                    case 2:
                        host_.Load(left, this->Rm(), width_);
                        return b::BuildUnaryArithmetic<b::UnaryArithmetic::Complement>(*this, left);
                    case 3:
                        host_.Load(left, this->Rm(), width_);
                        return b::BuildUnaryArithmetic<b::UnaryArithmetic::Negate>(*this, left);
                    default:
                        return false;
                }
            case 0xfe:
            case 0xff:
                if (opcode == 0xfe) width_ = 8;
                if (Reg() == 0) return b::BuildAlu<Increment, Rm, One>(*this);
                if (Reg() == 1) return b::BuildAlu<Decrement, Rm, One>(*this);
                return false;
            case 0xc0:
            case 0xc1:
            case 0xd0:
            case 0xd1:
            case 0xd2:
            case 0xd3:
                if (!(opcode & 1)) width_ = 8;
                return b::SelectShift(Reg(), [&]<b::Shift operation> {
                    if constexpr (operation == b::Shift::Rcl || operation == b::Shift::Rcr) {
                        return false;
                    } else {
                        EmitShift<operation>(opcode);
                        return true;
                    }
                });
            case 0x69:
            case 0x6b:
            case 0x1af:
                host_.Load(right, this->Rm(), width_);
                if (opcode == 0x1af)
                    host_.Load(left, Reg(), width_);
                else
                    host_.Constant(left, opcode == 0x6b ? uint32_t(int32_t(int8_t(immediate_))) : immediate_);
                b::BuildMultiply<true, b::ProductTarget::Register>(*this, left, right, width_, update_flags_);
                return true;
        }
        if ((opcode >= 0xb0 && opcode <= 0xb7) || opcode == 0x86 || opcode == 0x88 || opcode == 0x8a || opcode == 0xc6)
            return EmitData<uint8_t>(opcode);
        return width_ == 16 ? EmitData<uint16_t>(opcode) : EmitData<uint32_t>(opcode);
    }

    template <b::AluOperation, b::AluOperand, b::AluOperand>
    void Begin() {}

    template <b::AluOperand operand, b::AluInput input>
    std::optional<Gp> Read() {
        const auto dst = input == b::AluInput::Destination ? left : right;
        if constexpr (operand == b::AluOperand::Immediate)
            host_.Constant(dst, immediate_ & b::ShiftMask(width_));
        else if constexpr (operand == b::AluOperand::One)
            host_.Constant(dst, 1);
        else
            host_.Load(dst, Register<operand>(), width_);
        return dst;
    }

    template <b::AluOperation operation>
    Gp Compute(Gp lhs, Gp rhs) {
        result_ = host_.Alu<operation>(lhs, rhs, width_, update_flags_);
        return result_;
    }
    template <b::AluOperand operand>
    bool Write(Gp result) {
        host_.Store(result, Register<operand>(), width_);
        return true;
    }
    static bool Succeeded(bool success) { return success; }
    static bool ReadFailed() { return false; }
    template <b::AluOperation operation>
    bool CommitFlags() {
        EmitAluFlags<b::AluFlagKind<operation>>(result_);
        return true;
    }

    template <class T, class Operand, class Apply>
    bool WithValue(Operand operand, Apply apply) {
        if constexpr (std::is_same_v<Operand, b::ImmediateOperand>)
            host_.Constant(left, operand.bits);
        else
            host_.Load(left, Register(operand), sizeof(T) * 8);
        return apply(left);
    }
    template <class T, class Operand, class Apply>
    bool WithExchangeValue(Operand operand, Apply apply) {
        return WithValue<T>(operand, apply);
    }
    Gp SaveExchangeValue(Gp value) {
        host_.Move(right, value);
        return right;
    }
    static Gp RestoreExchangeValue(Gp saved) { return saved; }

    template <class T, class Operand>
    bool Write(Operand operand, Gp value) {
        host_.Store(value, Register(operand), sizeof(T) * 8);
        return true;
    }
    template <class T, class Operand>
    bool WriteExchange(Operand operand, Gp value) {
        return Write<T>(operand, value);
    }
    template <class Continue>
    bool Then(bool success, Continue next) {
        return success && next();
    }

    template <class Source, class Destination>
    Gp Extend(Gp value) {
        if constexpr (std::is_signed_v<Source> && sizeof(Source) < sizeof(Destination))
            host_.SignedExtend(value, value, sizeof(Source) * 8);
        return value;
    }

    Gp EffectiveAddress() {
        const auto descriptor = GetAddressDescriptor(&op_);
        const auto base = memdesc::BaseOffset(descriptor);
        const auto index = memdesc::IndexOffset(descriptor);
        const auto displacement = GetDisplacement(&op_);
        if (base == kNoRegOffset)
            host_.Constant(left, displacement);
        else
            host_.Load(left, base / sizeof(uint32_t), 32);
        if (index != kNoRegOffset) {
            host_.Load(right, index / sizeof(uint32_t), 32);
            host_.AddressAdd(left, right, memdesc::Scale(descriptor));
        }
        if (base != kNoRegOffset) host_.AddressAdd(left, displacement);
        if (op_.prefixes.flags.addrsize) host_.ShiftAnd(left, left, 0xffff);
        return left;
    }

    template <b::UnaryArithmetic operation>
    Gp UnaryResult(Gp value) {
        if constexpr (operation == b::UnaryArithmetic::Negate) return host_.Negate(value, width_, update_flags_);
        return host_.Complement(value);
    }
    bool StoreUnaryResult(Gp result) { return Write<b::AluOperand::Rm>(result); }
    static bool UnaryStoreSucceeded(bool success) { return success; }
    void CommitNegateFlags(Gp, Gp result) { EmitAluFlags<b::AluFlags::Subtract>(result); }

    template <bool sign>
    Gp MultiplyWide(Gp lhs, Gp rhs, unsigned width, bool full) {
        static_assert(sign);
        return host_.Product(lhs, rhs, width, full);
    }
    static Gp MultiplyLow(Gp result) { return result; }
    void WriteProductLow(unsigned width, Gp result) { host_.Store(result, Reg(), width); }
    template <bool sign>
    void SetMultiplyOverflow(Gp product, Gp, unsigned width) {
        static_assert(sign);
        host_.ProductFlags(product, width);
    }
};

using NativeBody = uint64_t (*)(EmuState*, uint64_t);

struct NativeBlock {
    NativeBody body;
    DecodedOp* continuation;
};

template <class Decode, class Install>
NativeJitCode EmitPrefix(size_t size, Decode decode, Install install) {
    EmissionError error;
    CodeHolder code;
    if (code.init(Environment::host()) != Error::kOk) return {};
    code.set_error_handler(&error);
    HostAssembler host(code);
    size_t count = 0;
    for (; count < size; ++count) {
        DecodedInstruction decoded;
        uint16_t opcode;
        if (!decode(count, decoded, opcode)) return {};
        if (!PrefixBuilder(host, decoded).Emit(opcode)) break;
    }
    if (count < 2 || !host.Supported()) return {};
    host.Return();
    if (error.failed || code.has_unresolved_fixups() || code.has_reloc_entries()) return {};
    const auto& buffer = code.text_section()->buffer();
    const auto entry = install(std::span<const uint8_t>{buffer.data(), buffer.size()});
    return entry ? NativeJitCode{{reinterpret_cast<uintptr_t>(entry)}, {}, count} : NativeJitCode{};
}

struct PrefixInput {
    struct Slot {
        DecodedInstruction published;
        size_t offset;
    };
    std::vector<Slot> slots;
    std::vector<uint8_t> bytes;

    std::string Key() const {
        std::string key(1, 'x');
        for (const auto& slot : slots) {
            key.push_back(char(slot.published.len));
            key.push_back(char(slot.published.meta.flags.no_flags));
            key.append(reinterpret_cast<const char*>(bytes.data() + slot.offset), slot.published.len);
        }
        return key;
    }
};

ATTR_PRESERVE_NONE int64_t EnterNativeBlock(EmuState* RESTRICT state, DecodedOp* RESTRICT op, int64_t instr_limit,
                                            mem::MicroTlbAbiWord utlb_tags, mem::MicroTlbAbiWord utlb_addend,
                                            uint32_t branch, uint64_t flags_cache FIBERCPU_PIN_PARAMS) {
    const auto& block = *static_cast<const NativeBlock*>(state->last_block->NativeJitContext());
    FIBERCPU_PIN_COMMIT(state);
    flags_cache = block.body(state, flags_cache);
    auto* next = block.continuation;
    ATTR_MUSTTAIL return next->handler(state, next, instr_limit, utlb_tags, utlb_addend, branch,
                                       flags_cache FIBERCPU_PIN_RESUME);
}

}  // namespace

constexpr uint16_t kI386NativeJitHotThreshold = 8;

struct I386NativeJit {
    struct Pending {
        BasicBlock* block;
        uint16_t revision;
        std::shared_ptr<const NativeJitTicket> ticket;
    };

    std::deque<NativeBlock> entries;
    std::shared_ptr<NativeJitMailbox> mailbox;
    std::vector<Pending> pending;
    std::unique_ptr<ExecutableArena::Region> slab;
    std::vector<std::unique_ptr<ExecutableArena::Region>> full_slabs;
    size_t used = 0;

    uint8_t* Install(std::span<const uint8_t> buffer) {
        constexpr size_t slab_bytes = 64 * 1024;
        const size_t size = buffer.size();
        if (!size || size > slab_bytes) return nullptr;
        if (!slab || used + size > slab->Size()) {
            auto arena = ExecutableArena::Shared();
            if (!arena) return nullptr;
            auto replacement = arena->Reserve(slab_bytes);
            if (!replacement) return nullptr;
            if (slab) full_slabs.push_back(std::move(slab));
            slab = std::move(replacement);
            used = 0;
        }
        auto* executable = slab->Data() + used;
        auto* writable = slab->WritableData() + used;
        {
            const ScopedJitWrite write;
            std::memcpy(writable, buffer.data(), size);
        }
        FlushJitInstructions(writable, executable, size);
        used += (size + 15) & ~size_t{15};
        return executable;
    }

    void Publish(BasicBlock& block, const NativeJitCode& code) {
        auto body = reinterpret_cast<NativeBody>(code.entries.front());
        const auto& entry = entries.emplace_back(body, block.LogicalOp(code.prefix_instructions));
        block.SetNativeJitContext(&entry);
        // Keep the decoded slots for the interpreter suffix and revalidation.
        block.EntryHandler() = &EnterNativeBlock;
    }
};

uint16_t I386NativeJitHotThreshold(const EmuState& state) {
    const auto& options = state.mmu.code_cache().run_options;
    if (!options || (options->jit_mode != JitMode::Exact && options->jit_mode != JitMode::Region)) return 0;
    return options->hot_threshold.value_or(kI386NativeJitHotThreshold);
}

void CompileHotI386NativeBlock(EmuState& state, BasicBlock& block) {
    if (!block.chain.has_native_jit_context || !block.IsValid()) return;
    if (state.mmu.code_cache_flush_pending()) {
        block.chain.jit_hot_count = 1;
        return;
    }
    if (!block_recipe::CanPromoteBlock(state, block)) return;
    auto& cache = state.mmu.code_cache();
    const auto revision = block.invalidation_revision;
    const auto generation = cache.generation;
    size_t size = 0;
    while (size < block.inst_count() && block.UnfusedTrainingId(size)) ++size;
    if (size < 2) return;

    auto& jit = cache.i386_native_jit;
    if (!jit) jit = std::make_shared<I386NativeJit>();
    if (const auto& options = cache.run_options; options && options->native_jit) {
        constexpr uint16_t retry_hot_count = 64;
        if (!options->native_jit->CanSubmit() || jit->pending.size() >= 128) {
            block.chain.jit_hot_count = retry_hot_count;
            return;
        }
        auto input = std::make_shared<PrefixInput>();
        input->slots.reserve(size);
        for (size_t i = 0; i < size; ++i) {
            const auto op = block.ReadOp(i);
            const auto offset = input->bytes.size();
            input->bytes.resize(offset + op.len);
            if (!CopyDecodedInstructionBytes(&state, op, std::span(input->bytes).subspan(offset))) return;
            input->slots.push_back({op, offset});
        }
        if (&state.mmu.code_cache() != &cache || cache.generation != generation ||
            revision != block.invalidation_revision || !block_recipe::CanPromoteBlock(state, block))
            return;
        if (!jit->mailbox) jit->mailbox = std::make_shared<NativeJitMailbox>();
        auto ticket = options->native_jit->Submit(
            [input] {
                return NativeJitPlan{input->Key(), [input](NativeJitCodeWriter& writer) {
                                         return EmitPrefix(
                                             input->slots.size(),
                                             [&](size_t i, DecodedInstruction& decoded, uint16_t& opcode) {
                                                 const auto& slot = input->slots[i];
                                                 return RedecodeGenericInstruction(
                                                     std::span(input->bytes).subspan(slot.offset, slot.published.len),
                                                     slot.published, decoded, &opcode);
                                             },
                                             [&](std::span<const uint8_t> bytes) { return writer.Install(bytes); });
                                     }};
            },
            jit->mailbox);
        if (ticket)
            jit->pending.push_back({&block, revision, std::move(ticket)});
        else
            block.chain.jit_hot_count = retry_hot_count;
        return;
    }

    const auto code = EmitPrefix(
        size,
        [&](size_t i, DecodedInstruction& decoded, uint16_t& opcode) {
            return RedecodeGenericInstruction(&state, block.ReadOp(i), decoded, &opcode);
        },
        [&](std::span<const uint8_t> bytes) -> uint8_t* {
            if (&state.mmu.code_cache() != &cache || cache.generation != generation ||
                block.invalidation_revision != revision || !block_recipe::CanPromoteBlock(state, block))
                return nullptr;
            return jit->Install(bytes);
        });
    if (!code.entries.empty()) jit->Publish(block, code);
}

void RetireI386NativeJit(mem::CodeCacheState& cache) {
    if (!cache.i386_native_jit) return;
    const auto threshold = cache.run_options->hot_threshold.value_or(kI386NativeJitHotThreshold);
    for (auto* block : cache.all_blocks) {
        if (!block->chain.has_native_jit_context) continue;
        if (block->NativeJitContext()) {
            block->EntryHandler() = block->FirstOp()->handler;
            block->SetNativeJitContext(nullptr);
        }
        if (block->IsValid() && block->entry == block->FirstOp()->handler) block->chain.jit_hot_count = threshold;
    }
    cache.i386_native_jit.reset();
}

void PublishI386NativeBlocks(EmuState& state) {
    if (state.mmu.code_cache_flush_pending()) return;
    const auto& jit = state.mmu.code_cache().i386_native_jit;
    if (!jit || !jit->mailbox || !jit->mailbox->ready.exchange(false, std::memory_order_acq_rel)) return;
    std::erase_if(jit->pending, [&](const auto& pending) {
        const auto status = pending.ticket->GetStatus();
        if (status == NativeJitTicket::Status::Pending) return false;
        if (status == NativeJitTicket::Status::Ready && pending.block->invalidation_revision == pending.revision &&
            block_recipe::CanPromoteBlock(state, *pending.block))
            jit->Publish(*pending.block, pending.ticket->Code());
        return true;
    });
}

}  // namespace fiberish
