#include "jit/arm_x64_builder.h"

#include <array>
#include <bit>
#include <cassert>
#include <cstring>

#include <asmjit/x86.h>

#include "aarch64/block_operands.h"
#include "aarch64/builder_integer.h"
#include "aarch64/builder_memory.h"
#include "aarch64/decoder.h"
#include "aarch64/dispatch.h"
#include "aarch64/integer.h"
#include "jit/arm_direct_jit.h"

namespace fiberish::arm_jit {
void TraceFastCode(uint64_t pc, uintptr_t address, size_t bytes, size_t members);

namespace {
using namespace aarch64;
using namespace aarch64::detail;
using namespace asmjit;
namespace x = asmjit::x86;

// The x64 threaded handler uses the System V ABI on all hosts.
constexpr auto state = x::rdi;
constexpr auto slot = x::rsi;
constexpr auto budget = x::rdx;
constexpr auto flags = x::ecx;

enum class FlagsSource { Packed, Add, Subtract };

struct Value {
    enum class Kind { Constant, GuestRegister, Result, Nzcv } kind = Kind::Constant;
    uint64_t data = 0;
    unsigned width = 64;
    unsigned shift = 0;
    unsigned mode = 0;

    uint64_t Immediate() const {
        assert(kind == Kind::Constant);
        return data;
    }
};

struct Predicate {
    unsigned condition;
};

struct EmissionError : asmjit::ErrorHandler {
    bool failed = false;
    void handle_error(Error, const char*, BaseEmitter*) override { failed = true; }
};

class X64Emitter {
    struct Exit {
        Label label;
        const BasicBlock* block;
        FlagsSource flags_source;
        const DecodedOp* replay;
        uint64_t target;
        unsigned refund;
    };
    x::Assembler& a;
    std::span<const BasicBlock* const> blocks;
    bool link_members;
    std::vector<Label> entries;
    std::vector<Exit> exits;
    FlagsSource flags_source = FlagsSource::Packed;

    static int32_t RegisterOffset(unsigned guest) {
        return guest == 31 ? offsetof(State, sp) : offsetof(State, x) + guest * sizeof(uint64_t);
    }

    void LoadValue(Value value, x::Gp reg) {
        const auto dest = value.width == 32 ? reg.r32() : reg.r64();
        if (value.kind == Value::Kind::Constant) {
            if (uint32_t(value.data) == value.data)
                a.mov(reg.r32(), uint32_t(value.data));
            else
                a.mov(dest, imm(value.data));
        } else if (value.kind == Value::Kind::GuestRegister) {
            a.mov(dest, x::ptr(state, RegisterOffset(value.data), dest.size()));
        } else if (value.kind == Value::Kind::Result) {
            if (reg.id() != x::rax.id()) a.mov(dest, value.width == 32 ? x::eax : x::rax);
        }
        if (value.shift) {
            switch (value.mode) {
                case 0:
                    a.shl(dest, value.shift);
                    break;
                case 1:
                    a.shr(dest, value.shift);
                    break;
                case 2:
                    a.sar(dest, value.shift);
                    break;
                case 3:
                    a.ror(dest, value.shift);
                    break;
            }
        }
    }

    void PackFlags() {
        if (flags_source == FlagsSource::Packed) return;
        a.sets(x::r8b);
        a.setz(x::r9b);
        if (flags_source == FlagsSource::Subtract)
            a.setae(x::r10b);
        else
            a.setb(x::r10b);
        a.seto(x::r11b);
        a.movzx(flags, x::r8b);
        a.movzx(x::r9d, x::r9b);
        a.movzx(x::r10d, x::r10b);
        a.movzx(x::r11d, x::r11b);
        a.shl(flags, 31);
        a.shl(x::r9d, 30);
        a.shl(x::r10d, 29);
        a.shl(x::r11d, 28);
        a.or_(flags, x::r9d);
        a.or_(flags, x::r10d);
        a.or_(flags, x::r11d);
        flags_source = FlagsSource::Packed;
    }

    void BranchOnCondition(unsigned condition, Label taken) {
        constexpr std::array conditions{
            x::CondCode::kE,  x::CondCode::kNE, x::CondCode::kAE, x::CondCode::kB,  x::CondCode::kS,
            x::CondCode::kNS, x::CondCode::kO,  x::CondCode::kNO, x::CondCode::kA,  x::CondCode::kBE,
            x::CondCode::kGE, x::CondCode::kL,  x::CondCode::kG,  x::CondCode::kLE,
        };
        if (condition >= conditions.size()) {
            a.jmp(taken);
            return;
        }
        if (flags_source != FlagsSource::Packed) {
            if (flags_source == FlagsSource::Add && (condition == 2 || condition == 3)) condition ^= 1;
            a.j(conditions[condition], taken);
            return;
        }

        constexpr std::array masks{Zero, Carry, Negative, Overflow};
        const auto group = condition / 2;
        bool jump_if_nonzero = false;
        if (group < 4) {
            a.test(flags, masks[group]);
            jump_if_nonzero = true;
        } else if (group == 4) {
            a.mov(x::eax, flags);
            a.and_(x::eax, Carry | Zero);
            a.cmp(x::eax, Carry);
        } else {
            a.mov(x::eax, flags);
            a.shr(x::eax, 3);
            a.xor_(x::eax, flags);  // N xor V in the V bit.
            if (group == 6) {
                a.and_(x::eax, Overflow);
                a.mov(x::r8d, flags);
                a.and_(x::r8d, Zero);
                a.or_(x::eax, x::r8d);
            }
            a.test(x::eax, group == 5 ? Overflow : (Overflow | Zero));
        }
        a.j((jump_if_nonzero ^ bool(condition & 1)) ? x::CondCode::kNE : x::CondCode::kE, taken);
    }

    Label Replay(const BasicBlock& block, const DecodedOp* current) {
        const auto label = a.new_label();
        exits.push_back({label, &block, flags_source, current, 0, 0});
        return label;
    }

    Label Transfer(const BasicBlock& block, uint64_t target, unsigned refund) {
        const auto label = a.new_label();
        exits.push_back({label, &block, flags_source, nullptr, target, refund});
        return label;
    }

    void EmitExit(const Exit& exit) {
        a.bind(exit.label);
        flags_source = exit.flags_source;
        PackFlags();

        if (exit.replay) {
            const auto offset =
                reinterpret_cast<const uint8_t*>(exit.replay) - reinterpret_cast<const uint8_t*>(exit.block->FirstOp());
            if (offset) a.lea(slot, x::ptr(slot, offset));
            a.jmp(x::qword_ptr(slot, offsetof(DecodedOp, handler)));
            return;
        }

        if (exit.refund) a.lea(budget, x::ptr(budget, exit.refund));
        for (size_t member = 0; link_members && member < blocks.size(); ++member) {
            const auto* next = blocks[member];
            if (next->start_pc() != exit.target) continue;
            const auto exhausted = a.new_label();
            a.test(budget, budget);
            a.js(exhausted);
            a.lea(budget, x::ptr(budget, -int32_t(next->inst_count())));
            if (blocks.size() == 1) {
                a.lea(x::rax, x::ptr(slot, -int32_t(sizeof(BasicBlock))));
            } else {
                a.mov(x::rax, x::qword_ptr(slot, int32_t(exit.block->RegionContextOffset())));
                a.mov(x::rax, x::qword_ptr(x::rax, int32_t(member * sizeof(void*))));
            }
            a.mov(x::qword_ptr(state, offsetof(State, last_block)), x::rax);
            a.lea(slot, x::ptr(x::rax, sizeof(BasicBlock)));
            a.jmp(entries[member]);
            a.bind(exhausted);
            break;
        }
        a.mov(x::rax, imm(exit.target));
        a.mov(x::qword_ptr(state, offsetof(State, pc)), x::rax);
        a.mov(x::rax, imm(reinterpret_cast<uintptr_t>(&FiberArmJitLeave)));
        a.jmp(x::rax);
    }

    struct X64Builder {
        X64Emitter& emitter;
        const BasicBlock& block;
        const DecodedOp* slot;
        const DecodedInstruction& op;
        bool terminal = false;

        static Value constant(uint64_t value) { return {Value::Kind::Constant, value}; }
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

        static Value eq(Value a, Value b) { return constant(a.Immediate() == b.Immediate()); }
        static Value ne(Value a, Value b) { return constant(a.Immediate() != b.Immediate()); }
        static Value select(Value condition, Value yes, Value no) { return condition.Immediate() ? yes : no; }
        static Value add(Value a, Value b) { return constant(a.Immediate() + b.Immediate()); }
        static Value sub(Value a, Value b) { return constant(a.Immediate() - b.Immediate()); }
        static Value lsr(Value a, Value b) { return constant(a.Immediate() >> (b.Immediate() & 63)); }
        static Value shl(Value a, Value b) { return constant(a.Immediate() << (b.Immediate() & 63)); }
        static Value asr(Value a, Value b) {
            return constant(std::bit_cast<int64_t>(a.Immediate()) >> (b.Immediate() & 63));
        }
        static Value bit_xor(Value a, Value b) { return constant(a.Immediate() ^ b.Immediate()); }
        static Value bit_or(Value a, Value b) { return constant(a.Immediate() | b.Immediate()); }

        static Value bit_and(Value value, Value mask) {
            const auto bits = mask.Immediate();
            if (value.kind == Value::Kind::Constant) return constant(value.data & bits);
            assert(bits == UINT32_MAX || bits == UINT64_MAX);
            if (bits == UINT32_MAX) value.width = 32;
            return value;
        }

        static Value shift(Value value, Value mode, Value amount, Value width) {
            if (value.kind == Value::Kind::Constant) return value;  // XZR.
            value.width = width.data;
            value.shift = amount.data;
            value.mode = mode.data;
            return value;
        }

        static Value read_gpr(Value reg, Value sp) {
            if (reg.data == 31 && !sp.data) return constant(0);
            return {Value::Kind::GuestRegister, reg.data};
        }

        void write_gpr(Value reg, Value sp, Value value) {
            if (reg.data == 31 && !sp.data) return;
            if (value.kind == Value::Kind::GuestRegister && value.data == reg.data && value.width == 64) return;
            emitter.LoadValue(value, x::rax);
            emitter.a.mov(x::qword_ptr(state, RegisterOffset(reg.data)), x::rax);
        }

        static Value read_nzcv() { return {Value::Kind::Nzcv}; }
        static Predicate test_condition(Value, Value condition) { return {unsigned(condition.data)}; }

        Value pc() const { return constant(block.start_pc() + 4 * slot->GuestIndex()); }
        Value bound_target() const { return constant(op.target_pc); }

        void branch(Predicate predicate, Value target) {
            // After an addition, C && !Z needs two x64 flag bits tested in guest form.
            if (emitter.flags_source == FlagsSource::Add && (predicate.condition == 8 || predicate.condition == 9))
                emitter.PackFlags();
            const auto taken = emitter.Transfer(block, target.data, block.inst_count() - slot->GuestIndex() - 1);
            emitter.BranchOnCondition(predicate.condition, taken);
            terminal = predicate.condition >= 14;
        }
        void branch(Value, Value target) { branch(Predicate{14}, target); }

        template <bool use_carry, bool live_flags>
        Value add_sub(Value left, Value right, Value width, Value subtract, Value set_flags) {
            static_assert(!use_carry);
            auto& a = emitter.a;
            const bool is_sub = subtract.data;
            const bool update_flags = live_flags && set_flags.data;
            const bool is32 = width.data == 32;
            const auto dst = is32 ? x::eax : x::rax;
            left.width = right.width = width.data;

            // A shifted operand can overwrite the flags even when the guest arithmetic does not.
            if (!update_flags && (right.shift || (is_sub && right.kind != Value::Kind::Constant))) emitter.PackFlags();
            emitter.LoadValue(left, x::rax);
            if (!update_flags && right.kind == Value::Kind::Constant) {
                const auto delta = int32_t(is_sub ? -right.data : right.data);
                if (delta) a.lea(dst, x::ptr(x::rax, delta));
            } else if (right.kind == Value::Kind::Constant) {
                if (is_sub)
                    a.sub(dst, imm(right.data));
                else
                    a.add(dst, imm(right.data));
            } else {
                emitter.LoadValue(right, x::r8);
                const auto src = is32 ? x::r8d : x::r8;
                if (is_sub)
                    a.sub(dst, src);
                else if (update_flags)
                    a.add(dst, src);
                else
                    a.lea(dst, x::ptr(x::rax, x::r8));
            }
            if (update_flags) emitter.flags_source = is_sub ? FlagsSource::Subtract : FlagsSource::Add;
            return {Value::Kind::Result, 0, unsigned(width.data)};
        }

        template <Kind kind>
        bool memory() {
            static_assert(kind == Kind::LoadStoreImmediate);
            if ((op.word & (1u << 26)) || op.mode != Offset || op.operation > Load || !slot->Has(RetainsPage))
                return false;

            const auto write = op.operation == Store;
            const unsigned bytes = op.width / 8;
            auto& a = emitter.a;
            emitter.PackFlags();
            const auto miss = emitter.Replay(block, slot);
            a.mov(x::r8, x::qword_ptr(state, RegisterOffset(op.rn)));
            if (op.rn == 31) {
                a.test(x::r8b, 15);
                a.jnz(miss);
            }
            const auto displacement = std::bit_cast<int64_t>(op.immediate);
            if (displacement) a.lea(x::r8, x::ptr(x::r8, int32_t(displacement)));
            a.mov(x::r9, x::r8);
            a.shr(x::r9, 32);
            a.jnz(miss);
            if (bytes > 1) {
                a.mov(x::r9d, x::r8d);
                a.and_(x::r9d, PageMask);
                a.cmp(x::r9d, PageBytes - bytes);
                a.ja(miss);
            }

            a.mov(x::r10, x::qword_ptr(state, offsetof(State, arm_flat_tlb)));
            a.test(x::r10, x::r10);
            a.jz(miss);
            a.mov(x::r9d, x::r8d);
            a.shr(x::r9d, mem::PAGE_SHIFT);
            constexpr auto table_bytes = mem::ArmFlatTlb::PageCount * sizeof(uintptr_t);
            a.mov(x::r11, x::qword_ptr(x::r10, x::r9, 3, write ? table_bytes : 0));
            a.test(x::r11, x::r11);
            a.jz(miss);
            const auto host = x::ptr(x::r11, x::r8, 0, 0, bytes);
            if (write) {
                // The interpreter invalidates a local exclusive reservation on writes.
                a.cmp(x::byte_ptr(state, offsetof(State, exclusive_size)), 0);
                a.jne(miss);
                emitter.LoadValue(read_gpr(constant(op.rd), constant(0)), x::rax);
                switch (bytes) {
                    case 1:
                        a.mov(host, x::al);
                        break;
                    case 2:
                        a.mov(host, x::ax);
                        break;
                    case 4:
                        a.mov(host, x::eax);
                        break;
                    case 8:
                        a.mov(host, x::rax);
                        break;
                }
            } else {
                if (bytes < 4)
                    a.movzx(x::eax, host);
                else if (bytes == 4)
                    a.mov(x::eax, host);
                else
                    a.mov(x::rax, host);
                if (op.rd != 31) a.mov(x::qword_ptr(state, RegisterOffset(op.rd)), x::rax);
            }
            return true;
        }
    };

    bool EmitMember(const BasicBlock& block, size_t member) {
        a.bind(entries[member]);
        flags_source = FlagsSource::Packed;
        unsigned count = 0;
        for (const auto* current = block.FirstOp(); current != block.Sentinel(); current = current->NextOp()) {
            // Baked fusions keep a slot for each instruction. Decode the raw
            // word so an x64 replay can still enter at any original slot.
            if (!current->Has(RetainsPage)) {
                if (count) a.jmp(Replay(block, current));
                return count != 0;
            }

            const auto word = block.Word(current->GuestIndex());
            if (word == NopWord) {
                ++count;
                continue;
            }
            auto op = DecodeFields(word);
            BindBlockOperands(op, block.start_pc() + 4 * current->GuestIndex());
            X64Builder builder{*this, block, current, op};
            bool ok = true;
            switch (op.kind) {
                case Kind::Address:
                    BuildAddress(builder);
                    break;
                case Kind::AddSubImmediate:
                    BuildInteger<Kind::AddSubImmediate, false>(builder);
                    break;
                case Kind::AddSubShifted:
                    BuildInteger<Kind::AddSubShifted, false>(builder);
                    break;
                case Kind::BranchImmediate:
                    BuildControl<Kind::BranchImmediate>(builder);
                    break;
                case Kind::BranchCondition:
                    BuildControl<Kind::BranchCondition>(builder);
                    break;
                case Kind::LoadStoreImmediate:
                    ok = BuildMemory<Kind::LoadStoreImmediate>(builder);
                    break;
                default:
                    ok = false;
                    break;
            }
            if (!ok) {
                if (count) a.jmp(Replay(block, current));
                return count != 0;
            }
            ++count;
            if (builder.terminal) return true;
        }
        if (!count || !block.HasSentinel()) return false;
        a.jmp(Transfer(block, block.end_pc(), 0));
        return true;
    }

public:
    X64Emitter(x::Assembler& assembler, std::span<const BasicBlock* const> blocks, bool link_members)
        : a(assembler), blocks(blocks), link_members(link_members) {}

    std::vector<size_t> Emit(CodeHolder& code) {
        entries.reserve(blocks.size());
        for (size_t i = 0; i < blocks.size(); ++i) entries.push_back(a.new_label());
        for (size_t i = 0; i < blocks.size(); ++i)
            if (!EmitMember(*blocks[i], i)) return {};
        for (const auto& exit : exits) EmitExit(exit);

        std::vector<size_t> offsets;
        offsets.reserve(entries.size());
        for (const auto& entry : entries) offsets.push_back(code.label_offset(entry));
        return offsets;
    }
};
template <class Install>
NativeJitCode CompileSnapshot(std::span<const BasicBlock* const> blocks, bool link_members, Install install) {
    EmissionError error;
    CodeHolder code;
    if (code.init(Environment::host()) != Error::kOk) return {};
    code.set_error_handler(&error);
    x::Assembler assembler(&code);
    const auto offsets = X64Emitter(assembler, blocks, link_members).Emit(code);
    if (offsets.empty() || error.failed || code.has_unresolved_fixups()) return {};
    const auto& buffer = code.section_by_id(0)->buffer();
    auto* code_base = install(std::span<const uint8_t>{buffer.data(), buffer.size()});
    if (!code_base) return {};
    TraceFastCode(blocks.front()->start_pc(), reinterpret_cast<uintptr_t>(code_base), buffer.size(), blocks.size());
    NativeJitCode result;
    for (const auto offset : offsets) result.entries.push_back(reinterpret_cast<uintptr_t>(code_base + offset));
    for (const auto* block : blocks) result.arm_page_offsets.push_back(uint16_t(block->start_pc() & PageMask));
    return result;
}
}  // namespace

NativeJitCode CompileX64ArmSnapshot(std::span<const BasicBlock* const> blocks, bool link_members,
                                    NativeJitCodeWriter& writer) {
    return CompileSnapshot(blocks, link_members, [&](auto bytes) { return writer.Install(bytes); });
}

uint8_t* X64ArmArena::Install(std::span<const uint8_t> code) {
    constexpr size_t slab_size = 64 * 1024;
    constexpr size_t alignment = 16;
    if (code.empty() || code.size() > slab_size) return nullptr;
    if (slabs_.empty() || used_ + code.size() > slabs_.back()->Size()) {
        const auto arena = ExecutableArena::Shared();
        if (!arena) return nullptr;
        auto slab = arena->Reserve(slab_size);
        if (!slab) return nullptr;
        slabs_.push_back(std::move(slab));
        used_ = 0;
    }
    auto* entry = slabs_.back()->Data() + used_;
    auto* writable = slabs_.back()->WritableData() + used_;
    {
        const ScopedJitWrite write;
        std::memcpy(writable, code.data(), code.size());
    }
    FlushJitInstructions(writable, entry, code.size());
    used_ += (code.size() + alignment - 1) & ~(alignment - 1);
    return entry;
}

aarch64::detail::HandlerFunc X64ArmArena::Compile(const BasicBlock& block, bool region) {
    const std::array blocks{&block};
    const auto entries = CompileMembers(blocks, region);
    return entries.empty() ? nullptr : entries.front();
}

std::vector<aarch64::detail::HandlerFunc> X64ArmArena::CompileRegion(std::span<const BasicBlock* const> blocks) {
    return CompileMembers(blocks, true);
}

std::vector<aarch64::detail::HandlerFunc> X64ArmArena::CompileMembers(std::span<const BasicBlock* const> blocks,
                                                                      bool link_members) {
    std::vector<HandlerFunc> entries;
    const auto code = CompileSnapshot(blocks, link_members, [&](auto bytes) { return Install(bytes); });
    for (const auto entry : code.entries) entries.push_back(reinterpret_cast<HandlerFunc>(entry));
    return entries;
}
}  // namespace fiberish::arm_jit
