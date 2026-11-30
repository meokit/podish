#pragma once

#include "block_operands.h"
#include "memory.h"
#include "native_atomic.h"

namespace fiberish::aarch64::detail {

struct CachedAtomicTransfers {
    State& state;
    const uint8_t* read;
    uint8_t* write;

    bool Read(uint64_t, void* dest, unsigned size) const {
        std::memcpy(dest, read, size);
        return true;
    }

    bool Write(uint64_t address, const void* src, unsigned size) const {
        std::memcpy(write, src, size);
        ClearOverlappingExclusive(state, address, size);
        return true;
    }
};

// Probe both permissions before changing registers or the exclusive monitor.
template <Kind kind, NativeAtomic action = NativeAtomic::Generic, class T = void, unsigned order = 0>
A64_FORCE_INLINE StepResult ProbeAtomicOperation(State& state, const DecodedInstruction& op,
                                                 const HotRegisters& registers,
                                                 const mem::SoftTlb* data_tlb A64_UTLB_REF_PARAMS) {
    constexpr bool lse = kind == Kind::LoadStoreAtomic;
    const auto address = registers.Read(op.rn, 64, true);
    constexpr bool specialized = action != NativeAtomic::Generic;
    const bool pair = !specialized && !lse && (op.mode == ExclusivePair || op.mode == CompareSwapPair);
    const bool cas = specialized ? action == NativeAtomic::CompareSwap
                                 : !lse && (op.mode == CompareSwap || op.mode == CompareSwapPair);
    const bool exclusive = specialized ? action == NativeAtomic::ExclusiveLoad || action == NativeAtomic::ExclusiveStore
                                       : !lse && (op.mode == Exclusive || op.mode == ExclusivePair);
    const bool load = specialized ? action == NativeAtomic::Load || action == NativeAtomic::ExclusiveLoad
                                  : !lse && !cas && op.operation == Load;
    const unsigned size = [&] {
        if constexpr (specialized) return unsigned(sizeof(T));
        return op.width / 8 * (pair ? 2u : 1u);
    }();
    if ((op.rn == 31 && (address & 15)) || (address & (size - 1))) [[unlikely]]
        return Alignment(address, load ? Access::Read : Access::Write);

    uint8_t* readable = nullptr;
    uint8_t* writable = nullptr;
    const bool unmatched_store =
        exclusive && !load && (state.exclusive_size != size || state.exclusive_address != address);
    if (!unmatched_store) {
        if ((lse || cas || load || exclusive) &&
            !ProbeDataTlb<false>(state, address, size, data_tlb A64_UTLB_ARGS, readable)) [[unlikely]]
            return {Stop::Replay};
        if (!load && !ProbeDataTlb<true>(state, address, size, data_tlb A64_UTLB_ARGS, writable)) [[unlikely]]
            return {Stop::Replay};
    }

#if FIBERCPU_AARCH64_SMP
    if constexpr (mem::ArmNativeScalars && std::endian::native == std::endian::little) {
        auto* host = load ? readable : writable;
        if constexpr (action != NativeAtomic::Generic) {
            if (unmatched_store || mem::ArmNativeMemory(host, address))
                return ExecuteNativeAtomic<action, T, order>(state, op, address, registers, host);
        }
#if defined(FIBERCPU_LLVM_ARM_TEMPLATE)
        else {
            const auto binding = NativeAtomicBinding(op);
            if (binding.bytes && (unmatched_store || mem::ArmNativeMemory(host, address))) {
                return SelectAtomic<kind>(binding, [&]<NativeAtomic selected, class Word, unsigned Ordering> {
                    if constexpr (selected != NativeAtomic::Generic)
                        return ExecuteNativeAtomic<selected, Word, Ordering>(state, op, address, registers, host);
                    else
                        return StepResult{Stop::Replay};
                });
            }
        }
#endif
    }
    const HostAtomicTransfers memory{state, readable, writable};
#else
    const CachedAtomicTransfers memory{state, readable, writable};
#endif
    if constexpr (lse)
        return AtomicMemoryOp(op, address, registers, memory);
    else
        return ExclusiveMemoryOp(state, op, address, registers, memory);
}

template <Kind kind, NativeAtomic action = NativeAtomic::Generic, class T = void, unsigned order = 0>
A64_FORCE_INLINE StepResult AtomicLogic(State& state, const DecodedOp*& current A64_UTLB_REF_PARAMS,
                                        uint32_t& A64_HOT_PIN_REF) {
    const auto op = GetOpOperands<kind>(*current);
    const HotRegisters registers{state A64_HANDLER_PIN_ARGS};
    auto step = ProbeAtomicOperation<kind, action, T, order>(state, op, registers, state.data_tlb A64_UTLB_ARGS);
    if constexpr (kind == Kind::LoadStoreExclusive) {
        if (step.reason == Stop::Undefined) [[unlikely]]
            step.address = current->GetStartPc(state);
    }
    return step;
}

template <Kind kind, NativeAtomic action = NativeAtomic::Generic, class T = void, unsigned order = 0>
constexpr HandlerBinding BindAtomicHandler() {
    constexpr DispatchPolicy policy{.wide = false, .may_replay = true, .may_exit = true};
    return {&DispatchWrapper<AtomicLogic<kind, action, T, order>, policy>};
}

#if FIBERCPU_AARCH64_SMP
template <Kind kind>
inline HandlerBinding LowerAtomic(const DecodedInstruction& op) {
    if constexpr (mem::ArmNativeScalars && std::endian::native == std::endian::little) {
        return SelectAtomic<kind>(NativeAtomicBinding(op), []<NativeAtomic action, class T, unsigned order> {
            return BindAtomicHandler<kind, action, T, order>();
        });
    }
    return BindAtomicHandler<kind>();
}
#endif

}  // namespace fiberish::aarch64::detail
