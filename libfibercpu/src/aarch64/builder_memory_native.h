#pragma once

#include "aarch64/builder_memory.h"
#include "aarch64/memory.h"

namespace fiberish::aarch64::detail {

template <unsigned width, int operation, int mode, int shift, int vector, bool TouchesPin, TransferMode transfer>
struct NativeMemoryBuilder {
    State& state;
    const DecodedInstruction& op;
    uint64_t target;
#if FIBERCPU_AARCH64_MICRO_TLB
    uint64_t& utlb_tags;
    uintptr_t& utlb_addend;
#endif
#define A64_MEMORY_PIN(reg, slot) uint64_t& pin_##slot;
    FIBERCPU_AARCH64_FOR_EACH_PIN(A64_MEMORY_PIN)
#undef A64_MEMORY_PIN

    template <Kind kind>
    FIBERCPU_FORCE_INLINE StepResult memory() const {
        constexpr bool full_address_tag = transfer == TransferMode::Direct;
        if (!ProbeLoadStore<kind, width, operation, mode, shift, vector, TouchesPin, full_address_tag, transfer>(
                state, op, target, state.data_tlb A64_UTLB_ARGS A64_HANDLER_PIN_ARGS)) [[unlikely]]
            return {Stop::Replay};
        return {};
    }
};

template <Kind kind, unsigned width, int operation, int mode, int shift, int vector, bool TouchesPin,
          TransferMode transfer>
FIBERCPU_FORCE_INLINE StepResult BuildNativeMemory(State& state, const DecodedInstruction& op,
                                                   uint64_t target A64_UTLB_REF_PARAMS A64_HOT_PIN_REF) {
    NativeMemoryBuilder<width, operation, mode, shift, vector, TouchesPin, transfer> builder{
        state, op, target A64_UTLB_ARGS A64_HANDLER_PIN_ARGS};
    return BuildMemory<kind>(builder);
}

}  // namespace fiberish::aarch64::detail
