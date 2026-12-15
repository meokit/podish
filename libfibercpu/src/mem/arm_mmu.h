#pragma once

#include "mem/tlb.h"
#include "mem/tlb_api.h"

namespace fiberish {
struct EmuState;

namespace mem {

using ArmFaultHandler = int (*)(EmuState*, uint64_t, int, void*);
using ArmMemHook = void (*)(EmuState*, uint64_t, uint32_t, int, uint64_t, void*);

// Keep i386's inline MMU and EmuState member offsets intact.
struct ArmMmuRuntime {
    SoftTlb tlb;
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
    ArmFlatTlb flat_tlb;
#endif
    FkTlbCursorV1 tlb_cursor{};
    ArmFaultHandler fault_handler = nullptr;
    void* fault_userdata = nullptr;
    ArmMemHook mem_hook = nullptr;
    void* mem_userdata = nullptr;
#if FIBERCPU_AARCH64_SMP
    Property callback_fault_permission = Property::None;
    bool shared_memory = true;
#if FIBERCPU_BROWSER_SMP
    bool wasm_atomic_tags = false;
#endif
#else
    static constexpr bool shared_memory = true;
#endif
};

}  // namespace mem
}  // namespace fiberish
