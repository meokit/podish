#pragma once

#include <stdint.h>

// The CPU borrows this interface for a single cooperative slice. No pointer
// is stored on EmuState, copied by clone, or carried across a round boundary.
// A null word probes readability only. The callback cannot fault in pages.
typedef int (*AArch64_KernelRead)(void* cpu, uint64_t address, uint32_t* word);
typedef int (*AArch64_KernelEntry)(const void* task, const void* futex, void* round, void* cpu, AArch64_KernelRead read,
                                   uint64_t pc_after, const uint64_t* x, uint64_t* result);

enum {
    ARM_KERNEL_FALLBACK = 0,
    ARM_KERNEL_RETURN = 1,
    ARM_KERNEL_PARK = 2,
    ARM_KERNEL_WAKE = 3,
};

struct AArch64_Kernel {
    AArch64_KernelEntry enter;
    const void* task;
    const void* futex;
    void* round;
};
