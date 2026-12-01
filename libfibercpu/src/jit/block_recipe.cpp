#include "jit/block_recipe.h"
#include "runtime_options.h"

#include <ankerl/unordered_dense.h>
#include <algorithm>
#include <ranges>

#if FIBERCPU_I386_NATIVE_JIT
#include "jit/i386_native_jit.h"
#endif
#if FIBERCPU_LINKED_BLOCK_CACHE
#include "jit/linked_block_cache.h"
#endif

#include "i386/ops.h"
#include "i386/ops/ops_alu_impl.h"
#include "i386/ops/ops_compare_impl.h"
#include "i386/ops/ops_control_impl.h"
#include "i386/ops/ops_data_mov_impl.h"
#include "i386/ops/ops_double_shift_impl.h"
#include "i386/ops/ops_fpu_impl.h"
#include "i386/ops/ops_groups_impl.h"
#include "i386/ops/ops_mmx_impl.h"
#include "i386/ops/ops_muldiv_impl.h"
#include "i386/ops/ops_shift_bit_impl.h"
#include "i386/ops/ops_sse_cvt_impl.h"
#include "i386/ops/ops_sse_fp_impl.h"
#include "i386/ops/ops_sse_int_impl.h"
#include "i386/ops/ops_sse_mov_impl.h"

namespace fiberish::block_recipe {
namespace {

const auto& Operations() {
    static const ankerl::unordered_dense::map<uint32_t, Operation> operations = {
#define FIBERCPU_BLOCK_CACHE_OP(Id, Name, Exact, Requirements, Extensions) \
    {FindScalarTrainingId(DispatchWrapper<op::Name>), {OpId{Id}, Requirements, Extensions}},
#include "block_cache_operations.inc"
#undef FIBERCPU_BLOCK_CACHE_OP
    };
    return operations;
}

}  // namespace

uint16_t HotThreshold(const EmuState& state) {
#if FIBERCPU_BLOCK_CACHE_PROFILE
    if (const auto* options = state.mmu.code_cache().run_options.get(); options && options->profile)
        return options->hot_threshold.value_or(64);
#else
    (void)state;
#endif
#if FIBERCPU_LINKED_BLOCK_CACHE
    if (LinkedBlockCacheEnabled()) return 1;
#endif
#if FIBERCPU_I386_NATIVE_JIT
    return I386NativeJitHotThreshold(state);
#else
    return 0;
#endif
}

OpId FindOperation(const DecodedInstruction& op, const BoundScalarHandler& binding) {
    const auto& operations = Operations();
    const auto match = operations.find(binding.id);
    return match != operations.end() && match->second.Matches(op) ? match->second.id : kInvalidOpId;
}

bool CanPromoteBlock(EmuState& state, BasicBlock& block) {
    return !state.mmu.code_cache_flush_pending() && block.IsValid() && block.HasUnfusedHandlers() &&
           block.entry == block.FirstOp()->handler && state.mmu.lookup_cached_block(block.start_eip()) == &block;
}

BlockExit FullBlockExit(const BasicBlock& block) {
    auto handler = block.Sentinel()->handler;
    if (std::ranges::find(g_ExitHandlersFallthrough, handler) != g_ExitHandlersFallthrough.end())
        return BlockExit::Fallthrough;
    if (std::ranges::find(g_ExitHandlersBranch, handler) != g_ExitHandlersBranch.end()) return BlockExit::Branch;
    return BlockExit::Dispatch;
}

bool PlanBlock(EmuState& state, const BasicBlock& block, Plan& plan) {
#if FIBERCPU_I386_SMP
    plan.parallel_memory = state.mmu.i386_parallel_selected();
#endif
    const auto count = std::min<size_t>(block.inst_count(), kMaxOps);
    const auto ops =
        std::views::iota(size_t{0}, count) | std::views::transform([&](size_t slot) { return block.ReadOp(slot); });
    return PlanBlock(
        ops, block.start_eip(), block.inst_count(), FullBlockExit(block),
        [&](const DecodedInstruction& op, DecodedInstruction& generic) {
            return RedecodeGenericInstruction(&state, op, generic);
        },
        plan);
}

void InstallBlockHandler(BasicBlock& block, std::span<const HandlerFunc> replay_handlers, HandlerFunc entry) {
    // Replay a slow load on its original scalar slot. The uncompiled suffix
    // keeps its independently selected SuperOpcodes and operand handlers.
    auto* op = block.FirstOp();
    for (const auto handler : replay_handlers) {
        op->handler = handler;
        if (!block.IsLinkOnlyReturn(op)) op->ClearOperandLowered();
        op = block.NextOp(op);
    }
    block.entry = entry;
}

}  // namespace fiberish::block_recipe
