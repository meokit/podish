#include "jit/arm_wasm_builder.h"

#include <array>
#include <bit>
#include <cassert>
#include <cstddef>

#include "aarch64/block.h"
#include "aarch64/block_operands.h"
#include "aarch64/builder_integer.h"
#include "aarch64/builder_memory.h"
#include "aarch64/decoder.h"
#include "aarch64/integer.h"
#include "jit/wasm_builder.h"
#include "mem/tlb.h"

namespace fiberish::arm_jit {
namespace {

using namespace aarch64;
using namespace aarch64::detail;
using namespace wasm_jit;

// These locals are the four incoming arguments of an unpinned AArch64 handler.
enum HandlerParameter : uint32_t { Cpu, Slot, Limit, Nzcv };

struct Value {
    enum class Kind { Constant, Register, Local, Flags } kind = Kind::Constant;
    uint64_t data = 0;
    bool narrow = false;

    uint64_t Immediate() const {
        assert(kind == Kind::Constant);
        return data;
    }
};

constexpr Value Constant(uint64_t value) { return {Value::Kind::Constant, value}; }

class BlockEmitter {
    const BasicBlock& block_;
    HandlerFunc leave_;
    WasmCodeEmitter w_;
    bool self_loop_;
    std::array<uint32_t, 24> temporaries_{};
    unsigned used_ = 0, allocated_ = 0;

    static bool HasSelfLoop(const BasicBlock& block) {
        for (auto* op = block.FirstOp(); op != block.Sentinel(); op = op->NextOp()) {
            if (!op->Has(HasBranchLink)) continue;
            const auto decoded = DecodeFields(block.Word(op->GuestIndex()));
            if (decoded.kind == Kind::BranchRegister) continue;
            if (decoded.immediate + 4 * op->GuestIndex() == 0) return true;
        }
        return false;
    }

    static uint32_t RegisterOffset(unsigned reg) {
        return reg == 31 ? offsetof(State, sp) : offsetof(State, x) + reg * sizeof(uint64_t);
    }

    uint32_t ReserveTemp() {
        assert(used_ < temporaries_.size());
        if (used_ == allocated_) temporaries_[allocated_++] = w_.AddLocal(ValType::I64);
        return temporaries_[used_++];
    }

    Value Save64(bool narrow = false) {
        const auto local = ReserveTemp();
        w_.LocalSet(local);
        return {Value::Kind::Local, local, narrow};
    }

    void Push64(Value value) {
        switch (value.kind) {
            case Value::Kind::Constant:
                w_.I64ConstU(value.data);
                break;
            case Value::Kind::Register:
                w_.LocalGet(Cpu);
                if (value.narrow) {
                    w_.I32Load(RegisterOffset(value.data), 2);
                    w_.I64ExtendI32U();
                } else {
                    w_.I64Load(RegisterOffset(value.data), 3);
                }
                break;
            case Value::Kind::Local:
                w_.LocalGet(value.data);
                break;
            case Value::Kind::Flags:
                w_.LocalGet(Nzcv);
                w_.I64ExtendI32U();
                break;
        }
    }

    void Push32(Value value) {
        switch (value.kind) {
            case Value::Kind::Constant:
                w_.I32ConstU(value.data);
                break;
            case Value::Kind::Register:
                w_.LocalGet(Cpu);
                w_.I32Load(RegisterOffset(value.data), 2);
                break;
            case Value::Kind::Local:
                w_.LocalGet(value.data);
                w_.I32WrapI64();
                break;
            case Value::Kind::Flags:
                w_.LocalGet(Nzcv);
                break;
        }
    }

    template <auto encode, class Fold>
    Value Binary(Value left, Value right, Fold fold) {
        if (left.kind == Value::Kind::Constant && right.kind == Value::Kind::Constant)
            return Constant(fold(left.data, right.data));
        Push64(left);
        Push64(right);
        (w_.*encode)();
        return Save64();
    }

    template <auto encode, class Fold>
    Value Compare(Value left, Value right, Fold fold) {
        if (left.kind == Value::Kind::Constant && right.kind == Value::Kind::Constant)
            return Constant(fold(left.data, right.data));
        Push64(left);
        Push64(right);
        (w_.*encode)();
        w_.I64ExtendI32U();
        return Save64(true);
    }

    void ChangeLimit(int64_t delta) {
        w_.LocalGet(Limit);
        w_.I64Const(delta);
        w_.I64Add();
        w_.LocalSet(Limit);
    }

    void TailArgs() {
        w_.LocalGet(Cpu);
        w_.LocalGet(Slot);
        w_.LocalGet(Limit);
        w_.LocalGet(Nzcv);
    }

    void Replay(const DecodedOp* op) {
        const auto offset = reinterpret_cast<uintptr_t>(op) - reinterpret_cast<uintptr_t>(block_.FirstOp());
        if (offset) {
            w_.LocalGet(Slot);
            w_.I32ConstU(offset);
            w_.I32Add();
            w_.LocalSet(Slot);
        }
        // The caller precharged the whole block. The interpreter's handler
        // refunds the unretired suffix on a fault using the original ordinal.
        TailArgs();
        w_.LocalGet(Slot);
        w_.I32Load(offsetof(DecodedOp, handler), 2);
        w_.ReturnCallIndirect(kHandlerTypeIndex, kDispatchTableIndex);
    }

    void Transfer(uint64_t target, unsigned refund, unsigned nested_ifs) {
        if (refund) ChangeLimit(refund);
        if (self_loop_ && target == block_.start_pc()) {
            // This is the same test used by threaded block links. An exact
            // run that is near its budget returns for interpreter dispatch.
            w_.LocalGet(Limit);
            w_.I64Const(0);
            w_.I64GeS();
            w_.If();
            ChangeLimit(-int64_t(block_.inst_count()));
            w_.Br(nested_ifs + 1);
            w_.End();
        }
        w_.LocalGet(Cpu);
        w_.I64ConstU(target);
        w_.I64Store(offsetof(State, pc), 3);
        TailArgs();
        w_.I32ConstU(reinterpret_cast<uintptr_t>(leave_));
        w_.ReturnCallIndirect(kHandlerTypeIndex, kDispatchTableIndex);
    }

    // ARM carry is the absence of a borrow for subtraction. The operands and
    // result are zero-extended for W operations, so the unsigned 64-bit
    // compares also implement the 32-bit carry tests.
    void PackArithmeticFlags(Value left, Value right, Value result, unsigned width, bool subtract) {
        const auto push_flag = [&](unsigned bit) {
            w_.I32ConstU(bit);
            w_.I32Shl();
        };

        Push64(result);
        w_.I64Const(width - 1);
        w_.I64ShrU();
        w_.I32WrapI64();
        push_flag(31);

        Push64(result);
        w_.I64Eqz();
        push_flag(30);
        w_.I32Or();

        Push64(subtract ? left : result);
        Push64(subtract ? right : left);
        if (subtract)
            w_.I64GeU();
        else
            w_.I64LtU();
        push_flag(29);
        w_.I32Or();

        Push64(left);
        Push64(result);
        w_.I64Xor();
        Push64(subtract ? left : right);
        Push64(subtract ? right : result);
        w_.I64Xor();
        w_.I64And();
        w_.I64Const(width - 1);
        w_.I64ShrU();
        w_.I32WrapI64();
        push_flag(28);
        w_.I32Or();
        w_.LocalSet(Nzcv);
    }

    void TestCondition(unsigned condition) {
        constexpr std::array masks{aarch64::detail::Zero, Carry, Negative, Overflow};
        const auto group = condition >> 1;
        bool invert = (condition & 1) != 0;
        if (group < masks.size()) {
            w_.LocalGet(Nzcv);
            w_.I32ConstU(masks[group]);
            w_.I32And();
            w_.I32Eqz();
            invert = !invert;
        } else if (group == 4) {
            w_.LocalGet(Nzcv);
            w_.I32ConstU(Carry | aarch64::detail::Zero);
            w_.I32And();
            w_.I32ConstU(Carry);
            w_.I32Eq();
        } else {
            w_.LocalGet(Nzcv);
            w_.LocalGet(Nzcv);
            w_.I32Const(3);
            w_.I32ShrU();
            w_.I32Xor();
            w_.I32ConstU(Overflow);
            w_.I32And();
            if (group == 6) {
                w_.LocalGet(Nzcv);
                w_.I32ConstU(aarch64::detail::Zero);
                w_.I32And();
                w_.I32Or();
            }
            w_.I32Eqz();
        }
        if (invert) w_.I32Eqz();
    }

    bool Memory(const DecodedInstruction& op, const DecodedOp* slot) {
        if ((op.word & (1u << 26)) || op.mode != Offset || op.operation > LoadSigned32 || !slot->Has(RetainsPage))
            return false;
        auto& w = w_;
        w.Block();  // Completed access continues at the next decoded operation.
        w.Block();  // All failed checks reach one interpreter replay.

        const bool write = op.operation == Store;
        const bool sign = op.operation >= LoadSigned64;
        const unsigned bytes = op.width / 8;
        const Value base{Value::Kind::Register, op.rn};
        if (op.rn == 31) {
            Push32(base);
            w.I32Const(15);
            w.I32And();
            w.BrIf(0);
        }
        if (write) {
            w.LocalGet(Cpu);
            w.I32Load8U(offsetof(State, exclusive_size));
            w.BrIf(0);
        }

        // The flat TLB only covers low guest addresses. Check the whole
        // transfer and the write permission before touching guest memory.
        Push64(base);
        if (op.immediate) {
            w.I64ConstU(op.immediate);
            w.I64Add();
        }
        const auto guest = Save64();
        Push64(guest);
        w.I64ConstU(UINT32_MAX);
        w.I64GtU();
        w.BrIf(0);
        if (bytes > 1) {
            Push32(guest);
            w.I32ConstU(PageMask);
            w.I32And();
            w.I32ConstU(PageBytes - bytes);
            w.I32GtU();
            w.BrIf(0);
        }

        w.LocalGet(Cpu);
        w.I32Load(offsetof(State, arm_flat_tlb), 2);
        w.I64ExtendI32U();
        const auto table = Save64();
        Push32(table);
        w.I32Eqz();
        w.BrIf(0);
        Push32(table);
        Push32(guest);
        w.I32Const(mem::PAGE_SHIFT);
        w.I32ShrU();
        w.I32Const(2);
        w.I32Shl();
        w.I32Add();
        constexpr auto WriteTableOffset = mem::ArmFlatTlb::PageCount * sizeof(uint32_t);
        w.I32Load(write ? WriteTableOffset : 0, 2);
        w.I64ExtendI32U();
        const auto addend = Save64();
        Push32(addend);
        w.I32Eqz();
        w.BrIf(0);

        if (!write && op.rd != 31) w.LocalGet(Cpu);
        Push32(addend);
        Push32(guest);
        w.I32Add();
        if (write) {
            const auto source = op.rd == 31 ? Constant(0) : Value{Value::Kind::Register, op.rd};
            if (bytes == 8) {
                Push64(source);
                w.I64Store();
            } else {
                Push32(source);
                if (bytes == 1)
                    w.I32Store8();
                else if (bytes == 2)
                    w.I32Store16();
                else
                    w.I32Store();
            }
        } else {
            if (bytes == 1) {
                if (sign)
                    w.I32Load8S();
                else
                    w.I32Load8U();
            } else if (bytes == 2) {
                if (sign)
                    w.I32Load16S();
                else
                    w.I32Load16U();
            } else if (bytes == 4) {
                w.I32Load();
            } else {
                w.I64Load();
            }
            if (op.rd == 31) {
                w.Drop();
            } else {
                if (op.operation == LoadSigned64)
                    w.I64ExtendI32S();
                else if (bytes != 8)
                    w.I64ExtendI32U();
                w.I64Store(RegisterOffset(op.rd), 3);
            }
        }
        w.Br(1);
        w.End();
        Replay(slot);
        w.End();
        return true;
    }

    struct Builder {
        BlockEmitter& e;
        const DecodedOp* slot;
        const DecodedInstruction& op;
        bool terminal = false;

        static Value constant(uint64_t value) { return Constant(value); }

        Value operand(BuilderOperand field) const {
            switch (field) {
                case BuilderOperand::Word:
                    return constant(op.word);
                case BuilderOperand::Immediate:
                    return constant(op.immediate);
                case BuilderOperand::Mask:
                    return constant(op.mask);
                case BuilderOperand::Width:
                    return constant(op.width);
                case BuilderOperand::Operation:
                    return constant(op.operation);
                case BuilderOperand::Mode:
                    return constant(op.mode);
                case BuilderOperand::Shift:
                    return constant(op.shift);
                case BuilderOperand::Rd:
                    return constant(op.rd);
                case BuilderOperand::Rn:
                    return constant(op.rn);
                case BuilderOperand::Rm:
                    return constant(op.rm);
                case BuilderOperand::Ra:
                    return constant(op.ra);
            }
            __builtin_unreachable();
        }

        static Value read_gpr(Value reg, Value sp) {
            if (reg.Immediate() == 31 && !sp.Immediate()) return constant(0);
            return {Value::Kind::Register, reg.Immediate()};
        }

        void write_gpr(Value reg, Value sp, Value value) {
            if (reg.Immediate() == 31 && !sp.Immediate()) return;
            if (value.kind == Value::Kind::Register && value.data == reg.Immediate() && !value.narrow) return;
            auto& w = e.w_;
            w.LocalGet(Cpu);
            e.Push64(value);
            w.I64Store(RegisterOffset(reg.Immediate()), 3);
        }

        static Value read_nzcv() { return {Value::Kind::Flags}; }
        void write_nzcv(Value value) {
            if (value.kind == Value::Kind::Flags) return;
            e.Push32(value);
            e.w_.LocalSet(Nzcv);
        }

        Value test_condition(Value, Value condition) {
            if (condition.Immediate() >= 14) return constant(1);
            e.TestCondition(condition.Immediate());
            e.w_.I64ExtendI32U();
            return e.Save64(true);
        }

        Value pc() const { return constant(e.block_.start_pc() + slot->GuestIndex() * 4); }
        Value bound_target() const { return constant(op.target_pc); }

        void branch(Value predicate, Value target) {
            const auto refund = e.block_.inst_count() - slot->GuestIndex() - 1;
            if (predicate.kind == Value::Kind::Constant) {
                if (!predicate.data) return;
                e.Transfer(target.Immediate(), refund, 0);
                terminal = true;
            } else {
                e.Push32(predicate);
                e.w_.If();
                e.Transfer(target.Immediate(), refund, 1);
                e.w_.End();
            }
        }

        template <bool use_carry, bool live_flags>
        Value add_sub(Value left, Value right, Value width, Value subtract, Value set_flags) {
            static_assert(!use_carry);
            auto& w = e.w_;
            const auto bits = unsigned(width.Immediate());
            const bool sub = subtract.Immediate();
            const bool update = live_flags && set_flags.Immediate();
            if (update && left.kind != Value::Kind::Constant) {
                e.Push64(left);
                left = e.Save64();
            }
            if (update && right.kind != Value::Kind::Constant && right.kind != Value::Kind::Local) {
                e.Push64(right);
                right = e.Save64();
            }
            if (bits == 32) {
                e.Push32(left);
                e.Push32(right);
                if (sub)
                    w.I32Sub();
                else
                    w.I32Add();
                w.I64ExtendI32U();
            } else {
                e.Push64(left);
                e.Push64(right);
                if (sub)
                    w.I64Sub();
                else
                    w.I64Add();
            }
            const auto result = e.Save64(bits == 32);
            if (update) e.PackArithmeticFlags(left, right, result, bits, sub);
            return result;
        }

        Value shift(Value value, Value mode, Value amount, Value width) {
            const auto bits = width.Immediate();
            const auto which = mode.Immediate();
            if (amount.kind == Value::Kind::Constant && !(amount.data & (bits - 1))) return value;
            auto& w = e.w_;
            if (bits == 32) {
                e.Push32(value);
                e.Push32(amount);
                constexpr std::array ops{&WasmCodeEmitter::I32Shl, &WasmCodeEmitter::I32ShrU, &WasmCodeEmitter::I32ShrS,
                                         &WasmCodeEmitter::I32Rotr};
                (w.*ops[which])();
                w.I64ExtendI32U();
            } else {
                e.Push64(value);
                e.Push64(amount);
                constexpr std::array ops{&WasmCodeEmitter::I64Shl, &WasmCodeEmitter::I64ShrU, &WasmCodeEmitter::I64ShrS,
                                         &WasmCodeEmitter::I64Rotr};
                (w.*ops[which])();
            }
            return e.Save64(bits == 32);
        }

        Value eq(Value a, Value b) { return e.BinaryCompare(a, b, true); }
        Value ne(Value a, Value b) { return e.BinaryCompare(a, b, false); }
        Value add(Value a, Value b) {
            return e.Binary<&WasmCodeEmitter::I64Add>(a, b, [](auto x, auto y) { return x + y; });
        }
        Value sub(Value a, Value b) {
            return e.Binary<&WasmCodeEmitter::I64Sub>(a, b, [](auto x, auto y) { return x - y; });
        }
        Value lsr(Value a, Value b) {
            return e.Binary<&WasmCodeEmitter::I64ShrU>(a, b, [](auto x, auto y) { return x >> (y & 63); });
        }
        Value shl(Value a, Value b) {
            return e.Binary<&WasmCodeEmitter::I64Shl>(a, b, [](auto x, auto y) { return x << (y & 63); });
        }
        Value asr(Value a, Value b) {
            return e.Binary<&WasmCodeEmitter::I64ShrS>(
                a, b, [](auto x, auto y) { return uint64_t(std::bit_cast<int64_t>(x) >> (y & 63)); });
        }
        Value bit_and(Value a, Value b) {
            if (b.kind == Value::Kind::Constant) {
                if (b.data == UINT64_MAX) return a;
                if (b.data == UINT32_MAX) {
                    if (a.kind == Value::Kind::Register) return {a.kind, a.data, true};
                    if (a.narrow || a.kind == Value::Kind::Flags) return a;
                }
            }
            return e.Binary<&WasmCodeEmitter::I64And>(a, b, [](auto x, auto y) { return x & y; });
        }
        Value bit_or(Value a, Value b) {
            return e.Binary<&WasmCodeEmitter::I64Or>(a, b, [](auto x, auto y) { return x | y; });
        }
        Value bit_xor(Value a, Value b) {
            return e.Binary<&WasmCodeEmitter::I64Xor>(a, b, [](auto x, auto y) { return x ^ y; });
        }
        Value bit_not(Value value) { return bit_xor(value, constant(UINT64_MAX)); }

        Value select(Value predicate, Value yes, Value no) {
            if (predicate.kind == Value::Kind::Constant) return predicate.data ? yes : no;
            e.Push64(yes);
            e.Push64(no);
            e.Push32(predicate);
            e.w_.Select();
            return e.Save64();
        }

        template <Kind kind>
        bool memory() {
            static_assert(kind == Kind::LoadStoreImmediate);
            return e.Memory(op, slot);
        }
    };

    Value BinaryCompare(Value a, Value b, bool equal) {
        if (equal) return Compare<&WasmCodeEmitter::I64Eq>(a, b, [](auto x, auto y) { return x == y; });
        return Compare<&WasmCodeEmitter::I64Ne>(a, b, [](auto x, auto y) { return x != y; });
    }

    bool EmitBody() {
        bool emitted = false;
        for (auto* slot = block_.FirstOp(); slot != block_.Sentinel(); slot = slot->NextOp()) {
            const auto word = block_.Word(slot->GuestIndex());
            if (word == NopWord) continue;
            auto op = DecodeFields(word);
            BindBlockOperands(op, block_.start_pc() + 4 * slot->GuestIndex());
            used_ = 0;
            Builder b{*this, slot, op};
            bool handled = slot->Has(RetainsPage);
            if (handled) {
                switch (op.kind) {
                    case Kind::Address:
                        BuildAddress(b);
                        break;
                    case Kind::AddSubImmediate:
                        BuildInteger<Kind::AddSubImmediate, false>(b);
                        break;
                    case Kind::AddSubShifted:
                        BuildInteger<Kind::AddSubShifted, false>(b);
                        break;
                    case Kind::AddSubExtended:
                        BuildInteger<Kind::AddSubExtended, false>(b);
                        break;
                    case Kind::MoveWide:
                        BuildInteger<Kind::MoveWide, false>(b);
                        break;
                    case Kind::BranchImmediate:
                        BuildControl<Kind::BranchImmediate>(b);
                        break;
                    case Kind::BranchCondition:
                        BuildControl<Kind::BranchCondition>(b);
                        break;
                    case Kind::CompareBranch:
                        BuildControl<Kind::CompareBranch>(b);
                        break;
                    case Kind::TestBranch:
                        BuildControl<Kind::TestBranch>(b);
                        break;
                    case Kind::LoadStoreImmediate:
                        handled = BuildMemory<Kind::LoadStoreImmediate>(b);
                        break;
                    default:
                        handled = false;
                        break;
                }
            }
            if (!handled) {
                if (emitted) Replay(slot);
                return emitted;
            }
            emitted = true;
            if (b.terminal) return true;
        }
        if (!emitted || !block_.HasSentinel()) return false;
        Replay(block_.Sentinel());
        return true;
    }

public:
    BlockEmitter(const BasicBlock& block, HandlerFunc leave, bool allow_self_loop)
        : block_(block), leave_(leave), self_loop_(allow_self_loop && HasSelfLoop(block)) {}

    std::vector<uint8_t> Compile(std::string_view debug_name) {
        w_.ResetAll(kArmHandlerParamCount);
        if (self_loop_) w_.Loop();
        if (!EmitBody()) return {};
        if (self_loop_) {
            w_.End();
            w_.Unreachable();
        }
        return w_.BuildArmModule(debug_name);
    }
};

}  // namespace

std::vector<uint8_t> CompileArmWasmBlock(const aarch64::detail::BasicBlock& block, aarch64::detail::HandlerFunc leave,
                                         std::string_view debug_name, bool allow_self_loop) {
    static_assert(FIBERCPU_AARCH64_PIN_COUNT == 0 && !FIBERCPU_AARCH64_MICRO_TLB);
    static_assert(sizeof(uintptr_t) == 4);
    return BlockEmitter(block, leave, allow_self_loop).Compile(debug_name);
}

}  // namespace fiberish::arm_jit
