#include "jit/arm_wasm_builder.h"

#include <algorithm>
#include <array>
#include <bit>
#include <cassert>
#include <cstddef>
#include <optional>

#include "aarch64/block.h"
#include "aarch64/block_operands.h"
#include "aarch64/builder_integer.h"
#include "aarch64/builder_memory.h"
#include "aarch64/builder_primitives.h"
#include "aarch64/decoder.h"
#include "aarch64/flag_liveness.h"
#include "aarch64/floating.h"
#include "aarch64/register_decoder.h"
#include "jit/arm_direct_jit.h"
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
    bool shared_ = false;
    bool self_loop_;
    bool link_direct_;
    enum class LoopPass { Normal, First, Repeat };
    LoopPass pass_ = LoopPass::Normal;
    // Avoid doubling large bodies and their per-Worker module cache cost.
    static constexpr unsigned MaxPeeledOps = 16;
    std::array<uint32_t, BlockMax> loop_addresses_{};
    std::span<BasicBlock* const> batch_members_;
    std::array<uint32_t, 32> registers_{};
    uint32_t initialized_ = 0;
    uint32_t dirty_ = 0;
    std::array<uint32_t, 32> vectors_{};
    uint32_t initialized_vectors_ = 0;
    uint32_t dirty_vectors_ = 0;
    uint32_t memory_address_ = 0;
    uint32_t memory_page_tag_ = 0;
    std::vector<uint32_t> temporaries_;
    unsigned used_ = 0;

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

    uint32_t RegisterLocal(unsigned reg) {
        auto& local = registers_[reg];
        if (!local) local = w_.AddLocal(ValType::I64);
        return local;
    }

    uint32_t ReadRegister(unsigned reg) {
        const auto local = RegisterLocal(reg);
        const auto bit = uint32_t{1} << reg;
        // A first-touch load must dominate later reads on every continuing path.
        if (!(initialized_ & bit)) {
            w_.LocalGet(Cpu);
            w_.I64Load(RegisterOffset(reg), 3);
            w_.LocalSet(local);
            initialized_ |= bit;
        }
        return local;
    }

    void WriteRegister(unsigned reg) {
        w_.LocalSet(RegisterLocal(reg));
        const auto bit = uint32_t{1} << reg;
        initialized_ |= bit;
        dirty_ |= bit;
    }

    void FlushRegisters(uint32_t dirty) {
        for (; dirty; dirty &= dirty - 1) {
            const auto reg = std::countr_zero(dirty);
            w_.LocalGet(Cpu);
            w_.LocalGet(registers_[reg]);
            w_.I64Store(RegisterOffset(reg), 3);
        }
    }

    static uint32_t VectorOffset(unsigned reg) { return offsetof(State, v) + reg * sizeof(Vector128); }

    uint32_t VectorLocal(unsigned reg) {
        auto& local = vectors_[reg];
        if (!local) local = w_.AddLocal(ValType::V128);
        return local;
    }

    void PushVector(unsigned reg) {
        const auto local = VectorLocal(reg);
        const auto bit = uint32_t{1} << reg;
        if (!(initialized_vectors_ & bit)) {
            w_.LocalGet(Cpu);
            w_.V128Load(VectorOffset(reg), 4);
            w_.LocalTee(local);
            initialized_vectors_ |= bit;
        } else {
            w_.LocalGet(local);
        }
    }

    void WriteVector(unsigned reg, bool full_width = true) {
        if (!full_width) {
            w_.I64Const(0);
            w_.I64x2ReplaceLane(1);
        }
        w_.LocalSet(VectorLocal(reg));
        const auto bit = uint32_t{1} << reg;
        initialized_vectors_ |= bit;
        dirty_vectors_ |= bit;
    }

    void FlushVectors(uint32_t dirty) {
        for (; dirty; dirty &= dirty - 1) {
            const auto reg = std::countr_zero(dirty);
            w_.LocalGet(Cpu);
            w_.LocalGet(vectors_[reg]);
            w_.V128Store(VectorOffset(reg), 4);
        }
    }

    uint32_t ReserveTemp() {
        if (used_ == temporaries_.size()) temporaries_.push_back(w_.AddLocal(ValType::I64));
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
                w_.LocalGet(ReadRegister(value.data));
                if (value.narrow) {
                    w_.I32WrapI64();
                    w_.I64ExtendI32U();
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
                w_.LocalGet(ReadRegister(value.data));
                w_.I32WrapI64();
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

    void AdvanceSlot(const DecodedOp* op) {
        const auto offset = reinterpret_cast<uintptr_t>(op) - reinterpret_cast<uintptr_t>(block_.FirstOp());
        if (offset) {
            w_.LocalGet(Slot);
            w_.I32ConstU(offset);
            w_.I32Add();
            w_.LocalSet(Slot);
        }
    }

    void Replay(const DecodedOp* op, uint32_t dirty, uint32_t dirty_vectors) {
        FlushRegisters(dirty);
        FlushVectors(dirty_vectors);
        AdvanceSlot(op);
        // The caller precharged the whole block. The interpreter's handler
        // refunds the unretired suffix on a fault using the original ordinal.
        // NZCV travels in the handler ABI. No Wasm locals survive the replay.
        TailArgs();
        w_.LocalGet(Slot);
        w_.I32Load(offsetof(DecodedOp, handler), 2);
        w_.ReturnCallIndirect(kHandlerTypeIndex, kDispatchTableIndex);
    }

    void TransferIndirect(const DecodedOp* op, Value target) {
        FlushRegisters(dirty_);
        FlushVectors(dirty_vectors_);
        const auto refund = block_.inst_count() - op->GuestIndex() - 1;
        if (refund) ChangeLimit(refund);
        w_.LocalGet(Cpu);
        Push64(target);
        w_.I64Store(offsetof(State, pc), 3);
        AdvanceSlot(op);
        TailArgs();
        w_.I32ConstU(reinterpret_cast<uintptr_t>(&ArmWasmJitBranchIndirect));
        w_.ReturnCallIndirect(kHandlerTypeIndex, kDispatchTableIndex);
    }

    void TransferWithinBatch(uint64_t target) {
        if (target == block_.start_pc()) return;
        const auto member = std::find_if(batch_members_.begin(), batch_members_.end(),
                                         [target](const BasicBlock* block) { return block->start_pc() == target; });
        if (member == batch_members_.end()) return;
        const auto* block = *member;
        // An owner can enter a compiled body only after the whole batch is
        // published. Invalidating any member retires the batch. Generated code
        // yields to native callbacks by tail exit, so the live member cannot
        // be replaced while a body is executing on the single guest CPU.
        w_.LocalGet(Limit);
        w_.I64Const(0);
        w_.I64GeS();
        w_.If();
        w_.LocalGet(Cpu);
        w_.I32ConstU(reinterpret_cast<uintptr_t>(block));
        w_.I32Store(offsetof(State, last_block), 2);
        w_.LocalGet(Cpu);
        w_.I32ConstU(reinterpret_cast<uintptr_t>(block->FirstOp()));
        w_.LocalGet(Limit);
        w_.I64Const(block->inst_count());
        w_.I64Sub();
        w_.LocalGet(Nzcv);
        w_.ReturnCall(uint32_t(member - batch_members_.begin()) + 1);
        w_.End();
    }

    void Transfer(const DecodedOp* slot, uint64_t target, unsigned refund, unsigned nested_ifs) {
        if (pass_ == LoopPass::Normal) {
            FlushRegisters(dirty_);
            FlushVectors(dirty_vectors_);
        }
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
        if (pass_ != LoopPass::Normal) {
            // The next iteration consumes locals directly. Spill only on an exit.
            FlushRegisters(dirty_);
            FlushVectors(dirty_vectors_);
        }
        if (link_direct_ && slot->Has(HasBranchLink)) {
            if (!batch_members_.empty()) TransferWithinBatch(target);
            // Taken direct branches can reuse the existing fixed-link
            // validation and target budget charge, including JIT targets
            // in another grouped module. Advance to the branch's own link.
            AdvanceSlot(slot);
            TailArgs();
            w_.I32ConstU(reinterpret_cast<uintptr_t>(&ArmWasmJitBranchDirect));
            w_.ReturnCallIndirect(kHandlerTypeIndex, kDispatchTableIndex);
            return;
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
    Value PackArithmeticFlags(Value left, Value right, Value result, unsigned width, bool subtract) {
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
        w_.I64ExtendI32U();
        return Save64(true);
    }

    void TestCondition(Value flags, unsigned condition) {
        constexpr std::array masks{aarch64::detail::Zero, Carry, Negative, Overflow};
        const auto group = condition >> 1;
        bool invert = (condition & 1) != 0;
        if (group < masks.size()) {
            Push32(flags);
            w_.I32ConstU(masks[group]);
            w_.I32And();
            w_.I32Eqz();
            invert = !invert;
        } else if (group == 4) {
            Push32(flags);
            w_.I32ConstU(Carry | aarch64::detail::Zero);
            w_.I32And();
            w_.I32ConstU(Carry);
            w_.I32Eq();
        } else {
            Push32(flags);
            Push32(flags);
            w_.I32Const(3);
            w_.I32ShrU();
            w_.I32Xor();
            w_.I32ConstU(Overflow);
            w_.I32And();
            if (group == 6) {
                Push32(flags);
                w_.I32ConstU(aarch64::detail::Zero);
                w_.I32And();
                w_.I32Or();
            }
            w_.I32Eqz();
        }
        if (invert) w_.I32Eqz();
    }

    static Value Gpr(unsigned reg, bool sp = false) {
        return reg == 31 && !sp ? Constant(0) : Value{Value::Kind::Register, reg};
    }

    static bool CanEmitFloatBits(const DecodedInstruction& op) {
        switch (DecodeFloatFamily(op.word)) {
            case FloatFamily::Immediate:
            case FloatFamily::MoveFromVector:
            case FloatFamily::MoveToVector:
                return true;
            case FloatFamily::Unary:
                return Field(op.word, 15, 6) <= 2;
            default:
                return false;
        }
    }

    static bool CanEmitVectorCopy(uint32_t word, bool q, bool u, bool scalar) {
        const auto imm5 = Field(word, 16, 5);
        const auto imm4 = Field(word, 11, 4);
        if (!(imm5 & 15)) return false;
        const auto size = std::countr_zero(imm5);
        if (scalar) return !u && !imm4;
        if (u) return q && !(imm4 & Ones(size));
        switch (imm4) {
            case 0:
                return q || size < 3;
            case 1:
                return (q || size < 3) && !(imm5 >> (size + 1));
            case 3:
                return q;
            case 5:
                return size < (q ? 3 : 2);
            case 7:
                return q == (size == 3);
            default:
                return false;
        }
    }

    void PushFloatBits(unsigned reg, unsigned width) {
        PushVector(reg);
        VectorLane(width == 32 ? 2 : 3, 0);
        if (width == 32) w_.I64ExtendI32U();
    }

    void FloatBits(const DecodedInstruction& op) {
        // FMOV, FABS and FNEG transform bits without consulting FPCR or FPSR.
        const unsigned width = Field(op.word, 22, 2) == 0 ? 32 : 64;
        const auto family = DecodeFloatFamily(op.word);
        if (family == FloatFamily::MoveFromVector) {
            if (op.rd != 31) {
                PushFloatBits(op.rn, width);
                WriteRegister(op.rd);
            }
            return;
        }
        if (family == FloatFamily::Immediate) {
            w_.V128Const(FPImmediate(width, Field(op.word, 13, 8)), 0);
            WriteVector(op.rd);
            return;
        }

        w_.V128ConstZero();
        switch (family) {
            case FloatFamily::MoveToVector:
                if (width == 32) {
                    Push32(Gpr(op.rn));
                    w_.I64ExtendI32U();
                } else {
                    Push64(Gpr(op.rn));
                }
                break;
            case FloatFamily::Unary: {
                PushFloatBits(op.rn, width);
                const auto operation = Field(op.word, 15, 6);
                if (operation == 1) {
                    w_.I64ConstU(~FPBits(width).sign);
                    w_.I64And();
                } else if (operation == 2) {
                    w_.I64ConstU(FPBits(width).sign);
                    w_.I64Xor();
                }
                break;
            }
            default:
                __builtin_unreachable();
        }
        w_.I64x2ReplaceLane(0);
        WriteVector(op.rd);
    }

    void VectorLane(unsigned size, unsigned lane, bool sign = false) {
        using enum Opcode;
        constexpr std::array extract_signed{I8X16ExtractLaneS, I16X8ExtractLaneS, I32X4ExtractLane, I64X2ExtractLane};
        constexpr std::array extract_unsigned{I8X16ExtractLaneU, I16X8ExtractLaneU, I32X4ExtractLane, I64X2ExtractLane};
        w_.SimdLaneOp((sign ? extract_signed : extract_unsigned)[size], lane);
    }

    void VectorCopy(const DecodedInstruction& op, bool q, bool u) {
        using enum Opcode;
        constexpr std::array replace{I8X16ReplaceLane, I16X8ReplaceLane, I32X4ReplaceLane, I64X2ReplaceLane};
        constexpr std::array splat{I8X16Splat, I16X8Splat, I32X4Splat, I64X2Splat};
        const auto imm5 = Field(op.word, 16, 5);
        const auto imm4 = Field(op.word, 11, 4);
        const auto size = std::countr_zero(imm5);
        const auto index = imm5 >> (size + 1);
        if (Field(op.word, 28, 1)) {
            w_.V128ConstZero();
            PushVector(op.rn);
            VectorLane(size, index);
            w_.SimdLaneOp(replace[size], 0);
            WriteVector(op.rd);
            return;
        }
        if (u) {
            PushVector(op.rd);
            PushVector(op.rn);
            VectorLane(size, imm4 >> size);
            w_.SimdLaneOp(replace[size], index);
        } else if (imm4 == 0) {
            PushVector(op.rn);
            VectorLane(size, index);
            w_.SimdOp(splat[size]);
        } else if (imm4 == 1 || imm4 == 3) {
            if (imm4 == 3) PushVector(op.rd);
            if (size == 3)
                Push64(Gpr(op.rn));
            else
                Push32(Gpr(op.rn));
            if (imm4 == 1)
                w_.SimdOp(splat[size]);
            else
                w_.SimdLaneOp(replace[size], index);
        } else {
            if (op.rd == 31) return;
            const bool sign = imm4 == 5;
            PushVector(op.rn);
            VectorLane(size, index, sign);
            if (sign && q)
                w_.I64ExtendI32S();
            else if (size != 3)
                w_.I64ExtendI32U();
            WriteRegister(op.rd);
            return;
        }
        WriteVector(op.rd, q);
    }

    void VectorImmediate(const DecodedInstruction& op, bool q) {
        const auto immediate = DecodeVectorImmediate(op.word);
        const bool merge = immediate.mode == VectorImmediateMode::Or || immediate.mode == VectorImmediateMode::BitClear;
        const auto bits = immediate.mode == VectorImmediateMode::Float ? FPImmediate(immediate.width, immediate.bits)
                                                                       : immediate.bits;
        const auto value = Replicate(bits, immediate.width, 64);
        if (merge) PushVector(op.rd);
        w_.V128Const(value, q ? value : 0);
        if (immediate.mode == VectorImmediateMode::Or)
            w_.V128Or();
        else if (immediate.mode == VectorImmediateMode::BitClear)
            w_.V128AndNot();
        WriteVector(op.rd, q || !merge);
    }

    static bool CanEmitVector(const DecodedInstruction& op) {
        const auto word = op.word;
        const bool q = Field(word, 30, 1);
        const bool u = Field(word, 29, 1);
        const bool scalar = Field(word, 28, 1);
        const unsigned size = Field(word, 22, 2);
        switch (DecodeVectorFamily(word)) {
            case VectorFamily::Three: {
                const auto operation = Field(word, 11, 5);
                if (scalar) return false;
                if (operation == 3) return true;  // Here size selects a logical opcode, not the lane width.
                if (size == 3 && !q) return false;
                switch (operation) {
                    case 6:
                    case 7:
                        return size < 3 || !u;
                    case 12:
                    case 13:
                    case 18:
                        return size < 3;
                    case 16:
                    case 17:
                        return true;
                    case 19:
                        return size < 3 && !u;
                    default:
                        return false;
                }
            }
            case VectorFamily::Structure:
                return ContiguousVectorRegisterCount(word) != 0;
            case VectorFamily::Copy:
                return CanEmitVectorCopy(word, q, u, scalar);
            case VectorFamily::ModifiedImmediate:
                return DecodeVectorImmediate(word).mode != VectorImmediateMode::Invalid;
            case VectorFamily::Extract:
                return Field(word, 11, 4) < (q ? 16u : 8u);
            case VectorFamily::Permute: {
                const auto operation = Field(word, 12, 3);
                return (q || size < 3) && (operation & 3);
            }
            case VectorFamily::Table:
                return true;
            default:
                return false;
        }
    }

    void VectorLogical(const DecodedInstruction& op, unsigned logic) {
        if (logic == 6 || logic == 7) {
            PushVector(logic == 6 ? op.rn : op.rd);
            PushVector(logic == 6 ? op.rd : op.rn);
            PushVector(op.rm);
            w_.V128Bitselect();
            return;
        }
        PushVector(op.rn);
        PushVector(op.rm);
        switch (logic) {
            case 0:
                w_.V128And();
                break;
            case 1:
                w_.V128AndNot();
                break;
            case 2:
                w_.V128Or();
                break;
            case 3:
                w_.V128Not();
                w_.V128Or();
                break;
            case 4:
                w_.V128Xor();
                break;
            case 5:
                PushVector(op.rd);
                w_.V128Bitselect();
                break;
        }
    }

    void VectorMultiply(const DecodedInstruction& op, bool q, unsigned size) {
        using enum Opcode;
        PushVector(op.rn);
        PushVector(op.rm);
        if (size) {
            w_.SimdOp(size == 1 ? I16X8Mul : I32X4Mul);
            return;
        }
        // With no byte multiply in Wasm SIMD, take the low byte of each widened product.
        w_.SimdOp(I16X8ExtmulLowI8X16U);
        if (q) {
            PushVector(op.rn);
            PushVector(op.rm);
            w_.SimdOp(I16X8ExtmulHighI8X16U);
        } else {
            w_.V128ConstZero();
        }
        static constexpr uint8_t low_bytes[] = {0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30};
        w_.I8x16Shuffle(low_bytes);
    }

    void VectorThree(const DecodedInstruction& op, bool q, bool u, unsigned size) {
        using enum Opcode;
        constexpr std::array add{I8X16Add, I16X8Add, I32X4Add, I64X2Add};
        constexpr std::array sub{I8X16Sub, I16X8Sub, I32X4Sub, I64X2Sub};
        constexpr std::array equal{I8X16Eq, I16X8Eq, I32X4Eq, I64X2Eq};
        const auto operation = Field(op.word, 11, 5);
        if (operation == 3) {
            VectorLogical(op, size | (u ? 4 : 0));
        } else if (operation == 18 || operation == 19) {
            if (operation == 18) PushVector(op.rd);
            VectorMultiply(op, q, size);
            if (operation == 18) w_.SimdOp((u ? sub : add)[size]);
        } else {
            PushVector(op.rn);
            PushVector(op.rm);
            switch (operation) {
                case 6: {
                    constexpr std::array gt_signed{I8X16GtS, I16X8GtS, I32X4GtS, I64X2GtS};
                    constexpr std::array gt_unsigned{I8X16GtU, I16X8GtU, I32X4GtU};
                    w_.SimdOp(u ? gt_unsigned[size] : gt_signed[size]);
                    break;
                }
                case 7: {
                    constexpr std::array ge_signed{I8X16GeS, I16X8GeS, I32X4GeS, I64X2GeS};
                    constexpr std::array ge_unsigned{I8X16GeU, I16X8GeU, I32X4GeU};
                    w_.SimdOp(u ? ge_unsigned[size] : ge_signed[size]);
                    break;
                }
                case 12: {
                    constexpr std::array max_signed{I8X16MaxS, I16X8MaxS, I32X4MaxS};
                    constexpr std::array max_unsigned{I8X16MaxU, I16X8MaxU, I32X4MaxU};
                    w_.SimdOp((u ? max_unsigned : max_signed)[size]);
                    break;
                }
                case 13: {
                    constexpr std::array min_signed{I8X16MinS, I16X8MinS, I32X4MinS};
                    constexpr std::array min_unsigned{I8X16MinU, I16X8MinU, I32X4MinU};
                    w_.SimdOp((u ? min_unsigned : min_signed)[size]);
                    break;
                }
                case 16:
                    w_.SimdOp((u ? sub : add)[size]);
                    break;
                case 17:
                    if (!u) {
                        w_.V128And();
                        w_.V128ConstZero();
                    }
                    w_.SimdOp(equal[size]);
                    if (!u) w_.V128Not();
                    break;
            }
        }
    }

    void VectorPermute(const DecodedInstruction& op, unsigned bytes, unsigned size) {
        const unsigned lane_bytes = 1u << size;
        const unsigned lanes = bytes / lane_bytes;
        const unsigned half = lanes / 2;
        const unsigned opcode = Field(op.word, 12, 3);
        const bool second = opcode & 4;
        std::array<uint8_t, 16> shuffle{};
        for (unsigned i = 0; i < half; ++i) {
            const bool unzip = (opcode & 3) == 1;
            const bool zip = (opcode & 3) == 3;
            const unsigned source = zip ? i + second * half : i * 2 + second;
            const unsigned a = unzip ? i : i * 2;
            const unsigned b = unzip ? i + half : i * 2 + 1;
            for (unsigned j = 0; j < lane_bytes; ++j) {
                shuffle[a * lane_bytes + j] = source * lane_bytes + j;
                shuffle[b * lane_bytes + j] = 16 + source * lane_bytes + j;
            }
        }
        w_.I8x16Shuffle(shuffle.data());
    }

    void VectorTable(const DecodedInstruction& op) {
        const unsigned length = 1 + Field(op.word, 13, 2);
        const bool keep = Field(op.word, 12, 1);
        for (unsigned i = 0; i < length; ++i) {
            PushVector((op.rn + i) & 31);
            PushVector(op.rm);
            if (i) {
                // Swizzle zeros out indexes outside [0, 15], including wrapped underflows.
                w_.I32Const(16 * i);
                w_.SimdOp(Opcode::I8X16Splat);
                w_.I8x16Sub();
            }
            w_.SimdOp(Opcode::I8X16Swizzle);
            if (i) w_.V128Or();
        }
        if (keep) {
            PushVector(op.rd);
            PushVector(op.rm);
            w_.I32Const(16 * length);
            w_.SimdOp(Opcode::I8X16Splat);
            w_.SimdOp(Opcode::I8X16LtU);
            w_.V128Bitselect();
        }
    }

    void Vector(const DecodedInstruction& op, const DecodedOp* slot) {
        const bool q = Field(op.word, 30, 1);
        const bool u = Field(op.word, 29, 1);
        const unsigned size = Field(op.word, 22, 2);
        const unsigned bytes = q ? 16 : 8;
        switch (DecodeVectorFamily(op.word)) {
            case VectorFamily::Structure: {
                auto transfer = op;
                transfer.operation = Field(op.word, 22, 1) ? Load : Store;
                transfer.width = bytes * 8;
                Memory<Kind::Vector>(transfer, slot, ContiguousVectorRegisterCount(op.word));
                return;
            }
            case VectorFamily::Copy:
                VectorCopy(op, q, u);
                return;
            case VectorFamily::ModifiedImmediate:
                VectorImmediate(op, q);
                return;
            case VectorFamily::Three:
                VectorThree(op, q, u, size);
                break;
            case VectorFamily::Table:
                VectorTable(op);
                break;
            case VectorFamily::Extract: {
                const auto index = Field(op.word, 11, 4);
                std::array<uint8_t, 16> shuffle{};
                for (unsigned i = 0; i < bytes; ++i) {
                    const auto source = i + index;
                    shuffle[i] = source < bytes ? source : 16 + source - bytes;
                }
                PushVector(op.rn);
                PushVector(op.rm);
                w_.I8x16Shuffle(shuffle.data());
                break;
            }
            case VectorFamily::Permute:
                PushVector(op.rn);
                PushVector(op.rm);
                VectorPermute(op, bytes, size);
                break;
            default:
                __builtin_unreachable();
        }
        WriteVector(op.rd, q);
    }

    static bool CanEmitMemory(const DecodedInstruction& op) {
        // The reserved vector literal encoding wraps to zero in DecodedInstruction::width.
        return op.width != 0 && op.operation <= LoadSigned32 &&
               (op.kind != Kind::LoadStoreImmediate || op.mode != Unprivileged);
    }

    void VectorMemoryTransfer(const DecodedInstruction& op, unsigned reg, unsigned offset) {
        auto& w = w_;
        if (op.operation == Store) {
            PushVector(reg);
            switch (op.width) {
                case 8:
                    w.V128Store8Lane(0, offset);
                    break;
                case 16:
                    w.V128Store16Lane(0, offset);
                    break;
                case 32:
                    w.V128Store32Lane(0, offset);
                    break;
                case 64:
                    w.V128Store64Lane(0, offset);
                    break;
                case 128:
                    w.V128Store(offset);
                    break;
            }
        } else {
            switch (op.width) {
                case 8:
                    w.V128ConstZero();
                    w.V128Load8Lane(0, offset);
                    break;
                case 16:
                    w.V128ConstZero();
                    w.V128Load16Lane(0, offset);
                    break;
                case 32:
                    w.V128Load32Zero(offset);
                    break;
                case 64:
                    w.V128Load64Zero(offset);
                    break;
                case 128:
                    w.V128Load(offset);
                    break;
            }
            WriteVector(reg);
        }
    }

    void MemoryTransfer(const DecodedInstruction& op, unsigned reg, unsigned offset) {
        auto& w = w_;
        const unsigned bytes = op.width / 8;
        if (shared_ && Field(op.word, 26, 1)) {
            const bool store = op.operation == Store;
            if (!store) w.V128ConstZero();
            for (unsigned i = 0; i < bytes; i += 8) {
                w.LocalGet(memory_address_);
                if (store) {
                    PushVector(reg);
                    if (bytes >= 8)
                        w.I64x2ExtractLane(i / 8);
                    else
                        w.I32x4ExtractLane(0);
                }
                w.AtomicMemory(std::min(bytes, 8u), store, offset + i);
                if (!store) {
                    if (bytes >= 8)
                        w.I64x2ReplaceLane(i / 8);
                    else
                        w.I32x4ReplaceLane(0);
                }
            }
            if (!store) WriteVector(reg);
            return;
        }
        w.LocalGet(memory_address_);
        if (Field(op.word, 26, 1)) {
            VectorMemoryTransfer(op, reg, offset);
            return;
        }
        if (op.operation == Store) {
            if (shared_) {
                if (bytes == 8)
                    Push64(Gpr(reg));
                else
                    Push32(Gpr(reg));
                w.AtomicMemory(bytes, true, offset);
            } else if (bytes == 8) {
                Push64(Gpr(reg));
                w.I64Store(offset);
            } else {
                Push32(Gpr(reg));
                if (bytes == 1)
                    w.I32Store8(offset);
                else if (bytes == 2)
                    w.I32Store16(offset);
                else
                    w.I32Store(offset);
            }
            return;
        }

        const bool sign = op.operation >= LoadSigned64;
        if (shared_) {
            w.AtomicMemory(bytes, false, offset);
            if (sign && bytes == 1) w.I32Extend8S();
            if (sign && bytes == 2) w.I32Extend16S();
        } else if (bytes == 1) {
            if (sign)
                w.I32Load8S(offset);
            else
                w.I32Load8U(offset);
        } else if (bytes == 2) {
            if (sign)
                w.I32Load16S(offset);
            else
                w.I32Load16U(offset);
        } else if (bytes == 4) {
            w.I32Load(offset);
        } else {
            w.I64Load(offset);
        }
        if (reg == 31) {
            w.Drop();
        } else {
            if (op.operation == LoadSigned64)
                w.I64ExtendI32S();
            else if (bytes != 8)
                w.I64ExtendI32U();
            WriteRegister(reg);
        }
    }

    template <Kind kind>
    void Memory(const DecodedInstruction& op, const DecodedOp* slot,
                unsigned count = kind == Kind::LoadStorePair ? 2 : 1) {
        const auto replay_dirty = dirty_;
        const auto replay_dirty_vectors = dirty_vectors_;
        auto& w = w_;
        // The first iteration executed every guard in program order. No
        // callback, TLB invalidation or change of exclusive state is possible
        // on a Wasm backedge. Reuse only the translation, never the value.
        constexpr bool fixed_offset =
            kind == Kind::LoadStoreImmediate || kind == Kind::LoadStorePair || kind == Kind::LoadLiteral;
        if constexpr (fixed_offset) {
            if (shared_ && pass_ == LoopPass::Repeat &&
                (kind == Kind::LoadLiteral || !(dirty_ & (uint32_t{1} << op.rn)))) {
                memory_address_ = loop_addresses_[slot->GuestIndex()];
                MemoryTransfer(op, op.rd, 0);
                if constexpr (kind == Kind::LoadStorePair) MemoryTransfer(op, op.ra, op.width / 8);
                return;
            }
        }
        if (!memory_page_tag_) memory_page_tag_ = w.AddLocal(ValType::I32);
        // Reserve a distinct address local for each shared access in the
        // peeled loop. Other paths never read a previous translation.
        if (!memory_address_ || (shared_ && pass_ != LoopPass::Normal)) memory_address_ = w.AddLocal(ValType::I32);
        if (shared_ && pass_ == LoopPass::First) loop_addresses_[slot->GuestIndex()] = memory_address_;
        w.Block();  // Completed access continues at the next decoded operation.
        w.Block();  // All failed checks reach one interpreter replay.

        const bool write = op.operation == Store;
        const unsigned bytes = op.width / 8;
        const unsigned span = count * bytes;
        if (write) {
            w.LocalGet(Cpu);
            w.I32Load8U(offsetof(State, exclusive_size));
            w.BrIf(0);
        }

        Value guest;
        Value writeback;
        bool update_base = false;
        if constexpr (kind == Kind::LoadLiteral) {
            guest = Constant(op.target_pc);
        } else {
            const auto base = Gpr(op.rn, true);
            if (op.rn == 31) {
                Push32(base);
                w.I32Const(15);
                w.I32And();
                w.BrIf(0);
            }
            if constexpr (kind == Kind::Vector) {
                guest = base;
                update_base = Field(op.word, 23, 1);
                if (update_base) {
                    const auto increment = op.rm == 31 ? Constant(span) : Gpr(op.rm);
                    writeback = Binary<&WasmCodeEmitter::I64Add>(base, increment, [](auto a, auto b) { return a + b; });
                }
            } else if constexpr (kind == Kind::LoadStoreRegister) {
                Push64(base);
                const auto index = Gpr(op.rm);
                if ((op.mode & 3) == 3) {
                    Push64(index);
                } else {
                    Push32(index);
                    if (op.mode & 4)
                        w.I64ExtendI32S();
                    else
                        w.I64ExtendI32U();
                }
                if (op.shift) {
                    w.I64ConstU(op.shift);
                    w.I64Shl();
                }
                w.I64Add();
                guest = Save64();
            } else {
                update_base = op.immediate && (op.mode == PostIndex || op.mode == PreIndex);
                writeback = op.immediate ? Binary<&WasmCodeEmitter::I64Add>(base, Constant(op.immediate),
                                                                            [](auto a, auto b) { return a + b; })
                                         : base;
                guest = op.mode == PostIndex ? base : writeback;
            }
        }
        // Check VA39 and natural atomic alignment together. A single
        // aligned scalar cannot cross a page. Pairs and split vectors
        // still need a full-span check before the first element is visible.
        const unsigned alignment = shared_ ? std::min(bytes, 8u) : 1;
        Push64(guest);
        if (alignment > 1) {
            w.I64ConstU(~uint64_t{mem::ArmTaskSize - 1} | (alignment - 1));
            w.I64And();
            w.I64Const(0);
            w.I64Ne();
        } else {
            w.I64ConstU(mem::ArmTaskSize - 1);
            w.I64GtU();
        }
        w.BrIf(0);
        if (span > alignment) {
            Push32(guest);
            w.I32ConstU(PageMask);
            w.I32And();
            w.I32ConstU(PageBytes - span);
            w.I32GtU();
            w.BrIf(0);
        }

        // Use the same tagged entries and permission checks as the interpreter's data TLB.
        const auto table_offset = write ? offsetof(mem::SoftTlb, write_tlb) : offsetof(mem::SoftTlb, read_tlb);
        const auto tag_offset = offsetof(mem::MicroTLB, tags) + (write ? sizeof(uint32_t) : 0);
        w.LocalGet(Cpu);
        w.I32Load(offsetof(State, data_tlb), 2);
        Push64(guest);
        w.I64Const(mem::PAGE_SHIFT);
        w.I64ShrU();
        w.I32WrapI64();
        w.LocalTee(memory_page_tag_);
        w.I32ConstU(mem::TLB_INDEX_MASK);
        w.I32And();
        w.I32ConstU(sizeof(mem::MicroTLB));
        w.I32Mul();
        w.I32Add();
        w.LocalTee(memory_address_);
        w.I32Load(table_offset + tag_offset, 2);
        w.LocalGet(memory_page_tag_);
        if (shared_) {
            w.I32ConstU(mem::ArmSharedAccessBit);
            w.I32Or();
        }
        w.I32Ne();
        w.BrIf(0);
        w.LocalGet(memory_address_);
        w.I32Load(table_offset + offsetof(mem::MicroTLB, addend), 2);
        Push32(guest);
        w.I32Add();
        w.LocalSet(memory_address_);
        if constexpr (kind == Kind::Vector) {
            for (unsigned i = 0; i < count; ++i) MemoryTransfer(op, (op.rd + i) & 31, i * bytes);
        } else {
            MemoryTransfer(op, op.rd, 0);
            if constexpr (kind == Kind::LoadStorePair) MemoryTransfer(op, op.ra, bytes);
        }
        if (update_base) {
            Push64(writeback);
            WriteRegister(op.rn);
        }

        w.Br(1);
        w.End();
        Replay(slot, replay_dirty, replay_dirty_vectors);
        w.End();
    }

    struct Builder {
        BlockEmitter& e;
        const DecodedOp* slot;
        const DecodedInstruction& op;
        bool terminal = false;
        Value flags{Value::Kind::Flags};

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

        static Value read_gpr(Value reg, Value sp) { return Gpr(reg.Immediate(), sp.Immediate()); }

        void write_gpr(Value reg, Value sp, Value value) {
            if (reg.Immediate() == 31 && !sp.Immediate()) return;
            if (value.kind == Value::Kind::Register && value.data == reg.Immediate() && !value.narrow) return;
            e.Push64(value);
            e.WriteRegister(reg.Immediate());
        }

        // Keep the incoming flags available while CCMP selects between the
        // arithmetic flags and its immediate based on the old condition.
        Value read_nzcv() const { return flags; }
        void write_nzcv(Value value) { flags = value; }

        void CommitFlags() {
            if (flags.kind == Value::Kind::Flags) return;
            e.Push32(flags);
            e.w_.LocalSet(Nzcv);
        }

        Value test_condition(Value flags, Value condition) {
            if (condition.Immediate() >= 14) return constant(1);
            e.TestCondition(flags, condition.Immediate());
            e.w_.I64ExtendI32U();
            return e.Save64(true);
        }

        Value pc() const { return constant(e.block_.start_pc() + slot->GuestIndex() * 4); }
        Value bound_target() const { return constant(op.target_pc); }

        template <Kind kind>
            requires(kind == Kind::BranchRegister)
        void native_control() {
            auto target = Gpr(op.rn);
            if (op.operation) {
                // BLR X30 targets the old link register.
                if (op.rn == 30) {
                    e.Push64(target);
                    target = e.Save64();
                }
                write_gpr(constant(30), constant(0), constant(pc().Immediate() + 4));
            }
            e.TransferIndirect(slot, target);
            terminal = true;
        }

        void branch(Value predicate, Value target) {
            const auto refund = e.block_.inst_count() - slot->GuestIndex() - 1;
            if (predicate.kind == Value::Kind::Constant) {
                if (!predicate.data) return;
                e.Transfer(slot, target.Immediate(), refund, 0);
                terminal = true;
            } else {
                e.Push32(predicate);
                e.w_.If();
                e.Transfer(slot, target.Immediate(), refund, 1);
                e.w_.End();
            }
        }

        template <bool use_carry, bool live_flags>
        Value add_sub(Value left, Value right, Value width, Value subtract, Value set_flags)
            requires(!use_carry)
        {
            auto& w = e.w_;
            const auto bits = unsigned(width.Immediate());
            const bool sub = subtract.Immediate();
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
            if constexpr (live_flags) {
                if (set_flags.Immediate()) write_nzcv(e.PackArithmeticFlags(left, right, result, bits, sub));
            }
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
        Value ult(Value a, Value b) {
            return e.Compare<&WasmCodeEmitter::I64LtU>(a, b, [](auto x, auto y) { return x < y; });
        }
        Value ule(Value a, Value b) {
            return e.Compare<&WasmCodeEmitter::I64LeU>(a, b, [](auto x, auto y) { return x <= y; });
        }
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

        Value clz(Value value) {
            if (value.kind == Value::Kind::Constant) return constant(std::countl_zero(value.data));
            e.Push64(value);
            e.w_.I64Clz();
            return e.Save64(true);
        }

        Value mul(Value a, Value b) {
            return e.Binary<&WasmCodeEmitter::I64Mul>(a, b, [](auto x, auto y) { return x * y; });
        }

        Value umulh(Value a, Value b) {
            if (a.kind == Value::Kind::Constant && b.kind == Value::Kind::Constant)
                return constant(BuilderUMulHigh(a.data, b.data));
            const auto half = constant(32);
            const auto mask = constant(UINT32_MAX);
            const auto alo = bit_and(a, mask), ahi = lsr(a, half);
            const auto blo = bit_and(b, mask), bhi = lsr(b, half);
            const auto low = mul(alo, blo);
            const auto mid_left = add(mul(ahi, blo), lsr(low, half));
            const auto mid_right = add(mul(alo, bhi), bit_and(mid_left, mask));
            return add(add(mul(ahi, bhi), lsr(mid_left, half)), lsr(mid_right, half));
        }

        Value smulh(Value a, Value b) {
            if (a.kind == Value::Kind::Constant && b.kind == Value::Kind::Constant)
                return constant(BuilderSMulHigh(a.data, b.data));
            const auto high = umulh(a, b);
            const auto borrow_a = bit_and(asr(a, constant(63)), b);
            const auto borrow_b = bit_and(asr(b, constant(63)), a);
            return sub(sub(high, borrow_a), borrow_b);
        }

        Value data_two_source(Value left, Value right, Value operation, Value width) {
            const auto which = operation.Immediate();
            if (which >= 8) return shift(left, constant(which - 8), right, width);

            // Wasm division traps on zero and signed overflow. For a signed
            // divisor of -1, wrapping negation also handles INT64_MIN.
            const bool is_signed = which == 3;
            if (is_signed && width.Immediate() == 32) {
                e.Push32(left);
                e.w_.I64ExtendI32S();
                left = e.Save64();
                e.Push32(right);
                e.w_.I64ExtendI32S();
                right = e.Save64();
            }
            // A zero divisor can skip the actual division, but later
            // instructions still use the same register cache.
            if (left.kind == Value::Kind::Register) e.ReadRegister(left.data);
            auto& w = e.w_;
            e.Push64(right);
            w.I64Eqz();
            w.If(ValType::I64);
            w.I64Const(0);
            w.Else();
            if (is_signed) {
                e.Push64(right);
                w.I64Const(-1);
                w.I64Eq();
                w.If(ValType::I64);
                w.I64Const(0);
                e.Push64(left);
                w.I64Sub();
                w.Else();
            }
            e.Push64(left);
            e.Push64(right);
            if (is_signed) {
                w.I64DivS();
                w.End();
            } else {
                w.I64DivU();
            }
            w.End();
            return e.Save64();
        }

        Value select(Value predicate, Value yes, Value no) {
            if (predicate.kind == Value::Kind::Constant) return predicate.data ? yes : no;
            e.Push64(yes);
            e.Push64(no);
            e.Push32(predicate);
            e.w_.Select();
            return e.Save64();
        }

        template <Kind kind>
        void memory() {
            e.Memory<kind>(op, slot);
        }
    };

    Value BinaryCompare(Value a, Value b, bool equal) {
        if (equal) return Compare<&WasmCodeEmitter::I64Eq>(a, b, [](auto x, auto y) { return x == y; });
        return Compare<&WasmCodeEmitter::I64Ne>(a, b, [](auto x, auto y) { return x != y; });
    }

#if FIBERCPU_BROWSER_SMP
    // Match only an unmodified pair readback or the discarded load of a
    // release store. Keep the CBNZ slot for ordinary branch accounting.
    bool PairLoop(const DecodedOp* slot) const {
        const unsigned i = slot->GuestIndex();
        if (!shared_ || i + 2 >= block_.inst_count() || slot->Span() != 1) return false;
        const auto* store = slot->NextOp();
        if (store == block_.Sentinel() || store->GuestIndex() != i + 1 || store->Span() != 1 ||
            !store->Has(RetainsPage))
            return false;
        const auto* retry = store->NextOp();
        if (retry == block_.Sentinel() || retry->GuestIndex() != i + 2 || !retry->Has(HasBranchLink)) return false;
        const auto a = block_.Word(i), b = block_.Word(i + 1);
        const unsigned base = Field(a, 5, 5), status = Field(b, 16, 5);
        const unsigned first = Field(a, 0, 5), second = Field(a, 10, 5);
        if (base == 31 || status == 31 || base == status || Field(b, 5, 5) != base ||
            block_.Word(i + 2) != (0x35ffffc0u | status))
            return false;
        if ((a & 0xffff8000u) == 0xc87f8000u && (b & 0xffe08000u) == 0xc8200000u)
            return (a & 0x7fff) == (b & 0x7fff) && first != second && first != 31 && second != 31 && base != first &&
                   base != second && status != first && status != second;
        return (a & 0xffff801fu) == 0xc87f001fu && (b & 0xffe08000u) == 0xc8208000u && second == status &&
               status != Field(b, 0, 5) && status != Field(b, 10, 5);
    }

    static void EmitPairLoop(Builder& builder, bool) {
        auto& e = builder.e;
        auto& w = e.w_;
        const auto* slot = builder.slot;
        const auto b = e.block_.Word(slot->GuestIndex() + 1);
        const bool write = Field(b, 15, 1);
        const auto dirty = e.dirty_;
        const auto guest = e.Gpr(Field(b, 5, 5));
        const auto entry = w.AddLocal(ValType::I32);
        const auto host = w.AddLocal(ValType::I32);
        const auto lock = w.AddLocal(ValType::I32);
        const auto spins = w.AddLocal(ValType::I32);
        w.Block();
        w.Block();  // Every exit before acquiring the lock replays the original load.
        e.Push64(guest);
        w.I64ConstU(~uint64_t{mem::ArmTaskSize - 1} | 15);
        w.I64And();
        w.I64Const(0);
        w.I64Ne();
        w.BrIf(0);

        // A single writable TLB entry must have both permissions, dirty
        // tracking completed and no outstanding COW or code invalidation.
        w.LocalGet(Cpu);
        w.I32Load(offsetof(State, data_tlb), 2);
        e.Push64(guest);
        w.I64Const(mem::PAGE_SHIFT);
        w.I64ShrU();
        w.I32WrapI64();
        w.LocalTee(entry);
        w.I32ConstU(mem::TLB_INDEX_MASK);
        w.I32And();
        w.I32ConstU(sizeof(mem::MicroTLB));
        w.I32Mul();
        w.I32Add();
        w.LocalSet(host);
        constexpr unsigned offset = offsetof(mem::SoftTlb, write_tlb);
        for (unsigned part : {0u, 4u}) {
            w.LocalGet(host);
            w.I32Load(offset + offsetof(mem::MicroTLB, tags) + part, 2);
            w.LocalGet(entry);
            w.I32ConstU(mem::ArmSharedAccessBit | mem::ArmSharedSlowBit);
            w.I32Or();
            w.I32Ne();
            w.BrIf(0);
        }
        w.LocalGet(host);
        w.I32Load(offset + offsetof(mem::MicroTLB, addend), 2);
        e.Push32(guest);
        w.I32Add();
        w.LocalTee(host);
        w.I32Const(15);
        w.I32And();
        w.BrIf(0);
        w.LocalGet(Cpu);
        w.I32Load(offsetof(State, data_tlb), 2);
        w.I32Load(offsetof(mem::SoftTlb, pair_pages), 2);
        w.LocalGet(host);
        w.I32Const(BrowserPairPages::Shift);
        w.I32ShrU();
        w.I32Add();
        w.I32Load8U();
        w.I32Eqz();
        w.BrIf(0);

        // Same hash as PairLockFor. Only the process-global stripe table
        // address is embedded in modules shared between worker instances.
        static_assert(sizeof(BrowserPairLock) == 64 && offsetof(BrowserPairLock, held) == 0);
        w.LocalGet(host);
        w.I32Const(4);
        w.I32ShrU();
        w.LocalTee(lock);
        w.LocalGet(lock);
        w.I32Const(12);
        w.I32ShrU();
        w.I32Xor();
        w.I32Const(PairLockCount - 1);
        w.I32And();
        w.I32Const(6);
        w.I32Shl();
        w.I32ConstU(reinterpret_cast<uintptr_t>(pair_locks));
        w.I32Add();
        w.LocalSet(lock);
        w.I32Const(8);
        w.LocalSet(spins);
        w.Block();
        w.Loop();
        w.LocalGet(lock);
        w.I32Const(0);
        w.I32Const(1);
        w.AtomicCompareExchange32();
        w.I32Eqz();
        w.BrIf(1);
        w.LocalGet(spins);
        w.I32Const(1);
        w.I32Sub();
        w.LocalTee(spins);
        w.BrIf(0);
        w.Br(2);
        w.End();
        w.End();

        for (unsigned i : {0u, 1u}) {
            const auto reg = Field(b, i ? 10 : 0, 5);
            w.LocalGet(host);
            if (write) e.Push64(e.Gpr(reg));
            w.AtomicMemory(8, write, i * 8);
            if (!write) e.WriteRegister(reg);
        }
        w.LocalGet(lock);
        w.I32Const(0);
        w.AtomicMemory(4, true, 0);
#if FIBERCPU_BROWSER_BOOT_PROFILE
        const auto counter = write ? 4u : 0u;
        w.LocalGet(Cpu);
        w.I32Load(offsetof(State, data_tlb), 2);
        w.I32Load(offsetof(mem::SoftTlb, fused_pairs), 2);
        w.LocalTee(entry);
        w.LocalGet(entry);
        w.I32Load(counter, 2);
        w.I32Const(1);
        w.I32Add();
        w.I32Store(counter, 2);
#endif
        w.LocalGet(Cpu);
        w.I32Const(0);
        w.I32Store8(offsetof(State, exclusive_size));
        w.I64Const(0);
        e.WriteRegister(Field(b, 16, 5));
        w.Br(1);
        w.End();
        e.Replay(slot, dirty, e.dirty_vectors_);
        w.End();
    }
#endif

    using EmitFn = void (*)(Builder&, bool);

    template <Kind kind>
    static void Emit(Builder& b, bool dead_flags) {
        if constexpr (kind == Kind::Vector) {
            b.e.Vector(b.op, b.slot);
        } else if constexpr (kind == Kind::ScalarFloat) {
            b.e.FloatBits(b.op);
        } else if constexpr (HasBuilderControl(kind)) {
            BuildControl<kind>(b);
        } else if constexpr (HasBuilderMemory(kind)) {
            BuildMemory<kind>(b);
        } else if constexpr (kind == Kind::AddSubImmediate || kind == Kind::AddSubShifted ||
                             kind == Kind::AddSubExtended || kind == Kind::AddSubCarry ||
                             kind == Kind::LogicalImmediate || kind == Kind::LogicalShifted ||
                             kind == Kind::ConditionalCompare) {
            if (dead_flags)
                BuildInteger<kind, true>(b);
            else
                BuildInteger<kind, false>(b);
        } else {
            BuildInteger<kind, false>(b);
        }
    }

    static EmitFn FindEmitter(const DecodedInstruction& op) {
        switch (op.kind) {
            case Kind::Address:
                return &Emit<Kind::Address>;
            case Kind::AddSubImmediate:
                return &Emit<Kind::AddSubImmediate>;
            case Kind::AddSubShifted:
                return &Emit<Kind::AddSubShifted>;
            case Kind::AddSubExtended:
                return &Emit<Kind::AddSubExtended>;
            case Kind::AddSubCarry:
                return &Emit<Kind::AddSubCarry>;
            case Kind::LogicalImmediate:
                return &Emit<Kind::LogicalImmediate>;
            case Kind::LogicalShifted:
                return &Emit<Kind::LogicalShifted>;
            case Kind::MoveWide:
                return &Emit<Kind::MoveWide>;
            case Kind::Bitfield:
                return &Emit<Kind::Bitfield>;
            case Kind::Extract:
                return &Emit<Kind::Extract>;
            case Kind::DataOneSource:
                return &Emit<Kind::DataOneSource>;
            case Kind::DataTwoSource:
                return op.operation < 16 ? &Emit<Kind::DataTwoSource> : nullptr;  // No CRC yet.
            case Kind::Multiply:
                return &Emit<Kind::Multiply>;
            case Kind::ConditionalSelect:
                return &Emit<Kind::ConditionalSelect>;
            case Kind::ConditionalCompare:
                return &Emit<Kind::ConditionalCompare>;
            case Kind::BranchImmediate:
                return &Emit<Kind::BranchImmediate>;
            case Kind::BranchRegister:
                return &Emit<Kind::BranchRegister>;
            case Kind::BranchCondition:
                return &Emit<Kind::BranchCondition>;
            case Kind::CompareBranch:
                return &Emit<Kind::CompareBranch>;
            case Kind::TestBranch:
                return &Emit<Kind::TestBranch>;
            case Kind::Vector:
                return CanEmitVector(op) ? &Emit<Kind::Vector> : nullptr;
            case Kind::ScalarFloat:
                return CanEmitFloatBits(op) ? &Emit<Kind::ScalarFloat> : nullptr;
            case Kind::LoadStoreImmediate:
                return CanEmitMemory(op) ? &Emit<Kind::LoadStoreImmediate> : nullptr;
            case Kind::LoadStoreRegister:
                return CanEmitMemory(op) ? &Emit<Kind::LoadStoreRegister> : nullptr;
            case Kind::LoadStorePair:
                return CanEmitMemory(op) ? &Emit<Kind::LoadStorePair> : nullptr;
            case Kind::LoadLiteral:
                return CanEmitMemory(op) ? &Emit<Kind::LoadLiteral> : nullptr;
            default:
                return nullptr;
        }
    }

    bool EmitBody(ArmWasmCompileStats& stats) {
        struct Instruction {
            const DecodedOp* slot;
            DecodedInstruction op;
            EmitFn emit;
        };
        std::array<Instruction, BlockMax> prefix;
        unsigned count = 0;
        auto* slot = block_.FirstOp();
        for (; slot != block_.Sentinel(); slot = slot->NextOp()) {
            const auto word = block_.Word(slot->GuestIndex());
            if (word == NopWord) continue;
            if (!slot->Has(RetainsPage)) {
#if FIBERCPU_AARCH64_HOT_PROFILE
                stats.stop = 1;
                stats.stop_word = word;
#endif
                break;
            }
            // Solo blocks run with exclusive guest access. Round handoff
            // synchronizes peers before shared code can run. Keep the guest
            // instruction in the retirement count, just like a NOP.
            if (!shared_ && IsDataBarrier(word)) {
                stats.emitted_mask |= uint32_t{1} << slot->GuestIndex();
                continue;
            }
            auto op = DecodeFields(word);
#if FIBERCPU_BROWSER_SMP
            if (op.kind == Kind::LoadStoreExclusive && PairLoop(slot)) {
                prefix[count++] = {slot, op, EmitPairLoop};
                slot = slot->NextOp();
                stats.emitted_mask |= uint32_t{1} << slot->GuestIndex();
                continue;
            }
#endif
            const auto emit = FindEmitter(op);
            if (!emit) {
#if FIBERCPU_AARCH64_HOT_PROFILE
                stats.stop = 2;
                stats.stop_word = word;
#endif
                break;
            }
            BindBlockOperands(op, block_.start_pc() + 4 * slot->GuestIndex());
            prefix[count++] = {slot, op, emit};
        }

        uint32_t dead = 0;
#if !defined(FIBERCPU_AARCH64_DFE) || FIBERCPU_AARCH64_DFE
        // The interpreter observes the full flags at the end of the prefix.
        // NZCVEffects also treats memory and taken branch edges as observers.
        uint32_t live = FlagMask;
        for (unsigned i = count; i-- > 0;) {
            if (OmitNZCV(prefix[i].op, live)) dead |= uint32_t{1} << i;
        }
#endif
        const auto emit_range = [&](unsigned begin, unsigned end) {
            for (unsigned i = begin; i < end; ++i) {
                const auto& [current, op, emit] = prefix[i];
                const auto bit = uint32_t{1} << current->GuestIndex();
                const bool dead_flags = (dead >> i) & 1;
                used_ = 0;
                Builder b{*this, current, op};
                emit(b, dead_flags);
                b.CommitFlags();
                stats.emitted_mask |= bit;
                if (dead_flags) stats.dead_nzcv_mask |= bit;
                if (b.terminal) return true;
            }
            return false;
        };

        // A straight-line loop ending at the first branch can keep its
        // registers in Wasm locals. Emit one checked iteration first so all
        // definitions dominate the backedge, including early fault spills.
        // Cap duplication and emit the fallthrough suffix only once.
        unsigned loop_end = 0;
        if (self_loop_) {
            for (unsigned i = 0; i < count && i < MaxPeeledOps; ++i) {
                const auto& op = prefix[i].op;
                if (op.kind == Kind::BranchRegister) break;
                if (!HasBranchTarget(op.kind)) continue;
                if (op.target_pc == block_.start_pc()) loop_end = i + 1;
                break;
            }
        }
        if (loop_end) {
            w_.Block();  // untaken first branch skips the repeated body
            w_.Block();  // taken first branch enters the repeated body
            pass_ = LoopPass::First;
            if (!emit_range(0, loop_end)) w_.Br(1);
            w_.End();
            w_.Loop();
            pass_ = LoopPass::Repeat;
            const bool terminal = emit_range(0, loop_end);
            w_.End();
            w_.End();
            pass_ = LoopPass::Normal;
            self_loop_ = false;
            if (terminal) {
                w_.Unreachable();
                return true;
            }
        } else if (self_loop_) {
            w_.Loop();
        }
        if (emit_range(loop_end, count)) return true;
        if (!count || (slot == block_.Sentinel() && !block_.HasSentinel())) {
#if FIBERCPU_AARCH64_HOT_PROFILE
            if (!stats.stop) stats.stop = 3;
#endif
            return false;
        }
        Replay(slot, dirty_, dirty_vectors_);
        return true;
    }

public:
    BlockEmitter(const BasicBlock& block, HandlerFunc leave, bool allow_self_loop, bool link_direct = false,
                 std::span<BasicBlock* const> batch_members = {}, bool shared = false)
        : block_(block),
          leave_(leave),
          shared_(shared),
          self_loop_(allow_self_loop && HasSelfLoop(block)),
          link_direct_(link_direct),
          batch_members_(batch_members) {}

    std::optional<WasmCodeEmitter> CompileBody(ArmWasmCompileStats* stats) {
        w_.ResetAll(kArmHandlerParamCount);
        ArmWasmCompileStats emitted;
        if (!EmitBody(emitted)) {
#if FIBERCPU_AARCH64_HOT_PROFILE
            if (stats) *stats = emitted;
#endif
            return {};
        }
        if (stats) *stats = emitted;
        if (self_loop_) {
            w_.End();
            w_.Unreachable();
        }
        return std::move(w_);
    }

    std::vector<uint8_t> Compile(std::string_view debug_name, ArmWasmCompileStats* stats) {
        auto body = CompileBody(stats);
        return body ? body->BuildArmModule(debug_name) : std::vector<uint8_t>{};
    }
};

}  // namespace

std::vector<uint8_t> CompileArmWasmBlock(const aarch64::detail::BasicBlock& block, aarch64::detail::HandlerFunc leave,
                                         std::string_view debug_name, bool allow_self_loop, ArmWasmCompileStats* stats,
                                         bool shared) {
    static_assert(FIBERCPU_AARCH64_PIN_COUNT == 0 && !FIBERCPU_AARCH64_MICRO_TLB);
    static_assert(sizeof(uintptr_t) == 4);
    return BlockEmitter(block, leave, allow_self_loop, false, {}, shared).Compile(debug_name, stats);
}

ArmWasmBatch CompileArmWasmBatch(std::span<BasicBlock* const> candidates, HandlerFunc leave, bool allow_self_loop) {
    ArmWasmBatch result;
    std::vector<WasmCodeEmitter> bodies;
    std::vector<uint32_t> emitted_masks;
    bodies.reserve(candidates.size());
    emitted_masks.reserve(candidates.size());
    for (auto* block : candidates) {
        ArmWasmCompileStats stats;
        auto body = BlockEmitter(*block, leave, allow_self_loop, true).CompileBody(&stats);
        if (!body) continue;
        result.members.push_back(block);
        bodies.push_back(std::move(*body));
        emitted_masks.push_back(stats.emitted_mask);
    }
    if (bodies.empty()) return result;
    // Ordinals are final after unsupported members are dropped. Only
    // rebuild bodies that emitted a branch to a different live member.
    for (size_t i = 0; i < result.members.size(); ++i) {
        const auto* source = result.members[i];
        for (auto* op = source->FirstOp(); op != source->Sentinel(); op = op->NextOp()) {
            if (!(emitted_masks[i] & (uint32_t{1} << op->GuestIndex())) || !op->Has(HasBranchLink) ||
                DecodeFields(source->Word(op->GuestIndex())).kind == Kind::BranchRegister)
                continue;
            const auto pc = GetExtraOperands(*op).primary;
            if (pc == source->start_pc() || std::none_of(result.members.begin(), result.members.end(),
                                                         [pc](const auto* block) { return block->start_pc() == pc; }))
                continue;
            if (auto linked = BlockEmitter(*source, leave, allow_self_loop, true, result.members).CompileBody(nullptr))
                bodies[i] = std::move(*linked);
            break;
        }
    }
    // Each block has the existing four-argument handler ABI. The dispatcher
    // reads the entry ordinal from the header immediately before FirstOp.
    // One table slot per batch. Direct edges embed only member addresses
    // whose lifetime is tied to this module.
    WasmCodeEmitter dispatcher;
    dispatcher.ResetAll(kArmHandlerParamCount);
    std::vector<uint32_t> depths;
    for (uint32_t i = 0; i < bodies.size(); ++i) {
        dispatcher.Block();
        depths.push_back(i);
    }
    dispatcher.Block();  // one extra label for the unreachable fallback below
    // Innermost label is entry 0; default exits one more level.
    dispatcher.LocalGet(Slot);
    dispatcher.I32ConstU(sizeof(BasicBlock));
    dispatcher.I32Sub();
    dispatcher.I32Load(offsetof(BasicBlock, header) + offsetof(BasicBlockHeader, wasm_entry_index), 2);
    dispatcher.BrTable(depths, static_cast<uint32_t>(bodies.size()));
    for (uint32_t i = 0; i < bodies.size(); ++i) {
        dispatcher.End();
        for (uint32_t arg = 0; arg < kArmHandlerParamCount; ++arg) dispatcher.LocalGet(arg);
        dispatcher.ReturnCall(i + 1);
    }
    dispatcher.End();
    dispatcher.Unreachable();
    result.bytes = dispatcher.BuildArmModule({}, bodies);
    return result;
}

}  // namespace fiberish::arm_jit
