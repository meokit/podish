#pragma once

#include <stddef.h>
#include <stdint.h>

// Versioned bounded-CPU-slice C ABI shared by Native and the future Browser
// adapter. Every field is fixed-width and no host pointer is stored verbatim,
// so the layout is identical on wasm32 and native targets.
#define FIBER_CPU_SLICE_ABI_VERSION 1u
#define FIBER_CPU_SLICE_REQUEST_SIZE 112u
#define FIBER_CPU_SLICE_RESULT_SIZE 144u

#ifdef __cplusplus
extern "C" {
#endif

typedef enum FiberCpuSliceKind {
    FIBER_CPU_SLICE_AARCH64_COOPERATIVE = 1,
    FIBER_CPU_SLICE_AARCH64_SOLO = 2,
    FIBER_CPU_SLICE_AARCH64_PLAIN = 3,
    FIBER_CPU_SLICE_I386_COOPERATIVE = 4,
    FIBER_CPU_SLICE_I386_OWNER_WINDOW = 5,
    FIBER_CPU_SLICE_I386_RETRY = 6,
    FIBER_CPU_SLICE_I386_PLAIN = 7,
    FIBER_CPU_SLICE_I386_STEP = 8
} FiberCpuSliceKind;

enum {
    FIBER_CPU_SLICE_FLAG_STEPPING = 1u << 0,
    FIBER_CPU_SLICE_FLAG_SHARED_MEMORY = 1u << 1,
    FIBER_CPU_SLICE_FLAG_MIXED_OWNER = 1u << 2,
    FIBER_CPU_SLICE_FLAG_EXCLUSIVE_DATA = 1u << 3,
    FIBER_CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME = 1u << 4,  // AARCH64_COOPERATIVE only; STEPPING/MIXED_OWNER clear
    FIBER_CPU_SLICE_FLAG_NATIVE_SERVICES = 1u << 5,     // Native only; invoke installed handlers as events
};

enum {
    FIBER_CPU_SLICE_RESULT_OWNER_RETRY = 1u << 0,
    FIBER_CPU_SLICE_RESULT_OWNER_REPLAY = 1u << 1,
};

typedef enum FiberCpuSliceExit {
    FIBER_CPU_SLICE_EXIT_BUDGET = 0,
    FIBER_CPU_SLICE_EXIT_YIELD = 1,
    FIBER_CPU_SLICE_EXIT_FAULT = 2,
    FIBER_CPU_SLICE_EXIT_SERVICE = 3,
    FIBER_CPU_SLICE_EXIT_WAIT = 4,
    FIBER_CPU_SLICE_EXIT_STOP = 5,
    FIBER_CPU_SLICE_EXIT_FAILURE = 6
} FiberCpuSliceExit;

// All opaque handles are pointer values encoded as uintptr_t. Lifetimes:
// the CPU state, stop flag, scheduler metadata, kernel entry and Rust kernel
// objects are borrowed only for the synchronous entry call; none is stored on
// EmuState or retained across a round.
typedef struct FiberCpuSliceRequestV1 {
    uint32_t size;                      // sizeof(FiberCpuSliceRequestV1) == 112
    uint32_t version;                   // FIBER_CPU_SLICE_ABI_VERSION == 1
    uint32_t kind;                      // FiberCpuSliceKind
    uint32_t flags;                     // FIBER_CPU_SLICE_FLAG_*
    uint64_t cpu;                       // EmuState*
    uint64_t stop;                      // AArch64_RoundStop* / GuestSmp_RoundStop*
    uint64_t task;                      // opaque scheduler task identity, echoed
    uint64_t dispatch_generation;       // echoed
    uint64_t address_space_generation;  // echoed
    uint64_t budget;                    // maximum guest instructions
    uint32_t lane;                      // physical lane index in [0, lane_count)
    uint32_t lane_count;                // lanes in the round / i386 topology
    uint32_t cache_lane;                // AArch64 JIT/cache lane
    uint32_t pinned_cpu;                // scheduler-selected CPU index, echoed
    uint64_t kernel_enter;              // AArch64_KernelEntry encoded as uintptr_t, 0 disables
    uint64_t kernel_task;               // opaque Rust Task* for kernel_enter
    uint64_t kernel_futex;              // opaque Rust futex table for kernel_enter
    uint64_t kernel_round;              // opaque KernelRound* / Rust Round*
} FiberCpuSliceRequestV1;

typedef struct FiberCpuSliceResultV1 {
    uint32_t size;           // written as sizeof(FiberCpuSliceResultV1) == 144
    uint32_t version;        // written as FIBER_CPU_SLICE_ABI_VERSION == 1
    uint32_t exit;           // FiberCpuSliceExit
    uint32_t status;         // raw EmuStatus
    uint32_t flags;          // FIBER_CPU_SLICE_RESULT_*
    int32_t fault_vector;    // -1 when none
    uint64_t pc;             // architectural PC after the slice
    uint64_t fault_address;  // target fault address
    uint64_t task;
    uint64_t dispatch_generation;
    uint64_t address_space_generation;
    uint32_t lane;
    uint32_t pinned_cpu;
    uint32_t stop_requested;       // raw GuestSmp_RoundStop requested bits
    uint32_t consumed_work;        // saturating CPU budget units charged across this slice
    int32_t interrupt_vector;      // deferred interrupt/service vector, -1 when none
    uint32_t fault_access;         // 1=write, 2=execute, 4=restartable (0=read)
    uint64_t fault_pc;             // exact retry PC captured at the deferred fault
    uint64_t interrupt_pc;         // exact PC captured at the deferred interrupt (advanced for SVC)
    uint64_t deferred_interrupts;  // managed interrupt hooks suppressed during this slice
    uint64_t deferred_faults;      // managed fault hooks suppressed during this slice
    uint64_t deferred_mem_hooks;   // managed memory hooks suppressed during this slice
    uint64_t deferred_logs;        // managed log callbacks suppressed during this slice
    uint64_t i386_claim_request;   // X86_ParallelPrivateClaimRequest value or UINT64_MAX
} FiberCpuSliceResultV1;

// Returns 1 when the request ran (including guest yield/fault/service) and 0
// when rejected or re-entered. On 0, result->exit is FAILURE.
typedef int32_t (*FiberCpuSliceEntryV1)(const FiberCpuSliceRequestV1* request, FiberCpuSliceResultV1* result);

int32_t FiberCpu_RunSliceV1(const FiberCpuSliceRequestV1* request, FiberCpuSliceResultV1* result);
// Returns &FiberCpu_RunSliceV1 only for version 1 and exact request/result sizes.
FiberCpuSliceEntryV1 FiberCpu_SliceEntryV1(uint32_t version, uint32_t request_size, uint32_t result_size);

#ifdef __cplusplus
}  // extern "C"
#endif

#if defined(__cplusplus)
static_assert(sizeof(FiberCpuSliceRequestV1) == FIBER_CPU_SLICE_REQUEST_SIZE);
static_assert(offsetof(FiberCpuSliceRequestV1, size) == 0);
static_assert(offsetof(FiberCpuSliceRequestV1, version) == 4);
static_assert(offsetof(FiberCpuSliceRequestV1, kind) == 8);
static_assert(offsetof(FiberCpuSliceRequestV1, flags) == 12);
static_assert(offsetof(FiberCpuSliceRequestV1, cpu) == 16);
static_assert(offsetof(FiberCpuSliceRequestV1, stop) == 24);
static_assert(offsetof(FiberCpuSliceRequestV1, task) == 32);
static_assert(offsetof(FiberCpuSliceRequestV1, dispatch_generation) == 40);
static_assert(offsetof(FiberCpuSliceRequestV1, address_space_generation) == 48);
static_assert(offsetof(FiberCpuSliceRequestV1, budget) == 56);
static_assert(offsetof(FiberCpuSliceRequestV1, lane) == 64);
static_assert(offsetof(FiberCpuSliceRequestV1, lane_count) == 68);
static_assert(offsetof(FiberCpuSliceRequestV1, cache_lane) == 72);
static_assert(offsetof(FiberCpuSliceRequestV1, pinned_cpu) == 76);
static_assert(offsetof(FiberCpuSliceRequestV1, kernel_enter) == 80);
static_assert(offsetof(FiberCpuSliceRequestV1, kernel_task) == 88);
static_assert(offsetof(FiberCpuSliceRequestV1, kernel_futex) == 96);
static_assert(offsetof(FiberCpuSliceRequestV1, kernel_round) == 104);
static_assert(sizeof(FiberCpuSliceResultV1) == FIBER_CPU_SLICE_RESULT_SIZE);
static_assert(offsetof(FiberCpuSliceResultV1, size) == 0);
static_assert(offsetof(FiberCpuSliceResultV1, version) == 4);
static_assert(offsetof(FiberCpuSliceResultV1, exit) == 8);
static_assert(offsetof(FiberCpuSliceResultV1, status) == 12);
static_assert(offsetof(FiberCpuSliceResultV1, flags) == 16);
static_assert(offsetof(FiberCpuSliceResultV1, fault_vector) == 20);
static_assert(offsetof(FiberCpuSliceResultV1, pc) == 24);
static_assert(offsetof(FiberCpuSliceResultV1, fault_address) == 32);
static_assert(offsetof(FiberCpuSliceResultV1, task) == 40);
static_assert(offsetof(FiberCpuSliceResultV1, dispatch_generation) == 48);
static_assert(offsetof(FiberCpuSliceResultV1, address_space_generation) == 56);
static_assert(offsetof(FiberCpuSliceResultV1, lane) == 64);
static_assert(offsetof(FiberCpuSliceResultV1, pinned_cpu) == 68);
static_assert(offsetof(FiberCpuSliceResultV1, stop_requested) == 72);
static_assert(offsetof(FiberCpuSliceResultV1, consumed_work) == 76);
static_assert(offsetof(FiberCpuSliceResultV1, interrupt_vector) == 80);
static_assert(offsetof(FiberCpuSliceResultV1, fault_access) == 84);
static_assert(offsetof(FiberCpuSliceResultV1, fault_pc) == 88);
static_assert(offsetof(FiberCpuSliceResultV1, interrupt_pc) == 96);
static_assert(offsetof(FiberCpuSliceResultV1, deferred_interrupts) == 104);
static_assert(offsetof(FiberCpuSliceResultV1, deferred_faults) == 112);
static_assert(offsetof(FiberCpuSliceResultV1, deferred_mem_hooks) == 120);
static_assert(offsetof(FiberCpuSliceResultV1, deferred_logs) == 128);
static_assert(offsetof(FiberCpuSliceResultV1, i386_claim_request) == 136);
#elif defined(__STDC_VERSION__) && __STDC_VERSION__ >= 201112L
_Static_assert(sizeof(FiberCpuSliceRequestV1) == FIBER_CPU_SLICE_REQUEST_SIZE, "request ABI size");
_Static_assert(sizeof(FiberCpuSliceResultV1) == FIBER_CPU_SLICE_RESULT_SIZE, "result ABI size");
#endif
