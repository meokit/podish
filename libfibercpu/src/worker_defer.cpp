#include "worker_defer.h"
#if FIBERCPU_GUEST_AARCH64
#include "aarch64/aarch64.h"
#endif
#include "state.h"

namespace fiberish {

namespace {
thread_local EmuState* g_worker_thread_state = nullptr;

uint64_t CurrentPc(EmuState* state) {
    if (state->worker_deferral.aarch64) {
#if FIBERCPU_GUEST_AARCH64
        return state->arm ? state->arm->pc : 0;
#else
        return 0;
#endif
    }
    return state->ctx.eip;
}
}  // namespace

bool WorkerDeferActive(const EmuState* state) { return state && state->worker_deferral.active; }

void WorkerAddConsumedWork(EmuState* state, uint64_t work) {
    if (!state || !state->worker_deferral.tracking_work || work == 0) return;
    auto& total = state->worker_deferral.consumed_work;
    total = work >= UINT64_MAX - total ? UINT64_MAX : total + work;
}

bool WorkerDeferInterrupt(EmuState* state, uint8_t vector) {
    if (!WorkerDeferActive(state)) return false;
    auto& deferred = state->worker_deferral;
    ++deferred.deferred_interrupts;
    if (!deferred.interrupt_pending) {
        deferred.interrupt_pending = true;
        deferred.interrupt_vector = vector;
        deferred.interrupt_pc = CurrentPc(state);
    }
    state->status = EmuStatus::Yield;
    return true;
}

bool WorkerDeferFault(EmuState* state, uint32_t access, uint64_t address) {
    if (!WorkerDeferActive(state)) return false;
    auto& deferred = state->worker_deferral;
    ++deferred.deferred_faults;
    if (!deferred.fault_pending) {
        deferred.fault_pending = true;
        deferred.fault_vector = state->fault_vector;
        deferred.fault_access = access;
        deferred.fault_address = address;
        deferred.fault_pc = CurrentPc(state);
    }
    state->status = EmuStatus::Fault;
    return true;
}

void WorkerDeferMemHook(EmuState* state) {
    if (WorkerDeferActive(state)) ++state->worker_deferral.deferred_mem_hooks;
}

void WorkerDeferLog(EmuState* state) {
    if (WorkerDeferActive(state)) ++state->worker_deferral.deferred_logs;
}

bool WorkerDeferGlobalLog() {
    auto* state = g_worker_thread_state;
    if (!WorkerDeferActive(state)) return false;
    ++state->worker_deferral.deferred_logs;
    return true;
}

EmuState* WorkerDeferSwapThreadState(EmuState* state) {
    auto* previous = g_worker_thread_state;
    g_worker_thread_state = state;
    return previous;
}

}  // namespace fiberish
