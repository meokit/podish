#pragma once

#include "block_cache_op_ids.h"
#include "i386/instruction_variants.h"

#include <algorithm>
#include <array>
#include <span>

namespace fiberish::block_recipe {

// The offline recipe format has room for every decoded instruction.
inline constexpr size_t kMaxOps = 64;
static_assert(BlockMax <= kMaxOps);

enum class BlockExit : uint8_t { Dispatch, Fallthrough, Branch };

inline constexpr uint8_t kExactRecipe = 1;
inline constexpr uint8_t kParallelMemoryRecipe = 2;

enum OperationRequirement : uint8_t {
    kRegisterOperand = 1,
    kMemoryOperand = 2,
    kMemoryWith66 = 8,
};

struct Operation {
    OpId id;
    uint8_t requirements;
    uint8_t extensions;

    bool Matches(const DecodedInstruction& op) const {
        if ((requirements & kRegisterOperand) && (!op.meta.flags.has_modrm || (op.modrm >> 6) != 3)) return false;
        if ((requirements & kMemoryOperand) && !HasMem(&op)) return false;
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

struct BlockKeyView {
    BlockExit exit;
    std::span<const BoundOperation> operations;
    std::span<const DecodedOperandShape> operands;
    std::span<const StepEip> eips = {};
    uint8_t uncompiled_ops = 0;
    bool parallel_memory = false;

    constexpr uint8_t Flags() const { return kExactRecipe | (parallel_memory ? kParallelMemoryRecipe : 0); }

    bool operator==(const BlockKeyView& other) const {
        return exit == other.exit && uncompiled_ops == other.uncompiled_ops &&
               parallel_memory == other.parallel_memory && std::ranges::equal(operations, other.operations) &&
               std::ranges::equal(operands, other.operands) && std::ranges::equal(eips, other.eips);
    }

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
    BlockExit exit = BlockExit::Dispatch;
    uint8_t uncompiled_ops = 0;
    bool parallel_memory = false;

    BlockKeyView Key() const {
        return BlockKeyView{exit,
                            {operations.data(), covered},
                            {operands.data(), covered},
                            {eips.data(), covered},
                            uncompiled_ops,
                            parallel_memory};
    }
    std::span<const HandlerFunc> ReplayHandlers() const { return {replay_handlers.data(), covered}; }
};

uint16_t HotThreshold(const EmuState& state);
OpId FindOperation(const DecodedInstruction& op, const BoundScalarHandler& binding);
bool CanPromoteBlock(EmuState& state, BasicBlock& block);
BlockExit FullBlockExit(const BasicBlock& block);

template <typename Ops, typename Redecode>
bool PlanBlock(Ops&& ops, uint32_t start_eip, size_t sentinel, BlockExit full_exit, Redecode redecode, Plan& plan) {
    plan.covered = 0;
    for (const auto& op : ops) {
        if (!CanPlanOp(op)) break;
        DecodedInstruction generic;
        if (!redecode(op, generic)) return false;
        const auto binding = BindScalarHandler(generic);
        if (!binding.handler) break;
        const auto id = FindOperation(generic, binding);
        if (id == kInvalidOpId) break;
        plan.operations[plan.covered] = {id, binding.shape};
        plan.operands[plan.covered] = DecodedOperandShape::Read(&generic, /*include_relative_offset=*/true);
        plan.eips[plan.covered] = {
            op.next_eip - start_eip,
            GetExtKind(&generic) == ExtKind::ControlFlow ? uint32_t(generic.ext.control.relative_width) : 0,
        };
        plan.replay_handlers[plan.covered++] = binding.handler;
    }
    plan.exit = plan.covered == sentinel ? full_exit : BlockExit::Dispatch;
    // The dispatcher prepays the whole decoded block, including a native suffix.
    plan.uncompiled_ops = 0;
    if (plan.covered < sentinel && std::ranges::any_of(
                                       std::span(plan.operations).first(plan.covered),
                                       [](auto& step) { return kHasBranchLinkSlot[static_cast<size_t>(step.id)]; })) {
        plan.uncompiled_ops = static_cast<uint8_t>(sentinel - plan.covered);
    }
    return plan.covered > 1 || (plan.covered == 1 && plan.exit != BlockExit::Dispatch);
}

bool PlanBlock(EmuState& state, const BasicBlock& block, Plan& plan);
void InstallBlockHandler(BasicBlock& block, std::span<const HandlerFunc> replay_handlers, HandlerFunc entry);

}  // namespace fiberish::block_recipe
