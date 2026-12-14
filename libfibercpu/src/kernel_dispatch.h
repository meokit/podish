#pragma once

#include "kernel_abi.g.h"

#if FIBERCPU_BROWSER_SMP
// The Rust dispatcher borrows this lane's snapshot and x0..x8 for this SVC
// only. Commit the separate result slot only on ARM_KERNEL_RETURN or WAKE.
#ifdef __cplusplus
extern "C"
#endif
    int32_t fk_browser_svc(BrowserKernel* context, uint64_t pc_after, const uint64_t* x, uint64_t* result);
#endif

// The CPU borrows this interface for a single cooperative slice. No pointer
// is stored on EmuState, copied by clone, or carried across a round boundary.
// A null word probes readability only. The callback cannot fault in pages.
typedef int (*AArch64_KernelRead)(void* cpu, uint64_t address, uint32_t* word);
typedef int (*AArch64_KernelEntry)(const void* task, const void* futex, void* round, void* cpu, AArch64_KernelRead read,
                                   uint64_t pc_after, const uint64_t* x, uint64_t* result);

struct AArch64_Kernel {
    AArch64_KernelEntry enter;
    const void* task;
    const void* futex;
    void* round;
};
