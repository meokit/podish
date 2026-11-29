#pragma once
#include <cstddef>
#include <limits>
#include "decoder.h"
#include "exec_utils.h"
#include "logger.h"
#include "operand_policy.h"
#include "specialization.h"
#include "state.h"

namespace fiberish {

#ifdef FIBERCPU_LLVM_BLOCK_TEMPLATE
extern "C" void FiberLLVMRegionEdge(EmuState* state, DecodedOp* op, int64_t budget, mem::MicroTlbAbiWord tags,
                                    mem::MicroTlbAbiWord addend, uint32_t eip,
                                    uint64_t flags FIBERCPU_PIN_PARAMS) noexcept;
extern "C" void FiberLLVMRegionExit(EmuState* state) noexcept;
extern "C" [[gnu::const]] BasicBlock* FiberLLVMChainTarget(BasicBlock* block);
#ifdef FIBERCPU_LLVM_SHARED_REGION_EXITS
extern "C" [[gnu::const]] bool FiberLLVMShareRegionExits();
#define FIBERCPU_REGION_EXIT_DECL(Name)                                                                              \
    extern "C" ATTR_PRESERVE_NONE int64_t Name(EmuState* state, DecodedOp* op, int64_t instr_limit,                  \
                                               mem::MicroTlbAbiWord tags, mem::MicroTlbAbiWord addend, uint32_t eip, \
                                               uint64_t flags_cache FIBERCPU_PIN_PARAMS)
FIBERCPU_REGION_EXIT_DECL(FiberLLVMRegionChainSingle);
FIBERCPU_REGION_EXIT_DECL(FiberLLVMRegionChainDouble);
FIBERCPU_REGION_EXIT_DECL(FiberLLVMRegionChainIndirectSingle);
FIBERCPU_REGION_EXIT_DECL(FiberLLVMRegionChainIndirectDouble);
FIBERCPU_REGION_EXIT_DECL(FiberLLVMRegionReturn);
#undef FIBERCPU_REGION_EXIT_DECL
#endif
#endif

FORCE_INLINE void RestoreLLVMBlockOnExit(EmuState* state) {
#ifdef FIBERCPU_LLVM_BLOCK_TEMPLATE
    FiberLLVMRegionExit(state);
#else
    (void)state;
#endif
}

// External reference to handlers
extern void* g_HandlerBase;
extern HandlerFunc g_Handlers[1024];

#ifdef FIBERCPU_ENABLE_HANDLER_PROFILE
FORCE_INLINE void RecordBlockHandlersUntil(EmuState* state, const DecodedOp* stop_op) {
    if (!state->current_block_head) return;
    for (const DecodedOp* current = state->current_block_head; current != stop_op;
         current = state->last_block->NextOp(current)) {
        state->handler_exec_counts[reinterpret_cast<uintptr_t>(current->handler)]++;
    }
}

FORCE_INLINE void RecordBlockHandlersThrough(EmuState* state, const DecodedOp* stop_op) {
    if (!state->current_block_head) return;
    for (const DecodedOp* current = state->current_block_head;; current = state->last_block->NextOp(current)) {
        state->handler_exec_counts[reinterpret_cast<uintptr_t>(current->handler)]++;
        if (current == stop_op) break;
    }
}
#else
FORCE_INLINE void RecordBlockHandlersUntil(EmuState*, const DecodedOp*) {}
FORCE_INLINE void RecordBlockHandlersThrough(EmuState*, const DecodedOp*) {}
#endif

extern ATTR_PRESERVE_NONE int64_t MemoryOpRestart(EmuState* RESTRICT state, DecodedOp* RESTRICT op, int64_t instr_limit,
                                                  mem::MicroTlbAbiWord utlb_tags, mem::MicroTlbAbiWord utlb_addend,
                                                  uint32_t branch, uint64_t flags_cache FIBERCPU_PIN_PARAMS);
extern ATTR_PRESERVE_NONE int64_t MemoryOpRetry(EmuState* RESTRICT state, DecodedOp* RESTRICT op, int64_t instr_limit,
                                                mem::MicroTlbAbiWord utlb_tags, mem::MicroTlbAbiWord utlb_addend,
                                                uint32_t branch, uint64_t flags_cache FIBERCPU_PIN_PARAMS);
extern ATTR_PRESERVE_NONE int64_t ResolveBranchTargetSlowLink(EmuState* RESTRICT state, DecodedOp* RESTRICT op,
                                                              int64_t instr_limit, mem::MicroTlbAbiWord utlb_tags,
                                                              mem::MicroTlbAbiWord utlb_addend, uint32_t branch,
                                                              uint64_t flags_cache FIBERCPU_PIN_PARAMS);
extern ATTR_PRESERVE_NONE int64_t ResolveBranchTargetSlowDoubleSlot(EmuState* RESTRICT state, DecodedOp* RESTRICT op,
                                                                    int64_t instr_limit, mem::MicroTlbAbiWord utlb_tags,
                                                                    mem::MicroTlbAbiWord utlb_addend, uint32_t branch,
                                                                    uint64_t flags_cache FIBERCPU_PIN_PARAMS);
extern ATTR_PRESERVE_NONE int64_t ResolveIndirectBranchTarget(EmuState* RESTRICT state, DecodedOp* RESTRICT op,
                                                              int64_t instr_limit, mem::MicroTlbAbiWord utlb_tags,
                                                              mem::MicroTlbAbiWord utlb_addend, uint32_t branch,
                                                              uint64_t flags_cache FIBERCPU_PIN_PARAMS);
extern ATTR_PRESERVE_NONE int64_t ResolveIndirectBranchTargetDoubleSlot(
    EmuState* RESTRICT state, DecodedOp* RESTRICT op, int64_t instr_limit, mem::MicroTlbAbiWord utlb_tags,
    mem::MicroTlbAbiWord utlb_addend, uint32_t branch, uint64_t flags_cache FIBERCPU_PIN_PARAMS);

// Return true when the entry needs profiling before it can dispatch.
FORCE_INLINE bool CountLLVMBlockEntryFast(EmuState* state, BasicBlock* block, BasicBlockChainPrefix chain) {
#if FIBERCPU_BLOCK_COMPILATION || FIBERCPU_WASM_JIT
#if FIBERCPU_LLVM_JIT
    if (chain.weighted_profile || chain.jit_execution_profile) [[unlikely]]
        return true;
#endif
    const auto count = chain.llvm_hot_count;
    if (!count) [[likely]]
        return false;
    if (count > 1) {
        block->chain.llvm_hot_count = count - 1;
    } else if (!state->llvm_hot_block) {
        block->chain.llvm_hot_count = 0;
        state->llvm_hot_block = block;
    }
#else
    (void)state;
    (void)block;
    (void)chain;
#endif
    return false;
}

#if FIBERCPU_BLOCK_COMPILATION
// Keep the threaded ABI so the fast chain needs neither a call nor a frame.
extern "C" [[gnu::cold, gnu::noinline]] ATTR_PRESERVE_NONE int64_t FiberX86ProfiledChain(
    EmuState* RESTRICT state, DecodedOp* RESTRICT op, int64_t instr_limit, mem::MicroTlbAbiWord utlb_tags,
    mem::MicroTlbAbiWord utlb_addend, uint32_t branch, uint64_t flags_cache FIBERCPU_PIN_PARAMS);
#endif

#ifndef FIBERCPU_LLVM_BLOCK_TEMPLATE
#if FIBERCPU_LLVM_JIT
[[gnu::cold, gnu::noinline]] void ProfileLLVMBlockEntry(EmuState* state, BasicBlock* block,
                                                        BasicBlockChainPrefix chain);
#endif

FORCE_INLINE void CountLLVMBlockEntry(EmuState* state, BasicBlock* block, BasicBlockChainPrefix chain) {
    if (CountLLVMBlockEntryFast(state, block, chain)) {
#if FIBERCPU_LLVM_JIT
        ProfileLLVMBlockEntry(state, block, chain);
#endif
    }
}
#endif

FORCE_INLINE ATTR_PRESERVE_NONE int64_t ReturnFromBlock(EmuState* RESTRICT state, DecodedOp* RESTRICT op,
                                                        int64_t instr_limit, mem::MicroTlbAbiWord utlb_tags,
                                                        mem::MicroTlbAbiWord utlb_addend, uint32_t branch,
                                                        uint64_t flags_cache FIBERCPU_PIN_PARAMS) {
#if defined(FIBERCPU_LLVM_BLOCK_TEMPLATE) && defined(FIBERCPU_LLVM_SHARED_REGION_EXITS)
    if (FiberLLVMShareRegionExits()) {
        ATTR_MUSTTAIL return FiberLLVMRegionReturn(state, nullptr, instr_limit, 0, 0, 0, flags_cache FIBERCPU_PIN_ARGS);
    }
#endif
    (void)op;
    (void)utlb_tags;
    (void)utlb_addend;
    (void)branch;
    FIBERCPU_PIN_COMMIT(state);
    CommitFlagsCache(state, flags_cache);
    return instr_limit;
}

enum class IntraBlockDirection : uint8_t { Forward, Backward };

[[gnu::cold, gnu::noinline]] ATTR_PRESERVE_NONE int64_t ExitIntraBlockBranch(
    EmuState* RESTRICT state, DecodedOp* RESTRICT op, int64_t instr_limit, mem::MicroTlbAbiWord utlb_tags,
    mem::MicroTlbAbiWord utlb_addend, uint32_t branch, uint64_t flags_cache FIBERCPU_PIN_PARAMS);

template <IntraBlockDirection Direction>
FORCE_INLINE ATTR_PRESERVE_NONE int64_t DispatchIntraBlockBranch(EmuState* RESTRICT state, DecodedOp* RESTRICT op,
                                                                 int64_t instr_limit, mem::MicroTlbAbiWord utlb_tags,
                                                                 mem::MicroTlbAbiWord utlb_addend, uint32_t branch,
                                                                 uint64_t flags_cache FIBERCPU_PIN_PARAMS) {
    // A restarted read can hit the now-warm TLB without consuming its
    // pending result. The next loop iteration can revisit the same op at
    // a different guest address, so retire the result on this taken edge.
    state->clear_pending_mem_op();
    const uint32_t jump = (op + 1)->intra_block_jump;
    if constexpr (Direction == IntraBlockDirection::Backward) {
        // The block's suffix was prepaid. Refund it before applying the
        // same budget test as the normal taken-edge resolver.
        const int64_t remaining = instr_limit + (jump >> 16);
        if (remaining <= 0) [[unlikely]] {
            ATTR_MUSTTAIL return ExitIntraBlockBranch(state, op, remaining, utlb_tags, utlb_addend, branch,
                                                      flags_cache FIBERCPU_PIN_ARGS);
        }
    }
    auto* target = op + static_cast<int8_t>(jump);
    instr_limit += static_cast<int8_t>(jump >> 8);
    ATTR_MUSTTAIL return target->handler(state, target, instr_limit, utlb_tags, utlb_addend,
                                         std::numeric_limits<uint32_t>::max(), flags_cache FIBERCPU_PIN_ARGS);
}

HandlerFunc IntraBlockScalarHandler(uint16_t opcode, IntraBlockDirection direction);

struct BlockChainTarget {
    DecodedOp* op;
    HandlerFunc entry;
    bool needs_profile;
};

template <unsigned LinkSlot>
FORCE_INLINE BlockChainTarget TryChainBlock(EmuState* state, DecodedOp* op, uint32_t target_eip, int64_t& instr_limit) {
    static_assert(LinkSlot <= 1);
    BasicBlock* next_block = (op + LinkSlot)->LoadBlockLink();
#ifdef FIBERCPU_LLVM_BLOCK_TEMPLATE
    next_block = FiberLLVMChainTarget(next_block);
#endif
    auto header = *reinterpret_cast<const volatile __uint128_t*>(next_block);
    auto header_ptr = reinterpret_cast<const BasicBlock*>(&header);
    if (!header_ptr->MatchesChainTarget(target_eip)) [[unlikely]]
        return {};
#ifdef ENABLE_TLB_STATS
    auto& dispatch_stats = state->mmu.dispatch_stats;
    ++dispatch_stats.direct_links;
    dispatch_stats.cross_page_links += ((state->last_block->start_eip() ^ target_eip) & ~mem::PAGE_MASK) != 0;
#endif
    state->last_block = next_block;
    instr_limit -= header_ptr->inst_count();
    DecodedOp* next_head = next_block->FirstOp();
    const bool needs_profile = CountLLVMBlockEntryFast(state, next_block, header_ptr->chain);
#if defined(FIBERCPU_ENABLE_BLOCK_PROFILE) || defined(FIBERCPU_ENABLE_HANDLER_PROFILE)
    next_block->ExecCountStorage()++;
#endif
#ifdef FIBERCPU_ENABLE_HANDLER_PROFILE
    state->current_block_head = next_head;
#endif
    auto entry = header_ptr->entry;
    __builtin_assume(entry != nullptr);
    return {next_head, entry, needs_profile};
}

template <unsigned LinkSlot, bool EmitRegionEdge = true, bool Indirect = false>
FORCE_INLINE ATTR_PRESERVE_NONE int64_t ResolveBranchTargetInline(EmuState* RESTRICT state, DecodedOp* RESTRICT op,
                                                                  int64_t instr_limit, mem::MicroTlbAbiWord utlb_tags,
                                                                  mem::MicroTlbAbiWord utlb_addend, uint32_t target_eip,
                                                                  uint64_t flags_cache FIBERCPU_PIN_PARAMS) {
    FIBERCPU_PIN_ASSUME;
    (void)op;
    (void)utlb_tags;
    (void)utlb_addend;
#ifdef FIBERCPU_LLVM_BLOCK_TEMPLATE
    if constexpr (EmitRegionEdge)
        FiberLLVMRegionEdge(state, op, instr_limit, utlb_tags, utlb_addend, target_eip,
                            flags_cache FIBERCPU_PIN_RELOAD);
#else
    // The caller prepaid the full decoded block. JIT steps already refund
    // their known suffix before calling this resolver.
    if constexpr (LinkSlot == 1 && EmitRegionEdge) instr_limit += op->BranchSuffix();
    state->clear_pending_mem_op();
#endif
    if (instr_limit <= 0) {
        RestoreLLVMBlockOnExit(state);
        state->ctx.eip = target_eip;
        ATTR_MUSTTAIL return ReturnFromBlock(state, op, instr_limit, utlb_tags, utlb_addend, target_eip,
                                             flags_cache FIBERCPU_PIN_ARGS);
    }

    static_assert(LinkSlot <= 1);
#if defined(FIBERCPU_LLVM_BLOCK_TEMPLATE) && defined(FIBERCPU_LLVM_SHARED_REGION_EXITS)
    if constexpr (EmitRegionEdge) {
        if (FiberLLVMShareRegionExits()) {
            RestoreLLVMBlockOnExit(state);
            constexpr auto exit =
                Indirect ? (LinkSlot == 0 ? FiberLLVMRegionChainIndirectSingle : FiberLLVMRegionChainIndirectDouble)
                         : (LinkSlot == 0 ? FiberLLVMRegionChainSingle : FiberLLVMRegionChainDouble);
            ATTR_MUSTTAIL return exit(state, op, instr_limit, utlb_tags, utlb_addend, target_eip,
                                      flags_cache FIBERCPU_PIN_RELOAD);
        }
    }
#endif
    const auto next = TryChainBlock<LinkSlot>(state, op, target_eip, instr_limit);
    if (next.op) [[likely]] {
#if FIBERCPU_LLVM_JIT && FIBERCPU_BLOCK_COMPILATION
        if (next.needs_profile) [[unlikely]] {
            ATTR_MUSTTAIL return FiberX86ProfiledChain(state, next.op, instr_limit, utlb_tags, utlb_addend, target_eip,
                                                       flags_cache FIBERCPU_PIN_RELOAD);
        }
#endif
        ATTR_MUSTTAIL return next.entry(state, next.op, instr_limit, utlb_tags, utlb_addend,
                                        std::numeric_limits<uint32_t>::max(), flags_cache FIBERCPU_PIN_RELOAD);
    }

    // The successful chain above publishes its target. A miss still needs the source.
    RestoreLLVMBlockOnExit(state);
    constexpr auto resolve = Indirect
                                 ? (LinkSlot == 0 ? ResolveIndirectBranchTarget : ResolveIndirectBranchTargetDoubleSlot)
                                 : (LinkSlot == 0 ? ResolveBranchTargetSlowLink : ResolveBranchTargetSlowDoubleSlot);
    ATTR_MUSTTAIL return resolve(state, op, instr_limit, utlb_tags, utlb_addend, target_eip,
                                 flags_cache FIBERCPU_PIN_RELOAD);
}

template <bool UseBranch>
FORCE_INLINE ATTR_PRESERVE_NONE int64_t OpExitBlockImpl(EmuState* RESTRICT state, DecodedOp* RESTRICT op,
                                                        int64_t instr_limit, mem::MicroTlbAbiWord utlb_tags,
                                                        mem::MicroTlbAbiWord utlb_addend, uint32_t branch,
                                                        uint64_t flags_cache FIBERCPU_PIN_PARAMS) {
    FIBERCPU_PIN_ASSUME;
    RecordBlockHandlersUntil(state, op);
    // Group 5's indirect target can use the full guest address range.
    const uint32_t target_eip =
        UseBranch ? branch : BakeableBlockEip<LLVMBlockEipField::Fallthrough>(op, state->last_block->sentinel_eip);
    ATTR_MUSTTAIL return ResolveBranchTargetInline<0, true, UseBranch>(state, op, instr_limit, utlb_tags, utlb_addend,
                                                                       target_eip, flags_cache FIBERCPU_PIN_RELOAD);
}

template <LogicFunc Live, LogicFunc Dead>
FORCE_INLINE LogicFlow RunFlagPolicy(uint8_t metadata, LogicFuncParams) {
    if (metadata & Meta::no_flags_mask) return Dead(LogicPassParams);
    return Live(LogicPassParams);
}

template <class OperandPolicy>
FORCE_INLINE GprCache OperandGprCache(GprCache gpr) {
    if constexpr (requires { OperandPolicy::baked_address; }) gpr.baked_address = OperandPolicy::baked_address;
    return gpr;
}

// Unbound entries are only decoder/catalog identities. Distinct addresses
// remain observable even on linkers that fold identical function bodies.
template <auto Tag>
ATTR_PRESERVE_NONE int64_t DecodeHandlerKey(EmuState*, DecodedOp*, int64_t, mem::MicroTlbAbiWord, mem::MicroTlbAbiWord,
                                            uint32_t, uint64_t FIBERCPU_PIN_PARAMS) {
    static volatile unsigned char identity;
    (void)identity;
    __builtin_trap();
}

template <LogicFunc Target>
ATTR_PRESERVE_NONE int64_t DispatchWrapper(EmuState*, DecodedOp*, int64_t, mem::MicroTlbAbiWord, mem::MicroTlbAbiWord,
                                           uint32_t, uint64_t FIBERCPU_PIN_PARAMS) {
    static volatile unsigned char identity;
    (void)identity;
    __builtin_trap();
}

#ifdef FIBERCPU_ENABLE_SEQUENCE_PROFILE
struct DispatchSequenceHistory {
    uint8_t length;
    std::array<uintptr_t, 2> handlers;
};

FORCE_INLINE DispatchSequenceHistory BeginDispatchSequence(EmuState* state, DecodedOp* op) {
    DispatchSequenceHistory history{state->sequence_expected_op == op ? state->sequence_history_length : uint8_t{0},
                                    state->sequence_history};
    state->sequence_expected_op = nullptr;
    state->sequence_history_length = 0;
    return history;
}

FORCE_INLINE void RecordDispatchSequence(EmuState* state, DecodedOp* op, DecodedOp* next_op,
                                         const DispatchSequenceHistory& history) {
    if (next_op == state->last_block->Sentinel()) return;
    const auto current = reinterpret_cast<uintptr_t>(op->handler);
    const auto next = reinterpret_cast<uintptr_t>(next_op->handler);
    state->sequence_counts[{current, next}]++;
    if (history.length >= 1) state->ngram_counts[{{history.handlers[1], current, next, 0}}]++;
    if (history.length >= 2) state->ngram_counts[{{history.handlers[0], history.handlers[1], current, next}}]++;
    state->sequence_history = {history.handlers[1], current};
    state->sequence_history_length = static_cast<uint8_t>(std::min<int>(2, history.length + 1));
    state->sequence_expected_op = next_op;
}
#endif

template <LogicFunc Target, OperandSpec::Executable OperandPolicy>
[[gnu::visibility("hidden")]]
ATTR_PRESERVE_NONE int64_t DispatchWrapper(EmuState* RESTRICT state, DecodedOp* RESTRICT op, int64_t instr_limit,
                                           mem::MicroTlbAbiWord utlb_tags, mem::MicroTlbAbiWord utlb_addend,
                                           uint32_t branch, uint64_t flags_cache FIBERCPU_PIN_PARAMS) {
    FIBERCPU_PIN_ASSUME;
#ifdef FIBERCPU_ENABLE_SEQUENCE_PROFILE
    const auto history = BeginDispatchSequence(state, op);
#endif
    mem::MicroTLB utlb = mem::DecodeMicroTlbAbi(utlb_tags, utlb_addend);
    OperandPolicy::Assume(op);
    const auto flow = Target(state, op, &utlb, OperandPolicy::Immediate(op), OperandPolicy::ModRM(op), &branch,
                             flags_cache, OperandGprCache<OperandPolicy>(FIBERCPU_GPR_CACHE));
    mem::EncodeMicroTlbAbi(utlb, utlb_tags, utlb_addend);

    switch (flow) {
        case LogicFlow::Continue:
            // Direct Relative Dispatch
            // Note: We don't check for 0 here for speed, assuming well-formed blocks
            // (sentinel always valid)
            if (auto* next_op = OperandSpec::Advance<OperandPolicy>(op)) {
#ifdef FIBERCPU_ENABLE_SEQUENCE_PROFILE
                RecordDispatchSequence(state, op, next_op, history);
#endif
                ATTR_MUSTTAIL return next_op->handler(state, next_op, instr_limit, utlb_tags, utlb_addend, branch,
                                                      flags_cache FIBERCPU_PIN_FORWARD(OperandPolicy));
            }
            __builtin_unreachable();
        case LogicFlow::ExitOnCurrentEIP:
            RecordBlockHandlersThrough(state, op);
            FIBERCPU_PIN_COMMIT(state);
            CommitFlagsCache(state, flags_cache);
            if (!state->eip_dirty) state->sync_eip_to_op_start(op);
            return instr_limit;
        case LogicFlow::ExitOnNextEIP:
            RecordBlockHandlersThrough(state, op);
            FIBERCPU_PIN_COMMIT(state);
            CommitFlagsCache(state, flags_cache);
            if (!state->eip_dirty) state->sync_eip_to_op_end(op);
            return instr_limit;
        case LogicFlow::RestartMemoryOp:
            RecordBlockHandlersThrough(state, op);
            ATTR_MUSTTAIL return MemoryOpRestart(state, op, instr_limit, utlb_tags, utlb_addend, branch,
                                                 flags_cache FIBERCPU_PIN_RELOAD);
        case LogicFlow::RetryMemoryOp:
            RecordBlockHandlersThrough(state, op);
            ATTR_MUSTTAIL return MemoryOpRetry(state, op, instr_limit, utlb_tags, utlb_addend, branch,
                                               flags_cache FIBERCPU_PIN_RELOAD);
        case LogicFlow::ExitToBranch:
            RecordBlockHandlersThrough(state, op);
            ATTR_MUSTTAIL return ResolveBranchTargetInline<1>(state, op, instr_limit, utlb_tags, utlb_addend, branch,
                                                              flags_cache FIBERCPU_PIN_RELOAD);
        case LogicFlow::ExitToIndirectBranch:
            RecordBlockHandlersThrough(state, op);
            ATTR_MUSTTAIL return ResolveBranchTargetInline<0, true, true>(
                state, op, instr_limit, utlb_tags, utlb_addend, branch, flags_cache FIBERCPU_PIN_RELOAD);
        case LogicFlow::ExitToIndirectBranchWithDataSlot:
            RecordBlockHandlersThrough(state, op);
            ATTR_MUSTTAIL return ResolveBranchTargetInline<1, true, true>(
                state, op, instr_limit, utlb_tags, utlb_addend, branch, flags_cache FIBERCPU_PIN_RELOAD);
        default:
            FIBERCPU_PIN_COMMIT(state);
            CommitFlagsCache(state, flags_cache);
            return instr_limit;
    }
}

}  // namespace fiberish
