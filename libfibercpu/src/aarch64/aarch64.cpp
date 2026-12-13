#include "aarch64/aarch64.h"

#include <array>
#include <cassert>
#include <cstdlib>
#include <cstring>
#include <limits>
#include <utility>

#if FIBERCPU_AARCH64_UNMANAGED_CACHE
#include <memory_resource>
#include <optional>
#include <unordered_map>
#endif

#if FIBERCPU_BROWSER_SMP
#include "aarch64/browser_decode_cache.h"
#include "browser_smp.h"
#endif
#include "aarch64/compare_branch.h"
#include "aarch64/flag_liveness.h"
#include "aarch64/indirect_branch_cache.h"
#include "aarch64/lowering.h"

#if FIBERCPU_AARCH64_WASM_JIT
#include "jit/arm_direct_jit.h"
#endif

namespace fiberish::aarch64 {
const detail::BasicBlock detail::BasicBlock::Invalid{};

namespace detail {

void BasicBlock::Invalidate() {
    if (!IsValid()) return;
    header.chain.metadata &= ~BasicBlockChainPrefix::Valid;
    ++invalidation_revision;
#if FIBERCPU_AARCH64_WASM_JIT
    if (flags & (FastJitFlag | WasmBatchMemberFlag)) ArmWasmJitOnBlockInvalidate(*this);
#endif
}

void DisableIndirectBranchCache(State& state) {
    if (state.active_run) state.active_run->indirect_targets = nullptr;
}

namespace {

#if FIBERCPU_AARCH64_SMP
template <Kind kind>
A64_FORCE_INLINE bool TrySharedMemoryTransfer(State& state, const DecodedInstruction& op, uint64_t pc,
                                              const HotRegisters& registers A64_UTLB_REF_PARAMS) {
    const auto literal_address = kind == Kind::LoadLiteral ? pc + op.immediate : 0;
    return LoadStoreTransfer<kind, 0, -1, -1, -1, -1, true, true, false, TransferMode::SharedReplay>(
               state, op, literal_address, state.data_tlb A64_UTLB_ARGS, nullptr, &registers)
               .reason == Stop::Continue;
}

A64_FORCE_INLINE bool TrySharedMemoryTransfer(State& state, uint32_t word, uint64_t pc,
                                              const HotRegisters& registers A64_UTLB_REF_PARAMS) {
    const auto op = DecodeFields(word);
    switch (op.kind) {
        case Kind::LoadStoreImmediate:
            return TrySharedMemoryTransfer<Kind::LoadStoreImmediate>(state, op, pc, registers A64_UTLB_ARGS);
        case Kind::LoadStoreRegister:
            return TrySharedMemoryTransfer<Kind::LoadStoreRegister>(state, op, pc, registers A64_UTLB_ARGS);
        case Kind::LoadStorePair:
            return TrySharedMemoryTransfer<Kind::LoadStorePair>(state, op, pc, registers A64_UTLB_ARGS);
        case Kind::LoadLiteral:
            return TrySharedMemoryTransfer<Kind::LoadLiteral>(state, op, pc, registers A64_UTLB_ARGS);
        case Kind::Vector:
            return VectorStructure<true, true>(state, nullptr, op, registers, state.data_tlb A64_UTLB_ARGS).reason ==
                   Stop::Continue;
        case Kind::System:
            return DecodeSystemOp(word) == SystemOp::ZeroCacheLine &&
                   ProbeZeroCacheLine<true>(state, op.rd, registers, state.data_tlb A64_UTLB_ARGS);
        default:
            return false;
    }
}
#endif

FIBERCPU_COLD_NOINLINE
StepResult ExecuteMemorySlow(State& state, const Memory& memory, uint32_t word) {
    const auto op = DecodeFields(word);
    switch (op.kind) {
        case Kind::LoadStoreImmediate:
            return LoadStore<Kind::LoadStoreImmediate>(state, memory, op);
        case Kind::LoadStoreRegister:
            return LoadStore<Kind::LoadStoreRegister>(state, memory, op);
        case Kind::LoadStorePair:
            return LoadStore<Kind::LoadStorePair>(state, memory, op);
        case Kind::LoadLiteral:
            return LoadStore<Kind::LoadLiteral>(state, memory, op);
        case Kind::LoadStoreExclusive:
            return ExclusiveMemory(state, memory, op);
        case Kind::LoadStoreAtomic:
            return AtomicMemory(state, memory, op);
        case Kind::System:
            return ZeroCacheLineSlow(state, memory, op);
        case Kind::Vector: {
#if FIBERCPU_AARCH64_MICRO_TLB
            uint64_t utlb_tags = 0;
            uintptr_t utlb_addend = 0;
#endif
            return VectorStructure<false>(state, &memory, op, ScalarRegisters{state}, nullptr A64_UTLB_ARGS);
        }
        default:
            return Undefined(state.pc);
    }
}

}  // namespace

// Memory replay publishes all architectural state before any callback and
// reloads it afterward. Only a callback-free access resumes the span.
FIBERCPU_COLD_NOINLINE
FIBERCPU_AARCH64_HANDLER_ABI int64_t MemoryOpGeneric(A64_HANDLER_PARAMS) {
    const auto pc = current->GetStartPc(state);
    // A slow access can unmap the executable page before reporting a fault.
    const auto word = state.last_block->Word(current->GuestIndex());
#if FIBERCPU_AARCH64_SMP
    // A direct-access tag miss can still hit a shared translation. Retry it
    // here so the plain handler can tail-dispatch without building a frame.
    if (current->Has(RetainsPage) &&
        TrySharedMemoryTransfer(state, word, pc, HotRegisters{state A64_HANDLER_PIN_ARGS} A64_UTLB_ARGS)) {
        A64_DISPATCH_NEXT(current->NextOp());
    }
#endif
    CommitDispatchState(state, pc, flags_cache A64_HANDLER_PIN_ARGS);
    const auto& memory = state.active_run->memory;
#ifdef ENABLE_TLB_STATS
    if (auto* stats = memory.dispatch_stats) ++stats->memory_replays;
#endif
    auto step = CompleteStep(state, current, ExecuteMemorySlow(state, memory, word));
#if FIBERCPU_AARCH64_SMP
    // A fault callback can replace the executable backing while resolving
    // the data access. Retire the access and refetch its successor.
    if (step.reason == Stop::Continue && !state.last_block->IsValid() && !state.last_block->HasInlineWords())
        step.reason = Stop::Refetch;
#endif
    A64_UTLB_INVALIDATE();
    flags_cache = state.nzcv;
    ReloadDispatchPins(state A64_HANDLER_PIN_ARGS);
    if (step.reason != Stop::Continue) {
        return ReturnFromBlock(state, current, instr_limit, flags_cache A64_HANDLER_PIN_ARGS, step, word);
    }
    A64_DISPATCH_NEXT(current->NextOp());
}

FIBERCPU_COLD_NOINLINE
FIBERCPU_AARCH64_HANDLER_ABI int64_t ResolveBranchTargetSlow(A64_HANDLER_PARAMS) {
    (void)current;
    auto& frame = *state.active_run;
    const auto target_pc = frame.exit_target;
#if FIBERCPU_AARCH64_TAIL_DISPATCH
    const auto& memory = frame.memory;
    if (instr_limit + frame.budget_reserve >= 0
#if FIBERCPU_AARCH64_UNMANAGED_CACHE
        && memory.lookup_cached_block
#endif
    ) {
#ifdef ENABLE_TLB_STATS
        auto* stats = memory.dispatch_stats;
#endif
        const auto* target = (target_pc & 3) || target_pc >= mem::ArmTaskSize
                                 ? nullptr
                                 : memory.lookup_cached_block(memory.context, target_pc, nullptr);
        if (target && target->IsValid() && target->start_pc() == target_pc) {
            if (frame.ExitIsIndirect() && frame.indirect_targets) frame.indirect_targets->Insert(target_pc, target);
            *frame.ExitLink() = BlockLink(target);
            if (instr_limit >= 0 || instr_limit + frame.budget_reserve + 1 >= target->inst_count()) {
#ifdef ENABLE_TLB_STATS
                if (stats) {
                    ++stats->resolved_links;
                    stats->cross_page_links += ((state.last_block->start_pc() ^ target_pc) & ~PageMask) != 0;
                }
#endif
                frame.SetExitLink(nullptr);
                state.last_block = target;
#if FIBERCPU_AARCH64_JIT
                CountJitBlockEntry(state, *target, target->header.chain);
#endif
                ATTR_MUSTTAIL return target->header.entry(state, target->FirstOp(),
                                                          instr_limit - target->inst_count() A64_UTLB_ARGS,
                                                          flags_cache A64_HANDLER_PIN_ARGS);
            }
            // A known target that does not fit is a budget exit.
#ifdef ENABLE_TLB_STATS
            stats = nullptr;
#endif
        }
#ifdef ENABLE_TLB_STATS
        if (stats) ++stats->link_misses;
#endif
    }
#endif
    // The caller has charged only the retired prefix, including the branch.
    CommitDispatchState(state, target_pc, flags_cache A64_HANDLER_PIN_ARGS);
    frame.exit = {};
    return instr_limit;
}

FIBERCPU_AARCH64_HANDLER_ABI int64_t OpExitBlock(A64_HANDLER_PARAMS) {
    A64_RESOLVE_BRANCH_TARGET_INLINE(current->FallthroughLink(), state.last_block->end_pc(), false);
}

FIBERCPU_AARCH64_HANDLER_ABI int64_t OpExitSingleStep(A64_HANDLER_PARAMS) {
    (void)current;
    CommitDispatchState(state, state.last_block->end_pc(), flags_cache A64_HANDLER_PIN_ARGS);
    auto& frame = *state.active_run;
    frame.exit = {};
    return instr_limit;
}

}  // namespace detail

namespace {

using namespace detail;

#if FIBERCPU_AARCH64_TAIL_DISPATCH
FIBERCPU_COLD_NOINLINE
FIBERCPU_AARCH64_HANDLER_ABI int64_t ExitIntraBlockBranch(A64_HANDLER_PARAMS) {
    CommitDispatchState(state, state.last_block->start_pc() + uint64_t{current->IntraBlockTarget()} * 4,
                        flags_cache A64_HANDLER_PIN_ARGS);
    state.active_run->exit = {};
    return instr_limit + current->BranchSuffix();
}

template <unsigned condition, bool backward>
FIBERCPU_AARCH64_HANDLER_ABI int64_t IntraBlockCondition(A64_HANDLER_PARAMS) {
    if (ConditionHolds(flags_cache, condition)) {
        if constexpr (backward) {
            if (instr_limit < 0) [[unlikely]] {
                ATTR_MUSTTAIL return ExitIntraBlockBranch(A64_HANDLER_ARGS);
            }
            instr_limit -= current->IntraBlockBackwardCharge();
        } else {
            instr_limit += current->IntraBlockForwardDelta();
        }
        A64_DISPATCH_NEXT(current->Advance(current->IntraBlockUnits()));
    }
    A64_DISPATCH_NEXT(current->NextOp<false>());
}

template <bool backward, size_t... condition>
constexpr auto IntraBlockConditionVariants(std::index_sequence<condition...>) {
    return std::array<HandlerFunc, sizeof...(condition)>{&IntraBlockCondition<condition, backward>...};
}
#endif

using Resolver = decltype(Profile::resolve);

constexpr bool UsesRawWordOperands(Kind kind) {
    return kind == Kind::System || kind == Kind::ScalarFloat || kind == Kind::Vector;
}

struct DecodedOpBinding {
    DecodedInstruction op;
    HandlerFunc handler = nullptr;
    uint8_t ordinal = 0;
    uint8_t span = 1;
    uint8_t flags = 0;
    bool can_follow = false;
    bool nop = false;

    bool Has(SlotFlag flag) const { return (flags & flag) != 0; }
};

struct CacheEntry {
    DecodedOpBinding slot;
    Resolver resolver = nullptr;
#if FIBERCPU_AARCH64_SMP
    bool shared_memory = false;
#endif
};

// The cache key is the word read from executable memory, so writes, remaps,
// permission changes and different guest address spaces need no invalidation.
constexpr unsigned CacheBits = 12;
thread_local std::array<CacheEntry, 1 << CacheBits> DecodeCache;

bool IsInteger(Kind kind) { return kind > Kind::Undefined && kind <= Kind::Multiply; }

DecodedOpBinding BindDecodedOp(uint32_t word, const Profile& profile) {
    DecodedOpBinding slot;
    slot.op = DecodeFields(word);
    const auto kind = slot.op.kind;
    const bool data_transfer = kind >= Kind::LoadStoreImmediate && kind <= Kind::LoadLiteral;
    [[maybe_unused]] const bool shared_transfer =
#if FIBERCPU_AARCH64_SMP
        profile.shared_memory && data_transfer;
#else
        false;
#endif
#if FIBERCPU_AARCH64_SMP
    const bool allow_baked = !shared_transfer || profile.baked_shared_memory;
#else
    constexpr bool allow_baked = true;
#endif
    const auto custom = allow_baked && profile.resolve ? profile.resolve(slot.op, false) : nullptr;
    slot.nop = !custom && word == NopWord;
    HandlerBinding binding{};
    if (custom) {
        binding.handler = custom;
#if FIBERCPU_AARCH64_SMP
    } else if (shared_transfer) {
        binding = SelectPinHandler(LowerMemory<TransferMode::SharedFast>(slot.op), slot.op);
#endif
    } else {
        binding = SelectPinHandler(Lower(slot.op), slot.op);
    }
    slot.handler = binding.handler;
    assert(slot.handler && "Instructions must provide a threaded handler");

    const bool branch = kind >= Kind::BranchImmediate && kind <= Kind::TestBranch;
    const bool arithmetic = kind == Kind::ScalarFloat || (kind == Kind::Vector && (word & 0xbe000000) != 0x0c000000);
    const bool contiguous_vector =
#if FIBERCPU_AARCH64_WASM_JIT
        kind == Kind::Vector && ContiguousVectorRegisterCount(word);
#else
        false;
#endif
    slot.can_follow = !branch && (IsInteger(kind) || data_transfer || arithmetic || contiguous_vector || slot.nop ||
                                  binding.can_follow);
#if FIBERCPU_BROWSER_SMP
    // Keep the exclusive pair and its retry branch in one translatable block.
    if (profile.shared_memory && kind == Kind::LoadStoreExclusive && slot.op.mode == ExclusivePair &&
        slot.op.width == 64)
        slot.can_follow = true;
#endif
    if (slot.can_follow || branch) slot.flags |= RetainsPage;
    if (branch) slot.flags |= HasBranchLink;
    if (HasExtraOperandSlot(slot.op)) slot.flags |= HasDataSlot;
    return slot;
}

const DecodedOpBinding& DecodeOpBinding(uint32_t word, const Profile& profile) {
    const auto index = (word * 0x9e3779b1u) >> (32 - CacheBits);
    auto& entry = DecodeCache[index];
    const bool same_mode =
#if FIBERCPU_AARCH64_SMP
        entry.shared_memory == profile.shared_memory;
#else
        true;
#endif
    if (!same_mode || !entry.slot.handler || entry.slot.op.word != word || entry.resolver != profile.resolve) {
        entry.slot = BindDecodedOp(word, profile);
        entry.resolver = profile.resolve;
#if FIBERCPU_AARCH64_SMP
        entry.shared_memory = profile.shared_memory;
#endif
    }
    return entry.slot;
}

#if FIBERCPU_AARCH64_UNMANAGED_CACHE
struct LocalBlockCache {
    std::pmr::monotonic_buffer_resource pool;
    std::unordered_map<uint64_t, BasicBlock*> by_pc;
};
#endif

struct RunScope {
    static inline thread_local bool active = false;
    State& state;
    detail::RunFrame* saved;
    const BasicBlock* saved_block;
    const mem::SoftTlb* saved_data_tlb;
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
    const uintptr_t* saved_flat_tlb;
#endif
    const bool outer = !std::exchange(active, true);

    RunScope(State& state, detail::RunFrame& frame)
        : state(state),
          saved(std::exchange(state.active_run, &frame)),
          saved_block(std::exchange(state.last_block, nullptr)) {
        static const mem::SoftTlb empty_tlb;
        saved_data_tlb = std::exchange(state.data_tlb, frame.memory.data_tlb ? frame.memory.data_tlb : &empty_tlb);
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
        saved_flat_tlb =
            std::exchange(state.arm_flat_tlb, state.data_tlb->arm_flat ? state.data_tlb->arm_flat->addends : nullptr);
#endif
    }

    ~RunScope() {
        state.active_run = saved;
        state.last_block = saved_block;
        state.data_tlb = saved_data_tlb;
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
        state.arm_flat_tlb = saved_flat_tlb;
#endif
        if (outer) active = false;
    }
};

std::byte* WriteDecodedSlot(std::byte* bytes, const DecodedOpBinding& binding, uint64_t block_pc,
                            unsigned block_inst_count) {
    const auto& op = binding.op;
    const auto operands = UsesRawWordOperands(op.kind) ? uint64_t{op.word} : PackOpOperands(op);
    const DecodedOp slot{
        .handler = binding.handler,
        .payload = DecodedOp::Pack(operands, binding.ordinal, binding.flags, binding.span,
                                   IsConditionalBranch(op.kind) ? block_inst_count - binding.ordinal - 1 : 0),
    };
    if (slot.Has(HasDataSlot)) {
        const auto primary = HasBranchTarget(op.kind)          ? op.target_pc
                             : op.kind == Kind::BranchRegister ? block_pc + uint64_t{slot.GuestIndex()} * 4
                                                               : op.immediate;
        const auto secondary = slot.Has(HasBranchLink) ? BlockLink(&BasicBlock::Invalid) : 0;
        new (bytes) DecodedOpWithDataSlot{slot, primary, secondary};
        return bytes + sizeof(DecodedOpWithDataSlot);
    }
    new (bytes) DecodedOp(slot);
    return bytes + sizeof(DecodedOp);
}

#if FIBERCPU_AARCH64_TAIL_DISPATCH
bool IsFusedCondition(const DecodedOpBinding* decoded, unsigned index) {
    const auto& branch = decoded[index];
    unsigned head = index;
    // A baked fusion can start at any preceding contiguous, followable slot.
    while (head && decoded[head - 1].can_follow && decoded[head - 1].ordinal + 1 == decoded[head].ordinal) {
        --head;
        if (head + decoded[head].span > index) return true;
    }
    if (head == index) return false;
    const auto& previous = decoded[index - 1];
    // LowerCompareBranch leaves its head at span one.
    return previous.handler == LowerCompareBranch(previous.op, branch.op);
}

uint32_t SelectIntraBlockConditions(uint32_t bcond_mask, DecodedOpBinding* decoded, unsigned slot_count, uint64_t pc,
                                    unsigned count) {
    constexpr auto conditions = std::make_index_sequence<ConditionalBranchCount>{};
    constexpr auto forward = IntraBlockConditionVariants<false>(conditions);
    constexpr auto backward = IntraBlockConditionVariants<true>(conditions);
    uint32_t selected = 0;
    while (bcond_mask) {
        const unsigned i = std::countr_zero(bcond_mask);
        bcond_mask &= bcond_mask - 1;
        auto& branch = decoded[i];
        if (branch.op.target_pc < pc || branch.op.target_pc >= pc + count * 4) continue;
        const unsigned target = unsigned((branch.op.target_pc - pc) / 4);
        // The slot index can be smaller than its ordinal when NOPs are folded.
        unsigned target_slot = std::min(target, slot_count - 1);
        while (decoded[target_slot].ordinal > target) --target_slot;
        if (decoded[target_slot].ordinal != target || IsFusedCondition(decoded, i)) continue;
        branch.handler = (target > branch.ordinal ? forward : backward)[branch.op.shift];
        branch.flags &= ~(HasDataSlot | HasBranchLink);
        selected |= uint32_t{1} << i;
    }
    return selected;
}

std::byte* WriteIntraBlockSlots(std::byte* bytes, const DecodedOpBinding* decoded, unsigned slot_count, uint64_t pc,
                                unsigned count, uint32_t selected) {
    std::array<int, BlockMax> unit_offsets;
    int units = 0;
    for (unsigned i = 0; i < slot_count; ++i) {
        unit_offsets[decoded[i].ordinal] = units;
        units += 1 + decoded[i].Has(HasDataSlot);
    }
    for (unsigned i = 0; i < slot_count; ++i) {
        const auto& slot = decoded[i];
        if (!(selected & (uint32_t{1} << i))) {
            bytes = WriteDecodedSlot(bytes, slot, pc, count);
            continue;
        }
        const unsigned target = unsigned((slot.op.target_pc - pc) / 4);
        const unsigned budget = target > slot.ordinal ? target - slot.ordinal - 1 : slot.ordinal - target;
        const auto operands =
            DecodedOp::PackIntraBlockOperands(unit_offsets[target] - unit_offsets[slot.ordinal], budget, target);
        new (bytes) DecodedOp{
            .handler = slot.handler,
            .payload = DecodedOp::Pack(operands, slot.ordinal, slot.flags, slot.span, count - slot.ordinal - 1)};
        bytes += sizeof(DecodedOp);
    }
    return bytes;
}
#endif

// Give each dispatcher its own decoder instantiation so the ordinary entry
// keeps the original single-caller inlining opportunity.
template <bool Cooperative>
const BasicBlock* DecodeBlock(uint64_t pc, const uint8_t* executable, const Profile& profile, const Memory& memory
#if FIBERCPU_AARCH64_UNMANAGED_CACHE
                              ,
                              LocalBlockCache* local
#endif
) {
    const auto* code = executable + (pc & PageMask);
#if FIBERCPU_AARCH64_UNMANAGED_CACHE
    const bool managed = memory.lookup_cached_block != nullptr;
    const bool has_inline_words = !managed;
    auto* cached = managed ? memory.lookup_cached_block(memory.context, pc, executable) : nullptr;
    if (!managed) {
        const auto it = local->by_pc.find(pc);
        if (it != local->by_pc.end()) cached = it->second;
    }
#else
    constexpr bool has_inline_words = false;
    const auto* cached = memory.lookup_cached_block(memory.context, pc, executable);
#endif
    const bool valid = cached && cached->IsValid() && cached->start_pc() == pc && cached->executable_page == executable;
    if (valid
#if FIBERCPU_AARCH64_UNMANAGED_CACHE
        && (managed || MatchesWords(*cached, code))
#endif
    ) {
#ifdef ENABLE_TLB_STATS
        if (auto* stats = memory.dispatch_stats) ++stats->block_lookup_hits;
#endif
#if FIBERCPU_AARCH64_HOT_PROFILE
        if (memory.hot_profile) ++memory.hot_profile->decode_hits;
#endif
        return cached;
    }
#if FIBERCPU_AARCH64_UNMANAGED_CACHE
    if (valid) cached->Invalidate();
#endif

#ifdef ENABLE_TLB_STATS
    if (auto* stats = memory.dispatch_stats) ++stats->block_lookup_misses;
#endif
#if FIBERCPU_AARCH64_HOT_PROFILE
    if (memory.hot_profile) ++memory.hot_profile->decode_misses;
    DecodeTimingSample time_decode(memory.hot_profile);
#endif
#if FIBERCPU_BROWSER_SMP && FIBERCPU_AARCH64_JIT
    auto* templates = browser_lane && profile.shared_memory && !profile.baked_shared_memory && !profile.record &&
                              !has_inline_words && memory.track_jit_entries && !memory.retain_region_context
                          ? browser_lane->templates
                          : nullptr;
    if (templates) {
        ++browser_lane->template_lookups;
        BrowserDecodeCache::Snapshot snapshot;
        if (templates->Load(pc, code, profile, snapshot)) {
            auto* storage = memory.allocate_block(memory.context, sizeof(BasicBlock) + snapshot.size, pc);
            if (!storage) return nullptr;
            auto* block = new (storage) BasicBlock;
            block->header.chain = BasicBlockChainPrefix::Pack(pc, snapshot.count, false);
            block->executable_page = executable;
            block->sentinel_slot_index = snapshot.units;
            block->flags = snapshot.flags;
            std::memcpy(block + 1, snapshot.ops, snapshot.size);
            block->header.entry = block->FirstOp()->handler;
            if (snapshot.producer == browser_lane->index)
                ++browser_lane->template_local;
            else
                ++browser_lane->template_peer;
            memory.cache_block(memory.context, block);
            return block;
        }
    }
#endif
    const unsigned limit = std::min(BlockMax, (PageBytes - unsigned(pc & PageMask)) / 4);
    std::array<DecodedOpBinding, BlockMax> decoded;
    std::array<uint32_t, BlockMax> words;
    unsigned count = 0;
    unsigned slot_count = 0;
    constexpr unsigned fallthrough_limit = 3;
    unsigned continued_branches = 0;
#if FIBERCPU_AARCH64_JIT
    const bool retain_region_context = memory.retain_region_context;
#else
    constexpr bool retain_region_context = false;
#endif
#if FIBERCPU_AARCH64_TAIL_DISPATCH
    const bool allow_compact =
#if FIBERCPU_AARCH64_JIT
        !retain_region_context && !memory.track_jit_entries;
#else
        true;
#endif
    uint32_t bcond_mask = 0;
#endif
    while (count < limit) {
        uint32_t raw_word;
        std::memcpy(&raw_word, code + count * 4, sizeof(raw_word));
#if FIBERCPU_BROWSER_SMP && FIBERCPU_AARCH64_JIT
        if (templates || has_inline_words) words[count] = raw_word;
#else
        if (has_inline_words) words[count] = raw_word;
#endif
        auto word = raw_word;
        if constexpr (std::endian::native == std::endian::big) word = std::byteswap(word);
        const auto& binding = DecodeOpBinding(word, profile);
        const auto ordinal = count++;
        if (binding.nop && slot_count) continue;

        auto& slot = decoded[slot_count++];
        slot = binding;
        slot.ordinal = ordinal;
        BindBlockOperands(slot.op, pc + ordinal * 4);
        if (!slot.can_follow) {
#if FIBERCPU_AARCH64_TAIL_DISPATCH
            if (allow_compact && slot.op.kind == Kind::BranchCondition && slot.op.shift < ConditionalBranchCount)
                bcond_mask |= uint32_t{1} << (slot_count - 1);
#endif
            if (!IsConditionalBranch(slot.op.kind) || continued_branches == fallthrough_limit) break;
            ++continued_branches;
        }
    }

    uint32_t dead = 0;
#if !defined(FIBERCPU_AARCH64_DFE) || FIBERCPU_AARCH64_DFE
    bool analyze_flags = true;
#if FIBERCPU_AARCH64_JIT
    if (memory.track_jit_entries && !retain_region_context && !profile.resolve && !profile.resolve_pair &&
        !profile.resolve_partial_pair && !profile.resolve_sequence) {
        static const bool quick_decode = [] {
            if (const auto* value = std::getenv("FIBERCPU_ARM_FAST_QUICK_DECODE")) return std::strcmp(value, "1") == 0;
#if FIBERCPU_AARCH64_JIT_X64 || FIBERCPU_AARCH64_WASM_JIT
            return false;
#else
            return true;
#endif
        }();
        analyze_flags = !quick_decode;
    }
#endif
    if (analyze_flags) {
        uint32_t live = FlagMask;
        for (unsigned i = slot_count; i-- > 0;) {
            const auto& slot = decoded[i];
            if (!slot.nop && OmitNZCV(slot.op, live)) dead |= uint32_t{1} << i;
        }
    }
#endif
    std::array<uint32_t, BlockMax> instructions;
    if (profile.resolve_pair || profile.resolve_sequence) {
        for (unsigned i = 0; i < slot_count; ++i) instructions[i] = CanonicalizeBakedWord(decoded[i].op);
    }
    unsigned following = 0;
    unsigned units = 0;
    for (unsigned i = slot_count; i-- > 0;) {
        auto& slot = decoded[i];
        const bool shared_transfer =
#if FIBERCPU_AARCH64_SMP
            profile.shared_memory && !profile.baked_shared_memory && slot.op.kind >= Kind::LoadStoreImmediate &&
            slot.op.kind <= Kind::LoadLiteral;
#else
            false;
#endif
        // Only the shared-safe table can fuse with a shared data transfer.
        if (shared_transfer) following = 0;
        if (i + 1 < slot_count && decoded[i + 1].ordinal != slot.ordinal + 1) following = 0;
        const uint32_t dead_from_here = dead >> i;
        if (slot.can_follow && following > 1 && profile.resolve_sequence) {
            unsigned length = 0;
            if (const auto fusion =
                    profile.resolve_sequence(instructions.data() + i, following + 1, &length, dead_from_here);
                fusion && length >= 3 && length <= following + 1) {
                slot.handler = fusion;
                slot.span = uint8_t(length);
            }
        }
        if (slot.span == 1 && slot.can_follow && following > 0) {
            const bool integer = IsInteger(slot.op.kind);
            auto fusion = integer && profile.resolve_pair
                              ? profile.resolve_pair(instructions[i], instructions[i + 1], dead_from_here)
                              : nullptr;
            const bool transfer = slot.op.kind >= Kind::LoadStoreImmediate && slot.op.kind <= Kind::LoadLiteral;
            if (!fusion && profile.resolve_partial_pair && (integer || transfer))
                fusion = profile.resolve_partial_pair(slot.op, decoded[i + 1].op, dead_from_here);
            if (fusion) {
                slot.handler = fusion;
                slot.span = 2;
            }
        }
        if (slot.span == 1) {
            if (dead_from_here & 1) {
                auto handler = profile.resolve ? profile.resolve(slot.op, true) : nullptr;
                if (!handler) handler = SelectPinHandler(LowerDeadNZCV(slot.op), slot.op).handler;
                if (handler) slot.handler = handler;
            } else if (following == 1 && i + 1 < slot_count && slot.can_follow) {
                if (const auto pair = LowerCompareBranch(slot.op, decoded[i + 1].op)) slot.handler = pair;
            }
        }
        following = shared_transfer ? 0 : slot.can_follow ? following + 1 : 1;
        units += 1 + slot.Has(HasDataSlot);
    }

    const bool has_sentinel = decoded[slot_count - 1].op.kind != Kind::BranchImmediate;
    const auto store = [&]<bool compact>(uint32_t selected = 0) -> const BasicBlock* {
        const unsigned stored_units = units - (compact ? std::popcount(selected) : 0);
        const auto size =
            BasicBlock::CalculateSize(stored_units, has_sentinel, retain_region_context, has_inline_words ? count : 0);
#if FIBERCPU_AARCH64_UNMANAGED_CACHE
        auto* storage = memory.allocate_block ? memory.allocate_block(memory.context, size, pc)
                                              : local->pool.allocate(size, alignof(BasicBlock));
#else
        auto* storage = memory.allocate_block(memory.context, size, pc);
#endif
        if (!storage) return nullptr;
        auto& block = *new (storage) BasicBlock;
        block.header.chain = BasicBlockChainPrefix::Pack(pc, count, retain_region_context);
        block.sentinel_slot_index = uint8_t(stored_units);
        block.flags =
            (has_sentinel ? BasicBlock::HasSentinelFlag : 0) | (has_inline_words ? BasicBlock::HasInlineWordsFlag : 0);
        block.executable_page = executable;

        auto* bytes = reinterpret_cast<std::byte*>(&block + 1);
#if FIBERCPU_AARCH64_TAIL_DISPATCH
        if constexpr (compact) {
            bytes = WriteIntraBlockSlots(bytes, decoded.data(), slot_count, pc, count, selected);
        } else
#endif
        {
            for (unsigned i = 0; i < slot_count; ++i) bytes = WriteDecodedSlot(bytes, decoded[i], pc, count);
        }
        if (has_sentinel)
            new (bytes) DecodedOp{.handler = GetExitHandlerFallthrough(), .payload = BlockLink(&BasicBlock::Invalid)};
        if (retain_region_context) block.SetRegionContext(nullptr);
        if (has_inline_words) std::memcpy(const_cast<uint32_t*>(block.Words()), words.data(), count * sizeof(uint32_t));
        block.header.entry = block.FirstOp()->handler;
#if FIBERCPU_BROWSER_SMP && FIBERCPU_AARCH64_JIT
        if (templates) templates->Store(block, size, words.data(), profile, browser_lane->index);
#endif
#if FIBERCPU_AARCH64_UNMANAGED_CACHE
        if (memory.cache_block)
            memory.cache_block(memory.context, &block);
        else
            local->by_pc[pc] = &block;
#else
        memory.cache_block(memory.context, &block);
#endif
        return &block;
    };

#if FIBERCPU_AARCH64_TAIL_DISPATCH
    // The emitter uses the wide branch layout and observes entries via links.
    if (bcond_mask) {
        if (const auto selected = SelectIntraBlockConditions(bcond_mask, decoded.data(), slot_count, pc, count))
            return store.template operator()<true>(selected);
    }
#endif
    return store.template operator()<false>();
}

struct SingleStepResult {
    StepResult step{};
    unsigned retired = 0;
};

// Build a stack-allocated 1-instruction BasicBlock with zero pool allocation
// and execute it through the unified threaded handler ABI.
SingleStepResult ExecuteSingleInstructionOnStack(State& state, RunFrame& frame, uint64_t pc, uint32_t word,
                                                 const DecodedOpBinding& cached_binding) {
    auto binding = cached_binding;
    binding.ordinal = 0;
    binding.span = 1;
    BindBlockOperands(binding.op, pc);

    const unsigned units = 1u + binding.Has(HasDataSlot);
    alignas(BasicBlock) std::byte storage[BasicBlock::CalculateSize(2, true, false, 1)];
    auto& block = *new (storage) BasicBlock;
    // Leave Valid clear so nothing can ever link to a stack-allocated block.
    block.header.chain = BasicBlockChainPrefix::Pack(pc, 1, false, false);
    block.sentinel_slot_index = uint8_t(units);
    block.flags = BasicBlock::HasSentinelFlag | BasicBlock::HasInlineWordsFlag;

    auto* bytes = WriteDecodedSlot(reinterpret_cast<std::byte*>(&block + 1), binding, pc, 1);
    new (bytes) DecodedOp{.handler = &OpExitSingleStep, .payload = BlockLink(&BasicBlock::Invalid)};
    auto raw_word = word;
    if constexpr (std::endian::native == std::endian::big) raw_word = std::byteswap(raw_word);
    std::memcpy(const_cast<uint32_t*>(block.Words()), &raw_word, sizeof(raw_word));

    const auto* saved_block = std::exchange(state.last_block, &block);
    frame.SetExitLink(nullptr);
    frame.exit = {};
    // Keep both instr_limit < 0 and instr_limit + budget_reserve < 0 so neither
    // TryChainBlock nor ResolveBranchTargetSlow can chain out of this stack block.
    const int64_t initial_limit = -frame.budget_reserve - 1;
    const int64_t remaining =
        binding.handler(state, block.FirstOp(), initial_limit A64_UTLB_INIT, state.nzcv A64_HANDLER_PIN_INIT);
    state.last_block = saved_block;
    frame.SetExitLink(nullptr);
    const unsigned retired = unsigned((initial_limit + 1) - remaining);
    return {frame.exit, retired};
}

}  // namespace

DecodedInstruction Decode(uint32_t instruction) { return detail::DecodeFields(instruction); }

template <bool Cooperative = false>
static RunResult RunDispatch(State& state, const Memory& memory, uint64_t budget, const Profile& profile,
                             BudgetMode budget_mode
#if FIBERCPU_AARCH64_SMP
                             ,
                             [[maybe_unused]] const CooperativePoll* poll = nullptr
#endif
) {
    constexpr int64_t MaxBatch = std::numeric_limits<int64_t>::max() - BlockMax;
    // Reserve room for the signed dispatch arithmetic and the returned
    // lifetime instruction count. Single steps always use exact accounting.
    const bool exact = budget_mode == BudgetMode::Exact || budget == 1 || budget > MaxBatch;
    detail::RunFrame frame{memory, exact ? BlockMax - 1 : 0};
    const RunScope scope(state, frame);
    uint64_t executed = 0;
    uint64_t dispatch_budget = budget;
#if FIBERCPU_AARCH64_SMP
    if constexpr (Cooperative) dispatch_budget = std::min(budget, poll->interval);
#endif
    uint64_t mapped_page = 0;
    const BasicBlock* previous = nullptr;
    BlockLinkWord* previous_link = nullptr;
#if FIBERCPU_AARCH64_UNMANAGED_CACHE
    std::optional<LocalBlockCache> local;
    if (!memory.lookup_cached_block && memory.executable_page) local.emplace();
#endif
#if FIBERCPU_AARCH64_JIT
    const auto observe_hot_block = [&] {
        if (const auto* hot = std::exchange(frame.jit_hot_block, nullptr))
            memory.observe_hot_block(memory.context, *const_cast<BasicBlock*>(hot));
    };
    // A short fence can defer an observation across iterations. A fault,
    // pressure or pause may leave the frame before observing that block.
    struct RetryUnobservedBlock {
        const RunFrame* frame;
        ~RetryUnobservedBlock() {
            if (frame && frame->jit_hot_block && frame->jit_hot_block->IsValid())
                frame->jit_hot_block->header.chain.jit_hot_count = 1;
        }
    } retry_unobserved{Cooperative ? &frame : nullptr};
#endif
    while (executed < budget) {
        const auto pc = state.pc;
        if (pc & 3) return {Stop::Alignment, executed, pc, 0, 0, Access::Execute};
        if (pc >= mem::ArmTaskSize) return {Stop::Fault, executed, pc, 0, 0, Access::Execute};

        const BasicBlock* block = nullptr;
        unsigned count = 1;
        bool full_block = false;
        if (scope.outer && memory.executable_page && !profile.record) {
#if !FIBERCPU_AARCH64_UNMANAGED_CACHE
            assert(memory.lookup_cached_block && memory.allocate_block && memory.cache_block);
#endif
            const auto page = pc & ~PageMask;
            if (!frame.executable || page != mapped_page) {
                frame.executable = memory.executable_page(memory.context, page);
                mapped_page = page;
            }
            if (frame.executable) {
#if FIBERCPU_AARCH64_UNMANAGED_CACHE
                block = DecodeBlock<Cooperative>(pc, frame.executable, profile, memory, local ? &*local : nullptr);
#else
                block = DecodeBlock<Cooperative>(pc, frame.executable, profile, memory);
#endif
                if (!block) return {Stop::CachePressure, executed, pc, 0, 0, Access::Execute};
                if (previous && previous->IsValid()
#if FIBERCPU_AARCH64_UNMANAGED_CACHE
                    && memory.lookup_cached_block
#endif
                )
                    *previous_link = BlockLink(block);
                count = block->inst_count();
                if (exact) count = unsigned(std::min<uint64_t>(count, budget - executed));
                full_block = count == block->inst_count();
            }
        }
        previous = nullptr;

        if (full_block) {
            state.last_block = block;
#if FIBERCPU_AARCH64_HOT_PROFILE
            ProfileEntry(state, *block, memory.hot_profile);
#endif
            frame.SetExitLink(nullptr);
            const auto* slots = block->FirstOp();
#if FIBERCPU_AARCH64_JIT
            CountJitBlockEntry(state, *block, block->header.chain);
#endif
            const auto batch = int64_t(std::min<uint64_t>(dispatch_budget - executed, MaxBatch));
            const auto available = batch - frame.budget_reserve - 1;
            const auto remaining =
                block->header.entry(state, slots, available - count A64_UTLB_INIT, state.nzcv A64_HANDLER_PIN_INIT);
            executed += uint64_t(available - remaining);
            const auto step = frame.exit;
            if (auto* link = frame.ExitLink()) {
                const auto* source = state.last_block;
                if (source->IsValid()) {
                    previous = source;
                    previous_link = link;
                    frame.executable = source->executable_page;
                    mapped_page = source->start_pc() & ~PageMask;
                }
            }
#if FIBERCPU_AARCH64_JIT
            if constexpr (Cooperative) {
                // Keep the pending observation in the frame at an artificial
                // budget exit. Real dispatcher exits keep their normal work.
                if (executed < dispatch_budget || (step.reason != Stop::Continue && step.reason != Stop::Branch))
                    observe_hot_block();
            } else {
                observe_hot_block();
            }
#endif
            switch (step.reason) {
                case Stop::Continue:
                    break;
                case Stop::Refetch:
                    frame.executable = nullptr;
                    state.pc += 4;
                    break;
                case Stop::Branch:
                    state.pc = step.address;
                    break;
                case Stop::Syscall:
                    state.pc += 4;
                    [[fallthrough]];
                default:
                    return {step.reason, executed, step.address, frame.exit_word, step.immediate, step.access};
            }
        } else if (block) {
            for (unsigned i = 0; i < count; ++i) {
                const auto step_pc = block->start_pc() + uint64_t{i} * 4;
                const auto word = block->Word(i);
                const auto& binding = DecodeOpBinding(word, profile);
                const auto res = ExecuteSingleInstructionOnStack(state, frame, step_pc, word, binding);
                executed += res.retired;
                if (res.step.reason == Stop::Continue) {
                    if (state.pc != step_pc + 4) break;
                    continue;
                }
                if (res.step.reason == Stop::Refetch) {
                    frame.executable = nullptr;
                    state.pc += 4;
                    break;
                }
                if (res.step.reason == Stop::Syscall) state.pc += 4;
                return {res.step.reason, executed, res.step.address, word, res.step.immediate, res.step.access};
            }
        } else {
            uint32_t word;
            if (!detail::ReadMemory(memory, pc, &word, sizeof(word), Access::Execute))
                return {Stop::Fault, executed, pc, 0, 0, Access::Execute};
            if constexpr (std::endian::native == std::endian::big) word = std::byteswap(word);
            DecodedOpBinding local_slot;
            // A memory callback may reenter Run. Preserve the enclosing
            // call's decode cache entries while it is suspended.
            const auto& binding =
                scope.outer ? DecodeOpBinding(word, profile) : (local_slot = BindDecodedOp(word, profile));
            const auto res = ExecuteSingleInstructionOnStack(state, frame, pc, word, binding);
            executed += res.retired;
            if (profile.record && res.retired)
                profile.record(profile.context, pc, word, binding.can_follow && res.step.reason == Stop::Continue);
            switch (res.step.reason) {
                case Stop::Continue:
                    break;
                case Stop::Refetch:
                    frame.executable = nullptr;
                    state.pc += 4;
                    break;
                case Stop::Syscall:
                    state.pc += 4;
                    [[fallthrough]];
                default:
                    return {res.step.reason, executed, res.step.address, word, res.step.immediate, res.step.access};
            }
        }
#if FIBERCPU_AARCH64_SMP
        if constexpr (Cooperative) {
            if (executed >= dispatch_budget) {
                const auto action = poll->check(poll->context);
                if (action != Stop::Continue) return {action, executed, state.pc, 0, 0, Access::Execute};
                dispatch_budget += std::min(poll->interval, budget - dispatch_budget);
            }
        }
#endif
    }
#if FIBERCPU_AARCH64_JIT
    if constexpr (Cooperative) observe_hot_block();
#endif
    return {Stop::Budget, executed, state.pc, 0, 0, Access::Execute};
}

RunResult Run(State& state, const Memory& memory, uint64_t budget, const Profile& profile, BudgetMode budget_mode) {
    return RunDispatch(state, memory, budget, profile, budget_mode);
}

#if FIBERCPU_AARCH64_SMP
RunResult RunCooperative(State& state, const Memory& memory, uint64_t budget, const Profile& profile,
                         const CooperativePoll& poll) {
    assert(poll.interval >= BlockMax);
    return RunDispatch<true>(state, memory, budget, profile, BudgetMode::Block, &poll);
}
#endif

}  // namespace fiberish::aarch64
