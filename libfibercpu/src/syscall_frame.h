#pragma once

#include <stdint.h>

// Internal optional syscall hook ABI. The frame lives only for the synchronous
// duration of the callback. Arguments and PC are input snapshots; only result
// and flags may be changed by the callback.
typedef struct {
    uint64_t pc_after;
    uint64_t arguments[6];
    uint64_t result;
    uint32_t number;
    uint32_t flags;
} X86_SyscallFrame;

enum { X86_SYSCALL_RESULT_VALID = 1u };

#ifdef __cplusplus
#include <cstddef>
static_assert(sizeof(X86_SyscallFrame) == 72);
static_assert(offsetof(X86_SyscallFrame, pc_after) == 0);
static_assert(offsetof(X86_SyscallFrame, arguments) == 8);
static_assert(offsetof(X86_SyscallFrame, result) == 56);
static_assert(offsetof(X86_SyscallFrame, number) == 64);
static_assert(offsetof(X86_SyscallFrame, flags) == 68);
#endif
