#pragma once

#include "instruction_variants.h"
#include "jit/llvm_block_jit.h"
#include "llvm_op_ids.h"

#include <algorithm>
#include <array>
#include <span>

namespace fiberish::block_recipe {

// The generated LLVM template and offline recipe format have 64 slots.
inline constexpr size_t kMaxOps = 64;
static_assert(BlockMax <= kMaxOps);

inline constexpr uint8_t kExactRecipe = 1;
inline constexpr uint8_t kParallelMemoryRecipe = 2;

enum LLVMRequirement : uint8_t {
    kRegisterOperand = 1,
    kMemoryOperand = 2,
    kExactOnly = 4,
    kMemoryWith66 = 8,
};

struct Operation {
    OpId id;
    uint8_t requirements;
    uint8_t extensions;

    bool Matches(const DecodedInstruction& op, bool exact) const {
        if ((requirements & kRegisterOperand) && (!op.meta.flags.has_modrm || (op.modrm >> 6) != 3)) return false;
        if ((requirements & kMemoryOperand) && !HasMem(&op)) return false;
        if ((requirements & kExactOnly) && !exact) return false;
        if ((requirements & kMemoryWith66) && op.prefixes.flags.opsize && !HasMem(&op)) return false;
        return extensions == 0xff || (op.meta.flags.has_modrm && (extensions & (1u << ((op.modrm >> 3) & 7))));
    }
};

inline bool CanPlanOp(const DecodedInstruction& op) {
#if FIBERCPU_I386_SMP
    if (IsI386AtomicInstruction(op)) return false;
#endif
    return op.len && !op.prefixes.flags.lock && (!HasMem(&op) || GetExtKind(&op) == ExtKind::Data);
}

struct BoundOperation {
    OpId id;
    BoundOperandShape shape;
    auto operator<=>(const BoundOperation&) const = default;
};

struct StepEip {
    uint32_t next_offset;  // Relative to the first guest instruction of the block.
    uint32_t branch_width;
    auto operator<=>(const StepEip&) const = default;
};

// The presence of operands distinguishes exact keys from generic keys.
// Generic kernels still bake the mandatory runtime binding.
struct BlockKeyView {
    LLVMBlockExit exit;
    std::span<const BoundOperation> operations;
    std::span<const DecodedOperandShape> operands;
    std::span<const StepEip> eips = {};
    uint8_t uncompiled_ops = 0;
#if FIBERCPU_I386_SMP
    bool parallel_memory = false;
#else
    static constexpr bool parallel_memory = false;
#endif

    constexpr bool IsExact() const { return !operands.empty(); }
    constexpr uint8_t Flags() const {
        return (IsExact() ? kExactRecipe : 0) | (parallel_memory ? kParallelMemoryRecipe : 0);
    }

    constexpr BlockKeyView WithParallelMemory([[maybe_unused]] bool enabled) const {
        auto key = *this;
#if FIBERCPU_I386_SMP
        key.parallel_memory = enabled;
#endif
        return key;
    }

    bool operator==(const BlockKeyView& other) const {
        return exit == other.exit && uncompiled_ops == other.uncompiled_ops &&
               parallel_memory == other.parallel_memory &&
               std::ranges::equal(operations, other.operations) && std::ranges::equal(operands, other.operands) &&
               std::ranges::equal(eips, other.eips);
    }

    // Keep this field order in sync with extract_linked_block_cache.py.
    auto operator<=>(const BlockKeyView& other) const {
        if (auto order = exit <=> other.exit; order != 0) return order;
        if (auto order = uncompiled_ops <=> other.uncompiled_ops; order != 0) return order;
        if (auto order = Flags() <=> other.Flags(); order != 0) return order;
        if (auto order = std::lexicographical_compare_three_way(operations.begin(), operations.end(),
                                                                other.operations.begin(), other.operations.end());
            order != 0)
            return order;
        if (auto order = std::lexicographical_compare_three_way(operands.begin(), operands.end(),
                                                                other.operands.begin(), other.operands.end());
            order != 0)
            return order;
        return std::lexicographical_compare_three_way(eips.begin(), eips.end(), other.eips.begin(), other.eips.end());
    }
};

struct Plan {
    std::array<BoundOperation, kMaxOps> operations;
    std::array<DecodedOperandShape, kMaxOps> operands;
    std::array<StepEip, kMaxOps> eips;
    std::array<HandlerFunc, kMaxOps> replay_handlers;
    size_t covered = 0;
    LLVMBlockExit exit = LLVMBlockExit::Dispatch;
    uint8_t uncompiled_ops = 0;
#if FIBERCPU_I386_SMP
    bool parallel_memory = false;
#else
    static constexpr bool parallel_memory = false;
#endif

    BlockKeyView Key(bool exact) const {
        return BlockKeyView{exit,
                            {operations.data(), covered},
                            {operands.data(), exact ? covered : 0},
                            {eips.data(), exact ? covered : 0},
                            uncompiled_ops}.WithParallelMemory(parallel_memory);
    }
    std::span<const HandlerFunc> ReplayHandlers() const { return {replay_handlers.data(), covered}; }
};

uint16_t HotThreshold(const EmuState& state);
void InitializeOperationLookup();
OpId FindOperation(const DecodedInstruction& op, const BoundScalarHandler& binding, bool exact);
bool CanPromoteBlock(EmuState& state, BasicBlock& block);
LLVMBlockExit FullBlockExit(const BasicBlock& block);

template <typename Ops, typename Redecode>
bool PlanBlock(Ops&& ops, uint32_t start_eip, size_t sentinel, LLVMBlockExit full_exit, bool exact, Redecode redecode,
               Plan& plan) {
    plan.covered = 0;
    for (const auto& op : ops) {
        if (!CanPlanOp(op)) break;
        DecodedInstruction generic;
        if (!redecode(op, generic)) return false;
        const auto binding = BindScalarHandler(generic);
        if (!binding.handler) break;
        const auto id = FindOperation(generic, binding, exact);
        if (id == kInvalidOpId) break;
        plan.operations[plan.covered] = {id, binding.shape};
        if (exact) {
            plan.operands[plan.covered] = DecodedOperandShape::Read(&generic, /*include_relative_offset=*/true);
            plan.eips[plan.covered] = {
                op.next_eip - start_eip,
                GetExtKind(&generic) == ExtKind::ControlFlow ? uint32_t(generic.ext.control.relative_width) : 0,
            };
        }
        plan.replay_handlers[plan.covered++] = binding.handler;
    }
    plan.exit = plan.covered == sentinel ? full_exit : LLVMBlockExit::Dispatch;
    // The dispatcher prepays the whole decoded block, including a native suffix.
    plan.uncompiled_ops = 0;
    if (plan.covered < sentinel && std::ranges::any_of(
                                       std::span(plan.operations).first(plan.covered),
                                       [](auto& step) { return kHasBranchLinkSlot[static_cast<size_t>(step.id)]; })) {
        plan.uncompiled_ops = static_cast<uint8_t>(sentinel - plan.covered);
    }
    return plan.covered > 1 || (plan.covered == 1 && plan.exit != LLVMBlockExit::Dispatch);
}

bool PlanBlock(EmuState& state, const BasicBlock& block, bool exact, Plan& plan);
void InstallBlockHandler(BasicBlock& block, std::span<const HandlerFunc> replay_handlers, HandlerFunc entry);

}  // namespace fiberish::block_recipe
