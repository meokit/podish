#pragma once

#include <algorithm>
#include <bit>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <optional>
#include <span>
#include <string>
#include <tuple>
#include <unordered_map>
#include <vector>

#include "aarch64/block.h"
#include "aarch64/block_operands.h"
#include "aarch64/builder_control.h"
#include "aarch64/builder_integer.h"
#include "aarch64/builder_memory.h"
#include "aarch64/builder_vector.h"
#include "aarch64/decoder.h"
#include "aarch64/dispatch.h"
#include "aarch64/integer.h"
#include "jit/arm_direct_jit.h"
#include "jit/executable_arena.h"
#include "mem/page_region.h"
#include "mem/tlb.h"

#if defined(__aarch64__) && defined(__APPLE__)
#include <asmjit/a64.h>
#endif

namespace fiberish::arm_jit {

void TraceFastCode(uint64_t pc, uintptr_t address, size_t bytes, size_t members);

#if defined(__aarch64__) && defined(__APPLE__) && !defined(FIBERCPU_AARCH64_STANDARD_THREAD_ABI) && \
    !FIBERCPU_AARCH64_MICRO_TLB && FIBERCPU_AARCH64_PIN_COUNT >= 2 && FIBERCPU_AARCH64_PIN_COUNT <= 3
inline constexpr bool kFastArmPrefixSupported =
#define A64_RAW_PIN_ORDER(reg, slot) &&(reg == (slot == 2 ? 31 : slot))
    true FIBERCPU_AARCH64_FOR_EACH_PIN(A64_RAW_PIN_ORDER);
#undef A64_RAW_PIN_ORDER
#else
inline constexpr bool kFastArmPrefixSupported = false;
#endif

inline bool FastArmRegionEnabled() {
    static const bool enabled = [] {
        const auto* value = std::getenv("FIBERCPU_ARM_FAST_REGION");
        return !value || std::strcmp(value, "1") == 0;
    }();
    return enabled;
}

inline bool FastArmLinksEnabled() {
    static const bool enabled = [] {
        const auto* value = std::getenv("FIBERCPU_ARM_FAST_LINK");
        return value && std::strcmp(value, "1") == 0;
    }();
    return enabled;
}

inline bool FastArmSharedEnabled() {
    static const bool enabled = [] {
        const auto* value = std::getenv("FIBERCPU_ARM_FAST_SHARED");
        return value && std::strcmp(value, "1") == 0;
    }();
    return enabled;
}

inline bool FastArmRegLinksEnabled() {
    static const bool enabled = [] {
        const auto* value = std::getenv("FIBERCPU_ARM_FAST_REGLINK");
        return FIBERCPU_AARCH64_PIN_COUNT == 2 && value && std::strcmp(value, "1") == 0 && FastArmLinksEnabled();
    }();
    return enabled;
}

inline bool FastArmStackGroupsEnabled() {
    static const bool enabled = [] {
        const auto* value = std::getenv("FIBERCPU_ARM_FAST_STACK_GROUPS");
        return value && std::strcmp(value, "1") == 0;
    }();
    return enabled;
}

inline bool FastArmBoundLinksEnabled() {
    static const bool enabled = [] {
        const auto* value = std::getenv("FIBERCPU_ARM_FAST_BOUND_LINK");
        return value && std::strcmp(value, "1") == 0;
    }();
    return enabled;
}

inline bool FastArmSelfLoopsEnabled() {
    static const bool enabled = [] {
        const auto* value = std::getenv("FIBERCPU_ARM_FAST_SELF_LOOP");
        return value && std::strcmp(value, "1") == 0 && !FastArmRegLinksEnabled();
    }();
    return enabled;
}

inline bool FastArmIndirectCacheEnabled() {
    static const bool enabled = std::getenv("FIBERCPU_ARM_FAST_INDIRECT_CACHE") != nullptr;
    return enabled;
}

inline bool FastArmKnownAddressesEnabled() {
    static const bool enabled = std::getenv("FIBERCPU_ARM_FAST_KNOWN_ADDRESSES") != nullptr;
    return enabled;
}

inline bool FastArmShareExitsEnabled() {
    static const bool enabled = std::getenv("FIBERCPU_ARM_FAST_SHARE_EXITS") != nullptr;
    return enabled;
}

inline bool FastArmPageReuseEnabled() {
    static const bool enabled = std::getenv("FIBERCPU_ARM_FAST_PAGE_REUSE") != nullptr;
    return enabled;
}

inline bool FastArmDirectEdgesEnabled() {
    static const bool enabled = std::getenv("FIBERCPU_ARM_FAST_DIRECT_EDGES") != nullptr && !FastArmRegLinksEnabled();
    return enabled;
}

inline bool FastArmSharedCodeEnabled() {
    static const bool enabled = std::getenv("FIBERCPU_ARM_FAST_SHARED_CODE") != nullptr && !FastArmDirectEdgesEnabled();
    return enabled;
}

inline bool FastArmAlignedMemoryEnabled() {
    static const bool enabled = std::getenv("FIBERCPU_ARM_FAST_ALIGNED_MEMORY") != nullptr;
    return enabled;
}

inline bool FastArmVectorEnabled() {
    static const bool enabled = std::getenv("FIBERCPU_ARM_FAST_VECTOR") != nullptr;
    return enabled;
}

inline bool FastArmShortBlocksEnabled() {
    static const bool enabled = std::getenv("FIBERCPU_ARM_FAST_SHORT") != nullptr;
    return enabled;
}

inline bool FastArmSamePageLinksEnabled() {
    static const bool enabled = std::getenv("FIBERCPU_ARM_FAST_SAME_PAGE_LINKS") != nullptr;
    return enabled;
}

#if defined(__aarch64__) && defined(__APPLE__) && !defined(FIBERCPU_AARCH64_STANDARD_THREAD_ABI) && \
    !FIBERCPU_AARCH64_MICRO_TLB && FIBERCPU_AARCH64_PIN_COUNT >= 2 && FIBERCPU_AARCH64_PIN_COUNT <= 3

namespace a64 = asmjit::a64;

// The preserve_none handler ABI carries State, slot, budget, NZCV and
// the pinned operands in consecutive registers starting at x20.
class FastArmPrefix {
    struct DirectBranch {
        size_t offset;
        uintptr_t target;
    };

    using BasicBlock = aarch64::detail::BasicBlock;
    using DecodedOp = aarch64::detail::DecodedOp;
    using Instruction = aarch64::DecodedInstruction;
    using Kind = aarch64::Kind;
    static constexpr unsigned state = 20;
    static constexpr unsigned slot = 21;
    static constexpr unsigned nzcv = 23;
    static constexpr unsigned address = 16;
    static constexpr unsigned temp = 17;
    static constexpr unsigned page = 19;
    static constexpr unsigned flat = FIBERCPU_AARCH64_PIN_COUNT == 2 ? 26 : 15;
    static constexpr unsigned available_gprs = 18 - FIBERCPU_AARCH64_PIN_COUNT;
    static constexpr unsigned store_table = 27;
    static constexpr unsigned region_table = 28;
    static constexpr unsigned budget = 22;
    static constexpr unsigned zr = 31;
    static constexpr uint32_t linked_registers = (uint32_t{3} << 2) | (uint32_t{3} << 30);
    static constexpr unsigned linked_prologue_bytes = 3 * sizeof(uint32_t);
#define A64_RAW_PIN_MASK(reg, slot) | (uint32_t{1} << reg)
    static constexpr uint32_t pin_mask = 0 FIBERCPU_AARCH64_FOR_EACH_PIN(A64_RAW_PIN_MASK);
#undef A64_RAW_PIN_MASK

    struct Exit {
        uint64_t dirty;
        bool flags_live;
        unsigned slot_offset;
        size_t branch;
        asmjit::Label label;
        size_t member = 0;
        bool leave = false;
        bool link = false;
        uint64_t target = 0;
        unsigned refund = 0;
        const BasicBlock* bound = nullptr;

        bool SharesTail(const Exit& other) const {
            return dirty == other.dirty && flags_live == other.flags_live && slot_offset == other.slot_offset &&
                   member == other.member && leave == other.leave && link == other.link && target == other.target &&
                   refund == other.refund && bound == other.bound;
        }
    };

    struct MemberCode {
        asmjit::Label check;
        asmjit::Label body;
    };

    struct RegisterLoad {
        size_t offset;
        unsigned guest;
        unsigned host;
    };

    std::array<uint8_t, 32> regs_{};
    std::array<uint8_t, 32> vectors_{};
    std::array<std::optional<uint64_t>, 32> known_{};
    unsigned next_reg_ = 0;
    unsigned next_vector_ = 0;
    uint64_t written_ = 0;
    bool flags_live_ = false;
    bool flags_dirty_ = false;
    bool flat_loaded_ = false;
    bool store_table_loaded_ = false;
    bool checked_monitor_ = false;
    bool checked_sp_ = false;
    bool reglink_ = false;
    bool uses_memory_ = false;
    bool uses_flags_ = false;
    bool updates_flags_ = false;
    std::optional<bool> translated_write_;
    struct EmissionError : asmjit::ErrorHandler {
        bool failed = false;
        void handle_error(asmjit::Error, const char*, asmjit::BaseEmitter*) override { failed = true; }
    } error_;
    asmjit::CodeHolder code_;
    a64::Assembler assembler_;
    std::vector<Exit> exits_;
    std::span<const BasicBlock* const> members_;
    std::vector<MemberCode> member_code_;
    std::vector<std::pair<asmjit::Label, uintptr_t>> literals_;
    std::vector<DirectBranch> direct_branches_;
    size_t member_ = 0;
    const BasicBlock* prefix_ = nullptr;
    std::optional<RegisterLoad> last_register_load_;

    static a64::Gp X(unsigned reg) { return reg == zr ? a64::xzr : a64::x(reg); }
    static a64::Gp W(unsigned reg) { return reg == zr ? a64::wzr : a64::w(reg); }
    static a64::Gp Gpr(unsigned reg, unsigned width) { return width == 64 ? X(reg) : W(reg); }
    static a64::Mem Mem(unsigned base, int32_t bytes = 0) { return a64::ptr(X(base), bytes); }

    std::span<const uint8_t> Code() const {
        if (error_.failed || code_.has_unresolved_fixups() || code_.has_reloc_entries()) return {};
        const auto& buffer = code_.text_section()->buffer();
        return {buffer.data(), buffer.size()};
    }

    void LoadX(unsigned rt, unsigned base, unsigned bytes) { assembler_.ldr(X(rt), Mem(base, bytes)); }

    void StoreX(unsigned rt, unsigned base, unsigned bytes) { assembler_.str(X(rt), Mem(base, bytes)); }

    void AddX(unsigned dest, unsigned src, int64_t displacement) {
        if (!displacement) {
            if (dest != src) assembler_.mov(X(dest), X(src));
            return;
        }
        const bool subtract = displacement < 0;
        auto magnitude = uint64_t(subtract ? -displacement : displacement);
        const auto emit = [&](uint64_t amount, unsigned shift) {
            if (subtract)
                assembler_.sub(X(dest), X(src), asmjit::imm(amount), a64::lsl(shift));
            else
                assembler_.add(X(dest), X(src), asmjit::imm(amount), a64::lsl(shift));
        };
        if (magnitude > 4095) {
            emit(magnitude >> 12, 12);
            magnitude &= 4095;
            if (!magnitude) return;
            src = dest;
        }
        emit(magnitude, 0);
    }

    void LoadRegister(unsigned guest, unsigned host) {
        if (last_register_load_ && last_register_load_->offset + 4 == assembler_.offset()) {
            const auto [offset, previous_guest, previous_host] = *last_register_load_;
            if (guest == previous_guest + 1 || previous_guest == guest + 1) {
                const auto lower = std::min(guest, previous_guest);
                const auto first = guest == lower ? host : previous_host;
                const auto second = guest == lower ? previous_host : host;
                if (assembler_.set_offset(offset) != asmjit::Error::kOk) error_.failed = true;
                assembler_.ldp(X(first), X(second), Mem(state, lower * sizeof(uint64_t)));
                last_register_load_.reset();
                return;
            }
        }
        last_register_load_ = RegisterLoad{assembler_.offset(), guest, host};
        LoadX(host, state, guest * sizeof(uint64_t));
    }

    unsigned Register(unsigned guest, bool read, bool sp = false) {
        if (guest == 31 && !sp) return zr;
        if (regs_[guest] < 32) return regs_[guest];
        assert(next_reg_ < available_gprs);
        const auto host = next_reg_++;
        regs_[guest] = uint8_t(host);
        if (read && members_.empty()) LoadRegister(guest, host);
        return host;
    }

    unsigned Destination(unsigned guest, bool read = false, bool sp = false) {
        known_[guest].reset();
        if (guest == 31 && sp) checked_sp_ = false;
        if (guest < 31 || sp) written_ |= uint32_t{1} << guest;
        return Register(guest, read, sp);
    }

    unsigned VectorRegister(unsigned guest, bool read, bool write = false) {
        if (write) written_ |= uint64_t{1} << (32 + guest);
        if (vectors_[guest] < 32) return vectors_[guest];
        assert(next_vector_ < 16);
        const auto host = next_vector_ < 8 ? next_vector_ : next_vector_ + 8;
        ++next_vector_;
        vectors_[guest] = uint8_t(host);
        if (read && members_.empty()) {
            constexpr unsigned base = offsetof(aarch64::State, v) / sizeof(aarch64::Vector128);
            constexpr unsigned padding = offsetof(aarch64::State, v) % sizeof(aarch64::Vector128);
            if constexpr (padding) AddX(page, state, padding);
            assembler_.ldr(a64::q(host), Mem(padding ? page : state, (base + guest) * 16));
        }
        return host;
    }

    void PrepareFlags() {
        uses_flags_ = true;
        if (!flags_live_) assembler_.msr(asmjit::imm(a64::Predicate::SysReg::kNZCV), X(nzcv));
        flags_live_ = true;
    }

    void Constant(unsigned reg, uint64_t value) {
        assembler_.movz(X(reg), asmjit::imm(value & 0xffff));
        for (unsigned shift = 16; shift < 64; shift += 16) {
            const auto part = (value >> shift) & 0xffff;
            if (part) assembler_.movk(X(reg), asmjit::imm(part), a64::lsl(shift));
        }
    }

    void Literal(unsigned reg, uintptr_t value) {
        const auto label = assembler_.new_label();
        literals_.emplace_back(label, value);
        assembler_.ldr(X(reg), a64::ptr(label));
    }

    void FinishLiterals() {
        if (literals_.empty()) return;
        if (assembler_.offset() % 8) assembler_.nop();
        for (const auto& [label, value] : literals_) {
            assembler_.bind(label);
            assembler_.embed_uint64(value);
        }
    }

    struct ConditionBranch {
        enum class Kind { Always, Flags, Zero, Bit } kind = Kind::Always;
        unsigned operand = 0;
        unsigned bit = 0;
        bool nonzero = false;
        unsigned width = 64;
    };

    void Branch(ConditionBranch condition, asmjit::Label target) {
        using enum ConditionBranch::Kind;
        const auto reg = Gpr(condition.operand, condition.width);
        switch (condition.kind) {
            case Always:
                assembler_.b(target);
                break;
            case Flags:
                assembler_.b(asmjit::arm::CondCode(condition.operand + 2), target);
                break;
            case Zero:
                if (condition.nonzero)
                    assembler_.cbnz(reg, target);
                else
                    assembler_.cbz(reg, target);
                break;
            case Bit:
                if (condition.nonzero)
                    assembler_.tbnz(reg, asmjit::imm(condition.bit), target);
                else
                    assembler_.tbz(reg, asmjit::imm(condition.bit), target);
                break;
        }
    }

    asmjit::Label Jump(ConditionBranch condition) {
        const auto label = assembler_.new_label();
        Branch(condition, label);
        return label;
    }

    static ConditionBranch Zero(unsigned reg, bool nonzero = false, unsigned width = 64) {
        return {ConditionBranch::Kind::Zero, reg, 0, nonzero, width};
    }

    static ConditionBranch Bit(unsigned reg, unsigned bit, bool nonzero = false) {
        return {ConditionBranch::Kind::Bit, reg, bit, nonzero, bit < 32 ? 32u : 64u};
    }

#include "jit/arm_fast_control_builder.inc"
#include "jit/arm_fast_integer_builder.inc"

    void Check(unsigned offset, ConditionBranch condition) {
        const auto branch = assembler_.offset();
        const auto label = Jump(condition);
        exits_.push_back({written_, flags_dirty_, offset, branch, label, member_});
    }

    void LowBits(unsigned dest, unsigned src, unsigned size) {
        assembler_.and_(X(dest), X(src), asmjit::imm((uint64_t{1} << size) - 1));
    }

    void ShiftPage(unsigned dest, unsigned src, unsigned shift) { assembler_.lsr(X(dest), X(src), asmjit::imm(shift)); }

    void PrepareMemory(unsigned offset, bool write) {
        uses_memory_ = true;
        if (!flat_loaded_) {
            if (members_.empty()) LoadX(flat, state, offsetof(aarch64::State, arm_flat_tlb));
            Check(offset, Zero(flat));
            flat_loaded_ = true;
        }
        if (write && !checked_monitor_) {
            assembler_.ldrb(W(temp), Mem(state, offsetof(aarch64::State, exclusive_size)));
            Check(offset, Zero(temp, true, 32));
            checked_monitor_ = true;
        }
    }

    void ValidateSp(unsigned offset, unsigned base) {
        if (!checked_sp_) {
            LowBits(page, base, 4);
            Check(offset, Zero(page, true));
            checked_sp_ = true;
        }
    }

    void ValidateLowAddress(unsigned offset, unsigned source, unsigned alignment) {
        const auto low = std::countr_zero(alignment);
        assembler_.and_(X(page), X(source), asmjit::imm(0xffffffff00000000ULL | ((uint64_t{1} << low) - 1)));
        Check(offset, Zero(page, true));
    }

    void Translate(unsigned offset, bool write, bool checked_range = false, unsigned source = address) {
        if (!checked_range) {
            ShiftPage(temp, source, 32);
            Check(offset, Zero(temp, true));
        }
        ShiftPage(page, source, 12);
        if (write && !store_table_loaded_) {
            AddX(store_table, flat, mem::ArmFlatTlb::PageCount * sizeof(uintptr_t));
            store_table_loaded_ = true;
        }
        const auto table = write ? store_table : flat;
        assembler_.ldr(X(temp), a64::ptr(X(table), X(page), a64::lsl(3)));
        Check(offset, Zero(temp));
    }

    void ValidateSpan(unsigned offset, unsigned bytes, unsigned source = address) {
        if (bytes <= 1) return;
        LowBits(temp, source, 12);
        AddX(temp, temp, bytes - 1);
        Check(offset, Bit(temp, 12, true));
    }

    bool ReusePage() const { return members_.size() <= 1 && FastArmPageReuseEnabled(); }

    void RememberPage(bool write, bool keep, unsigned source = address) {
        if (!ReusePage()) return;
        if (keep) {
            // Sign-independent page base with zero offset bits.
            assembler_.and_(X(region_table), X(source), asmjit::imm(~uint64_t{0xfff}));
            translated_write_ = write;
        } else {
            translated_write_.reset();
        }
    }

    std::optional<asmjit::Label> TryRememberedPage(bool write, unsigned bytes, unsigned source) {
        if (translated_write_ != write) return {};
        assembler_.eor(X(page), X(source), X(region_table));
        // Zero means both the page and transfer alignment match. A page-
        // aligned base makes the low bits of the XOR the raw offset bits.
        const auto align = std::countr_zero(bytes);
        assembler_.and_(X(page), X(page), asmjit::imm(~uint64_t{0xfff} | ((uint64_t{1} << align) - 1)));
        return Jump(Zero(page));
    }

    bool NextMayReuse(const BasicBlock& block, const DecodedOp* current, bool write) const {
        if (!ReusePage()) return false;
        const auto* sentinel = block.Sentinel();
        for (unsigned distance = 0; current != sentinel && distance < 4; ++distance, current = current->NextOp()) {
            using enum Kind;
            const auto next = aarch64::detail::DecodeFields(block.Word(current->GuestIndex()));
            if (next.kind == LoadStoreImmediate || next.kind == LoadStoreRegister || next.kind == LoadStorePair)
                return (next.operation == aarch64::detail::Store) == write;
            if (next.kind == BranchImmediate || next.kind == BranchRegister || next.kind == Undefined) break;
        }
        return false;
    }

#include "jit/arm_fast_memory_builder.inc"
#include "jit/arm_fast_vector_builder.inc"

    void Spill(uint64_t live, bool flags_live) {
        auto dirty = uint32_t(live) & ~pin_mask;
        while (dirty) {
            const unsigned guest = std::countr_zero(dirty);
            dirty &= dirty - 1;
            if (guest < 31 && (dirty & (uint32_t{1} << (guest + 1)))) {
                assembler_.stp(X(regs_[guest]), X(regs_[guest + 1]), Mem(state, guest * 8));
                dirty &= dirty - 1;
            } else {
                StoreX(regs_[guest], state, guest * 8);
            }
        }
        auto vectors = uint32_t(live >> 32);
        constexpr unsigned padding = offsetof(aarch64::State, v) % sizeof(aarch64::Vector128);
        if (vectors && padding) AddX(region_table, state, padding);
        for (; vectors; vectors &= vectors - 1) {
            constexpr unsigned base = offsetof(aarch64::State, v) / sizeof(aarch64::Vector128);
            const unsigned guest = std::countr_zero(vectors);
            assembler_.str(a64::q(vectors_[guest]), Mem(padding ? region_table : state, (base + guest) * 16));
        }
        if (flags_live) assembler_.mrs(X(nzcv), asmjit::imm(a64::Predicate::SysReg::kNZCV));
    }

    void Tail(uint64_t dirty, bool flags_live, unsigned offset) {
        Spill(dirty | (reglink_ ? linked_registers : 0), flags_live);
        if (FastArmDirectEdgesEnabled()) {
            AddX(address, slot, -int(sizeof(BasicBlock)));
            StoreX(address, state, offsetof(aarch64::State, last_block));
        }
        AddX(slot, slot, offset);
        LoadX(temp, slot, 0);
        assembler_.br(X(temp));
    }

    template <class EmitTail>
    bool EmitExits(EmitTail emit_tail) {
        const bool share = FastArmShareExitsEnabled();
        size_t target = 0;
        const Exit* last = nullptr;
        for (const auto& exit : exits_) {
            const bool reuse = share && last && exit.SharesTail(*last);
            if (!reuse) target = assembler_.offset();
            if (target - exit.branch >= (1 << 15)) return false;
            if (code_.bind_label(exit.label, code_.text_section()->section_id(), target) != asmjit::Error::kOk)
                return false;
            if (!reuse) emit_tail(exit);
            last = &exit;
        }
        return true;
    }

    std::pair<asmjit::Label, asmjit::Label> LoadLinkHeader(unsigned target_reg) {
        assembler_.ldp(X(temp), X(flat), Mem(address));
        const auto invalid = Jump(Bit(temp, 45));
        if (target_reg == 32) return {invalid, invalid};
        LowBits(region_table, temp, 39);
        assembler_.eor(X(region_table), X(region_table), X(target_reg));
        return {invalid, Jump(Zero(region_table, true))};
    }

    void TailLinked(uint64_t dirty, bool flags_live, unsigned offset, uint64_t target, unsigned refund,
                    unsigned target_reg = 32, uint64_t return_pc = 0, bool fallthrough = false) {
        const auto available = refund ? page : budget;
        if (refund) AddX(available, budget, refund);
        const auto budget_miss = Jump(Bit(available, 63, true));
        LoadX(address, slot, offset + (fallthrough ? 0 : sizeof(DecodedOp)) + sizeof(uint64_t));
        const bool indirect = target_reg != 32;
        if (!indirect && !FastArmBoundLinksEnabled()) {
            Constant(store_table, target);
            target_reg = store_table;
        }
        auto [invalid, wrong_pc] = LoadLinkHeader(target_reg);
        auto no_cache = budget_miss;
        if (indirect && (reglink_ || FastArmIndirectCacheEnabled())) {
            const auto hit = Jump({});
            assembler_.bind(invalid);
            if (wrong_pc != invalid) assembler_.bind(wrong_pc);
            LoadX(address, state, offsetof(aarch64::State, active_run));
            LoadX(address, address, offsetof(aarch64::detail::RunFrame, indirect_targets));
            no_cache = Jump(Zero(address));
            constexpr auto index_high = 2 + aarch64::detail::IndirectBranchCache::IndexBits - 1;
            assembler_.ubfm(X(region_table), X(target_reg), asmjit::imm(2), asmjit::imm(index_high));
            assembler_.ldr(X(address), a64::ptr(X(address), X(region_table), a64::lsl(3)));
            std::tie(invalid, wrong_pc) = LoadLinkHeader(target_reg);
            assembler_.bind(hit);
        }
        ShiftPage(region_table, temp, 48);
        asmjit::Label hot_count;
        if (reglink_) {
            const auto zero = Jump(Zero(region_table));
            AddX(region_table, region_table, -1);
            hot_count = Jump(Zero(region_table));
            constexpr size_t count_offset = offsetof(aarch64::detail::BasicBlockChainPrefix, jit_hot_count);
            assembler_.strh(W(region_table), Mem(address, count_offset));
            assembler_.bind(zero);
        } else {
            hot_count = Jump(Zero(region_table, true));
        }
        std::optional<asmjit::Label> live_edge;
        if (reglink_) {
            assembler_.ldrb(W(region_table), Mem(address, offsetof(BasicBlock, flags)));
            const auto ordinary = Jump(Bit(region_table, 2));
            Spill(dirty & ~uint64_t{linked_registers}, false);
            if (return_pc) Constant(regs_[30], return_pc);
            AddX(flat, flat, linked_prologue_bytes);
            live_edge = Jump({});
            assembler_.bind(ordinary);
        }
        Spill(dirty | (reglink_ ? linked_registers : 0), flags_live);
        if (return_pc) {
            Constant(store_table, return_pc);
            StoreX(store_table, state, 30 * sizeof(uint64_t));
        }
        if (live_edge) assembler_.bind(*live_edge);
        StoreX(address, state, offsetof(aarch64::State, last_block));
        assembler_.ubfm(X(temp), X(temp), asmjit::imm(39), asmjit::imm(44));
        assembler_.sub(X(budget), X(available), X(temp));
        AddX(slot, address, sizeof(BasicBlock));
        assembler_.br(X(flat));
        for (const auto& miss : {budget_miss, invalid, hot_count}) assembler_.bind(miss);
        if (wrong_pc != invalid) assembler_.bind(wrong_pc);
        if (no_cache != budget_miss) assembler_.bind(no_cache);
        Tail(dirty, flags_live, offset);
    }

    const BasicBlock* BoundTarget(const DecodedOp* current, uint64_t pc, bool fallthrough = false) const {
        using namespace aarch64::detail;
        if (!FastArmDirectEdgesEnabled()) return nullptr;
        const auto* bound = LoadBlockLink(fallthrough ? current->payload : GetExtraOperands(*current).secondary);
        if (!bound || !bound->IsValid() || bound->start_pc() != pc || !(bound->flags & BasicBlock::FastJitFlag) ||
            bound->header.chain.jit_hot_count)
            return nullptr;
        return bound;
    }

    void TailBound(uint64_t dirty, bool flags_live, unsigned offset, unsigned refund, const BasicBlock& bound,
                   uint64_t return_pc = 0) {
        using namespace aarch64::detail;
        const auto available = refund ? page : budget;
        if (refund) AddX(available, budget, refund);
        const auto exhausted = Jump(Bit(available, 63, true));
        // Code-cache invalidation visits every block on the backing page
        // before execution resumes. Both prefixes are bound to that page.
        const bool same_page = FastArmSamePageLinksEnabled() && prefix_->executable_page == bound.executable_page &&
                               !((prefix_->start_pc() ^ bound.start_pc()) & ~PageMask);
        auto invalid = exhausted;
        if (!same_page) {
            Literal(address, reinterpret_cast<uintptr_t>(&bound));
            constexpr auto metadata = offsetof(BasicBlockChainPrefix, metadata) + 1;
            assembler_.ldrb(W(temp), Mem(address, metadata));
            invalid = Jump(Bit(temp, 5));
        }
        Spill(dirty, flags_live);
        if (return_pc) {
            Constant(store_table, return_pc);
            StoreX(store_table, state, 30 * sizeof(uint64_t));
        }
        AddX(budget, available, -int(bound.inst_count()));
        if (same_page)
            Literal(slot, reinterpret_cast<uintptr_t>(bound.FirstOp()));
        else
            AddX(slot, address, sizeof(BasicBlock));
        const auto entry = reinterpret_cast<uintptr_t>(bound.header.entry);
        direct_branches_.push_back({assembler_.offset(), entry});
        Literal(temp, entry);
        assembler_.br(X(temp));
        assembler_.bind(exhausted);
        if (invalid != exhausted) assembler_.bind(invalid);
        Tail(dirty, flags_live, offset);
    }

    size_t MemberAt(uint64_t pc) const {
        const auto at = std::ranges::find_if(members_, [pc](const auto* block) { return block->start_pc() == pc; });
        return size_t(at - members_.begin());
    }

    void ToMember(size_t target, unsigned retired) {
        AddX(budget, budget, -int64_t(retired));
        assembler_.b(member_code_[target].check);
    }

    void RegionPc(unsigned dest, uint64_t offset) {
        using Region = mem::PageRegion<BasicBlock>;
        if (members_.size() == 1) {
            assembler_.ldur(X(dest), Mem(slot, -int(sizeof(BasicBlock))));
            LowBits(dest, dest, 39);
            AddX(dest, dest, int64_t(offset) - int64_t(members_[0]->start_pc() & aarch64::detail::PageMask));
        } else {
            LoadX(dest, region_table, offsetof(Region, guest_page));
            AddX(dest, dest, offset);
        }
    }

    void LoadPackedOperands(unsigned offset, unsigned dest) {
        using namespace aarch64::detail;
        if (members_.size() <= 1) {
            LoadX(dest, slot, offset + offsetof(DecodedOp, payload));
        } else {
            LoadX(dest, region_table, member_ * sizeof(void*));
            LoadX(dest, dest, sizeof(BasicBlock) + offset + offsetof(DecodedOp, payload));
        }
    }

    struct NativeAddressBuilder {
        FastArmPrefix& emitter;
        const Instruction& op;
        unsigned offset;
        uint64_t pc;

        struct PackedTarget {
            unsigned offset;
        };

        unsigned operand([[maybe_unused]] aarch64::detail::BuilderOperand field) const {
            assert(field == aarch64::detail::BuilderOperand::Rd);
            return op.rd;
        }
        static unsigned constant(unsigned value) { return value; }
        PackedTarget bound_target() const { return {offset}; }

        void write_gpr(unsigned rd, unsigned, PackedTarget target) {
            using namespace aarch64::detail;
            if (rd == 31) return;
            emitter.LoadPackedOperands(target.offset, page);
            emitter.assembler_.sbfx(X(emitter.Destination(rd)), X(page), asmjit::imm(AddressTargetShift),
                                    asmjit::imm(AddressTargetBits));
            if (emitter.members_.empty() && FastArmKnownAddressesEnabled()) {
                const auto base = op.operation ? pc & ~PageMask : pc;
                emitter.known_[rd] = base + op.immediate;
            }
        }
    };

    template <bool region>
    ControlResult LowerInstruction(const BasicBlock& block, const DecodedOp* current, const Instruction& op,
                                   uint64_t pc, unsigned offset, bool link, ControlPlan& plan) {
        using namespace aarch64::detail;
        const auto result = [](bool emitted) { return emitted ? ControlResult::Continue : ControlResult::Unsupported; };
        switch (op.kind) {
#define ARM_INTEGER(name)                                            \
    case Kind::name: {                                               \
        if constexpr (Kind::name == Kind::Address) {                 \
            NativeAddressBuilder builder{*this, op, offset, pc};     \
            BuildAddress(builder);                                   \
            return ControlResult::Continue;                          \
        } else {                                                     \
            NativeIntegerBuilder builder{*this, op};                 \
            return result(BuildInteger<Kind::name, false>(builder)); \
        }                                                            \
    }
#define ARM_BRANCH(name, form)                                                            \
    case Kind::name: {                                                                    \
        NativeControlBuilder<region> builder{*this, op, current, pc, offset, link, plan}; \
        return BuildControl<Kind::name>(builder);                                         \
    }
#define ARM_MEMORY(name, fallback)                                                                    \
    case Kind::name: {                                                                                \
        NativeMemoryBuilder<> builder{*this, op, offset,                                              \
                                      NextMayReuse(block, current->NextOp(), op.operation == Store)}; \
        return result(BuildMemory<Kind::name>(builder));                                              \
    }
#define ARM_EXTRA(name)
#include "aarch64/operation_catalog.def"
#undef ARM_EXTRA
#undef ARM_MEMORY
#undef ARM_BRANCH
#undef ARM_INTEGER
            case Kind::Vector:
            case Kind::ScalarFloat: {
                if (!FastArmVectorEnabled()) return ControlResult::Unsupported;
                NativeVectorBuilder builder{*this, op};
                return result(op.kind == Kind::Vector ? BuildVector<Kind::Vector>(builder, op)
                                                      : BuildVector<Kind::ScalarFloat>(builder, op));
            }
            default:
                return ControlResult::Unsupported;
        }
    }

    unsigned EmitRegionMember(const BasicBlock& block, unsigned count) {
        using namespace aarch64::detail;
        auto& labels = member_code_[member_];
        assembler_.bind(labels.check);
        Check(0, Bit(budget, 63, true));
        exits_.back().leave = true;
        assembler_.bind(labels.body);
        flat_loaded_ = false;
        checked_monitor_ = false;
        checked_sp_ = false;
        translated_write_.reset();
        flags_live_ = true;
        flags_dirty_ = true;
        unsigned emitted = 0;
        const auto* first = block.FirstOp();
        const auto* current = first;
        for (; current != block.Sentinel() && next_reg_ <= available_gprs - 4 && next_vector_ <= 12 &&
               current->GuestIndex() < count;
             current = current->NextOp()) {
            const auto ordinal = current->GuestIndex();
            const auto pc = block.start_pc() + 4 * ordinal;
            const auto offset = unsigned(reinterpret_cast<const char*>(current) - reinterpret_cast<const char*>(first));
            const auto raw = block.Word(ordinal);
            if (raw == NopWord) continue;
            const auto op = DecodeFields(raw);
            ControlPlan plan;
            const auto control = LowerInstruction<true>(block, current, op, pc, offset, false, plan);
            if (control == ControlResult::Terminal) return emitted + 1;
            if (control == ControlResult::Continue) {
                ++emitted;
                continue;
            }
            break;
        }
        const auto ordinal = current == block.Sentinel() ? block.inst_count() : current->GuestIndex();
        const auto successor = MemberAt(block.start_pc() + 4 * count);
        if (ordinal >= count && successor != members_.size()) {
            ToMember(successor, count);
        } else {
            Check(unsigned(reinterpret_cast<const char*>(current) - reinterpret_cast<const char*>(first)), {});
        }
        return emitted;
    }

    void EmitRegionExit(const Exit& exit) {
        const auto& block = *members_[exit.member];
        if (members_.size() > 1) {
            LoadX(slot, region_table, exit.member * sizeof(void*));
            StoreX(slot, state, offsetof(aarch64::State, last_block));
            AddX(slot, slot, sizeof(BasicBlock) + exit.slot_offset);
        } else if (FastArmDirectEdgesEnabled()) {
            AddX(address, slot, -int(sizeof(BasicBlock)));
            StoreX(address, state, offsetof(aarch64::State, last_block));
        }
        if (exit.leave) {
            RegionPc(temp, block.start_pc() & aarch64::detail::PageMask);
            StoreX(temp, state, offsetof(aarch64::State, pc));
            Constant(temp, reinterpret_cast<uintptr_t>(aarch64::detail::FiberArmJitLeave));
        } else {
            if (members_.size() == 1) AddX(slot, slot, exit.slot_offset);
            AddX(budget, budget, -int64_t(block.inst_count()));
            LoadX(temp, slot, 0);
        }
    }

    void EmitWrapper(size_t member) {
        const auto& block = *members_[member];
        if (members_.size() > 1) LoadX(region_table, slot, block.RegionContextOffset());
        if (uses_memory_) {
            LoadX(flat, state, offsetof(aarch64::State, arm_flat_tlb));
            AddX(store_table, flat, mem::ArmFlatTlb::PageCount * sizeof(uintptr_t));
        }
        for (unsigned guest = 0; guest <= 31; ++guest) {
            if (regs_[guest] == 32 || ((pin_mask >> guest) & 1)) continue;
            if (guest < 31 && regs_[guest + 1] < 32 && !((pin_mask >> (guest + 1)) & 1)) {
                assembler_.ldp(X(regs_[guest]), X(regs_[guest + 1]), Mem(state, guest * 8));
                ++guest;
            } else {
                LoadX(regs_[guest], state, guest * 8);
            }
        }
        if (next_vector_) {
            constexpr unsigned base = offsetof(aarch64::State, v) / sizeof(aarch64::Vector128);
            constexpr unsigned padding = offsetof(aarch64::State, v) % sizeof(aarch64::Vector128);
            if constexpr (padding) AddX(page, state, padding);
            for (unsigned guest = 0; guest <= 31; ++guest) {
                if (vectors_[guest] < 32)
                    assembler_.ldr(a64::q(vectors_[guest]), Mem(padding ? page : state, (base + guest) * 16));
            }
        }
        if (uses_flags_ || updates_flags_) assembler_.msr(asmjit::imm(a64::Predicate::SysReg::kNZCV), X(nzcv));
        AddX(budget, budget, block.inst_count());
        assembler_.b(member_code_[member].body);
    }

public:
    FastArmPrefix() {
        regs_.fill(32);
        vectors_.fill(32);
#define A64_RAW_PIN_INIT(reg, slot) regs_[reg] = 24 + slot;
        FIBERCPU_AARCH64_FOR_EACH_PIN(A64_RAW_PIN_INIT)
#undef A64_RAW_PIN_INIT
        if (code_.init(asmjit::Environment::host()) != asmjit::Error::kOk) {
            error_.failed = true;
            return;
        }
        code_.set_error_handler(&error_);
        if (code_.attach(&assembler_) != asmjit::Error::kOk) error_.failed = true;
        exits_.reserve(32);
    }

    std::span<const uint8_t> Compile(const BasicBlock& block) {
        if (error_.failed) return {};
        using namespace aarch64::detail;
        prefix_ = &block;
        const auto* first = block.FirstOp();
        const auto* current = first;
        unsigned emitted = 0;
        const bool link = FastArmLinksEnabled();
        reglink_ = FastArmRegLinksEnabled();
        if (reglink_) {
            regs_[2] = 0;
            regs_[3] = 1;
            regs_[30] = 2;
            regs_[31] = 3;
            next_reg_ = 4;
            assembler_.ldp(X(0), X(1), Mem(state, 2 * 8));
            assembler_.ldp(X(2), X(3), Mem(state, 30 * 8));
            PrepareFlags();
            flags_dirty_ = true;
            assert(error_.failed || assembler_.offset() == linked_prologue_bytes);
        }
        ControlPlan plan;
        for (; current != block.Sentinel() && next_reg_ <= available_gprs - 4 && next_vector_ <= 12;) {
            if (FastArmStackGroupsEnabled()) {
                if (const auto count = MemoryGroup(block, current)) {
                    emitted += count;
                    continue;
                }
            }
            const auto offset = unsigned(reinterpret_cast<const char*>(current) - reinterpret_cast<const char*>(first));
            const auto raw = block.Word(current->GuestIndex());
            if (raw == NopWord) {
                current = current->NextOp();
                continue;
            }
            const auto op = DecodeFields(raw);
            const auto pc = block.start_pc() + current->GuestIndex() * 4;
            if (LowerInstruction<false>(block, current, op, pc, offset, link, plan) != ControlResult::Continue) break;
            ++emitted;
            current = current->NextOp();
        }
        if (emitted < 2 && !(FastArmShortBlocksEnabled() && (plan.terminal_bound || (emitted && plan.terminal_link))))
            return {};
        const auto offset = unsigned(reinterpret_cast<const char*>(current) - reinterpret_cast<const char*>(first));
        if (plan.terminal_bound)
            TailBound(written_, flags_dirty_, offset, 0, *plan.terminal_bound, plan.return_pc);
        else if (plan.terminal_link)
            TailLinked(written_, flags_dirty_, offset, plan.terminal_target, 0, plan.terminal_reg, plan.return_pc);
        else if (link && current == block.Sentinel()) {
            if (const auto* bound = BoundTarget(current, block.end_pc(), true))
                TailBound(written_, flags_dirty_, offset, 0, *bound);
            else
                TailLinked(written_, flags_dirty_, offset, block.end_pc(), 0, 32, 0, true);
        } else
            Tail(written_, flags_dirty_, offset);
        if (!EmitExits([&](const Exit& exit) {
                if (exit.bound)
                    TailBound(exit.dirty, exit.flags_live, exit.slot_offset, exit.refund, *exit.bound);
                else if (exit.link)
                    TailLinked(exit.dirty, exit.flags_live, exit.slot_offset, exit.target, exit.refund);
                else
                    Tail(exit.dirty, exit.flags_live, exit.slot_offset);
            }))
            return {};
        FinishLiterals();
        return Code();
    }

    std::span<const uint8_t> LinkDirectBranches(uintptr_t base) {
        if (direct_branches_.empty()) return Code();
        if (code_.relocate_to_base(base) != asmjit::Error::kOk) return {};
        for (const auto& branch : direct_branches_) {
            const auto delta = std::bit_cast<int64_t>(branch.target - (base + branch.offset));
            if (delta < -(int64_t{1} << 27) || delta >= (int64_t{1} << 27)) continue;
            if (assembler_.set_offset(branch.offset) != asmjit::Error::kOk ||
                assembler_.b(asmjit::imm(branch.target)) != asmjit::Error::kOk)
                return {};
        }
        return Code();
    }

    std::span<const uint8_t> CompileRegion(std::span<const BasicBlock* const> members, std::vector<size_t>& wrappers) {
        if (error_.failed) return {};
        members_ = members;
        member_code_.reserve(members.size());
        for (size_t i = 0; i < members.size(); ++i)
            member_code_.push_back({assembler_.new_label(), assembler_.new_label()});
        store_table_loaded_ = true;
        unsigned emitted = 0;
        for (member_ = 0; member_ < members.size(); ++member_) {
            const auto& block = *members[member_];
            auto count = block.inst_count();
            if (member_ + 1 < members.size())
                count = std::min(count, unsigned(members[member_ + 1]->start_pc() - block.start_pc()) / 4);
            emitted += EmitRegionMember(block, count);
        }
        if (emitted < 2 * members.size()) return {};
        uint64_t live = 0;
        for (unsigned guest = 2; guest <= 31; ++guest) {
            if (regs_[guest] < 32) live |= uint32_t{1} << guest;
        }
        for (unsigned guest = 0; guest <= 31; ++guest) {
            if (vectors_[guest] < 32) live |= uint64_t{1} << (32 + guest);
        }
        const auto tail = assembler_.new_label();
        assembler_.bind(tail);
        Spill(live, updates_flags_);
        assembler_.br(X(temp));
        if (!EmitExits([&](const Exit& exit) {
                EmitRegionExit(exit);
                assembler_.b(tail);
            }))
            return {};
        for (size_t member = 0; member < members.size(); ++member) {
            wrappers.push_back(assembler_.offset());
            EmitWrapper(member);
        }
        return Code();
    }
};

class FastArmArena {
    std::vector<std::unique_ptr<ExecutableArena::Region>> slabs_;
    std::unordered_map<std::string, uint8_t*> region_code_;
    size_t used_ = 0;
    bool permanent_ = false;

    uint8_t* Install(std::span<const uint8_t> machine_code, FastArmPrefix* prefix = nullptr) {
        const auto bytes = machine_code.size();
        if (!bytes || bytes > 64 * 1024) return nullptr;
        if (slabs_.empty() || used_ + bytes > slabs_.back()->Size()) {
            const auto arena = ExecutableArena::Shared();
            if (!arena) return nullptr;
            constexpr size_t slab_size = 64 * 1024;
            constexpr size_t max_shared_slabs = (16 * 1024 * 1024) / slab_size;
            if (permanent_ && slabs_.size() >= max_shared_slabs) return nullptr;
            const auto lifetime =
                permanent_ ? ExecutableArena::Lifetime::Permanent : ExecutableArena::Lifetime::Generation;
            auto slab = arena->Reserve(slab_size, lifetime);
            if (!slab) return nullptr;
            slabs_.push_back(std::move(slab));
            used_ = 0;
        }
        auto* code = slabs_.back()->Data() + used_;
        if (prefix) {
            machine_code = prefix->LinkDirectBranches(reinterpret_cast<uintptr_t>(code));
            if (machine_code.empty()) return nullptr;
            assert(machine_code.size() == bytes);
        }
        used_ += (bytes + 15) & ~size_t{15};
        {
            ScopedJitWrite write;
            std::memcpy(code, machine_code.data(), bytes);
        }
        FlushJitInstructions(code, bytes);
        return code;
    }

public:
    explicit FastArmArena(bool permanent = false) : permanent_(permanent) {}

    aarch64::detail::HandlerFunc Compile(const aarch64::detail::BasicBlock& block, bool allow_self_loop = true) {
        if constexpr (!kFastArmPrefixSupported) return nullptr;
        if (allow_self_loop && FastArmSelfLoopsEnabled()) {
            using namespace aarch64::detail;
            for (const auto* current = block.FirstOp(); current != block.Sentinel(); current = current->NextOp()) {
                if (!current->Has(HasBranchLink)) continue;
                const auto op = DecodeFields(block.Word(current->GuestIndex()));
                const auto pc = block.start_pc() + 4 * current->GuestIndex();
                if (op.kind != aarch64::Kind::BranchRegister && pc + op.immediate == block.start_pc()) {
                    const std::array members{&block};
                    auto entries = CompileRegion(members);
                    if (!entries.empty()) return entries[0];
                    break;
                }
            }
        }
        FastArmPrefix compiler;
        const auto machine_code = compiler.Compile(block);
        auto* code = Install(machine_code, &compiler);
        if (code) TraceFastCode(block.start_pc(), reinterpret_cast<uintptr_t>(code), machine_code.size(), 1);
        return reinterpret_cast<aarch64::detail::HandlerFunc>(code);
    }

    std::vector<aarch64::detail::HandlerFunc> CompileRegion(
        std::span<const aarch64::detail::BasicBlock* const> blocks) {
        if constexpr (!kFastArmPrefixSupported) return {};
        std::vector<size_t> wrappers;
        FastArmPrefix compiler;
        const auto machine_code = compiler.CompileRegion(blocks, wrappers);
        if (machine_code.empty()) return {};
        std::string key(reinterpret_cast<const char*>(machine_code.data()), machine_code.size());
        const auto known = region_code_.find(key);
        auto* code = known == region_code_.end() ? Install(machine_code) : known->second;
        if (!code) return {};
        if (known == region_code_.end()) region_code_.emplace(std::move(key), code);
        TraceFastCode(blocks.front()->start_pc(), reinterpret_cast<uintptr_t>(code), machine_code.size(),
                      blocks.size());
        std::vector<aarch64::detail::HandlerFunc> entries;
        for (const auto wrapper : wrappers)
            entries.push_back(reinterpret_cast<aarch64::detail::HandlerFunc>(code + wrapper));
        return entries;
    }
};

#else
class FastArmArena {
public:
    explicit FastArmArena(bool = false) {}

    aarch64::detail::HandlerFunc Compile(const aarch64::detail::BasicBlock&, bool = true) { return nullptr; }
    std::vector<aarch64::detail::HandlerFunc> CompileRegion(std::span<const aarch64::detail::BasicBlock* const>) {
        return {};
    }
};
#endif

class SharedArmPrefixes {
    FastArmArena code_{true};
    std::mutex lock_;
    std::unordered_map<std::string, aarch64::detail::HandlerFunc> prefixes_;

    static std::string Key(const aarch64::detail::BasicBlock& block) {
        const auto pc = block.start_pc();
        std::string key;
        key.reserve(sizeof pc + block.inst_count() * sizeof(uint32_t) + block.sentinel_slot_index);
        key.append(reinterpret_cast<const char*>(&pc), sizeof pc);
        key.push_back(char(block.inst_count()));
        key.push_back(char(block.HasSentinel()));
        for (unsigned ordinal = 0; ordinal < block.inst_count(); ++ordinal) {
            const auto word = block.Word(ordinal);
            key.append(reinterpret_cast<const char*>(&word), sizeof word);
        }
        for (auto* slot = block.FirstOp(); slot != block.Sentinel(); slot = slot->NextOp()) {
            key.push_back(char(slot->GuestIndex() | (slot->Has(aarch64::detail::HasDataSlot) ? 32 : 0)));
        }
        return key;
    }

public:
    aarch64::detail::HandlerFunc Find(const aarch64::detail::BasicBlock& block, bool allow_self_loop, bool compile) {
        auto key = Key(block);
        key.push_back(char(allow_self_loop));
        std::lock_guard lock(lock_);
        if (const auto existing = prefixes_.find(key); existing != prefixes_.end()) return existing->second;
        if (!compile) return nullptr;
        const auto result = code_.Compile(block, allow_self_loop);
        if (prefixes_.size() < 128 * 1024) prefixes_.emplace(std::move(key), result);
        return result;
    }
};

inline SharedArmPrefixes& SharedPrefixes() {
    static SharedArmPrefixes prefixes;
    return prefixes;
}

}  // namespace fiberish::arm_jit
