#include "aarch64/block_operands.h"
#include "aarch64/dispatch.h"
#include "aarch64/memory.h"
#include "aarch64/operation_binding.h"

#define ARM_OPERATION_KERNEL(Name)                                                                                     \
    extern "C" OperationFlow FiberArmJit##Name(State& state, const DecodedInstruction& op, uint64_t pc,                \
                                               const mem::SoftTlb* tlb A64_UTLB_REF_PARAMS, uint32_t& nzcv, bool dead, \
                                               uint64_t& target A64_HOT_PIN_REF)

namespace fiberish::aarch64::detail {

extern "C" FIBERCPU_AARCH64_HANDLER_ABI int64_t FiberArmJitRetry(A64_HANDLER_PARAMS);

extern "C" FIBERCPU_AARCH64_HANDLER_ABI int64_t FiberArmJitABI(A64_HANDLER_PARAMS) {
    ATTR_MUSTTAIL return FiberArmJitRetry(A64_HANDLER_ARGS);
}

extern "C" HandlerFunc FiberArmJitTryLink(State& state, const DecodedOp* slot, int64_t& remaining,
                                          const DecodedOp*& next, uint64_t indirect_pc, uint64_t fallthrough_pc,
                                          BlockExitLink kind) {
    auto* link = &slot->payload;
    uint64_t target_pc = fallthrough_pc;
    if (kind != BlockExitLink::Fallthrough) {
        const auto& branch = GetExtraOperands(*slot);
        target_pc = kind == BlockExitLink::Direct ? branch.primary : indirect_pc;
        link = kind == BlockExitLink::Indirect && target_pc == fallthrough_pc ? &state.last_block->Sentinel()->payload
                                                                              : &branch.secondary;
    }
    const BasicBlock* target;
    const bool indirect = kind == BlockExitLink::Indirect;
    const auto entry =
        indirect ? TryChainBlock<ChainProbe::LinkThenIndirectCache>(state, target, *link, target_pc, remaining)
                 : TryChainBlock(state, target, *link, target_pc, remaining);
    if (entry) [[likely]] {
        next = target->FirstOp();
        return entry;
    }
    auto& frame = *state.active_run;
    frame.exit_target = target_pc;
    frame.SetExitLink(link, indirect);
    next = slot;
    return nullptr;
}

template <Kind kind>
uint64_t JitTarget(const DecodedInstruction& op, uint64_t pc) {
    if constexpr (HasBlockTarget(kind)) {
        auto bound = op;
        BindBlockOperands(bound, pc);
        return BlockTarget<kind>(bound);
    }
    return 0;
}

template <Kind kind>
OperationFlow RunInteger(State& state, const DecodedInstruction& op, uint64_t pc, uint32_t& nzcv, bool dead,
                         uint64_t& target A64_HOT_PIN_REF) {
    const auto bound_target = JitTarget<kind>(op, pc);
    if constexpr (kind == Kind::AddSubImmediate || kind == Kind::AddSubShifted || kind == Kind::AddSubExtended ||
                  kind == Kind::AddSubCarry || kind == Kind::LogicalImmediate || kind == Kind::LogicalShifted ||
                  kind == Kind::ConditionalCompare) {
        if (dead) {
            HotInteger<kind, 0, -1, -1, false>(state, op, pc, bound_target, nzcv A64_HANDLER_PIN_ARGS);
            return OperationFlow::Continue;
        }
    }
    const auto result = HotInteger<kind>(state, op, pc, bound_target, nzcv A64_HANDLER_PIN_ARGS);
    if constexpr (kind >= Kind::BranchImmediate && kind <= Kind::TestBranch) {
        if (result.reason == Stop::Branch) {
            target = result.address;
            return OperationFlow::Branch;
        }
    }
    return OperationFlow::Continue;
}

#if FIBERCPU_AARCH64_SMP
extern "C" bool FiberArmJitUseSharedTransfers() noexcept;
#endif

template <Kind kind>
[[gnu::always_inline]] inline OperationFlow RunMemory(State& state, const DecodedInstruction& op, uint64_t pc,
                                                      const mem::SoftTlb* tlb A64_UTLB_REF_PARAMS A64_HOT_PIN_REF) {
    const auto address = JitTarget<kind>(op, pc);
#if FIBERCPU_AARCH64_SMP
    if (FiberArmJitUseSharedTransfers())
        return ProbeLoadStore<kind, 0, -1, -1, -1, -1, true, true, TransferMode::SharedFast>(
                   state, op, address, tlb A64_UTLB_ARGS A64_HANDLER_PIN_ARGS)
                   ? OperationFlow::Continue
                   : OperationFlow::Replay;
    constexpr auto solo = kind == Kind::LoadStoreRegister ? TransferMode::SoloWithSharedLoads
                                                         : TransferMode::Direct;
#else
    constexpr auto solo = TransferMode::Direct;
#endif
    return ProbeLoadStore<kind, 0, -1, -1, -1, -1, true, true, solo>(
               state, op, address, tlb A64_UTLB_ARGS A64_HANDLER_PIN_ARGS)
               ? OperationFlow::Continue
               : OperationFlow::Replay;
}

#define ARM_INTEGER(Name)                                                                      \
    ARM_OPERATION_KERNEL(Name) {                                                               \
        [[clang::always_inline]]                                                               \
        return RunInteger<Kind::Name>(state, op, pc, nzcv, dead, target A64_HANDLER_PIN_ARGS); \
    }
#define ARM_BRANCH(Name, Form) ARM_INTEGER(Name)
#define ARM_MEMORY(Name, FallbackWidth)                                                             \
    ARM_OPERATION_KERNEL(Name) {                                                                   \
        return RunMemory<Kind::Name>(state, op, pc, tlb A64_UTLB_ARGS A64_HANDLER_PIN_ARGS);         \
    }
#define ARM_EXTRA(Name)
#include "aarch64/operation_catalog.def"
#undef ARM_EXTRA
#undef ARM_MEMORY
#undef ARM_BRANCH
#undef ARM_INTEGER

}  // namespace fiberish::aarch64::detail

#include "jit/llvm_arm_register_kernel.h"
#include "jit/llvm_arm_system_kernel.h"

#undef ARM_OPERATION_KERNEL
