#pragma once

#include <bit>
#include <cassert>
#include <cstring>
#include <new>

#include "aarch64/aarch64.h"
#include "block_limits.h"
#include "mem/types.h"

namespace fiberish::aarch64::detail {

using ::fiberish::BlockMax;
constexpr unsigned PageBytes = 4096;
constexpr uint64_t PageMask = PageBytes - 1;
constexpr unsigned MaxBakedFusionLength = 24;

enum SlotFlag : uint8_t {
    HasDataSlot = 1,
    RetainsPage = 2,
    HasBranchLink = 4,
};

// wasm32 uses a 4-byte table index and a 4-byte block address. Keep
// payload halves individually aligned even at odd 12-byte slot offsets.
// The sentinel's low half is its mutable fallthrough link.
#if defined(__wasm32__)
struct SlotPayload {
    uint32_t low, high;
    constexpr SlotPayload(uint64_t value) : low(uint32_t(value)), high(uint32_t(value >> 32)) {}
    constexpr operator uint64_t() const { return low | (uint64_t{high} << 32); }
};
using BlockLinkWord = uint32_t;
inline constexpr size_t SlotAlignment = 4;
#else
using SlotPayload = uint64_t;
using BlockLinkWord = uint64_t;
inline constexpr size_t SlotAlignment = 16;
#endif

struct alignas(SlotAlignment) DecodedOp {
    HandlerFunc handler = nullptr;
    // Conditional branches store their fallthrough instruction count in
    // unused bits of the operand field.
    mutable SlotPayload payload = 0;

    BlockLinkWord& FallthroughLink() const {
#if defined(__wasm32__)
        return payload.low;
#else
        return payload;
#endif
    }

    static constexpr unsigned BranchSuffixShift = 46;
    // Compact B.cond carries a signed slot delta, budget adjustment, and
    // target ordinal. A backward branch stores its cycle length minus one.
    static constexpr unsigned IntraBlockUnitsBits = 7;
    static constexpr unsigned IntraBlockBudgetBits = 5;
    static constexpr unsigned IntraBlockTargetShift = IntraBlockUnitsBits + IntraBlockBudgetBits;
    static constexpr unsigned SpanShift = 51;
    static constexpr unsigned FlagsShift = 56;
    static constexpr unsigned GuestIndexShift = 59;
    static constexpr unsigned GuestIndexMask = (1u << (64 - GuestIndexShift)) - 1;
    static constexpr unsigned SpanMask = (1u << (FlagsShift - SpanShift)) - 1;
    static constexpr unsigned FlagsMask = (1u << (GuestIndexShift - FlagsShift)) - 1;
    static constexpr unsigned BranchSuffixMask = (1u << (SpanShift - BranchSuffixShift)) - 1;
    static constexpr uint64_t OperandMask = (uint64_t{1} << SpanShift) - 1;

    static_assert(BlockMax - 1 <= GuestIndexMask && BlockMax - 1 <= BranchSuffixMask);
    static_assert(BlockMax - 1 <= SpanMask && MaxBakedFusionLength <= BlockMax);
    static_assert((HasDataSlot | RetainsPage | HasBranchLink) <= FlagsMask);
    static_assert(BranchSuffixShift >= 32);
    static_assert(IntraBlockTargetShift + 5 <= BranchSuffixShift);
    static_assert(2 * (BlockMax - 1) < (1u << (IntraBlockUnitsBits - 1)));
    static_assert(BlockMax <= (1u << IntraBlockBudgetBits));

    static constexpr uint64_t PackIntraBlockOperands(int units, unsigned budget, unsigned target) {
        assert(target <= GuestIndexMask && budget < (1u << IntraBlockBudgetBits));
        assert(units >= -(1 << (IntraBlockUnitsBits - 1)) && units < (1 << (IntraBlockUnitsBits - 1)));
        return (unsigned(units) & ((1u << IntraBlockUnitsBits) - 1)) | (budget << IntraBlockUnitsBits) |
               (target << IntraBlockTargetShift);
    }

    static constexpr uint64_t Pack(uint64_t operands, unsigned ordinal, uint8_t flags, uint8_t span,
                                   unsigned branch_suffix) {
        assert(operands <= OperandMask && ordinal <= GuestIndexMask && flags <= FlagsMask && span &&
               span <= SpanMask + 1 && branch_suffix <= BranchSuffixMask &&
               (!branch_suffix || operands < (uint64_t{1} << BranchSuffixShift)));
        // Store span minus one so a profile can fuse all 32 instructions in a block.
        return operands | (uint64_t{ordinal} << GuestIndexShift) | (uint64_t{span - 1u} << SpanShift) |
               (uint64_t{flags} << FlagsShift) | (uint64_t{branch_suffix} << BranchSuffixShift);
    }

    uint64_t Operands() const { return payload & OperandMask; }
    unsigned GuestIndex() const { return payload >> GuestIndexShift; }
    unsigned Span() const { return ((payload >> SpanShift) & SpanMask) + 1; }
    unsigned BranchSuffix() const { return (payload >> BranchSuffixShift) & BranchSuffixMask; }
    int IntraBlockUnits() const {
        constexpr unsigned shift = 32 - IntraBlockUnitsBits;
        return int32_t(uint32_t(payload) << shift) >> shift;
    }
    unsigned IntraBlockForwardDelta() const {
        return (payload >> IntraBlockUnitsBits) & ((1u << IntraBlockBudgetBits) - 1);
    }
    unsigned IntraBlockBackwardCharge() const { return IntraBlockForwardDelta() + 1; }
    unsigned IntraBlockTarget() const { return (payload >> IntraBlockTargetShift) & GuestIndexMask; }
    bool Has(SlotFlag flag) const { return (payload >> FlagsShift) & flag; }

    const DecodedOp* Advance(int units) const {
        return reinterpret_cast<const DecodedOp*>(reinterpret_cast<const std::byte*>(this) +
                                                  units * int(sizeof(DecodedOp)));
    }

    template <bool wide>
    const DecodedOp* NextOp() const {
        return Advance(1 + wide);
    }

    const DecodedOp* NextOp() const { return Advance(1 + Has(HasDataSlot)); }

    const DecodedOp* LastOp(unsigned length) const {
        auto* slot = this;
        for (unsigned i = 1; i < length; ++i) slot = slot->NextOp();
        return slot;
    }

    uint64_t GetStartPc(const State& state) const;
};

struct DecodedOpWithDataSlot {
    DecodedOp head;
#if defined(__wasm32__)
    // Accessed by value only. Clang emits an unaligned i64.load.
    [[gnu::packed]] uint64_t primary = 0;
#else
    uint64_t primary = 0;  // Bound target, branch-register PC or immediate.
#endif
    mutable BlockLinkWord secondary = 0;  // Taken link for branches.
};

inline const DecodedOpWithDataSlot& GetExtraOperands(const DecodedOp& slot) {
    return *reinterpret_cast<const DecodedOpWithDataSlot*>(&slot);
}

inline const BasicBlock* LoadBlockLink(uint64_t link) {
    return reinterpret_cast<const BasicBlock*>(static_cast<uintptr_t>(link));
}

inline BlockLinkWord BlockLink(const BasicBlock* block) { return reinterpret_cast<uintptr_t>(block); }

static_assert(offsetof(DecodedOp, handler) == 0);
static_assert(sizeof(DecodedOpWithDataSlot) == 2 * sizeof(DecodedOp));
#if defined(__wasm32__)
static_assert(sizeof(DecodedOp) == 12 && offsetof(DecodedOp, payload) == 4);
static_assert(offsetof(DecodedOpWithDataSlot, primary) == 12);
static_assert(offsetof(DecodedOpWithDataSlot, secondary) == 20);
#else
static_assert(sizeof(DecodedOp) == 16);
static_assert(offsetof(DecodedOp, payload) == 8);
#endif

struct BasicBlockChainPrefix {
    uint32_t pc_low;
    uint16_t metadata;
    mutable uint16_t jit_hot_count;

    static constexpr unsigned CountShift = 7;
    static constexpr uint16_t Valid = uint16_t{1} << 13;
    static constexpr uint16_t HasRegionContext = uint16_t{1} << 15;
    static constexpr uint64_t StartPcMask = mem::ArmTaskSize - 1;

    static constexpr BasicBlockChainPrefix Pack(uint64_t pc, unsigned count, bool region_context, bool valid = true) {
        return {uint32_t(pc),
                uint16_t((pc >> 32) | (count << CountShift) | (valid ? Valid : 0) |
                         (region_context ? HasRegionContext : 0)),
                0};
    }

    uint64_t Packed() const {
        if constexpr (std::endian::native == std::endian::little) return std::bit_cast<uint64_t>(*this);
        return (uint64_t{jit_hot_count} << 48) | (uint64_t{metadata} << 32) | pc_low;
    }

    uint64_t start_pc() const { return Packed() & StartPcMask; }
    unsigned inst_count() const { return (Packed() >> (32 + CountShift)) & 0x3f; }
};

struct alignas(16) BasicBlockHeader {
    BasicBlockChainPrefix chain{};
    HandlerFunc entry = nullptr;
#if INTPTR_MAX == INT32_MAX
    // Entry ordinal of the shared Wasm module; used only on wasm32.
    uint32_t wasm_entry_index = 0;
#endif
    uint64_t start_pc() const { return chain.start_pc(); }
    unsigned inst_count() const { return chain.inst_count(); }
    bool IsValid() const { return chain.Packed() & (uint64_t{BasicBlockChainPrefix::Valid} << 32); }
};

struct alignas(16) BasicBlock {
    static constexpr size_t MaxRegionMembers = 24;
    static const BasicBlock Invalid;

    enum : uint8_t {
        HasSentinelFlag = 1,
        HasInlineWordsFlag = 2,
        FastJitFlag = 4,
        NativeJitEligibleFlag = 8,
        WasmBatchMemberFlag = 16,
        WasmReferencedFlag = 32
    };

    BasicBlockHeader header;
    const uint8_t* executable_page = nullptr;
    uint8_t sentinel_slot_index = 0;
    mutable uint8_t flags = 0;
    uint16_t invalidation_revision = 0;
#if FIBERCPU_BROWSER_SMP
    BasicBlock** browser_slot = nullptr;
#elif FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
    uint32_t native_slab = 0;
#endif

    uint64_t start_pc() const { return header.start_pc(); }
    unsigned inst_count() const { return header.inst_count(); }
    uint64_t end_pc() const { return start_pc() + uint64_t{inst_count()} * 4; }
    bool IsValid() const { return header.IsValid(); }
    void Invalidate();

    static constexpr size_t RegionContextOffset(unsigned units, bool has_sentinel) {
        return (units + has_sentinel) * sizeof(DecodedOp);
    }

    static constexpr size_t CalculateSize(unsigned units, bool has_sentinel, bool retain_region_context,
                                          unsigned inline_word_count) {
        return sizeof(BasicBlock) + RegionContextOffset(units, has_sentinel) +
               (retain_region_context ? sizeof(void*) : 0) + inline_word_count * sizeof(uint32_t);
    }

    const DecodedOp* FirstOp() const { return reinterpret_cast<const DecodedOp*>(this + 1); }
    // End of the instruction slots, even when no sentinel is stored there.
    const DecodedOp* Sentinel() const { return FirstOp()->Advance(sentinel_slot_index); }
    HandlerFunc& EntryHandler() { return header.entry; }
    bool HasSentinel() const { return flags & HasSentinelFlag; }
    bool HasInlineWords() const { return flags & HasInlineWordsFlag; }
    bool HasRegionContext() const { return header.chain.metadata & BasicBlockChainPrefix::HasRegionContext; }
    size_t RegionContextOffset() const { return RegionContextOffset(sentinel_slot_index, HasSentinel()); }
    const void* RegionContext() const {
        return HasRegionContext() ? *reinterpret_cast<const void* const*>(reinterpret_cast<const std::byte*>(this + 1) +
                                                                          RegionContextOffset())
                                  : nullptr;
    }
    void SetRegionContext(const void* context) {
        *reinterpret_cast<const void**>(reinterpret_cast<std::byte*>(this + 1) + RegionContextOffset()) = context;
    }

    // The footer uses guest ordinals, so it includes instructions with no slot.
    const uint32_t* Words() const {
        assert(HasInlineWords());
        const auto* footer = reinterpret_cast<const std::byte*>(this + 1) + RegionContextOffset();
        return reinterpret_cast<const uint32_t*>(footer + (HasRegionContext() ? sizeof(void*) : 0));
    }

    uint32_t Word(unsigned ordinal) const {
        uint32_t word;
        if (HasInlineWords())
            word = Words()[ordinal];
        else
            std::memcpy(&word, executable_page + (start_pc() & PageMask) + ordinal * sizeof(word), sizeof(word));
        if constexpr (std::endian::native == std::endian::big) return std::byteswap(word);
        return word;
    }
};

inline uint64_t DecodedOp::GetStartPc(const State& state) const {
    return state.last_block->start_pc() + uint64_t{GuestIndex()} * 4;
}

static_assert(alignof(BasicBlock) >= alignof(DecodedOp));
static_assert(mem::ArmTaskSize == (uint64_t{1} << 39) && BlockMax < 64);
static_assert(sizeof(BasicBlockChainPrefix) == 8);
static_assert(offsetof(BasicBlockChainPrefix, jit_hot_count) == 6);
static_assert(sizeof(BasicBlockHeader) == 16);
static_assert(offsetof(BasicBlockHeader, chain) == 0 && offsetof(BasicBlockHeader, entry) == 8);
static_assert(offsetof(BasicBlock, header) == 0);
static_assert(sizeof(BasicBlock) == 32);

}  // namespace fiberish::aarch64::detail
