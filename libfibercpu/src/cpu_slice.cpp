#include "bindings.h"
#include "common.h"
#include "guest_round_stop.h"
#include "kernel_abi.g.h"
#if FIBERCPU_GUEST_AARCH64
#include "aarch64/aarch64.h"
#endif
#include "state.h"
#include "worker_defer.h"

using fiberish::EmuStatus;
using fiberish::WorkerCallbackDeferral;

namespace {

constexpr uint32_t kNativeServicesFlag = FIBER_CPU_SLICE_FLAG_NATIVE_SERVICES;
constexpr uint32_t kLocalFutexResumeFlag = FIBER_CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME;
constexpr uint32_t kAArch64CooperativeFlags =
    FIBER_CPU_SLICE_FLAG_STEPPING | FIBER_CPU_SLICE_FLAG_MIXED_OWNER | kLocalFutexResumeFlag | kNativeServicesFlag;
constexpr uint32_t kAArch64PlainFlags =
    FIBER_CPU_SLICE_FLAG_STEPPING | FIBER_CPU_SLICE_FLAG_SHARED_MEMORY | kNativeServicesFlag;
constexpr uint32_t kI386CooperativeFlags = FIBER_CPU_SLICE_FLAG_EXCLUSIVE_DATA | kNativeServicesFlag;

template <typename T>
T* HandleAs(uint64_t value) {
    return reinterpret_cast<T*>(static_cast<uintptr_t>(value));
}

template <typename T>
const T* ConstHandleAs(uint64_t value) {
    return reinterpret_cast<const T*>(static_cast<uintptr_t>(value));
}

bool IsAArch64Kind(uint32_t kind) {
    return kind == FIBER_CPU_SLICE_AARCH64_COOPERATIVE || kind == FIBER_CPU_SLICE_AARCH64_SOLO ||
           kind == FIBER_CPU_SLICE_AARCH64_PLAIN;
}

bool IsI386Kind(uint32_t kind) {
    return kind == FIBER_CPU_SLICE_I386_COOPERATIVE || kind == FIBER_CPU_SLICE_I386_OWNER_WINDOW ||
           kind == FIBER_CPU_SLICE_I386_RETRY || kind == FIBER_CPU_SLICE_I386_PLAIN ||
           kind == FIBER_CPU_SLICE_I386_STEP;
}

bool UsesStop(uint32_t kind) {
    return kind == FIBER_CPU_SLICE_AARCH64_COOPERATIVE || kind == FIBER_CPU_SLICE_AARCH64_SOLO ||
           kind == FIBER_CPU_SLICE_I386_COOPERATIVE || kind == FIBER_CPU_SLICE_I386_OWNER_WINDOW;
}

bool ValidHandle(uint64_t value) {
    if constexpr (sizeof(uintptr_t) < sizeof(uint64_t)) {
        return (value >> (sizeof(uintptr_t) * 8)) == 0;
    } else {
        (void)value;
        return true;
    }
}

void ResetResult(FiberCpuSliceResultV1* result) {
    if (!result) return;
    *result = {};
    result->size = sizeof(FiberCpuSliceResultV1);
    result->version = FIBER_CPU_SLICE_ABI_VERSION;
    result->exit = FIBER_CPU_SLICE_EXIT_FAILURE;
    result->fault_vector = -1;
    result->interrupt_vector = -1;
    result->i386_claim_request = UINT64_MAX;
}

// Activates per-execution callback deferral without touching the installed
// callbacks or any global. The previous state is restored even on rejection.
struct ScopedWorkerDeferral {
    EmuState* state;
    WorkerCallbackDeferral previous;
    EmuState* previous_thread_state;

    ScopedWorkerDeferral(EmuState* target, bool aarch64, bool defer_callbacks, bool local_futex_resume)
        : state(target),
          previous(target->worker_deferral),
          previous_thread_state(fiberish::WorkerDeferSwapThreadState(target)) {
        state->worker_deferral = {};
        state->worker_deferral.active = defer_callbacks;
        state->worker_deferral.aarch64 = aarch64;
        state->worker_deferral.tracking_work = true;
        state->worker_deferral.local_futex_resume = local_futex_resume;
    }

    ~ScopedWorkerDeferral() {
        state->worker_deferral = previous;
        fiberish::WorkerDeferSwapThreadState(previous_thread_state);
    }
};

void EchoRequest(const FiberCpuSliceRequestV1* request, FiberCpuSliceResultV1* result) {
    result->task = request->task;
    result->dispatch_generation = request->dispatch_generation;
    result->address_space_generation = request->address_space_generation;
    result->lane = request->lane;
    result->pinned_cpu = request->pinned_cpu;
}

uint64_t ReadPc(EmuState* state, uint32_t kind) {
    if (IsAArch64Kind(kind)) {
#if FIBERCPU_GUEST_AARCH64
        return state->arm ? state->arm->pc : 0;
#else
        return 0;
#endif
    }
#if FIBERCPU_GUEST_I386
    return state->ctx.eip;
#else
    return 0;
#endif
}

void FillOutcome(EmuState* state, const FiberCpuSliceRequestV1* request, FiberCpuSliceResultV1* result,
                 bool kernel_used, const WorkerCallbackDeferral& deferred, uint64_t ticket_before = 0,
                 uint64_t woken_before = 0) {
    result->status = static_cast<uint32_t>(state->status);
    const uint8_t fault_vector =
        deferred.fault_pending ? static_cast<uint8_t>(deferred.fault_vector) : state->fault_vector;
    result->fault_vector = fault_vector == 0xFF ? -1 : static_cast<int32_t>(fault_vector);
    result->pc = ReadPc(state, request->kind);
    result->fault_address = deferred.fault_pending
                                ? deferred.fault_address
                                : (IsAArch64Kind(request->kind) ? state->arm_fault_address : state->fault_addr);
    result->interrupt_vector = deferred.interrupt_pending ? static_cast<int32_t>(deferred.interrupt_vector) : -1;
    result->interrupt_pc = deferred.interrupt_pending ? deferred.interrupt_pc : 0;
    result->fault_access = deferred.fault_pending ? deferred.fault_access : 0;
    result->fault_pc = deferred.fault_pending ? deferred.fault_pc : 0;
    result->deferred_interrupts = deferred.deferred_interrupts;
    result->deferred_faults = deferred.deferred_faults;
    result->deferred_mem_hooks = deferred.deferred_mem_hooks;
    result->deferred_logs = deferred.deferred_logs;
    result->consumed_work =
        deferred.consumed_work > UINT32_MAX ? UINT32_MAX : static_cast<uint32_t>(deferred.consumed_work);

    const bool stop_used = UsesStop(request->kind);
    AArch64_RoundStop* stop = stop_used ? HandleAs<AArch64_RoundStop>(request->stop) : nullptr;
    if (stop) result->stop_requested = stop->requested.load(std::memory_order_relaxed);

#if FIBERCPU_I386_SMP
    if (IsI386Kind(request->kind)) result->i386_claim_request = X86_ParallelPrivateClaimRequest(state);
    if (request->kind == FIBER_CPU_SLICE_I386_COOPERATIVE) {
        if (X86_ParallelOwnerRetryRequested(state) != 0) result->flags |= FIBER_CPU_SLICE_RESULT_OWNER_RETRY;
        if (X86_ParallelCross16OwnerReplay(state) != 0) result->flags |= FIBER_CPU_SLICE_RESULT_OWNER_REPLAY;
    }
#endif

    bool kernel_wait = false;
    bool kernel_wake = false;
    if (kernel_used && request->kernel_round != 0) {
        const auto* round = ConstHandleAs<KernelRound>(request->kernel_round);
        kernel_wait = round->ticket != ticket_before;
        kernel_wake = static_cast<uint64_t>(round->woken) != woken_before;
    }

    const EmuStatus status = state->status;
    if (status == EmuStatus::Fault || deferred.fault_pending) {
        result->exit = FIBER_CPU_SLICE_EXIT_FAULT;
    } else if (deferred.interrupt_pending) {
        result->exit = FIBER_CPU_SLICE_EXIT_SERVICE;
    } else if (request->kind == FIBER_CPU_SLICE_I386_COOPERATIVE &&
               (result->flags & FIBER_CPU_SLICE_RESULT_OWNER_RETRY) != 0) {
        result->exit = FIBER_CPU_SLICE_EXIT_SERVICE;
    } else if (status == EmuStatus::Yield) {
        if (kernel_used && kernel_wait)
            result->exit = FIBER_CPU_SLICE_EXIT_WAIT;
        else if (kernel_used && kernel_wake)
            result->exit = FIBER_CPU_SLICE_EXIT_SERVICE;
        else if (deferred.browser_service_pending)
            result->exit = FIBER_CPU_SLICE_EXIT_SERVICE;
        else
            result->exit = FIBER_CPU_SLICE_EXIT_YIELD;
    } else if (deferred.browser_stop_pending || (result->stop_requested & fiberish::kGuestRoundUrgentIngress) != 0) {
        result->exit = FIBER_CPU_SLICE_EXIT_STOP;
    } else if ((result->stop_requested & fiberish::kGuestRoundServiceStop) != 0 || status == EmuStatus::CachePressure) {
        result->exit = FIBER_CPU_SLICE_EXIT_SERVICE;
    } else {
        result->exit = FIBER_CPU_SLICE_EXIT_BUDGET;
    }
}

bool KindSupported(uint32_t kind, bool kernel_entry) {
    switch (kind) {
        case FIBER_CPU_SLICE_AARCH64_COOPERATIVE:
#if FIBERCPU_AARCH64_SMP && FIBERCPU_GUEST_AARCH64
#if FIBERCPU_BROWSER_SMP
            return !kernel_entry;
#else
            return true;
#endif
#else
            (void)kernel_entry;
            return false;
#endif
        case FIBER_CPU_SLICE_AARCH64_SOLO:
#if FIBERCPU_AARCH64_SMP && FIBERCPU_GUEST_AARCH64
            return !kernel_entry;
#else
            (void)kernel_entry;
            return false;
#endif
        case FIBER_CPU_SLICE_AARCH64_PLAIN:
#if FIBERCPU_GUEST_AARCH64
            return !kernel_entry;
#else
            (void)kernel_entry;
            return false;
#endif
        case FIBER_CPU_SLICE_I386_COOPERATIVE:
        case FIBER_CPU_SLICE_I386_OWNER_WINDOW:
        case FIBER_CPU_SLICE_I386_RETRY:
#if FIBERCPU_I386_SMP && FIBERCPU_GUEST_I386
            return !kernel_entry;
#else
            (void)kernel_entry;
            return false;
#endif
        case FIBER_CPU_SLICE_I386_PLAIN:
        case FIBER_CPU_SLICE_I386_STEP:
#if FIBERCPU_GUEST_I386
            return !kernel_entry;
#else
            (void)kernel_entry;
            return false;
#endif
        default:
            (void)kernel_entry;
            return false;
    }
}

// Pure request validation. Must never dereference any handle, so malformed
// requests (including cpu == 1 in tests) are rejected before state is read.
bool ValidateRequest(const FiberCpuSliceRequestV1* request) {
    if (request->size != sizeof(FiberCpuSliceRequestV1) || request->version != FIBER_CPU_SLICE_ABI_VERSION)
        return false;
    if (!ValidHandle(request->cpu) || !ValidHandle(request->stop) || !ValidHandle(request->kernel_enter) ||
        !ValidHandle(request->kernel_task) || !ValidHandle(request->kernel_futex) ||
        !ValidHandle(request->kernel_round))
        return false;
    if (request->cpu == 0) return false;

    const uint32_t kind = request->kind;
    const uint32_t flags = request->flags;
    const bool has_kernel_any = request->kernel_enter != 0 || request->kernel_task != 0 || request->kernel_futex != 0 ||
                                request->kernel_round != 0;
    if (!KindSupported(kind, request->kernel_enter != 0)) return false;
#if defined(__EMSCRIPTEN__) || FIBERCPU_BROWSER_SMP
    if ((flags & kNativeServicesFlag) != 0) return false;
#endif
    if ((flags & kLocalFutexResumeFlag) != 0 &&
        (kind != FIBER_CPU_SLICE_AARCH64_COOPERATIVE ||
         (flags & (FIBER_CPU_SLICE_FLAG_STEPPING | FIBER_CPU_SLICE_FLAG_MIXED_OWNER)) != 0))
        return false;

    if (has_kernel_any) {
        if (kind != FIBER_CPU_SLICE_AARCH64_COOPERATIVE || request->kernel_enter == 0 || request->kernel_task == 0 ||
            request->kernel_futex == 0 || request->kernel_round == 0)
            return false;
        if ((flags & (FIBER_CPU_SLICE_FLAG_STEPPING | FIBER_CPU_SLICE_FLAG_MIXED_OWNER)) != 0) return false;
    }

    switch (kind) {
        case FIBER_CPU_SLICE_AARCH64_COOPERATIVE:
            if ((flags & ~kAArch64CooperativeFlags) != 0) return false;
            if (request->budget == 0 || request->stop == 0 || request->lane_count < 2 || request->lane_count > 64 ||
                request->lane >= request->lane_count || request->cache_lane >= request->lane_count)
                return false;
            break;
        case FIBER_CPU_SLICE_AARCH64_SOLO:
            if ((flags & ~kNativeServicesFlag) != 0 || request->budget == 0 || request->stop == 0) return false;
            break;
        case FIBER_CPU_SLICE_AARCH64_PLAIN:
            if ((flags & ~kAArch64PlainFlags) != 0 || request->budget == 0) return false;
            break;
        case FIBER_CPU_SLICE_I386_COOPERATIVE:
            if ((flags & ~kI386CooperativeFlags) != 0) return false;
            if (request->budget == 0 || request->stop == 0 || request->lane_count < 2 || request->lane_count > 64 ||
                request->lane >= request->lane_count)
                return false;
            break;
        case FIBER_CPU_SLICE_I386_OWNER_WINDOW:
            if ((flags & ~kNativeServicesFlag) != 0 || request->budget == 0 || request->stop == 0) return false;
            break;
        case FIBER_CPU_SLICE_I386_RETRY:
        case FIBER_CPU_SLICE_I386_STEP:
            if ((flags & ~kNativeServicesFlag) != 0) return false;
            break;
        case FIBER_CPU_SLICE_I386_PLAIN:
            if ((flags & ~kNativeServicesFlag) != 0 || request->budget == 0) return false;
            break;
        default:
            return false;
    }

    if (IsI386Kind(kind)) {
        if (request->lane_count < 1 || request->lane_count > 64 || request->lane >= request->lane_count) return false;
    }
    return true;
}

}  // namespace

extern "C" {

int32_t FiberCpu_RunSliceV1(const FiberCpuSliceRequestV1* request, FiberCpuSliceResultV1* result) {
    if (!result) return 0;
    ResetResult(result);
    if (!request) return 0;
    if (request->size != sizeof(FiberCpuSliceRequestV1) || request->version != FIBER_CPU_SLICE_ABI_VERSION) return 0;
    if (!ValidateRequest(request)) return 0;
    EchoRequest(request, result);

    auto* state = HandleAs<EmuState>(request->cpu);
    const uint32_t kind = request->kind;
    const uint32_t flags = request->flags;
    const uint64_t budget = request->budget;
    const bool stepping = (flags & FIBER_CPU_SLICE_FLAG_STEPPING) != 0;
    bool accepted = false;
    bool kernel_used = false;
    uint64_t ticket_before = 0;
    uint64_t woken_before = 0;
    const bool native_services = (flags & kNativeServicesFlag) != 0;
    const bool local_futex_resume = (flags & kLocalFutexResumeFlag) != 0;
    ScopedWorkerDeferral deferral_scope(state, IsAArch64Kind(kind), !native_services, local_futex_resume);

    switch (kind) {
        case FIBER_CPU_SLICE_AARCH64_COOPERATIVE: {
#if FIBERCPU_AARCH64_SMP && FIBERCPU_GUEST_AARCH64
            auto* stop = HandleAs<AArch64_RoundStop>(request->stop);
            if (request->kernel_enter != 0) {
#if !FIBERCPU_BROWSER_SMP
                const auto* kernel_round = ConstHandleAs<KernelRound>(request->kernel_round);
                ticket_before = kernel_round->ticket;
                woken_before = kernel_round->woken;
                const auto enter = reinterpret_cast<AArch64_KernelEntry>(static_cast<uintptr_t>(request->kernel_enter));
                const int rc = AArch64_RunKernelSlice(
                    state, budget, static_cast<int>(request->cache_lane), static_cast<int>(request->lane_count), stop,
                    enter, ConstHandleAs<void>(request->kernel_task), ConstHandleAs<void>(request->kernel_futex),
                    HandleAs<void>(request->kernel_round));
                accepted = rc != 0;
                kernel_used = accepted;
#else
                return 0;
#endif
            } else {
                const int rc =
                    AArch64_RunCooperativeSlice(state, budget, stepping ? 1 : 0, static_cast<int>(request->cache_lane),
                                                static_cast<int>(request->lane_count),
                                                (flags & FIBER_CPU_SLICE_FLAG_MIXED_OWNER) != 0 ? 1 : 0, stop);
                accepted = stepping ? rc >= 0 : rc != 0;
            }
#else
            return 0;
#endif
            break;
        }
        case FIBER_CPU_SLICE_AARCH64_SOLO: {
#if FIBERCPU_AARCH64_SMP && FIBERCPU_GUEST_AARCH64
            auto* stop = HandleAs<AArch64_RoundStop>(request->stop);
            accepted = AArch64_RunInterruptibleSoloSlice(state, budget, stop) != 0;
#else
            return 0;
#endif
            break;
        }
        case FIBER_CPU_SLICE_AARCH64_PLAIN: {
#if FIBERCPU_GUEST_AARCH64
            const int rc = AArch64_RunSliceWithMemoryMode(state, budget, stepping ? 1 : 0,
                                                          (flags & FIBER_CPU_SLICE_FLAG_SHARED_MEMORY) != 0 ? 1 : 0);
            accepted = stepping ? rc >= 0 : rc != 0;
#else
            return 0;
#endif
            break;
        }
        case FIBER_CPU_SLICE_I386_COOPERATIVE: {
#if FIBERCPU_I386_SMP && FIBERCPU_GUEST_I386
            auto* stop = HandleAs<GuestSmp_RoundStop>(request->stop);
            const int rc = (flags & FIBER_CPU_SLICE_FLAG_EXCLUSIVE_DATA) != 0
                               ? X86_RunCooperativeSliceExclusive(state, budget, static_cast<int>(request->lane),
                                                                  static_cast<int>(request->lane_count), stop)
                               : X86_RunCooperativeSlice(state, budget, static_cast<int>(request->lane),
                                                         static_cast<int>(request->lane_count), stop);
            accepted = rc != 0;
#else
            return 0;
#endif
            break;
        }
        case FIBER_CPU_SLICE_I386_OWNER_WINDOW: {
#if FIBERCPU_I386_SMP && FIBERCPU_GUEST_I386
            X86_SetVirtualCpuTopology(state, request->lane, request->lane_count);
            auto* stop = HandleAs<GuestSmp_RoundStop>(request->stop);
            accepted = X86_RunI386OwnerWindow(state, budget, stop) != 0;
#else
            return 0;
#endif
            break;
        }
        case FIBER_CPU_SLICE_I386_RETRY: {
#if FIBERCPU_I386_SMP && FIBERCPU_GUEST_I386
            X86_SetVirtualCpuTopology(state, request->lane, request->lane_count);
            const int rc = X86_RetryCooperativeInstruction(state);
            accepted = rc >= 0;
#else
            return 0;
#endif
            break;
        }
        case FIBER_CPU_SLICE_I386_PLAIN: {
#if FIBERCPU_GUEST_I386
#if FIBERCPU_I386_SMP
            X86_SetVirtualCpuTopology(state, request->lane, request->lane_count);
#endif
            accepted = X86_Run(state, 0, budget) != 0;
#else
            return 0;
#endif
            break;
        }
        case FIBER_CPU_SLICE_I386_STEP: {
#if FIBERCPU_GUEST_I386
#if FIBERCPU_I386_SMP
            X86_SetVirtualCpuTopology(state, request->lane, request->lane_count);
#endif
            const int rc = X86_Step(state);
            accepted = rc >= 0;
#else
            return 0;
#endif
            break;
        }
        default:
            return 0;
    }

    if (!accepted) {
        result->exit = FIBER_CPU_SLICE_EXIT_FAILURE;
        return 0;
    }
    FillOutcome(state, request, result, kernel_used, state->worker_deferral, ticket_before, woken_before);
    return 1;
}

FiberCpuSliceEntryV1 FiberCpu_SliceEntryV1(uint32_t version, uint32_t request_size, uint32_t result_size) {
    if (version != FIBER_CPU_SLICE_ABI_VERSION || request_size != sizeof(FiberCpuSliceRequestV1) ||
        result_size != sizeof(FiberCpuSliceResultV1))
        return nullptr;
    return &FiberCpu_RunSliceV1;
}

}  // extern "C"
