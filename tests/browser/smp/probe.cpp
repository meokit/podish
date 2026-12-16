// Same guest programs and fixed work on Native and Browser. Only the
// dispatch wrapper differs. Both run real translations of AArch64 code.
#include "../../native/tlb_bootstrap.h"
#include "bindings.h"
#include "guest_round_stop.h"

#undef NDEBUG
#include <array>
#include <atomic>
#include <cassert>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <semaphore>
#include <thread>

#ifdef __EMSCRIPTEN__
#include "../../native/tlb_api_test.h"
#include "browser_smp.h"
#include <emscripten/emscripten.h>
#include <pthread.h>

// clang-format off
using ProbeResumeCallback = void (*)(unsigned);
extern "C" void fiber_smp_probe_resume(unsigned handle);
extern "C" void fk_browser_pool_resume(uint32_t resume_id);
extern "C" void SmpProbeResumeThunk(unsigned handle) { fiber_smp_probe_resume(handle); }
extern "C" void SmpProbePumpResumeThunk(unsigned resume_id) { fk_browser_pool_resume(resume_id); }

EM_JS_DEPS(probe_pump_resume_deps, "$runtimeKeepalivePush,$runtimeKeepalivePop,$callUserCallback");
EM_JS(void, ProbeSchedulePumpResumeJs, (unsigned resume_id, ProbeResumeCallback cb), {
    var table = typeof wasmTable !== 'undefined' ? wasmTable : __indirect_function_table;
    var resume = table.get(cb);
    if (typeof resume !== 'function') return;
    runtimeKeepalivePush();
    setTimeout(function() {
        runtimeKeepalivePop();
        callUserCallback(function() { resume(resume_id); });
    }, 0);
});
extern "C" void SmpProbeSchedulePumpResume(unsigned resume_id) {
    ProbeSchedulePumpResumeJs(resume_id, SmpProbePumpResumeThunk);
}

EM_JS(void, ProbeInstallBlockListenerJs, (unsigned token, unsigned* words), {
    var key = words >>> 2;
    var listener = function(e) {
        var data = e.data;
        if (!data || data.fiberProbeBlockToken !== token) return;
        e.stopImmediatePropagation();
        if (data.fiberProbeRetire) {
            Atomics.store(HEAPU32, key + 4, 1);
        } else {
            var result = 0;
            if (data.fiberProbeModule instanceof WebAssembly.Module) {
                try { result = new WebAssembly.Instance(data.fiberProbeModule).exports.f() | 0; } catch (_) { result = -1; }
            }
            Atomics.store(HEAPU32, key + 3, result >>> 0);
            Atomics.store(HEAPU32, key + 4, 2);
        }
        self.removeEventListener('message', listener, true);
    };
    self.addEventListener('message', listener, true);
});

EM_JS(int, ProbePostModuleToPthreadJs, (unsigned thread, unsigned token, int kind), {
    if (typeof PThread === 'undefined' || !PThread.pthreads) return 0;
    var worker = PThread.pthreads[thread];
    if (!worker) return 0;
    if ((kind === 0 || kind === 2) && typeof globalThis !== 'undefined') {
        if (!globalThis.__fiberSmpProbeWorkers) globalThis.__fiberSmpProbeWorkers = new Map();
        globalThis.__fiberSmpProbeWorkers.set(token, worker);
    }
    if (kind === 2) {
        worker.postMessage({fiberProbeResumeToken: token, fiberProbeStop: true});
        return 1;
    }
    var bytes = new Uint8Array([0,97,115,109,1,0,0,0,1,5,1,96,0,1,127,3,2,1,0,7,5,1,1,102,0,0,10,6,1,4,0,65,42,11]);
    var module = new WebAssembly.Module(bytes);
    if (kind === 1)
        worker.postMessage({fiberProbeResumeToken: token, fiberProbeModule: module});
    else
        worker.postMessage({fiberProbeBlockToken: token, fiberProbeModule: module});
    return 1;
});

EM_JS(int, ProbePostLateModuleJs, (unsigned token), {
    var workers = globalThis.__fiberSmpProbeWorkers;
    var worker = workers && workers.get(token);
    if (workers) workers.delete(token);
    if (!worker) return 0;
    var bytes = new Uint8Array([0,97,115,109,1,0,0,0,1,5,1,96,0,1,127,3,2,1,0,7,5,1,1,102,0,0,10,6,1,4,0,65,42,11]);
    worker.postMessage({fiberProbeResumeToken: token, fiberProbeModule: new WebAssembly.Module(bytes)});
    return 1;
});

EM_JS(int, ProbeRetireBlockListenerJs, (unsigned token), {
    var workers = globalThis.__fiberSmpProbeWorkers;
    var worker = workers && workers.get(token);
    if (workers) workers.delete(token);
    if (!worker) return 0;
    worker.postMessage({fiberProbeBlockToken: token, fiberProbeRetire: true});
    return 1;
});

EM_JS(void, ProbeForgetWorkerJs, (unsigned token), {
    var workers = globalThis.__fiberSmpProbeWorkers;
    if (workers) workers.delete(token);
});

EM_JS(int, ProbeLivePthreadCountJs, (), {
    if (typeof PThread === 'undefined' || !PThread.pthreads) return -1;
    return Object.keys(PThread.pthreads).length;
});

EM_JS(void, ProbeCacheWorkerJs, (unsigned thread, unsigned token), {
    if (typeof PThread === 'undefined' || !PThread.pthreads) return;
    var worker = PThread.pthreads[thread];
    if (!worker) return;
    if (!globalThis.__fiberSmpProbeWorkers) globalThis.__fiberSmpProbeWorkers = new Map();
    globalThis.__fiberSmpProbeWorkers.set(token, worker);
});

EM_JS_DEPS(smp_probe_resume_deps, "$runtimeKeepalivePush,$runtimeKeepalivePop,$callUserCallback");
EM_JS(int, ProbeResumeArmJs, (unsigned token, int timeout_ms, unsigned* words, unsigned handle, ProbeResumeCallback cb), {
    var table = typeof wasmTable !== 'undefined' ? wasmTable : __indirect_function_table;
    var resume = table.get(cb);
    if (typeof resume !== 'function') return 0;
    var key = words >>> 2;
    var state = globalThis.__fiberSmpProbeResumeChannels;
    if (!state)
        state = globalThis.__fiberSmpProbeResumeChannels = {entries: new Map(), listener: null};
    if (!state.listener) {
        state.listener = function(e) {
            var data = e.data;
            if (!data || typeof data.fiberProbeResumeToken !== 'number') return;
            var entry = state.entries.get(data.fiberProbeResumeToken);
            if (!entry) return;
            e.stopImmediatePropagation();
            if (data.fiberProbeStop) {
                entry.finish(3, 0);
                return;
            }
            var result = 0;
            if (data.fiberProbeModule instanceof WebAssembly.Module) {
                try { result = new WebAssembly.Instance(data.fiberProbeModule).exports.f() | 0; } catch (_) { result = -1; }
            }
            entry.finish(1, result);
        };
        self.addEventListener('message', state.listener, true);
    }
    var done = false;
    var timer = 0;
    var entry = {
        finish: function(reason, moduleResult) {
            // Stale timers or listeners must not touch released Wasm memory:
            // only the currently registered generation may publish a result.
            if (done || state.entries.get(token) !== entry) return;
            done = true;
            if (timer) clearTimeout(timer);
            state.entries.delete(token);
            Atomics.store(HEAPU32, key + 2, reason >>> 0);
            Atomics.store(HEAPU32, key + 3, moduleResult >>> 0);
            runtimeKeepalivePop();
            callUserCallback(function() { resume(handle); });
        }
    };
    state.entries.set(token, entry);
    runtimeKeepalivePush();
    if (timeout_ms > 0) timer = setTimeout(function() { entry.finish(2, 0); }, timeout_ms);
    return 1;
});

extern "C" int SmpProbeResumeArm(unsigned token, int timeout_ms, unsigned* words, unsigned handle) {
    return ProbeResumeArmJs(token, timeout_ms, words, handle, SmpProbeResumeThunk);
}
extern "C" int SmpProbePostResumeModule(unsigned thread, unsigned token) {
    return ProbePostModuleToPthreadJs(thread, token, 1);
}
extern "C" int SmpProbePostResumeStop(unsigned thread, unsigned token) {
    return ProbePostModuleToPthreadJs(thread, token, 2);
}
extern "C" int SmpProbePostLateModule(unsigned token) {
    return ProbePostLateModuleJs(token);
}
extern "C" int SmpProbePostBlockModule(unsigned thread, unsigned token) {
    return ProbePostModuleToPthreadJs(thread, token, 0);
}
extern "C" int SmpProbeRetireBlockListener(unsigned token) {
    return ProbeRetireBlockListenerJs(token);
}
extern "C" void SmpProbeCacheWorker(unsigned thread, unsigned token) {
    ProbeCacheWorkerJs(thread, token);
}
extern "C" void SmpProbeForgetWorker(unsigned token) {
    ProbeForgetWorkerJs(token);
}
extern "C" void SmpProbeInstallBlockListener(unsigned token, unsigned* words) {
    ProbeInstallBlockListenerJs(token, words);
}
// clang-format on

struct ProbeLeaseRoute {
    uint64_t allowed;
    int32_t slot;
    int32_t rank;
};
static_assert(sizeof(ProbeLeaseRoute) == 16);

// Local mirror of the 48-byte Rust OwnedRoute wasm32 ABI.
struct ProbeOwnedLeaseRoute {
    uint64_t allowed;
    int32_t slot;
    int32_t rank;
    uint64_t epoch;
    uint64_t task;
    uint64_t state;
    int32_t tid;
    int32_t ready_slot;
};
static_assert(sizeof(ProbeOwnedLeaseRoute) == 48);
static_assert(offsetof(ProbeOwnedLeaseRoute, allowed) == 0);
static_assert(offsetof(ProbeOwnedLeaseRoute, slot) == 8);
static_assert(offsetof(ProbeOwnedLeaseRoute, rank) == 12);
static_assert(offsetof(ProbeOwnedLeaseRoute, epoch) == 16);
static_assert(offsetof(ProbeOwnedLeaseRoute, task) == 24);
static_assert(offsetof(ProbeOwnedLeaseRoute, state) == 32);
static_assert(offsetof(ProbeOwnedLeaseRoute, tid) == 40);
static_assert(offsetof(ProbeOwnedLeaseRoute, ready_slot) == 44);
static_assert(sizeof(BrowserLeasePlan) == 72, "BrowserLeasePlan wasm32 ABI");
static_assert(offsetof(BrowserLeasePlan, slot) == 40);
static_assert(offsetof(BrowserLeasePlan, next_work) == 56);
static_assert(sizeof(BrowserKernel) == 216, "BrowserKernel wasm32 ABI");
static_assert(sizeof(BrowserSmpSlice) == 264, "BrowserSmpSlice wasm32 ABI");
static_assert(offsetof(BrowserSmpSlice, kernel) == 32);
static_assert(offsetof(BrowserSmpSlice, continuation_limit) == 248);
static_assert(offsetof(BrowserSmpSlice, executed_lane) == 252);
static_assert(offsetof(BrowserSmpSlice, executed_work) == 256);
static_assert(offsetof(BrowserSmpSlice, round_max_us) == 260);

// Local test mirror of the shared 80-byte StopTraceV1 ABI. Production keeps
// its own definition; these asserts independently pin the wasm32 layout.
struct ProbeStopTraceV1 {
    uint32_t size;
    uint32_t version;
    uint32_t phase;
    uint32_t reason;
    uint64_t generation;
    uint64_t initial_active_mask;
    uint64_t observed_peer_mask;
    uint64_t remaining_ticket_mask;
    uint64_t duration_ns;
    uint32_t terminal_state;
    uint32_t failed;
    uint32_t observed_lane;
    int32_t logical_tid;
    uint32_t observed_stop_bits;
    uint32_t failed_lane;
};
constexpr uint32_t ProbeStopTraceVersion = 1;
constexpr uint32_t ProbeStopTraceSize = 80;
constexpr uint32_t ProbeStopTracePhaseRunning = 1;
constexpr uint32_t ProbeStopTracePhaseTerminal = 2;
constexpr uint32_t ProbeStopTraceReasonNone = 0;
constexpr uint32_t ProbeStopTraceReasonNormal = 1;
constexpr uint32_t ProbeStopTraceReasonService = 2;
constexpr uint32_t ProbeStopTraceReasonFaultReplay = 3;
constexpr uint32_t ProbeStopTraceReasonWait = 4;
constexpr uint32_t ProbeStopTraceReasonUrgent = 5;
constexpr uint32_t ProbeStopTraceReasonMode2 = 6;
constexpr uint32_t ProbeStopTraceReasonFailed = 7;
constexpr uint32_t ProbeStopTraceTerminalNone = 0;
constexpr uint32_t ProbeStopTraceTerminalSuccess = 1;
constexpr uint32_t ProbeStopTraceTerminalFailed = 2;
constexpr uint32_t ProbeStopTraceLaneNone = 0xffffffffu;
constexpr int32_t ProbeStopTraceTidNone = -1;
static_assert(sizeof(ProbeStopTraceV1) == ProbeStopTraceSize);
static_assert(alignof(ProbeStopTraceV1) == 8);
static_assert(offsetof(ProbeStopTraceV1, size) == 0);
static_assert(offsetof(ProbeStopTraceV1, version) == 4);
static_assert(offsetof(ProbeStopTraceV1, phase) == 8);
static_assert(offsetof(ProbeStopTraceV1, reason) == 12);
static_assert(offsetof(ProbeStopTraceV1, generation) == 16);
static_assert(offsetof(ProbeStopTraceV1, initial_active_mask) == 24);
static_assert(offsetof(ProbeStopTraceV1, observed_peer_mask) == 32);
static_assert(offsetof(ProbeStopTraceV1, remaining_ticket_mask) == 40);
static_assert(offsetof(ProbeStopTraceV1, duration_ns) == 48);
static_assert(offsetof(ProbeStopTraceV1, terminal_state) == 56);
static_assert(offsetof(ProbeStopTraceV1, failed) == 60);
static_assert(offsetof(ProbeStopTraceV1, observed_lane) == 64);
static_assert(offsetof(ProbeStopTraceV1, logical_tid) == 68);
static_assert(offsetof(ProbeStopTraceV1, observed_stop_bits) == 72);
static_assert(offsetof(ProbeStopTraceV1, failed_lane) == 76);

static ProbeStopTraceV1 ProbeStopTraceSentinel() {
    ProbeStopTraceV1 out{};
    std::memset(&out, 0xA5, sizeof(out));
    return out;
}
static bool ProbeStopTraceUnchanged(const ProbeStopTraceV1& out) {
    const auto* bytes = reinterpret_cast<const uint8_t*>(&out);
    for (size_t i = 0; i < sizeof(out); ++i)
        if (bytes[i] != 0xA5)
            return false;
    return true;
}
static bool ProbeStopTraceBytesUnchanged(const uint8_t* bytes, size_t size) {
    for (size_t i = 0; i < size; ++i)
        if (bytes[i] != 0xA5)
            return false;
    return true;
}

extern "C" {
void* fk_browser_pool_create(uint32_t lanes, const void* hooks, uint32_t* threads, int32_t* status);
int32_t fk_browser_pool_destroy(void* handle);
uint64_t fk_browser_pool_begin(void* handle, uint32_t active_mask, uint32_t count, size_t payload,
                               BrowserLeasePlan* plan, uint64_t dispatch_generation);
int32_t fk_browser_pool_advance(void* handle, uint64_t ticket, uint32_t mode);
int32_t fk_browser_pool_failed_lane(void* handle);
uint32_t fk_browser_pool_lanes(void* handle);
int32_t fk_browser_pool_set_stop_trace_v1(void* handle, uint32_t enabled);
int32_t fk_browser_pool_stop_trace_v1(void* handle, uint64_t ticket, void* out, uint32_t size);
int AArch64_SetBrowserStopTraceV1(BrowserSmpPool* pool, uint32_t enabled);
int AArch64_BrowserStopTraceV1(BrowserSmpPool* pool, uint64_t ticket, void* out, uint32_t size);
void* fk_leases_new();
void fk_leases_drop(void* leases);
uint64_t fk_leases_begin(void* leases, const ProbeLeaseRoute* routes, size_t count, uint64_t active);
uint64_t fk_leases_begin_owned(void* leases, void* coord, const ProbeOwnedLeaseRoute* routes, size_t count,
                               uint64_t active);
int32_t fk_leases_end(void* leases, uint64_t generation);
void* fk_process_new();
void fk_process_drop(void* process);
int32_t fk_process_write(void* process, int32_t field, int32_t value);
void* fk_exit_new();
void fk_exit_free(void* coord);
uint64_t fk_exit_group_register(void* coord, int32_t tgid);
uint64_t fk_exit_task_register_owned(void* coord, int32_t tid, int32_t tgid, uint64_t group_epoch, void* task);
int32_t fk_exit_task_close(void* coord, int32_t tid, uint64_t epoch);
void* fk_task_new(void* process, int32_t tid);
void fk_task_drop(void* task);
int32_t fk_task_ready_slot(void* task);
void* fk_ready_new();
void fk_ready_drop(void* queue);
int32_t fk_ready_push(void* queue, void* task);
uint64_t AArch64_BeginBrowserRound(BrowserSmpPool* pool, BrowserSmpSlice* slices, int count, uint32_t budget,
                                   uint32_t max_us, AArch64_RoundStop* stop, BrowserLeasePlan* plan);
int AArch64_AdvanceBrowserRound(BrowserSmpPool* pool, uint64_t ticket, uint32_t mode);
}

// Test-only synchronous convenience wrappers for existing strict raw/production
// cases. The shipping API is begin+advance; wrappers loop mode 1 through every
// completion until the submission reaches a terminal drained state.
static int ProbePoolRunSync(void* handle, uint32_t active_mask, uint32_t count, size_t payload, BrowserLeasePlan* plan,
                            uint64_t dispatch_generation) {
    const uint64_t ticket = fk_browser_pool_begin(handle, active_mask, count, payload, plan, dispatch_generation);
    if (!ticket)
        return 0;
    for (;;) {
        const int rc = fk_browser_pool_advance(handle, ticket, 1);
        if (rc == 0 || rc == 1)
            return rc;
        if (rc != 2 && rc != 3)
            return 0;
    }
}

static int ProbeRunBrowserRoundSync(BrowserSmpPool* pool, BrowserSmpSlice* slices, int count, uint32_t budget,
                                    uint32_t max_us, AArch64_RoundStop* stop, BrowserLeasePlan* plan) {
    const uint64_t ticket = AArch64_BeginBrowserRound(pool, slices, count, budget, max_us, stop, plan);
    if (!ticket)
        return 0;
    for (;;) {
        const int rc = AArch64_AdvanceBrowserRound(pool, ticket, 1);
        if (rc == 0 || rc == 1)
            return rc;
        if (rc != 2 && rc != 3)
            return 0;
    }
}

static unsigned ProbeThreadId() {
    return static_cast<unsigned>(reinterpret_cast<uintptr_t>(pthread_self()));
}

constexpr uint32_t ProbeBrowserAbiVersion = 2;
static BrowserSmpPool* ProbeCreateBrowserPool(int lanes) {
    return AArch64_CreateBrowserPoolChecked(lanes, ProbeBrowserAbiVersion,
                                            static_cast<uint32_t>(sizeof(BrowserSmpSlice)),
                                            static_cast<uint32_t>(sizeof(BrowserKernel)));
}

struct ProbeIndependentGate {
    static constexpr uint32_t MaxLanes = 4;
    std::atomic<uint32_t> execute[MaxLanes];
    std::atomic<unsigned> thread[MaxLanes][2];
    // Each lane reads only its own target slot. Rust writes executed_lane/work
    // before launching the job and after consuming the previous completion.
    std::atomic<BrowserSmpSlice*> slot_targets[MaxLanes];
    std::atomic<uint32_t> held_entered;
    std::atomic<uint32_t> held_returned;
    std::atomic<uint32_t> target_second_entered;
    std::atomic<uint32_t> release;
    std::atomic<uint32_t> mismatch_returned;
    std::atomic<uint32_t> timed_out;
    std::atomic<uint32_t> violation;
    std::atomic<uint32_t> second_saw_held_blocked;
    std::atomic<uint32_t> held_after_second;
    uint32_t lanes = 0;
    uint32_t held_lane = 0;
    uint32_t target_lane = 1;
    int32_t mismatch_tid = 0;
    bool mismatch_pinned_cpu = false;
    bool sparse = false;

    void reset(uint32_t lane_count, uint32_t held, uint32_t target) {
        lanes = lane_count;
        held_lane = held;
        target_lane = target;
        mismatch_tid = 0;
        mismatch_pinned_cpu = false;
        sparse = false;
        for (uint32_t i = 0; i < MaxLanes; ++i) {
            execute[i].store(0, std::memory_order_relaxed);
            thread[i][0].store(0, std::memory_order_relaxed);
            thread[i][1].store(0, std::memory_order_relaxed);
            slot_targets[i].store(nullptr, std::memory_order_relaxed);
        }
        held_entered.store(0, std::memory_order_relaxed);
        held_returned.store(0, std::memory_order_relaxed);
        target_second_entered.store(0, std::memory_order_relaxed);
        release.store(0, std::memory_order_relaxed);
        mismatch_returned.store(0, std::memory_order_relaxed);
        timed_out.store(0, std::memory_order_relaxed);
        violation.store(0, std::memory_order_relaxed);
        second_saw_held_blocked.store(0, std::memory_order_relaxed);
        held_after_second.store(0, std::memory_order_relaxed);
    }

    void bind_targets(BrowserSmpSlice* targets, uint32_t lane_count) {
        for (uint32_t i = 0; i < MaxLanes; ++i)
            slot_targets[i].store(i < lane_count ? &targets[i] : nullptr, std::memory_order_release);
    }
};

struct ProbeRenewGate {
    static constexpr uint32_t MaxLanes = 4;
    static constexpr uint32_t NoHeldLane = 0xffffffffu;
    std::atomic<uint32_t> execute[MaxLanes];
    std::atomic<unsigned> thread[MaxLanes];
    std::atomic<unsigned> expected_thread[MaxLanes];
    std::atomic<uint32_t> held_entered;
    std::atomic<uint32_t> held_returned;
    std::atomic<uint32_t> release;
    std::atomic<uint32_t> timed_out;
    std::atomic<uint32_t> violation;
    uint32_t lanes = 0;
    uint32_t held_lane = NoHeldLane;
    uint32_t fast_lane = 0;
    uint32_t held_allowed = 1;

    void reset(uint32_t lane_count, uint32_t held, uint32_t fast) {
        lanes = lane_count;
        held_lane = held;
        fast_lane = fast;
        held_allowed = 1;
        for (uint32_t i = 0; i < MaxLanes; ++i) {
            execute[i].store(0, std::memory_order_relaxed);
            thread[i].store(0, std::memory_order_relaxed);
            expected_thread[i].store(0, std::memory_order_relaxed);
        }
        held_entered.store(0, std::memory_order_relaxed);
        held_returned.store(0, std::memory_order_relaxed);
        release.store(0, std::memory_order_relaxed);
        timed_out.store(0, std::memory_order_relaxed);
        violation.store(0, std::memory_order_relaxed);
    }

    void bind_threads(const uint32_t* threads) {
        for (uint32_t i = 0; i < MaxLanes; ++i)
            expected_thread[i].store(threads[i], std::memory_order_release);
    }
};

constexpr uint32_t ProbeOwnedSwitchLane = 1;
constexpr int32_t ProbeOwnedSwitchPrimaryTid = 101;
constexpr int32_t ProbeOwnedSwitchCandidateTid = 201;
constexpr uint32_t ProbeOwnedSwitchPrimaryWork = 7;
constexpr uint32_t ProbeOwnedSwitchCandidateWork = 3;
constexpr uint64_t ProbeOwnedSwitchParkOwner = 23;

// Fresh per-case gate; immutable configuration stays alive through terminal.
struct ProbeOwnedSwitchGate {
    const int32_t stop_value;
    const uint32_t primary_exit;
    const uint32_t primary_service;
    const bool reject_candidate;
    uint32_t primary_stop = 0;
    std::atomic<uint32_t> calls{0};
    std::atomic<uint32_t> primary_state{0}; // 0 idle, 1 entered, 2 returned
    std::atomic<uint32_t> candidate_state{0};
    std::atomic<unsigned> primary_thread{0};
    std::atomic<unsigned> candidate_thread{0};
    std::atomic<uint32_t> release_primary{0};
    std::atomic<uint32_t> release_candidate{0};
    std::atomic<uint32_t> failure{0}; // bit 0 watchdog timeout, higher bits hook violations
    std::atomic<uint32_t> pump_count{0};
    bool async_pump = false;
    bool clear_pending_on_pump = false;

    ProbeOwnedSwitchGate(int32_t stop, uint32_t exit, uint32_t service, bool reject)
        : stop_value(stop)
        , primary_exit(exit)
        , primary_service(service)
        , reject_candidate(reject) {}
};

// Shared bounded watchdog wait for hook gates and owner-side observations.
static bool ProbeOwnedSwitchWait(std::atomic<uint32_t>& flag, std::atomic<uint32_t>& failure) {
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
    while (flag.load(std::memory_order_acquire) == 0) {
        if (std::chrono::steady_clock::now() >= deadline) {
            failure.fetch_or(1u, std::memory_order_release);
            return false;
        }
        std::this_thread::yield();
    }
    return true;
}

struct ProbePoolHookState {
    int bind[4]{};
    int pump[4]{};
    int execute[4]{};
    int close[4]{};
    int retire[4]{};
    int pending[4]{};
    int fail_lane = -1;
    int fail_bind_lane = -1;
    unsigned owner_thread = 0;
    unsigned bind_thread[4]{};
    unsigned execute_thread[4]{};
    unsigned close_thread[4]{};
    ProbeIndependentGate* independent = nullptr;
    ProbeRenewGate* renew = nullptr;
    ProbeOwnedSwitchGate* owned = nullptr;
    int stop_requested_value = 0;
    int reentrant_armed = 0;
    int reentrant_fired = 0;
    void* reentrant_handle = nullptr;
    uint64_t reentrant_ticket = 0;
    size_t reentrant_payload = 0;
    uint32_t reentrant_mask = 0;
    uint32_t reentrant_count = 0;
    uint64_t reentrant_generation = 0;
    int reentrant_advance_rc = 0;
    uint64_t reentrant_begin_ticket = 0;
    void* stop_trace_handle = nullptr;
    int stop_trace_armed = 0;
    int stop_trace_fired = 0;
    uint64_t stop_trace_ticket = 0;
    int stop_trace_snapshot_rc = 0;
    int stop_trace_set_rc = 0;
    ProbeStopTraceV1 stop_trace_output{};
    int custom_result = 0;
    uint32_t custom_exit = 0;
    uint32_t custom_stop_requested = 0;
    int32_t custom_service = 0;
    uint64_t custom_deferred_interrupts = 0;
    uint64_t custom_deferred_faults = 0;
    int32_t custom_interrupt_vector = -1;
};

struct ProbePoolHooks {
    void* context;
    int (*bind)(void*, uint32_t);
    int (*pump)(void*, uint32_t, uint32_t);
    void (*close)(void*, uint32_t);
    void (*retire)(void*, uint32_t);
    int (*pending)(void*, uint32_t);
    int (*execute_v2)(void*, uint32_t, size_t, BrowserStepResult*);
    int (*stop_requested)(void*, uint32_t);
};
static_assert(sizeof(ProbePoolHooks) == 8 * sizeof(void*), "probe hook table layout");

extern "C" int ProbePoolBindHook(void* context, uint32_t lane) {
    auto* state = static_cast<ProbePoolHookState*>(context);
    if (!state || lane >= 4)
        return 0;
    ++state->bind[lane];
    state->bind_thread[lane] = ProbeThreadId();
    return state->fail_bind_lane >= 0 && lane == static_cast<uint32_t>(state->fail_bind_lane) ? 0 : 1;
}
extern "C" int ProbePoolPumpHook(void* context, uint32_t lane, uint32_t resume_id) {
    auto* state = static_cast<ProbePoolHookState*>(context);
    if (!state || lane >= 4)
        return -1;
    ++state->pump[lane];
    if (state->owned && state->owned->async_pump) {
        auto& gate = *state->owned;
        gate.pump_count.fetch_add(1u, std::memory_order_acq_rel);
        if (gate.clear_pending_on_pump)
            __atomic_store_n(&state->pending[lane], 0, __ATOMIC_RELEASE);
        SmpProbeSchedulePumpResume(resume_id);
        return 1;
    }
    return 0;
}
extern "C" void ProbePoolCloseHook(void* context, uint32_t lane) {
    auto* state = static_cast<ProbePoolHookState*>(context);
    if (!state || lane >= 4)
        return;
    ++state->close[lane];
    state->close_thread[lane] = ProbeThreadId();
}
extern "C" void ProbePoolRetireHook(void* context, uint32_t lane) {
    auto* state = static_cast<ProbePoolHookState*>(context);
    if (state && lane < 4)
        ++state->retire[lane];
}
extern "C" int ProbePoolPendingHook(void* context, uint32_t lane) {
    auto* state = static_cast<ProbePoolHookState*>(context);
    if (!state || lane >= 4)
        return 0;
    return __atomic_load_n(&state->pending[lane], __ATOMIC_ACQUIRE);
}
static size_t ProbeEncodedPrimaryPayload(uint32_t lane) {
    // Production encodes primary kind 0, target index lane, and pinned CPU.
    // All probe targets have enabled=0, so the coordinator pins lane to lane.
    return (static_cast<size_t>(lane) << 2) | (static_cast<size_t>(lane) << 6);
}

static int ProbeRenewExecute(ProbePoolHookState* state, uint32_t lane, size_t payload, BrowserStepResult* out) {
    auto& gate = *state->renew;
    if (!out) {
        gate.violation.fetch_or(1u, std::memory_order_relaxed);
        return 0;
    }
    *out = {};
    if (lane >= ProbeRenewGate::MaxLanes || lane >= gate.lanes) {
        gate.violation.fetch_or(1u, std::memory_order_relaxed);
        return 0;
    }
    if (payload != ProbeEncodedPrimaryPayload(lane))
        gate.violation.fetch_or(32u, std::memory_order_relaxed);
    const uint32_t count = gate.execute[lane].fetch_add(1, std::memory_order_acq_rel) + 1;
    const unsigned observed_thread = ProbeThreadId();
    gate.thread[lane].store(observed_thread, std::memory_order_release);
    const unsigned expected_thread = gate.expected_thread[lane].load(std::memory_order_acquire);
    if (expected_thread != 0 && observed_thread != expected_thread)
        gate.violation.fetch_or(2u, std::memory_order_relaxed);
    if (lane == gate.held_lane) {
        if (count > gate.held_allowed)
            gate.violation.fetch_or(4u, std::memory_order_relaxed);
        gate.held_entered.store(1, std::memory_order_release);
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        for (;;) {
            if (gate.release.load(std::memory_order_acquire) != 0)
                break;
            if (std::chrono::steady_clock::now() >= deadline) {
                gate.timed_out.store(1, std::memory_order_release);
                break;
            }
            std::this_thread::yield();
        }
        gate.held_returned.store(1, std::memory_order_release);
    }
    // Clean positive-work pure BUDGET for every primary execution. No slice
    // reads here: only owner-published outputs are read after terminal.
    out->accepted = 1u;
    out->exit = 0u; // FIBER_CPU_SLICE_EXIT_BUDGET
    out->consumed_work = 1u;
    out->stop_requested = 0u;
    out->service = 0;
    out->interrupt_vector = -1;
    out->promoted = 0u;
    out->tid = 100 + static_cast<int32_t>(lane);
    out->pinned_cpu = lane;
    return 1;
}

static int ProbeIndependentExecute(ProbePoolHookState* state, uint32_t lane, size_t payload, BrowserStepResult* out) {
    auto& gate = *state->independent;
    if (lane >= ProbeIndependentGate::MaxLanes || lane >= gate.lanes) {
        gate.violation.fetch_or(1u, std::memory_order_relaxed);
        return 0;
    }
    if (payload != ProbeEncodedPrimaryPayload(lane))
        gate.violation.fetch_or(32u, std::memory_order_relaxed);
    const uint32_t count = gate.execute[lane].fetch_add(1, std::memory_order_acq_rel) + 1;
    if (count <= 2)
        gate.thread[lane][count - 1].store(ProbeThreadId(), std::memory_order_release);
    auto* target = gate.slot_targets[lane].load(std::memory_order_acquire);
    if (!target) {
        gate.violation.fetch_or(64u, std::memory_order_relaxed);
    } else if (count == 1) {
        if (target->executed_lane != 0 || target->executed_work != 0)
            gate.violation.fetch_or(64u, std::memory_order_relaxed);
    } else if (count == 2) {
        if (target->executed_lane != lane + 1 || target->executed_work != 1)
            gate.violation.fetch_or(128u, std::memory_order_relaxed);
    }
    bool ok = true;
    int32_t mismatch_tid = 0;
    uint32_t pinned = lane;
    if (gate.sparse) {
        if (lane != gate.target_lane) {
            gate.violation.fetch_or(16u, std::memory_order_relaxed);
            ok = false;
        } else if (count > 2) {
            gate.violation.fetch_or(8u, std::memory_order_relaxed);
            ok = false;
        }
    } else if (lane == gate.held_lane) {
        if (count != 1) {
            gate.violation.fetch_or(2u, std::memory_order_relaxed);
            ok = false;
        } else {
            gate.held_entered.store(1, std::memory_order_release);
            const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
            for (;;) {
                if (gate.release.load(std::memory_order_acquire) != 0)
                    break;
                if (gate.mismatch_returned.load(std::memory_order_acquire) != 0)
                    break;
                if (std::chrono::steady_clock::now() >= deadline) {
                    gate.timed_out.store(1, std::memory_order_release);
                    break;
                }
                std::this_thread::yield();
            }
            gate.held_returned.store(1, std::memory_order_release);
            if (gate.target_second_entered.load(std::memory_order_acquire) != 0)
                gate.held_after_second.store(1, std::memory_order_release);
        }
    } else if (lane == gate.target_lane) {
        const bool mismatch = gate.mismatch_tid != 0 || gate.mismatch_pinned_cpu;
        if (count == 1) {
            if (!mismatch) {
                const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
                while (gate.held_entered.load(std::memory_order_acquire) == 0) {
                    if (std::chrono::steady_clock::now() >= deadline) {
                        gate.timed_out.store(1, std::memory_order_release);
                        break;
                    }
                    std::this_thread::yield();
                }
            }
            if (mismatch) {
                if (gate.mismatch_tid != 0)
                    mismatch_tid = gate.mismatch_tid;
                if (gate.mismatch_pinned_cpu)
                    pinned = (lane + 1) % gate.lanes;
                gate.mismatch_returned.store(1, std::memory_order_release);
            }
        } else if (count == 2) {
            if (gate.held_entered.load(std::memory_order_acquire) == 0 ||
                gate.held_returned.load(std::memory_order_acquire) != 0) {
                gate.violation.fetch_or(4u, std::memory_order_relaxed);
            } else {
                gate.second_saw_held_blocked.store(1, std::memory_order_release);
            }
            gate.target_second_entered.store(1, std::memory_order_release);
            gate.release.store(1, std::memory_order_release);
        } else {
            gate.violation.fetch_or(8u, std::memory_order_relaxed);
            ok = false;
        }
    } else if (count != 1) {
        gate.violation.fetch_or(16u, std::memory_order_relaxed);
        ok = false;
    }
    const int32_t target_tid = target ? target->kernel.tid : 100 + static_cast<int32_t>(lane);
    const int32_t result_tid = mismatch_tid != 0 ? mismatch_tid : target_tid;
    if (!ok) {
        if (out) {
            out->accepted = 0u;
            out->exit = 6u;
            out->consumed_work = 0u;
            out->interrupt_vector = -1;
            out->tid = result_tid;
            out->pinned_cpu = lane;
        }
        return 0;
    }
    if (out) {
        out->accepted = 1u;
        out->exit = 0u;
        out->consumed_work = 1u;
        out->stop_requested = 0u;
        out->interrupt_vector = -1;
        out->tid = result_tid;
        out->pinned_cpu = pinned;
    }
    return 1;
}

static int ProbeOwnedSwitchExecute(ProbePoolHookState* state, uint32_t lane, size_t payload, BrowserStepResult* out) {
    auto& gate = *state->owned;
    if (!out || lane != ProbeOwnedSwitchLane) {
        gate.failure.fetch_or(2u, std::memory_order_relaxed);
        return 0;
    }
    *out = {};
    const unsigned observed_thread = ProbeThreadId();
    const uint32_t call = gate.calls.fetch_add(1u, std::memory_order_acq_rel) + 1u;
    if (call == 1u) {
        gate.primary_thread.store(observed_thread, std::memory_order_release);
        if (payload != ProbeEncodedPrimaryPayload(lane))
            gate.failure.fetch_or(4u, std::memory_order_relaxed);
        gate.primary_state.store(1u, std::memory_order_release);
        (void)ProbeOwnedSwitchWait(gate.release_primary, gate.failure);
        gate.primary_state.store(2u, std::memory_order_release);
        out->accepted = 1u;
        out->exit = gate.primary_exit;
        out->consumed_work = ProbeOwnedSwitchPrimaryWork;
        out->stop_requested = gate.primary_stop;
        out->service = static_cast<int32_t>(gate.primary_service);
        out->interrupt_vector = -1;
        out->tid = ProbeOwnedSwitchPrimaryTid;
        out->pinned_cpu = lane;
        return 1;
    }
    if (call == 2u) {
        gate.candidate_thread.store(observed_thread, std::memory_order_release);
        const size_t expected_lease = 1u | ((static_cast<size_t>(lane) & 0x3f) << 6);
        if (payload != expected_lease)
            gate.failure.fetch_or(8u, std::memory_order_relaxed);
        gate.candidate_state.store(1u, std::memory_order_release);
        (void)ProbeOwnedSwitchWait(gate.release_candidate, gate.failure);
        gate.candidate_state.store(2u, std::memory_order_release);
        out->accepted = gate.reject_candidate ? 0u : 1u;
        out->exit = gate.reject_candidate ? 6u : 0u;
        out->consumed_work = gate.reject_candidate ? 0u : ProbeOwnedSwitchCandidateWork;
        out->interrupt_vector = -1;
        out->tid = ProbeOwnedSwitchCandidateTid;
        out->pinned_cpu = lane;
        return gate.reject_candidate ? 0 : 1;
    }
    gate.failure.fetch_or(16u, std::memory_order_relaxed);
    out->accepted = 0u;
    out->exit = 6u;
    out->interrupt_vector = -1;
    out->tid = ProbeOwnedSwitchCandidateTid;
    out->pinned_cpu = lane;
    return 0;
}

extern "C" int ProbePoolExecuteV2Hook(void* context, uint32_t lane, size_t payload, BrowserStepResult* out) {
    if (out)
        *out = {};
    auto* state = static_cast<ProbePoolHookState*>(context);
    if (state && lane < 4) {
        ++state->execute[lane];
        state->execute_thread[lane] = ProbeThreadId();
    }
    if (state && state->owned)
        return ProbeOwnedSwitchExecute(state, lane, payload, out);
    if (state && state->independent)
        return ProbeIndependentExecute(state, lane, payload, out);
    if (state && state->renew)
        return ProbeRenewExecute(state, lane, payload, out);
    if (state && state->custom_result && lane < 4 && state->fail_lane < 0) {
        if (out) {
            out->accepted = 1u;
            out->exit = state->custom_exit;
            out->consumed_work = 1u;
            out->stop_requested = state->custom_stop_requested;
            out->deferred_interrupts = state->custom_deferred_interrupts;
            out->deferred_faults = state->custom_deferred_faults;
            out->service = state->custom_service;
            out->interrupt_vector = state->custom_interrupt_vector;
            out->promoted = 0u;
            out->tid = 100 + static_cast<int32_t>(lane);
            out->pinned_cpu = lane;
        }
        return 1;
    }
    int ok = 0;
    if (state && lane < 4)
        ok = state->fail_lane >= 0 && lane == static_cast<uint32_t>(state->fail_lane) ? 0 : 1;
    if (out) {
        out->accepted = ok ? 1u : 0u;
        out->exit = ok ? 0u : 6u;
        out->consumed_work = ok ? 1u : 0u;
        out->interrupt_vector = -1;
        out->tid = 100 + static_cast<int32_t>(lane);
        out->pinned_cpu = lane;
    }
    return ok;
}
extern "C" int ProbePoolStopRequestedHook(void* context, uint32_t lane) {
    auto* state = static_cast<ProbePoolHookState*>(context);
    if (!state || lane >= 4)
        return 0;
    if (__atomic_load_n(&state->reentrant_armed, __ATOMIC_ACQUIRE) && state->reentrant_handle &&
        __atomic_exchange_n(&state->reentrant_fired, 1, __ATOMIC_ACQ_REL) == 0) {
        state->reentrant_advance_rc = fk_browser_pool_advance(state->reentrant_handle, state->reentrant_ticket, 0);
        state->reentrant_begin_ticket =
            fk_browser_pool_begin(state->reentrant_handle, state->reentrant_mask, state->reentrant_count,
                                  state->reentrant_payload, nullptr, state->reentrant_generation);
    }
    if (__atomic_load_n(&state->stop_trace_armed, __ATOMIC_ACQUIRE) && state->stop_trace_handle &&
        __atomic_exchange_n(&state->stop_trace_fired, 1, __ATOMIC_ACQ_REL) == 0) {
        ProbeStopTraceV1 out = ProbeStopTraceSentinel();
        state->stop_trace_snapshot_rc =
            fk_browser_pool_stop_trace_v1(state->stop_trace_handle, state->stop_trace_ticket, &out, sizeof(out));
        state->stop_trace_set_rc = fk_browser_pool_set_stop_trace_v1(state->stop_trace_handle, 0);
        state->stop_trace_output = out;
    }
    if (state->owned)
        return static_cast<int>(state->owned->stop_value);
    return state->stop_requested_value;
}

ProbePoolHooks ProbePoolHooksFor(ProbePoolHookState* state) {
    return ProbePoolHooks{state,
                          ProbePoolBindHook,
                          ProbePoolPumpHook,
                          ProbePoolCloseHook,
                          ProbePoolRetireHook,
                          ProbePoolPendingHook,
                          ProbePoolExecuteV2Hook,
                          ProbePoolStopRequestedHook};
}
#endif

namespace {
constexpr int Lanes = 4;
constexpr int Rounds = 16;
constexpr int Trials = 7;
constexpr int Budget = 262144;
constexpr uint64_t Code = 0x100000000, Data = 0x200000000;
using Clock = std::chrono::steady_clock;

#ifdef __EMSCRIPTEN__
#ifdef TEST_ANDROID_BOOT_CACHE
void TestLinkedWorkerBlocks() {
    // Two actual Android boot recipes. Each lane must install each one,
    // even at the same guest PC after replacing the executable mapping.
    alignas(4096) std::array<uint32_t, 1024> store{0xf9000149, 0xd65f03c0}; // str x9, [x10]; ret
    alignas(4096) std::array<uint32_t, 1024> load{0xf9400000, 0xd65f03c0};  // ldr x0, [x0]; ret
    alignas(4096) std::array<uint64_t, 512> data{};
    char error[256]{};
    constexpr char options[] = "JitMode=region\0JitHotThreshold=1\0";
    auto* run = X86_CreateRun(options, sizeof(options) - 1, error, sizeof(error));
    assert(run);
    auto* pool = ProbeCreateBrowserPool(2);
    auto* stop = AArch64_CreateRoundStop();
    BrowserSmpSlice slices[2]{{X86_CreateForRun(run)}, {X86_CreateForRun(run)}};
    assert(pool && stop);
    for (auto& slice : slices) {
        assert(slice.state);
        AArch64_Reset(slice.state);
        assert(AArch64_MemMapHostPage(slice.state, Data, data.data(), 3 | 64));
    }
    for (auto* page : {store.data(), load.data()}) {
        // A cold store can resume at RET after replay. Cache that separate
        // entry first so only the two memory recipes count below.
        for (auto& slice : slices) {
            assert(AArch64_MemMapHostPage(slice.state, Code, page, 5));
            AArch64_RegWrite(slice.state, 30, Code + 4);
            AArch64_RegWrite(slice.state, 32, Code + 4);
        }
        AArch64_BeginBudgetRound(stop, 0);
        assert(ProbeRunBrowserRoundSync(pool, slices, 2, 1, 0, stop, nullptr));
        const auto before = X86_GetLinkedBlockHitCount();
        // First touch and then hot TLB hits. Read the other lane's word.
        for (unsigned pass = 0; pass < 4; ++pass) {
            for (unsigned i = 0; i < 2; ++i) {
                auto* cpu = slices[i].state;
                AArch64_RegWrite(cpu, 0, Data + 8 * (1 - i));
                AArch64_RegWrite(cpu, 9, 100 + pass + i);
                AArch64_RegWrite(cpu, 10, Data + 8 * i);
                AArch64_RegWrite(cpu, 30, Code);
                AArch64_RegWrite(cpu, 32, Code);
            }
            AArch64_BeginBudgetRound(stop, 0);
            assert(ProbeRunBrowserRoundSync(pool, slices, 2, 2, 0, stop, nullptr));
            for (unsigned i = 0; i < 2; ++i) {
                assert(!slices[i].service && !slices[i].jit_installs);
                if (page == store.data())
                    assert(data[i] == 100 + pass + i);
                else
                    assert(AArch64_RegRead(slices[i].state, 0) == 104 - i);
            }
            assert(X86_GetLinkedBlockHitCount() == before + 2);
        }
        for (auto& slice : slices)
            AArch64_MemUnmap(slice.state, Code, 4096);
    }
    AArch64_DestroyBrowserPool(pool);
    AArch64_DestroyRoundStop(stop);
    for (auto& slice : slices)
        X86_Destroy(slice.state);
    X86_DestroyRun(run);
}
#endif

template <size_t N>
void TestWorkerClock(const char (&options)[N], unsigned capacity) {
    // Compile exactly at the threshold, so only a subsequent execution
    // sets the reference bit. Then overflow an actual Worker table.
    alignas(4096) std::array<uint32_t, 3 * 1024> code{};
    for (unsigned i = 0; i < code.size(); i += 2) {
        code[i] = 0x91000400;     // add x0, x0, #1
        code[i + 1] = 0x17ffffff; // b .-4
    }
    char error[256]{};
    auto* run = X86_CreateRun(options, sizeof(options) - 1, error, sizeof(error));
    assert(run);
    auto* engine = X86_CreateForRun(run);
    auto* pool = ProbeCreateBrowserPool(2);
    auto* stop = AArch64_CreateRoundStop();
    assert(engine && pool && stop);
    AArch64_Reset(engine);
    for (unsigned i = 0; i < 3; ++i)
        assert(AArch64_MemMapHostPage(engine, Code + 4096 * i, code.data() + 1024 * i, 5));
    BrowserSmpSlice slices[2]{{}, {engine}};
    auto execute = [&](unsigned block, unsigned budget, unsigned installs, unsigned evictions) {
        AArch64_RegWrite(engine, 0, 0);
        AArch64_RegWrite(engine, 32, Code + 8 * block);
        AArch64_BeginBudgetRound(stop, 0);
        assert(ProbeRunBrowserRoundSync(pool, slices, 2, budget, 0, stop, nullptr));
        assert(!slices[1].service && AArch64_RegRead(engine, 0) == budget / 2);
        if (slices[1].jit_installs != installs || slices[1].jit_evictions != evictions)
            std::printf("block %u installs %u evictions %u\n", block, slices[1].jit_installs, slices[1].jit_evictions);
        assert(slices[1].jit_installs == installs && slices[1].jit_evictions == evictions);
    };
    for (unsigned i = 0; i < capacity; ++i)
        execute(i, 4, 1, 0);
    execute(0, 256, 0, 0);
    execute(capacity, 4, 1, 1);
    execute(0, 256, 0, 0);
    execute(1, 256, 1, 1);
    // The decoded block was evicted from the executable table, but its
    // complete Wasm bytes remain in this Worker's separate module cache.
    assert(slices[1].jit_local_reuses == 1 && !slices[1].jit_peer_reuses);
    AArch64_MemUnmap(engine, Code + 4096, 4096);
    execute(capacity + 1, 4, 1, 0);
    // Reusing a guest PC with new bytes must build the new program, even
    // while the old program's module is still present in the local LRU.
    AArch64_MemUnmap(engine, Code, 4096);
    code[0] = 0x91000800; // add x0, x0, #2
    assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));
    AArch64_RegWrite(engine, 0, 0);
    AArch64_RegWrite(engine, 32, Code);
    AArch64_BeginBudgetRound(stop, 0);
    assert(ProbeRunBrowserRoundSync(pool, slices, 2, 256, 0, stop, nullptr));
    assert(!slices[1].service && AArch64_RegRead(engine, 0) == 256);
    assert(slices[1].jit_installs == 1 && !slices[1].jit_local_reuses && !slices[1].jit_peer_reuses);
    AArch64_DestroyBrowserPool(pool);
    AArch64_DestroyRoundStop(stop);
    X86_Destroy(engine);
    X86_DestroyRun(run);
}

void TestWorkerLoop() {
    alignas(4096) std::array<uint32_t, 1024> code{
        0xf9400065, // ldr x5, [x3]
        0xf9400086, // ldr x6, [x4]
        0x8b0600a5, // add x5, x5, x6
        0xf9000065, // str x5, [x3]
        0x91002084, // add x4, x4, #8
        0xf1000400, // subs x0, x0, #1
        0x54ffff41, // b.ne -24
        0x91001ca1, // add x1, x5, #7
        0xd4000001, // svc #0
    };
    alignas(4096) std::array<uint64_t, 512> data{}, replacement{};
    char error[256]{};
    constexpr char options[] = "JitMode=region\0JitHotThreshold=1\0";
    auto* run = X86_CreateRun(options, sizeof(options) - 1, error, sizeof(error));
    assert(run);
    auto* engine = X86_CreateForRun(run);
    auto* pool = ProbeCreateBrowserPool(2);
    auto* stop = AArch64_CreateRoundStop();
    assert(engine && pool && stop);
    AArch64_Reset(engine);
    assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));
    BrowserSmpSlice slices[2]{{}, {engine}};
    auto run_loop = [&](unsigned count, unsigned service, uint64_t base = Data) {
        AArch64_RegWrite(engine, 0, count);
        AArch64_RegWrite(engine, 3, base);
        AArch64_RegWrite(engine, 4, Data + 4096 - 24);
        AArch64_RegWrite(engine, 32, Code);
        AArch64_BeginBudgetRound(stop, 0);
        assert(ProbeRunBrowserRoundSync(pool, slices, 2, 128, 0, stop, nullptr));
        assert(slices[1].service == int(service));
    };
    assert(AArch64_MemMapHostPage(engine, Data, data.data(), 3 | 64));
    data[509] = 2;
    data[510] = 3;
    data[511] = 5;
    run_loop(3, 1);
    assert(slices[1].jit_installs && data[0] == 10 && AArch64_RegRead(engine, 1) == 17);
    run_loop(1, 1);
    assert(data[0] == 12 && AArch64_RegRead(engine, 1) == 19);
    // Replay a misaligned scalar before issuing a trapping Wasm atomic.
    run_loop(2, 1, Data + 9);
    assert(data[1] == (5u << 8) && AArch64_RegRead(engine, 1) == 12);
    // Noncanonical high bits must not alias the same low TLB tag.
    const uint64_t invalid = Data | (uint64_t{1} << 48);
    run_loop(1, 0, invalid);
    assert(X86_GetFaultVector(engine) == 14 && AArch64_GetFaultAddress(engine) == invalid);
    assert(AArch64_RegRead(engine, 32) == Code && data[0] == 12);
    // The same compiled code must translate again on a new invocation.
    AArch64_MemUnmap(engine, Data, 4096);
    assert(AArch64_MemMapHostPage(engine, Data, replacement.data(), 3 | 64));
    replacement[509] = 20;
    replacement[510] = 30;
    replacement[511] = 50;
    run_loop(4, 2);
    assert(!slices[1].jit_installs && replacement[0] == 100 && data[0] == 12);
    assert(AArch64_RegRead(engine, 32) == Code + 4 && AArch64_RegRead(engine, 0) == 1);
    assert(AArch64_RegRead(engine, 4) == Data + 4096 && AArch64_RegRead(engine, 5) == 100);
    AArch64_DestroyBrowserPool(pool);
    AArch64_DestroyRoundStop(stop);
    X86_Destroy(engine);
    X86_DestroyRun(run);
}

void TestPairAliases() {
    // Separate MMUs, different guest addresses, identical backing. Start with
    // a warm scalar translation on lane 0 before lane 1 promotes the page.
    alignas(4096) std::array<uint64_t, 512> data{};
    alignas(4096) std::array<uint32_t, 1024> code{
        0xc87fa137, 0xc82a2137, 0x35ffffca, // ldaxp; stxp (readback); cbnz
        0xca0802e5, 0xaa0500c6, 0x17fffffb, // eor; orr x6 (accumulate torn snapshots); b
        0xc87f291f, 0xc82aa513, 0x35ffffca, // ldxp; stlxp (publish); cbnz
        0x91000673, 0xaa1303e9, 0x17fffffb, // add; mov; b
        0xc87f0861, 0x91000421, 0xc8240861, // ldxp; add; stxp (must not fuse)
        0x35ffffa4, 0x910004a5, 0x17fffffb, // cbnz; add x5 (count successes); b
        0xf8210062, 0x910004a5, 0x17fffffe, // ldadd; add x5; b
        0xf9400060, 0xf9400461, 0xeb01001f, // ldr low; ldr high; cmp
        0x9a8694c6, 0x17fffffc,             // cinc x6, x6, hi; b
    };
    char error[256]{};
    constexpr char options[] = "JitMode=region\0JitHotThreshold=2\0";
    auto* run = X86_CreateRun(options, sizeof(options) - 1, error, sizeof(error));
    assert(run);
    auto* pool = ProbeCreateBrowserPool(2);
    auto* stop = AArch64_CreateRoundStop();
    auto* reader = X86_CreateForRun(run);
    auto* writer = X86_CreateForRun(run);
    assert(pool && stop && reader && writer);
    for (auto* engine : {reader, writer}) {
        AArch64_Reset(engine);
        const auto alias = engine == reader ? Data : Data + 4096;
        assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));
        assert(AArch64_MemMapHostPage(engine, alias, data.data(), 3 | 64));
        AArch64_RegWrite(engine, 3, alias);
    }
    BrowserSmpSlice lanes[2]{{reader}, {writer}};
    auto round = [&](unsigned count, unsigned budget) {
        AArch64_BeginBudgetRound(stop, 0);
        assert(ProbeRunBrowserRoundSync(pool, lanes, count, budget, 0, stop, nullptr));
    };
    AArch64_RegWrite(reader, 32, Code + 84);
    round(1, 128);
    assert(lanes[0].jit_installs);
    AArch64_RegWrite(writer, 8, Data + 4096);
    AArch64_RegWrite(writer, 32, Code + 24);
    round(2, 128);
    assert(lanes[1].service == 2 && AArch64_RegRead(writer, 32) == Code + 24);
    AArch64_RegWrite(reader, 9, Data);
    AArch64_RegWrite(reader, 32, Code);
    AArch64_RegWrite(writer, 19, 1);
    AArch64_RegWrite(writer, 9, 1);
    round(2, Budget);
    assert(!lanes[0].service && !lanes[1].service);
    assert(AArch64_RegRead(reader, 6) == 0 && data[0] == data[1] && data[0] > 100);
    assert(lanes[0].jit_installs && lanes[1].jit_installs);

    // Re-enter the scalar module warmed before promotion. For a monotonic
    // publisher, low followed by high may observe low < high but never low > high.
    AArch64_RegWrite(reader, 32, Code + 84);
    AArch64_RegWrite(writer, 32, Code + 24);
    AArch64_RegWrite(writer, 19, data[0] + 1);
    AArch64_RegWrite(writer, 9, data[0] + 1);
    round(2, Budget);
    assert(!lanes[0].service && !lanes[1].service);
    assert(!lanes[0].jit_installs && !AArch64_RegRead(reader, 6));
    assert(AArch64_RegRead(reader, 0) && data[0] == data[1]);

    // Scalar atomic RMW and a non-fusible exclusive loop must serialize.
    data[0] = data[1] = 0;
    AArch64_RegWrite(reader, 32, Code + 48);
    AArch64_RegWrite(writer, 32, Code + 72);
    AArch64_RegWrite(writer, 1, 1);
    for (auto* engine : {reader, writer})
        AArch64_RegWrite(engine, 5, 0);
    round(2, Budget);
    assert(!lanes[0].service && !lanes[1].service);
    const auto counted = AArch64_RegRead(reader, 5) + AArch64_RegRead(writer, 5);
    assert(counted > 100 && data[0] >= counted && data[0] <= counted + 2 && !data[1]);
    // The readback loop still has a guest store. After write protection,
    // LDAXP must retire and STXP must fault at its own PC without writing.
    const auto before = data[0];
    AArch64_MemProtect(reader, Data, 4096, 1);
    AArch64_RegWrite(reader, 32, Code);
    round(1, 128);
    assert(lanes[0].service == 2 && AArch64_RegRead(reader, 32) == Code + 4);
    assert(AArch64_RegRead(reader, 23) == before && data[0] == before);
    // A hot module must not reuse a previous page's promotion on remap.
    alignas(4096) std::array<uint64_t, 512> other{11, 12};
    AArch64_MemUnmap(reader, Data, 4096);
    assert(AArch64_MemMapHostPage(reader, Data, other.data(), 3 | 64));
    AArch64_RegWrite(reader, 32, Code);
    round(1, 128);
    assert(lanes[0].service == 2 && AArch64_RegRead(reader, 32) == Code);
    round(1, 128);
    assert(!lanes[0].service && AArch64_RegRead(reader, 23) == 11 && AArch64_RegRead(reader, 8) == 12);
    AArch64_DestroyBrowserPool(pool);
    AArch64_DestroyRoundStop(stop);
    X86_Destroy(reader);
    X86_Destroy(writer);
    X86_DestroyRun(run);
}

void TestWorkerSyscalls() {
    alignas(4096) std::array<uint32_t, 1024> code{
        0xd4000001, // svc #0
        0xd4000001, // svc #0
        0xd4000001, // svc #0
    };
    auto* pool = ProbeCreateBrowserPool(2);
    auto* stop = AArch64_CreateRoundStop();
    assert(pool && stop);
    BrowserSmpSlice slices[2]{};
    int tid = 100;
    for (auto& lane : slices) {
        lane.state = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
        assert(lane.state);
        AArch64_Reset(lane.state);
        assert(AArch64_MemMapHostPage(lane.state, Code, code.data(), 5));
        AArch64_RegWrite(lane.state, 32, Code);
        AArch64_RegWrite(lane.state, 8, 178); // gettid
        lane.kernel.enabled = 1;
        lane.kernel.tid = ++tid;
    }
    // Both lanes must run all SVCs up to the budget without requesting a join.
    AArch64_BeginBudgetRound(stop, 0);
    assert(ProbeRunBrowserRoundSync(pool, slices, 2, 3, 0, stop, nullptr));
    for (auto& lane : slices) {
        assert(!lane.service && lane.kernel.identities == 3 && !lane.kernel.fallbacks);
        assert(AArch64_RegRead(lane.state, 0) == uint64_t(lane.kernel.tid));
        assert(AArch64_RegRead(lane.state, 32) == Code + 12 && lane.kernel.last_pc == Code + 12);
    }
    // Reuse the pthread with a new snapshot. Unsupported and disabled SVCs
    // must preserve the original arguments, clear old results and advance PC once.
    X86_Destroy(slices[0].state);
    slices[0] = {};
    auto& lane = slices[1];
    for (unsigned enabled : {1u, 0u}) {
        lane.kernel.enabled = enabled;
        AArch64_RegWrite(lane.state, 32, Code);
        AArch64_RegWrite(lane.state, 0, Data + 1);
        AArch64_RegWrite(lane.state, 8, enabled ? 93 : 178);
        AArch64_BeginBudgetRound(stop, 0);
        assert(ProbeRunBrowserRoundSync(pool, slices, 2, 3, 0, stop, nullptr));
        assert(lane.service == 1 && lane.kernel.fallbacks == enabled);
        assert(!lane.kernel.identities && !lane.kernel.last_pc);
        assert(AArch64_RegRead(lane.state, 0) == Data + 1 && AArch64_RegRead(lane.state, 32) == Code + 4);
    }
    X86_Destroy(lane.state);
    AArch64_DestroyBrowserPool(pool);
    AArch64_DestroyRoundStop(stop);
}

void TestWorkerWrites() {
    alignas(4096) std::array<uint32_t, 1024> code{
        0xd4000001, // svc #0
        0xc87fb46a, // ldaxp x10, x13, [x3]
    };
    alignas(4096) std::array<uint64_t, 1024> data{};
    auto* engine = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    auto* pool = ProbeCreateBrowserPool(2);
    auto* stop = AArch64_CreateRoundStop();
    assert(engine && pool && stop);
    AArch64_Reset(engine);
    assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));
    assert(AArch64_MemMapHostPage(engine, Data, data.data(), 3 | 64));
    assert(AArch64_MemMapHostPage(engine, Data + 4096, data.data() + 512, 3 | 64));
    BrowserSmpSlice slices[2]{{}, {engine}};
    auto& lane = slices[1];
    lane.kernel.enabled = 1;
    lane.kernel.writable_page = Data;
    auto run = [&](uint64_t pc) {
        AArch64_RegWrite(engine, 32, pc);
        AArch64_BeginBudgetRound(stop, 0);
        assert(ProbeRunBrowserRoundSync(pool, slices, 2, 1, 0, stop, nullptr));
    };
    auto query = [&](uint64_t address, bool direct) {
        data.fill(99);
        auto expected = data;
        if (direct) {
            expected[(address - Data) / 8] = 0;
            expected[(address - Data) / 8 + 1] = 1000000;
        }
        AArch64_RegWrite(engine, 8, 114); // clock_getres(CLOCK_MONOTONIC, address)
        AArch64_RegWrite(engine, 0, 1);
        AArch64_RegWrite(engine, 1, address);
        run(Code);
        assert(lane.service == !direct && lane.kernel.fallbacks == !direct);
        assert(lane.kernel.queries == unsigned(direct) && !lane.kernel.clocks);
        assert(AArch64_RegRead(engine, 32) == Code + 4 && AArch64_RegRead(engine, 0) == !direct);
        assert(AArch64_RegRead(engine, 1) == address && data == expected);
    };

    query(Data, false); // First write must be resolved on the owner.
    uint8_t byte = 1;
    AArch64_MemWrite(engine, Data, &byte, 1);
    AArch64_MemWrite(engine, Data + 4096, &byte, 1);
    query(Data + 4080, true);
    // Both pages pass the C++ MMU check. Only the first was granted by C#.
    assert(AArch64_CanCopyGuestMemoryNoFault(engine, Data + 4088, 16, 1));
    query(Data + 4088, false);
    query(Data + 4096, false);
    // A paired atomic promotes the backing. The syscall copy now takes
    // the same granule lock as LDAXP and must still finish on the lane.
    AArch64_RegWrite(engine, 3, Data);
    run(Code + 4);
    assert(lane.service == 2 && AArch64_RegRead(engine, 32) == Code + 4);
    query(Data, true);
    for (unsigned clock : {0u, 1u}) {
        data[0] = data[1] = UINT64_MAX;
        AArch64_RegWrite(engine, 8, 113); // clock_gettime
        AArch64_RegWrite(engine, 0, clock);
        AArch64_RegWrite(engine, 1, Data);
        run(Code);
        assert(!lane.service && !lane.kernel.queries && lane.kernel.clocks == 1);
        assert(!AArch64_RegRead(engine, 0) && data[0] != UINT64_MAX && data[1] < 1000000000);
        if (!clock)
            assert(data[0] > 1000000000); // Unix realtime in seconds
    }
    AArch64_MemProtect(engine, Data, 4096, 1);
    query(Data, false);
    X86_Destroy(engine);
    AArch64_DestroyBrowserPool(pool);
    AArch64_DestroyRoundStop(stop);
}

struct FutexKey {
    uint64_t owner, page;
    uint32_t offset, kind;
};
struct FutexCompletion {
    uint64_t ticket, drained;
};
extern "C" void* fk_futex_new();
extern "C" void fk_futex_free(void*);
extern "C" int32_t fk_futex_count(void*, FutexKey);
extern "C" int32_t fk_futex_drain(void*, FutexKey, FutexCompletion*, int32_t);
extern "C" uint64_t fk_futex_next(void*, FutexKey, uint64_t);
extern "C" int32_t fk_futex_wake_parallel(void*, FutexKey, uint32_t, int32_t);
extern "C" uint64_t fk_futex_epoch(void*, FutexKey);

void TestWorkerFutex() {
    constexpr FutexKey key{17, Data, 4, 0};
    constexpr uint64_t address = key.page + key.offset;
    alignas(4096) std::array<uint32_t, 1024> code{0xd4000001}; // svc #0
    alignas(4096) std::array<uint32_t, 1024> data{0, 7};
    auto* table = fk_futex_new();
    auto* pool = ProbeCreateBrowserPool(2);
    auto* stop = AArch64_CreateRoundStop();
    assert(table && pool && stop);
    BrowserSmpSlice slices[2]{};
    auto prepare = [&](BrowserSmpSlice& lane, uint32_t op, uint64_t value, uint64_t timeout) {
        AArch64_RegWrite(lane.state, 32, Code);
        AArch64_RegWrite(lane.state, 8, 98);
        AArch64_RegWrite(lane.state, 0, address);
        AArch64_RegWrite(lane.state, 1, op);
        AArch64_RegWrite(lane.state, 2, value);
        AArch64_RegWrite(lane.state, 3, timeout);
    };
    auto run = [&] {
        AArch64_BeginBudgetRound(stop, 0);
        assert(ProbeRunBrowserRoundSync(pool, slices, 2, 1, 0, stop, nullptr));
    };
    for (auto& lane : slices) {
        lane.state = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
        assert(lane.state);
        AArch64_Reset(lane.state);
        assert(AArch64_MemMapHostPage(lane.state, Code, code.data(), 5));
        assert(AArch64_MemMapHostPage(lane.state, Data, data.data(), 3 | 64));
        lane.kernel.enabled = 1;
        lane.kernel.futex_table = reinterpret_cast<uintptr_t>(table);
        lane.kernel.owner = key.owner;
        lane.kernel.user_limit = uint64_t{1} << 39;
    }
    slices[0].kernel.tid = 200;
    slices[1].kernel.tid = 201;

    // A timed wait must return to the owner without registering a ticket.
    auto* first = slices[0].state;
    auto* second = slices[1].state;
    slices[0].state = nullptr;
    auto& worker = slices[1];
    prepare(worker, 128, 7, Data + 64);
    run();
    assert(worker.service == 1 && !worker.kernel.ticket && !worker.kernel.futexes);
    assert(AArch64_RegRead(worker.state, 0) == address && AArch64_RegRead(worker.state, 3) == Data + 64);
    prepare(worker, 128, 7, 0);
    AArch64_RegWrite(worker.state, 0, address + 4096); // Missing page must not fault on the worker.
    run();
    assert(worker.service == 1 && !worker.kernel.ticket && !worker.kernel.futexes);
    assert(AArch64_RegRead(worker.state, 0) == address + 4096 && X86_GetFaultVector(worker.state) == -1);
    assert(fk_futex_count(table, key) == 0);
    prepare(worker, 128, 8, 0);
    run();
    assert(!worker.service && worker.kernel.futexes == 1 && AArch64_RegRead(worker.state, 0) == uint64_t(-11));
    prepare(worker, 128, 7, 0);
    run();
    const auto ticket = worker.kernel.ticket;
    assert(worker.service == 3 && ticket && worker.kernel.created == 1 && worker.kernel.address == address);
    assert(AArch64_RegRead(worker.state, 0) == address && AArch64_RegRead(worker.state, 32) == Code + 4);
    assert(fk_futex_count(table, key) == 1);

    // Race two wakers for one ticket. Either lane may win the handoff,
    // but the owner may only receive the completion once.
    slices[0].state = first;
    for (auto& lane : slices)
        prepare(lane, 129, 1, 0);
    run();
    assert(slices[0].kernel.woken + slices[1].kernel.woken == 1);
    for (auto& lane : slices) {
        assert(lane.kernel.futexes == 1 && !lane.kernel.ticket && !lane.kernel.created);
        assert(lane.service == (lane.kernel.woken ? 3 : 0));
        assert(AArch64_RegRead(lane.state, 0) == uint64_t(lane.kernel.woken));
    }
    FutexCompletion completion{};
    assert(fk_futex_count(table, key) == 0);
    assert(fk_futex_drain(table, key, &completion, 1) == 1 && completion.ticket == ticket && completion.drained);
    assert(fk_futex_drain(table, key, &completion, 1) == 0);

    // Isolated single-active calls attribute service=3 PARK to WAIT and
    // service=3 WAKE to SERVICE without racing wakers.
    assert(AArch64_SetBrowserStopTraceV1(pool, 1) == 1);
    auto run_traced = [&]() -> uint64_t {
        AArch64_BeginBudgetRound(stop, 0);
        const uint64_t traced_ticket = AArch64_BeginBrowserRound(pool, slices, 2, 1, 0, stop, nullptr);
        assert(traced_ticket != 0);
        int rc = 2;
        for (uint32_t calls = 0; (rc == 2 || rc == 3) && calls < 100u; ++calls)
            rc = AArch64_AdvanceBrowserRound(pool, traced_ticket, 1);
        assert(rc == 1);
        return traced_ticket;
    };
    slices[0].state = nullptr;
    prepare(worker, 128, 7, 0);
    const uint64_t park_ticket = run_traced();
    const uint64_t isolated_ticket = worker.kernel.ticket;
    assert(worker.service == 3 && isolated_ticket && worker.kernel.created == 1 && worker.kernel.address == address);
    assert(AArch64_RegRead(worker.state, 0) == address && AArch64_RegRead(worker.state, 32) == Code + 4);
    assert(fk_futex_count(table, key) == 1);
    ProbeStopTraceV1 trace{};
    assert(AArch64_BrowserStopTraceV1(pool, park_ticket, &trace, ProbeStopTraceSize) == 1);
    assert(trace.phase == ProbeStopTracePhaseTerminal && trace.reason == ProbeStopTraceReasonWait &&
           trace.generation == park_ticket && trace.initial_active_mask == 2 && trace.observed_peer_mask == 0 &&
           trace.remaining_ticket_mask == 0 && trace.terminal_state == ProbeStopTraceTerminalSuccess &&
           trace.failed == 0 && trace.observed_lane == 1 && trace.logical_tid == 201 && trace.observed_stop_bits == 1 &&
           trace.failed_lane == ProbeStopTraceLaneNone);
    slices[0].state = first;
    slices[1].state = nullptr;
    prepare(slices[0], 129, 1, 0);
    const uint64_t wake_ticket = run_traced();
    assert(slices[0].service == 3 && slices[0].kernel.woken == 1 && !slices[0].kernel.ticket);
    assert(AArch64_RegRead(slices[0].state, 0) == 1);
    trace = {};
    assert(AArch64_BrowserStopTraceV1(pool, wake_ticket, &trace, ProbeStopTraceSize) == 1);
    assert(trace.phase == ProbeStopTracePhaseTerminal && trace.reason == ProbeStopTraceReasonService &&
           trace.generation == wake_ticket && trace.initial_active_mask == 1 && trace.observed_peer_mask == 0 &&
           trace.remaining_ticket_mask == 0 && trace.terminal_state == ProbeStopTraceTerminalSuccess &&
           trace.failed == 0 && trace.observed_lane == 0 && trace.logical_tid == 200 && trace.observed_stop_bits == 1 &&
           trace.failed_lane == ProbeStopTraceLaneNone);
    FutexCompletion isolated{};
    assert(fk_futex_count(table, key) == 0);
    assert(fk_futex_drain(table, key, &isolated, 1) == 1 && isolated.ticket == isolated_ticket && isolated.drained);
    assert(fk_futex_drain(table, key, &isolated, 1) == 0);
    slices[1].state = second;
    AArch64_DestroyBrowserPool(pool);
    AArch64_DestroyRoundStop(stop);
    for (auto& lane : slices)
        X86_Destroy(lane.state);
    fk_futex_free(table);
}

void TestWorkerExits() {
    alignas(4096) std::array<uint32_t, 1024> code{
        0xd4000001, // svc #0
        0xf9400060, // ldr x0, [x3]
        0xc87fb46a, // ldaxp x10, x13, [x3]
        0xc82b9062, // stlxp w11, x2, x4, [x3]
        0xd4000001, // svc #0
        0x4860fc82, // caspal x0, x1, x2, x3, [x4]
        0xd4000001, // svc #0
    };
    alignas(4096) std::array<uint64_t, 512> data{10, 20};
    auto* engine = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    auto* pool = ProbeCreateBrowserPool(2);
    auto* stop = AArch64_CreateRoundStop();
    assert(engine && pool && stop);
    AArch64_Reset(engine);
    assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));
    BrowserSmpSlice slices[2]{{}, {engine}};
    auto check = [&](unsigned pc, int service) {
        AArch64_BeginBudgetRound(stop, 0);
        assert(ProbeRunBrowserRoundSync(pool, slices, 2, 32, 0, stop, nullptr));
        assert(slices[1].service == service);
        assert(AArch64_RegRead(engine, 32) == Code + pc);
    };
    auto replay = [&] { assert(AArch64_RunSliceWithMemoryMode(engine, 1, 1, 0) >= 0); };
    AArch64_RegWrite(engine, 32, Code);
    AArch64_RegWrite(engine, 3, Data);
    check(4, 1); // SVC already committed.
    check(4, 2); // Missing page, uncommitted.
    assert(AArch64_MemMapHostPage(engine, Data, data.data(), 3 | 64));
    replay();
    assert(AArch64_RegRead(engine, 0) == 10);
    check(8, 2);
    replay();
    assert(AArch64_RegRead(engine, 13) == 20);
    AArch64_RegWrite(engine, 2, 30);
    AArch64_RegWrite(engine, 4, 40);
    check(20, 1); // The promoted page no longer requires owner replay.
    assert(data[0] == 30 && data[1] == 40);
    AArch64_RegWrite(engine, 0, 30);
    AArch64_RegWrite(engine, 1, 40);
    AArch64_RegWrite(engine, 2, 50);
    AArch64_RegWrite(engine, 3, 60);
    AArch64_RegWrite(engine, 4, Data);
    check(28, 1);
    assert(data[0] == 50 && data[1] == 60);
    X86_Destroy(engine);
    AArch64_DestroyBrowserPool(pool);
    AArch64_DestroyRoundStop(stop);
}

void TestBrowserPoolRustAbi() {
    int32_t status = -1;
    uint32_t threads[4]{};
    // Raw lifecycle rows supply real target descriptors: distinct dummy states,
    // disabled kernels, tids matching ProbePoolExecuteV2Hook, and no followup.
    auto init_targets = [](BrowserSmpSlice* targets, uint32_t lanes) {
        for (uint32_t i = 0; i < 4; ++i)
            targets[i] = {};
        for (uint32_t i = 0; i < lanes; ++i) {
            targets[i].state = reinterpret_cast<EmuState*>(uintptr_t{0x6000} * (i + 1));
            targets[i].kernel.tid = 100 + static_cast<int32_t>(i);
            targets[i].continuation_limit = 0;
            targets[i].round_max_us = 0;
        }
    };
    assert(fk_browser_pool_create(0, nullptr, threads, &status) == nullptr && status == 0);
    assert(fk_browser_pool_create(1, nullptr, threads, &status) == nullptr && status == 0);
    assert(fk_browser_pool_create(5, nullptr, threads, &status) == nullptr && status == 0);
    assert(fk_browser_pool_create(2, nullptr, threads, &status) == nullptr && status == 0);
    BrowserSmpSlice null_targets[4]{};
    init_targets(null_targets, 2);
    assert(ProbePoolRunSync(nullptr, 3, 2, reinterpret_cast<size_t>(null_targets), nullptr, 1) == 0);
    assert(fk_browser_pool_destroy(nullptr) == 0);
    assert(fk_browser_pool_failed_lane(nullptr) == -1);
    assert(fk_browser_pool_lanes(nullptr) == 0);
    for (int iteration = 0; iteration < 3; ++iteration) {
        ProbePoolHookState state{};
        state.owner_thread = ProbeThreadId();
        auto hooks = ProbePoolHooksFor(&state);
        status = -1;
        assert(fk_browser_pool_create(5, &hooks, threads, &status) == nullptr && status == 0);
        assert(fk_browser_pool_create(2, &hooks, nullptr, &status) == nullptr && status == 0);
        void* pool = fk_browser_pool_create(2, &hooks, threads, &status);
        assert(pool && status == 1);
        // Lane zero runs on its own Rust-owned pthread, distinct from the
        // owner and every other lane.
        assert(threads[0] != 0 && threads[1] != 0 && threads[0] != threads[1]);
        assert(threads[0] != state.owner_thread && threads[1] != state.owner_thread);
        assert(state.bind[0] == 1 && state.bind[1] == 1);
        assert(state.bind_thread[0] == threads[0] && state.bind_thread[1] == threads[1]);
        assert(ProbeLivePthreadCountJs() == 2);
        assert(fk_browser_pool_lanes(pool) == 2);
        BrowserSmpSlice targets[4]{};
        init_targets(targets, 2);
        // Zero payload is rejected on otherwise valid target input with no dispatch.
        assert(ProbePoolRunSync(pool, 3, 2, 0, nullptr, 1) == 0);
        assert(state.execute[0] == 0 && state.execute[1] == 0);
        assert(targets[0].executed_lane == 0 && targets[1].executed_lane == 0);
        // Invalid count/mask rejections still receive valid slice arrays.
        assert(ProbePoolRunSync(pool, 0, 0, reinterpret_cast<size_t>(targets), nullptr, 1) == 0);
        assert(ProbePoolRunSync(pool, 0x4, 2, reinterpret_cast<size_t>(targets), nullptr, 1) == 0);
        assert(ProbePoolRunSync(pool, 3, 3, reinterpret_cast<size_t>(targets), nullptr, 1) == 0);
        assert(state.execute[0] == 0 && state.execute[1] == 0);
        // All-hole rounds leave both lanes idle; full rounds own one thread each.
        assert(ProbePoolRunSync(pool, 0, 2, reinterpret_cast<size_t>(targets), nullptr, 1) == 1);
        assert(state.execute[0] == 0 && state.execute[1] == 0);
        assert(ProbePoolRunSync(pool, 3, 2, reinterpret_cast<size_t>(targets), nullptr, 1) == 1);
        assert(state.execute[0] == 1 && state.execute[1] == 1);
        assert(state.execute_thread[0] == threads[0] && state.execute_thread[1] == threads[1]);
        assert(targets[0].executed_lane == 1 && targets[0].executed_work == 1);
        assert(targets[1].executed_lane == 2 && targets[1].executed_work == 1);
        // Inject a real lane failure on either lane and verify visibility and
        // cleanup, including lane zero's channel and owning thread.
        const int fail_lane = iteration % 2;
        init_targets(targets, 2);
        state.fail_lane = fail_lane;
        assert(ProbePoolRunSync(pool, 3, 2, reinterpret_cast<size_t>(targets), nullptr, 1) == 0);
        assert(fk_browser_pool_failed_lane(pool) == fail_lane);
        assert(fk_browser_pool_destroy(pool) == 1);
        assert(state.retire[0] == 1 && state.retire[1] == 1);
        assert(state.close[0] == 1 && state.close[1] == 1);
        assert(state.close_thread[0] == threads[0] && state.close_thread[1] == threads[1]);
        assert(ProbeLivePthreadCountJs() == 0);
    }
    // A peer that fails bind startup rolls back every started pthread cleanly.
    for (int fail_lane : {0, 1}) {
        ProbePoolHookState state{};
        state.owner_thread = ProbeThreadId();
        state.fail_bind_lane = fail_lane;
        auto hooks = ProbePoolHooksFor(&state);
        status = -1;
        assert(fk_browser_pool_create(2, &hooks, threads, &status) == nullptr && status == 0);
        assert(state.bind[0] == 1 && state.bind[1] == 1);
        assert(state.bind_thread[0] != state.owner_thread && state.bind_thread[1] != state.owner_thread);
        assert(state.bind_thread[0] != state.bind_thread[1]);
        assert(state.close[0] == 1 && state.close[1] == 1);
        assert(state.close_thread[0] == state.bind_thread[0]);
        assert(state.close_thread[1] == state.bind_thread[1]);
        assert(state.retire[0] == 1 && state.retire[1] == 1);
        assert(ProbeLivePthreadCountJs() == 0);
    }
    // A partially spawned pool cleans up the lanes it started, including lane
    // zero's channel, without disturbing an existing pool.
    {
        ProbePoolHookState existing_state{};
        existing_state.owner_thread = ProbeThreadId();
        auto existing_hooks = ProbePoolHooksFor(&existing_state);
        status = -1;
        void* existing = fk_browser_pool_create(2, &existing_hooks, threads, &status);
        assert(existing && status == 1);
        assert(ProbeLivePthreadCountJs() == 2);
        ProbePoolHookState partial{};
        partial.owner_thread = ProbeThreadId();
        auto partial_hooks = ProbePoolHooksFor(&partial);
        uint32_t partial_threads[4]{};
        status = -1;
        assert(fk_browser_pool_create(4, &partial_hooks, partial_threads, &status) == nullptr && status == 0);
        assert(partial.bind[0] == 1 && partial.bind[1] == 1);
        assert(partial.bind[2] == 0 && partial.bind[3] == 0);
        assert(partial.close[0] == 1 && partial.close[1] == 1);
        assert(partial.close[2] == 0 && partial.close[3] == 0);
        assert(partial.close_thread[0] == partial.bind_thread[0]);
        assert(partial.close_thread[1] == partial.bind_thread[1]);
        assert(partial.retire[0] == 1 && partial.retire[1] == 1);
        assert(partial.retire[2] == 0 && partial.retire[3] == 0);
        assert(ProbeLivePthreadCountJs() == 2);
        BrowserSmpSlice existing_targets[4]{};
        init_targets(existing_targets, 2);
        assert(ProbePoolRunSync(existing, 3, 2, reinterpret_cast<size_t>(existing_targets), nullptr, 1) == 1);
        assert(existing_state.execute[0] == 1 && existing_state.execute[1] == 1);
        assert(fk_browser_pool_destroy(existing) == 1);
        assert(ProbeLivePthreadCountJs() == 0);
    }
    std::printf("[b25b] browser pool partial startup ok\n");
    // N=4 owns all four prewarmed workers: a second pool is rejected without
    // stealing a lane, and the first pool still runs rounds.
    {
        ProbePoolHookState state{};
        state.owner_thread = ProbeThreadId();
        auto hooks = ProbePoolHooksFor(&state);
        uint32_t full_threads[4]{};
        status = -1;
        void* full = fk_browser_pool_create(4, &hooks, full_threads, &status);
        assert(full && status == 1);
        assert(ProbeLivePthreadCountJs() == 4);
        for (uint32_t lane = 0; lane < 4; ++lane) {
            assert(full_threads[lane] != 0 && full_threads[lane] != state.owner_thread);
            assert(state.bind_thread[lane] == full_threads[lane]);
            for (uint32_t prior = 0; prior < lane; ++prior)
                assert(full_threads[lane] != full_threads[prior]);
        }
        uint32_t extra[4]{};
        status = -1;
        assert(fk_browser_pool_create(2, &hooks, extra, &status) == nullptr && status == 0);
        assert(ProbeLivePthreadCountJs() == 4);
        BrowserSmpSlice full_targets[4]{};
        init_targets(full_targets, 4);
        assert(ProbePoolRunSync(full, 0xf, 4, reinterpret_cast<size_t>(full_targets), nullptr, 1) == 1);
        for (uint32_t lane = 0; lane < 4; ++lane) {
            assert(state.execute[lane] == 1 && state.execute_thread[lane] == full_threads[lane]);
            assert(full_targets[lane].executed_lane == lane + 1 && full_targets[lane].executed_work == 1);
        }
        assert(fk_browser_pool_destroy(full) == 1);
        assert(state.close[0] == 1 && state.close[1] == 1 && state.close[2] == 1 && state.close[3] == 1);
        assert(ProbeLivePthreadCountJs() == 0);
        status = -1;
        void* reused = fk_browser_pool_create(2, &hooks, extra, &status);
        assert(reused && status == 1);
        assert(fk_browser_pool_destroy(reused) == 1);
        assert(ProbeLivePthreadCountJs() == 0);
    }
    std::printf("[b25b] browser lane-zero pthread ok threads=owner_detached\n");
    std::printf("[b25b] browser strict pool capacity ok\n");
    std::printf("[b25b] browser pool idle stop ok\n");
}

void TestBrowserPoolRawRejectionAndReentrant() {
    assert(ProbeLivePthreadCountJs() == 0);
    ProbePoolHookState state{};
    state.owner_thread = ProbeThreadId();
    auto hooks = ProbePoolHooksFor(&state);
    uint32_t threads[4]{};
    int32_t status = -1;
    void* pool = fk_browser_pool_create(2, &hooks, threads, &status);
    assert(pool && status == 1);
    assert(ProbeLivePthreadCountJs() == 2);

    auto init_raw_targets = [](BrowserSmpSlice* targets, uint32_t lanes, int32_t tid_base, uint32_t enabled,
                               uint32_t cpu_base) {
        for (uint32_t i = 0; i < 4; ++i)
            targets[i] = {};
        for (uint32_t i = 0; i < lanes; ++i) {
            targets[i].state = reinterpret_cast<EmuState*>(uintptr_t{0x8000} * (i + 1));
            targets[i].kernel.tid = tid_base + static_cast<int32_t>(i);
            targets[i].kernel.enabled = enabled;
            targets[i].kernel.cpu = cpu_base + i;
            targets[i].continuation_limit = 0;
            targets[i].round_max_us = 0;
        }
    };

    // Prelaunch rejection: second active lane is enabled with CPU >= 64.
    // Begin must reject before dispatching any lane.
    BrowserSmpSlice bad[4]{};
    for (uint32_t i = 0; i < 4; ++i)
        bad[i] = {};
    bad[0].state = reinterpret_cast<EmuState*>(uintptr_t{0x8000});
    bad[0].kernel.tid = 100;
    bad[0].kernel.enabled = 1;
    bad[0].kernel.cpu = 0;
    bad[1].state = reinterpret_cast<EmuState*>(uintptr_t{0x10000});
    bad[1].kernel.tid = 101;
    bad[1].kernel.enabled = 1;
    bad[1].kernel.cpu = 64;
    const uint64_t bad_ticket = fk_browser_pool_begin(pool, 3u, 2u, reinterpret_cast<size_t>(bad), nullptr, 1);
    if (bad_ticket != 0)
        std::printf("[b28] prelaunch-cpu accepted=%llu\n", static_cast<unsigned long long>(bad_ticket));
    assert(bad_ticket == 0);
    for (uint32_t i = 0; i < 4; ++i)
        assert(state.execute[i] == 0);

    // One valid active ticket with one active lane.
    BrowserSmpSlice active[4]{};
    active[0].state = reinterpret_cast<EmuState*>(uintptr_t{0x8000});
    active[0].kernel.tid = 100;
    active[0].continuation_limit = 0;
    active[0].round_max_us = 0;
    const size_t active_payload = reinterpret_cast<size_t>(active);
    const uint64_t ticket = fk_browser_pool_begin(pool, 1u, 2u, active_payload, nullptr, 2);
    if (!ticket)
        std::printf("[b28] reentrant-begin failed after prelaunch rejection\n");
    assert(ticket != 0);

    BrowserSmpSlice nested[4]{};
    for (uint32_t i = 0; i < 4; ++i) {
        nested[i].state = i < 2 ? reinterpret_cast<EmuState*>(uintptr_t{0x9000} * (i + 1)) : nullptr;
        nested[i].kernel.tid = 300 + static_cast<int32_t>(i);
        nested[i].kernel.cpu = i;
        nested[i].continuation_limit = 9;
        nested[i].executed_lane = 44 + i;
        nested[i].executed_work = 55 + i;
        nested[i].round_max_us = 123 + i;
        nested[i].service = 8;
    }
    state.reentrant_handle = pool;
    state.reentrant_ticket = ticket;
    state.reentrant_payload = reinterpret_cast<size_t>(nested);
    state.reentrant_mask = 1u;
    state.reentrant_count = 2u;
    state.reentrant_generation = 3;
    __atomic_store_n(&state.reentrant_armed, 1, __ATOMIC_RELEASE);
    const int outer = fk_browser_pool_advance(pool, ticket, 1);
    __atomic_store_n(&state.reentrant_armed, 0, __ATOMIC_RELEASE);
    if (outer != 1 || __atomic_load_n(&state.reentrant_fired, __ATOMIC_ACQUIRE) == 0)
        std::printf("[b28] reentrant outer=%d fired=%d nested-advance=%d nested-begin=%llu\n", outer,
                    state.reentrant_fired, state.reentrant_advance_rc,
                    static_cast<unsigned long long>(state.reentrant_begin_ticket));
    assert(outer == 1);
    assert(__atomic_load_n(&state.reentrant_fired, __ATOMIC_ACQUIRE) == 1);
    assert(state.reentrant_advance_rc == -1);
    assert(state.reentrant_begin_ticket == 0);
    assert(state.execute[0] == 1);
    assert(state.execute[1] == 0);
    assert(active[0].executed_lane == 1 && active[0].executed_work == 1);
    assert(active[1].executed_lane == 0 && active[1].executed_work == 0);
    for (uint32_t i = 0; i < 4; ++i) {
        assert(nested[i].state == (i < 2 ? reinterpret_cast<EmuState*>(uintptr_t{0x9000} * (i + 1)) : nullptr));
        assert(nested[i].kernel.tid == 300 + static_cast<int32_t>(i));
        assert(nested[i].kernel.cpu == i);
        assert(nested[i].continuation_limit == 9);
        assert(nested[i].executed_lane == 44 + i);
        assert(nested[i].executed_work == 55 + i);
        assert(nested[i].round_max_us == 123 + i);
        assert(nested[i].service == 8);
    }

    // Reuse the same pool with a fresh valid ticket and two active lanes.
    BrowserSmpSlice reuse[4]{};
    init_raw_targets(reuse, 2, 100, 0, 0);
    const int reused = ProbePoolRunSync(pool, 3u, 2u, reinterpret_cast<size_t>(reuse), nullptr, 4);
    assert(reused == 1);
    assert(state.execute[0] == 2 && state.execute[1] == 1);
    assert(reuse[0].executed_lane == 1 && reuse[0].executed_work == 1);
    assert(reuse[1].executed_lane == 2 && reuse[1].executed_work == 1);
    assert(fk_browser_pool_destroy(pool) == 1);
    for (uint32_t i = 0; i < 2; ++i) {
        assert(state.close[i] == 1 && state.retire[i] == 1);
        assert(state.close_thread[i] == threads[i]);
    }
    assert(ProbeLivePthreadCountJs() == 0);
    std::printf("[b28] browser prelaunch cpu rejection ok\n");
    std::printf("[b28] browser raw reentrant rejection ok\n");
}

void TestBrowserPoolProductionLifecycle() {
    assert(FiberCpu_SliceEntryV1(FIBER_CPU_SLICE_ABI_VERSION, static_cast<uint32_t>(sizeof(FiberCpuSliceRequestV1)),
                                 static_cast<uint32_t>(sizeof(FiberCpuSliceResultV1))) == &FiberCpu_RunSliceV1);
    assert(ProbeCreateBrowserPool(0) == nullptr);
    assert(ProbeCreateBrowserPool(1) == nullptr);
    assert(ProbeCreateBrowserPool(5) == nullptr);
    alignas(4096) std::array<uint32_t, 1024> code{0x91000400, 0x17ffffff}; // add x0, x0, #1; b
    char error[256]{};
    constexpr char options[] = "JitMode=region\0JitHotThreshold=1\0";
    auto* run = X86_CreateRun(options, sizeof(options) - 1, error, sizeof(error));
    auto* stop = AArch64_CreateRoundStop();
    assert(run && stop);
    for (int iteration = 0; iteration < 3; ++iteration) {
        const int lane_count = 2 + (iteration % 3);
        auto* pool = ProbeCreateBrowserPool(lane_count);
        assert(pool);
        assert(ProbeLivePthreadCountJs() == lane_count);
        auto* first = X86_CreateForRun(run);
        auto* second = X86_CreateForRun(run);
        assert(first && second);
        AArch64_Reset(first);
        AArch64_Reset(second);
        assert(AArch64_MemMapHostPage(first, Code, code.data(), 5));
        auto* mmu = X86_EngineGetMmu(first);
        assert(X86_EngineAttachMmu(second, mmu));
        X86_MmuRelease(mmu);
        BrowserSmpSlice slices[2]{{first}, {second}};
        BrowserSmpSlice duplicate[2]{{first}, {first}};
        BrowserSmpSlice holes[2]{};
        assert(ProbeRunBrowserRoundSync(nullptr, slices, 2, 8, 0, stop, nullptr) == 0);
        assert(ProbeRunBrowserRoundSync(pool, nullptr, 2, 8, 0, stop, nullptr) == 0);
        assert(ProbeRunBrowserRoundSync(pool, slices, 0, 8, 0, stop, nullptr) == 0);
        assert(ProbeRunBrowserRoundSync(pool, slices, lane_count + 1, 8, 0, stop, nullptr) == 0);
        assert(ProbeRunBrowserRoundSync(pool, slices, 2, 0, 0, stop, nullptr) == 0);
        assert(ProbeRunBrowserRoundSync(pool, slices, 2, 8, 0, nullptr, nullptr) == 0);
        assert(ProbeRunBrowserRoundSync(pool, duplicate, 2, 8, 0, stop, nullptr) == 0);
        for (auto* engine : {first, second}) {
            AArch64_RegWrite(engine, 0, 0);
            AArch64_RegWrite(engine, 32, Code);
        }
        AArch64_BeginBudgetRound(stop, 0);
        assert(ProbeRunBrowserRoundSync(pool, slices, 2, 8, 0, stop, nullptr) == 1);
        assert(ProbeRunBrowserRoundSync(pool, holes, 2, 8, 0, stop, nullptr) == 1);
        if (lane_count == 4) {
            // The full pool owns all four prewarmed workers, including lane
            // zero; a second create must fail its pthread spawn, roll back,
            // and leave this pool operational.
            assert(ProbeCreateBrowserPool(2) == nullptr);
            assert(ProbeLivePthreadCountJs() == 4);
            for (auto* engine : {first, second}) {
                AArch64_RegWrite(engine, 0, 0);
                AArch64_RegWrite(engine, 32, Code);
            }
            AArch64_BeginBudgetRound(stop, 0);
            assert(ProbeRunBrowserRoundSync(pool, slices, 2, 8, 0, stop, nullptr) == 1);
        }
        AArch64_DestroyBrowserPool(pool);
        assert(ProbeLivePthreadCountJs() == 0);
        X86_Destroy(first);
        X86_Destroy(second);
    }
    AArch64_DestroyRoundStop(stop);
    X86_DestroyRun(run);
    std::printf("[b23d] browser pool production lifecycle ok\n");
}

void TestBrowserLeases() {
    alignas(4096) std::array<uint32_t, 1024> loop{0x91000400, 0x17ffffff};                // add; b
    alignas(4096) std::array<uint32_t, 1024> service{0x91000400, 0xd4000001, 0x17fffffe}; // add; svc; b
    auto* stop = AArch64_CreateRoundStop();
    char error[256]{};
    constexpr char options[] = "JitMode=region\0JitHotThreshold=1\0";
    auto* run = X86_CreateRun(options, sizeof(options) - 1, error, sizeof(error));
    assert(run && stop);
    auto make_engine = [&](uint64_t address, uint32_t* code) {
        auto* engine = X86_CreateForRun(run);
        assert(engine);
        AArch64_Reset(engine);
        assert(AArch64_MemMapHostPage(engine, address, code, 5));
        AArch64_RegWrite(engine, 32, address);
        return engine;
    };
    constexpr uint64_t ServiceCode = Code + 0x1000;
    auto* primary0 = make_engine(Code, loop.data());
    auto* primary1 = make_engine(Code, loop.data());
    assert(AArch64_MemMapHostPage(primary1, ServiceCode, service.data(), 5));
    auto* candidate0 = make_engine(Code, loop.data());
    auto* pool = ProbeCreateBrowserPool(2);
    assert(pool);
    void* leases = fk_leases_new();
    assert(leases);
    ProbeLeaseRoute route{2ull, 0, 1}; // only physical lane 1 (pinned CPU 1) may claim
    BrowserSmpSlice slices[2]{};
    BrowserSmpSlice candidates[1]{};
    BrowserLeasePlan plan{};
    auto prepare = [&](BrowserSmpSlice* slice, EmuState* engine, uint32_t enabled, int32_t tid, uint32_t cpu) {
        *slice = {};
        slice->state = engine;
        slice->kernel.enabled = enabled;
        slice->kernel.tid = tid;
        slice->kernel.cpu = cpu;
        AArch64_RegWrite(engine, 0, 0);
        AArch64_RegWrite(engine, 8, 0);
        AArch64_RegWrite(engine, 32, Code);
    };
    auto reset_primaries = [&] {
        prepare(&slices[0], primary0, 1, 100, 0);
        prepare(&slices[1], primary1, 1, 101, 1);
    };
    auto reset_candidate = [&](int32_t tid) { prepare(&candidates[0], candidate0, 0, tid, 0); };
    auto reset_plan = [&](uint64_t generation) {
        plan = {};
        plan.candidates = candidates;
        plan.candidate_count = 1;
        plan.leases = leases;
        plan.reserved = 0;
        plan.generation = generation;
        for (int i = 0; i < 4; ++i) {
            plan.first_work[i] = 0;
            plan.slot[i] = -1;
            plan.next_work[i] = 0;
        }
    };

    // Invalid plan is rejected before dispatch.
    uint64_t generation = fk_leases_begin(leases, &route, 1, 3);
    assert(generation != 0);
    reset_primaries();
    reset_candidate(205);
    reset_plan(generation);
    plan.reserved = 1;
    AArch64_BeginBudgetRound(stop, 0);
    assert(ProbeRunBrowserRoundSync(pool, slices, 2, 32, 0, stop, &plan) == 0);
    assert(plan.slot[1] == -1 && AArch64_RegRead(candidate0, 0) == 0);
    assert(fk_leases_end(leases, generation) == 0);

    // Two distinct guest tasks execute on peer lane 1 in one owner submission.
    generation = fk_leases_begin(leases, &route, 1, 3);
    assert(generation != 0);
    reset_primaries();
    reset_candidate(201);
    reset_plan(generation);
    AArch64_BeginBudgetRound(stop, 0);
    assert(ProbeRunBrowserRoundSync(pool, slices, 2, 32, 0, stop, &plan) == 1);
    assert(plan.slot[0] == -1 && plan.slot[1] == 0);
    assert(plan.first_work[0] > 0 && plan.first_work[1] > 0);
    assert(plan.next_work[0] == 0 && plan.next_work[1] > 0);
    assert(candidates[0].service == 0 && candidates[0].kernel.enabled == 0);
    assert(candidates[0].kernel.tid == 201 && candidates[0].kernel.cpu == 1);
    assert(AArch64_RegRead(primary1, 0) > 0 && AArch64_RegRead(candidate0, 0) > 0);
    assert(fk_leases_end(leases, generation) == 1);

    // A stale pre-begin/ended generation claims nothing.
    generation = fk_leases_begin(leases, &route, 1, 3);
    assert(generation != 0);
    assert(fk_leases_end(leases, generation) == 0);
    reset_primaries();
    reset_candidate(202);
    reset_plan(generation);
    AArch64_BeginBudgetRound(stop, 0);
    assert(ProbeRunBrowserRoundSync(pool, slices, 2, 32, 0, stop, &plan) == 1);
    assert(plan.slot[0] == -1 && plan.slot[1] == -1 && plan.next_work[1] == 0);
    assert(plan.first_work[1] > 0 && AArch64_RegRead(candidate0, 0) == 0);
    assert(candidates[0].kernel.cpu == 0);

    // Deferred owner service on the primary suppresses the follow-up claim.
    generation = fk_leases_begin(leases, &route, 1, 3);
    assert(generation != 0);
    reset_primaries();
    reset_candidate(203);
    reset_plan(generation);
    AArch64_RegWrite(primary1, 8, 9999);
    AArch64_RegWrite(primary1, 32, ServiceCode);
    AArch64_BeginBudgetRound(stop, 0);
    assert(ProbeRunBrowserRoundSync(pool, slices, 2, 32, 0, stop, &plan) == 1);
    assert(slices[1].service == 1);
    assert(plan.slot[0] == -1 && plan.slot[1] == -1 && plan.next_work[1] == 0);
    assert(plan.first_work[1] > 0 && AArch64_RegRead(candidate0, 0) == 0);
    assert(candidates[0].kernel.cpu == 0);
    assert(fk_leases_end(leases, generation) == 0);

    // Urgent round stop suppresses the follow-up claim as well.
    generation = fk_leases_begin(leases, &route, 1, 3);
    assert(generation != 0);
    reset_primaries();
    reset_candidate(204);
    reset_plan(generation);
    AArch64_BeginBudgetRound(stop, 0);
    AArch64_RequestUrgentRoundStop(stop);
    assert(ProbeRunBrowserRoundSync(pool, slices, 2, 32, 0, stop, &plan) == 1);
    assert(plan.slot[0] == -1 && plan.slot[1] == -1 && plan.next_work[1] == 0);
    assert(AArch64_RegRead(candidate0, 0) == 0 && candidates[0].kernel.cpu == 0);
    assert(fk_leases_end(leases, generation) == 0);

    fk_leases_drop(leases);
    AArch64_DestroyBrowserPool(pool);
    X86_Destroy(primary0);
    X86_Destroy(primary1);
    X86_Destroy(candidate0);
    AArch64_DestroyRoundStop(stop);
    X86_DestroyRun(run);
    std::printf("[b23e] browser ready lease switch ok\n");
}

struct ProbeOwnedTaskRoots {
    void* process = nullptr;
    void* coord = nullptr;
    void* queue = nullptr;
    void* task = nullptr;
    void* leases = nullptr;
    uint64_t group_epoch = 0;
    uint64_t task_epoch = 0;
    int32_t tid = 0;
    int32_t ready_slot = -1;
    bool closed = false;

    explicit ProbeOwnedTaskRoots(int32_t task_tid)
        : tid(task_tid) {
        constexpr int32_t Tgid = 40;
        process = fk_process_new();
        assert(process);
        assert(fk_process_write(process, 0, Tgid) == 0);
        coord = fk_exit_new();
        assert(coord);
        group_epoch = fk_exit_group_register(coord, Tgid);
        assert(group_epoch != 0);
        task = fk_task_new(process, tid);
        assert(task);
        task_epoch = fk_exit_task_register_owned(coord, tid, Tgid, group_epoch, task);
        assert(task_epoch != 0);
        queue = fk_ready_new();
        assert(queue);
        ready_slot = fk_ready_push(queue, task);
        assert(ready_slot >= 0);
        assert(fk_task_ready_slot(task) == ready_slot);
    }
    ~ProbeOwnedTaskRoots() {
        // Clean lease pins, queue tokens and registration before dropping Task.
        if (leases)
            fk_leases_drop(leases);
        if (queue)
            fk_ready_drop(queue);
        if (task && coord && !closed)
            (void)fk_exit_task_close(coord, tid, task_epoch);
        if (coord)
            fk_exit_free(coord);
        if (task)
            fk_task_drop(task);
        if (process)
            fk_process_drop(process);
    }
    uint64_t begin_leases(uint64_t candidate_state) {
        assert(!leases);
        leases = fk_leases_new();
        assert(leases);
        ProbeOwnedLeaseRoute route{1ull << ProbeOwnedSwitchLane,
                                   0,
                                   0,
                                   task_epoch,
                                   static_cast<uint64_t>(reinterpret_cast<uintptr_t>(task)),
                                   candidate_state,
                                   tid,
                                   ready_slot};
        const uint64_t generation = fk_leases_begin_owned(leases, coord, &route, 1, 1ull << ProbeOwnedSwitchLane);
        assert(generation != 0);
        return generation;
    }
    void close_task() {
        assert(!closed && task && coord);
        assert(fk_exit_task_close(coord, tid, task_epoch) == 1);
        closed = true;
    }
    int32_t end_leases(uint64_t generation) {
        return fk_leases_end(leases, generation);
    }
};

void TestBrowserWorkerOwnedReadySwitch() {
    assert(ProbeLivePthreadCountJs() == 0);
    ProbePoolHookState state{};
    state.owner_thread = ProbeThreadId();
    auto hooks = ProbePoolHooksFor(&state);
    uint32_t threads[4]{};
    int32_t status = -1;
    void* pool = fk_browser_pool_create(2, &hooks, threads, &status);
    assert(pool && status == 1);
    assert(fk_browser_pool_set_stop_trace_v1(pool, 1) == 1);
    auto* futex_table = fk_futex_new();
    assert(futex_table);
    assert(ProbeLivePthreadCountJs() == 2);
    const unsigned owner_thread = ProbeThreadId();
    uint64_t next_generation = 1;
    auto init_slice = [](BrowserSmpSlice& s, uintptr_t state, int32_t tid) {
        s = {};
        s.state = reinterpret_cast<EmuState*>(state);
        s.kernel.tid = tid;
        s.kernel.cpu = ProbeOwnedSwitchLane;
    };
    enum class Kind {
        Normal,
        Close,
        Service,
        Stop,
        Drain,
        Resolved,
        StillPending,
        WaitValid,
        WaitNoTicket,
        WaitWoken,
        WaitMask,
        WaitAddress,
        WaitServiceResult,
        WaitServiceSlice,
        WaitUrgent,
        Reject,
    };
    struct Spec {
        const char* name;
        Kind kind;
        uint32_t advance_mode;
        int32_t stop_value;
        uint32_t primary_exit;
        uint32_t primary_service;
        bool close_before_release;
        bool reject;
        int32_t terminal;
        int32_t claims;
    };
    const Spec cases[] = {
        {"normal", Kind::Normal, 1, 0, 0, 0, false, false, 1, 1},
        {"close", Kind::Close, 1, 0, 0, 0, true, false, 1, 0},
        {"service", Kind::Service, 1, 0, 3, 1, false, false, 1, 0},
        {"stop", Kind::Stop, 1, 1, 0, 0, false, false, 1, 0},
        {"drain", Kind::Drain, 2, 0, 0, 0, false, false, 1, 1},
        {"resolved", Kind::Resolved, 1, 0, 0, 0, false, false, 1, 1},
        {"pending", Kind::StillPending, 1, 0, 0, 0, false, false, 1, 1},
        {"wait-valid", Kind::WaitValid, 1, 1, 3, 3, false, false, 1, 1},
        {"wait-no-ticket", Kind::WaitNoTicket, 1, 1, 3, 3, false, false, 1, 0},
        {"wait-woken", Kind::WaitWoken, 1, 1, 3, 3, false, false, 1, 0},
        {"wait-mask", Kind::WaitMask, 1, 1, 3, 3, false, false, 1, 0},
        {"wait-address", Kind::WaitAddress, 1, 1, 3, 3, false, false, 1, 0},
        {"wait-service-result", Kind::WaitServiceResult, 1, 1, 3, 1, false, false, 1, 0},
        {"wait-service-slice", Kind::WaitServiceSlice, 1, 1, 3, 3, false, false, 1, 0},
        {"wait-urgent", Kind::WaitUrgent, 1, 2, 3, 3, false, false, 1, 0},
        {"reject", Kind::Reject, 1, 0, 0, 0, false, true, 0, 1},
    };
    for (const Spec& spec : cases) {
        ProbeOwnedSwitchGate gate(spec.stop_value, spec.primary_exit, spec.primary_service, spec.reject);
        const bool park_case = spec.kind == Kind::WaitValid || spec.kind == Kind::WaitNoTicket ||
                               spec.kind == Kind::WaitWoken || spec.kind == Kind::WaitMask ||
                               spec.kind == Kind::WaitAddress || spec.kind == Kind::WaitServiceResult ||
                               spec.kind == Kind::WaitServiceSlice || spec.kind == Kind::WaitUrgent;
        if (park_case)
            gate.primary_stop = 1;
        gate.async_pump = spec.kind == Kind::Resolved || spec.kind == Kind::StillPending;
        gate.clear_pending_on_pump = spec.kind == Kind::Resolved;
        __atomic_store_n(&state.pending[ProbeOwnedSwitchLane], gate.async_pump ? 1 : 0, __ATOMIC_RELEASE);
        ProbeOwnedTaskRoots roots(ProbeOwnedSwitchCandidateTid);
        BrowserSmpSlice slices[2]{};
        BrowserSmpSlice candidates[1]{};
        BrowserLeasePlan plan{};
        init_slice(slices[ProbeOwnedSwitchLane], 0x9000, ProbeOwnedSwitchPrimaryTid);
        init_slice(candidates[0], 0xa000, ProbeOwnedSwitchCandidateTid);
        if (park_case) {
            auto& kernel = slices[ProbeOwnedSwitchLane].kernel;
            kernel.enabled = 1;
            kernel.allowed_cpus = 1ull << ProbeOwnedSwitchLane;
            kernel.futex_table = reinterpret_cast<uintptr_t>(futex_table);
            kernel.owner = ProbeOwnedSwitchParkOwner;
            kernel.user_limit = uint64_t{1} << 39;
            kernel.futexes = 1;
            kernel.address = Data;
            kernel.mask = 0xffffffffu;
            kernel.created = 1;
            kernel.last_pc = Code + 4;
            kernel.ticket = spec.kind == Kind::WaitNoTicket ? 0 : 0x1234;
            if (spec.kind == Kind::WaitWoken)
                kernel.woken = 1;
            if (spec.kind == Kind::WaitMask)
                kernel.mask = 0;
            if (spec.kind == Kind::WaitAddress)
                kernel.address = Data + 2;
            slices[ProbeOwnedSwitchLane].service = spec.kind == Kind::WaitServiceSlice ? 1 : 3;
        }
        plan.candidates = candidates;
        plan.candidate_count = 1;
        plan.reserved = 0;
        for (uint32_t i = 0; i < 4; ++i)
            plan.slot[i] = -1;
        const uint64_t lease_generation = roots.begin_leases(reinterpret_cast<uintptr_t>(candidates[0].state));
        plan.leases = roots.leases;
        plan.generation = lease_generation;
        state.owned = &gate;
        const uint64_t ticket = fk_browser_pool_begin(pool, 1u << ProbeOwnedSwitchLane, 2u,
                                                      reinterpret_cast<size_t>(slices), &plan, next_generation++);
        assert(ticket != 0);
        auto release_gates = [&] {
            gate.release_primary.store(1u, std::memory_order_release);
            gate.release_candidate.store(1u, std::memory_order_release);
        };
        auto require = [&](bool ok, const char* check) {
            if (!ok) {
                release_gates();
                std::printf("[b34] owned-switch-failure case=%s check=%s primary=%u candidate=%u calls=%u pumps=%u "
                            "failure=0x%x\n",
                            spec.name, check, gate.primary_state.load(std::memory_order_acquire),
                            gate.candidate_state.load(std::memory_order_acquire),
                            gate.calls.load(std::memory_order_acquire), gate.pump_count.load(std::memory_order_acquire),
                            gate.failure.load(std::memory_order_acquire));
            }
            assert(ok);
        };
        const bool expect_candidate = spec.kind == Kind::Normal || spec.kind == Kind::Drain ||
                                      spec.kind == Kind::Resolved || spec.kind == Kind::Reject ||
                                      spec.kind == Kind::WaitValid;
        require(ProbeOwnedSwitchWait(gate.primary_state, gate.failure), "primary-gate");
        require(gate.primary_state.load(std::memory_order_acquire) == 1u, "primary-gate-held");
        if (spec.kind == Kind::StillPending) {
            require(__atomic_load_n(&state.pending[ProbeOwnedSwitchLane], __ATOMIC_ACQUIRE) != 0,
                    "pending-after-resume");
            gate.release_candidate.store(1u, std::memory_order_release);
            gate.release_primary.store(1u, std::memory_order_release);
        } else {
            if (spec.close_before_release)
                roots.close_task();
            if (!expect_candidate)
                gate.release_candidate.store(1u, std::memory_order_release);
            gate.release_primary.store(1u, std::memory_order_release);
            if (expect_candidate) {
                require(ProbeOwnedSwitchWait(gate.candidate_state, gate.failure), "candidate-before-advance");
                const unsigned primary = gate.primary_thread.load(std::memory_order_acquire);
                const unsigned candidate = gate.candidate_thread.load(std::memory_order_acquire);
                require(primary != 0 && primary == candidate && primary == threads[ProbeOwnedSwitchLane] &&
                            primary != owner_thread && candidate != owner_thread,
                        "candidate-worker");
                gate.release_candidate.store(1u, std::memory_order_release);
            }
        }
        int rc = 0;
        if (spec.kind == Kind::StillPending) {
            rc = fk_browser_pool_advance(pool, ticket, 1);
            require(rc == 3, "owner-followup-pending");
            rc = fk_browser_pool_advance(pool, ticket, 1);
        } else {
            rc = fk_browser_pool_advance(pool, ticket, spec.advance_mode);
        }
        require(rc == spec.terminal, "terminal-advance");
        ProbeStopTraceV1 trace{};
        require(fk_browser_pool_stop_trace_v1(pool, ticket, &trace, ProbeStopTraceSize) == 1, "trace-snapshot");
        if (spec.kind == Kind::Stop)
            require(trace.phase == ProbeStopTracePhaseTerminal &&
                        trace.terminal_state == ProbeStopTraceTerminalSuccess && trace.failed == 0 &&
                        trace.reason == ProbeStopTraceReasonService && trace.observed_stop_bits == 1 &&
                        trace.observed_lane == ProbeStopTraceLaneNone && trace.logical_tid == ProbeStopTraceTidNone &&
                        trace.remaining_ticket_mask == 0,
                    "stop-trace");
        else if (spec.kind == Kind::Service)
            require(trace.reason == ProbeStopTraceReasonService && trace.observed_lane == ProbeOwnedSwitchLane &&
                        trace.logical_tid == ProbeOwnedSwitchPrimaryTid,
                    "service-trace");
        else if (spec.kind == Kind::Drain)
            require(trace.phase == ProbeStopTracePhaseTerminal &&
                        trace.terminal_state == ProbeStopTraceTerminalSuccess &&
                        trace.reason == ProbeStopTraceReasonMode2,
                    "drain-trace");
        else if (spec.kind == Kind::Normal || spec.kind == Kind::Resolved || spec.kind == Kind::StillPending)
            require(trace.phase == ProbeStopTracePhaseTerminal &&
                        trace.terminal_state == ProbeStopTraceTerminalSuccess &&
                        trace.reason == ProbeStopTraceReasonNormal,
                    "normal-trace");
        else if (spec.kind == Kind::WaitValid)
            require(trace.phase == ProbeStopTracePhaseTerminal &&
                        trace.terminal_state == ProbeStopTraceTerminalSuccess && trace.failed == 0 &&
                        trace.reason == ProbeStopTraceReasonWait && trace.observed_lane == ProbeOwnedSwitchLane &&
                        trace.logical_tid == ProbeOwnedSwitchPrimaryTid && trace.observed_stop_bits == 1,
                    "park-trace");
        else if (spec.kind == Kind::Reject)
            require(trace.phase == ProbeStopTracePhaseTerminal &&
                        trace.terminal_state == ProbeStopTraceTerminalFailed && trace.failed == 1,
                    "reject-trace");
        else if (park_case)
            require(trace.phase == ProbeStopTracePhaseTerminal &&
                        trace.terminal_state == ProbeStopTraceTerminalSuccess && trace.failed == 0,
                    "wait-negative-trace");
        require(fk_browser_pool_advance(pool, ticket, 1) == -1, "stale-advance");
        require(gate.primary_state.load(std::memory_order_acquire) == 2u &&
                    gate.primary_thread.load(std::memory_order_acquire) == threads[ProbeOwnedSwitchLane] &&
                    gate.primary_thread.load(std::memory_order_acquire) != owner_thread,
                "primary-worker");
        require(gate.failure.load(std::memory_order_acquire) == 0u, "hook-health");
        if (spec.kind == Kind::Resolved)
            require(gate.pump_count.load(std::memory_order_acquire) == 1u, "resolved-pump");
        else if (spec.kind == Kind::StillPending)
            require(gate.pump_count.load(std::memory_order_acquire) >= 1u, "pending-pump");
        require(plan.slot[0] == -1 && plan.first_work[0] == 0 && plan.next_work[0] == 0 &&
                    slices[0].executed_lane == 0 && slices[0].executed_work == 0,
                "inactive-lane");
        require(plan.first_work[1] == ProbeOwnedSwitchPrimaryWork &&
                    slices[1].executed_lane == ProbeOwnedSwitchLane + 1 &&
                    slices[1].executed_work == ProbeOwnedSwitchPrimaryWork &&
                    slices[1].kernel.tid == ProbeOwnedSwitchPrimaryTid &&
                    slices[1].kernel.enabled == (park_case ? 1u : 0u) && slices[1].kernel.cpu == ProbeOwnedSwitchLane,
                "primary-result");
        require(candidates[0].kernel.tid == ProbeOwnedSwitchCandidateTid && candidates[0].kernel.enabled == 0 &&
                    candidates[0].kernel.cpu == ProbeOwnedSwitchLane && candidates[0].service == 0,
                "candidate-identity");
        const int32_t claims = roots.end_leases(lease_generation);
        require(claims == spec.claims, "claims");
        if (expect_candidate || spec.kind == Kind::StillPending) {
            require(gate.calls.load(std::memory_order_acquire) == 2u &&
                        gate.candidate_state.load(std::memory_order_acquire) == 2u &&
                        gate.candidate_thread.load(std::memory_order_acquire) ==
                            gate.primary_thread.load(std::memory_order_acquire),
                    "candidate-hooks");
        } else {
            require(gate.calls.load(std::memory_order_acquire) == 1u &&
                        gate.candidate_state.load(std::memory_order_acquire) == 0u &&
                        gate.candidate_thread.load(std::memory_order_acquire) == 0u,
                    "no-early-candidate");
        }
        if (spec.kind == Kind::Normal || spec.kind == Kind::Drain || spec.kind == Kind::Resolved ||
            spec.kind == Kind::StillPending || spec.kind == Kind::WaitValid) {
            require(plan.slot[1] == 0 && plan.next_work[1] == ProbeOwnedSwitchCandidateWork &&
                        candidates[0].executed_lane == ProbeOwnedSwitchLane + 1 &&
                        candidates[0].executed_work == ProbeOwnedSwitchCandidateWork,
                    "candidate-result");
        } else if (spec.kind == Kind::Reject) {
            // Claimed candidate rejection still preserves the primary result.
            require(plan.first_work[1] == ProbeOwnedSwitchPrimaryWork &&
                        slices[1].executed_lane == ProbeOwnedSwitchLane + 1 &&
                        slices[1].executed_work == ProbeOwnedSwitchPrimaryWork,
                    "rejected-primary-preserved");
        } else {
            require(plan.slot[1] == -1 && plan.next_work[1] == 0 && candidates[0].executed_lane == 0 &&
                        candidates[0].executed_work == 0,
                    "no-candidate-result");
        }
        state.owned = nullptr;
    }
    assert(fk_browser_pool_destroy(pool) == 1);
    assert(ProbeLivePthreadCountJs() == 0);
    fk_futex_free(futex_table);
    std::printf("[b34] browser worker owned ready switch ok cases=normal,close,service,stop,reject,drain "
                "claims=1,0,0,0,1,1 owner_pump=none\n");
    std::printf("[b34] browser worker owned ready switch async ok cases=resolved,pending resolved_pumps=1 "
                "owner_followup=3,1 owner_pump=none\n");
}

struct ProbeGuestOwnedSwitchFixture {
    static constexpr uint32_t PrimaryBudget = 100'000;
    static constexpr uint64_t CandidateCode = Code + 0x1000;
    alignas(4096) std::array<uint32_t, 1024> primary_code{};
    alignas(4096) std::array<uint32_t, 1024> candidate_code{};
    AArch64_RoundStop* stop = nullptr;
    X86_RunContext* run = nullptr;
    EmuState* primary = nullptr;
    EmuState* candidate = nullptr;
    BrowserSmpPool* pool = nullptr;
    BrowserSmpSlice slices[1]{};
    BrowserSmpSlice candidates[1]{};
    BrowserLeasePlan plan{};
    ProbeStopTraceV1 trace{};
    uint64_t lease_generation = 0;
    char error[256]{};
    bool terminal = false;
    const char* tag = "guest-switch";
    const char* setup_check = nullptr;

    bool start() {
        setup_check = "initial-idle";
        if (ProbeLivePthreadCountJs() != 0)
            return false;
        setup_check = "create-run";
        constexpr char options[] = "JitMode=off\0";
        stop = AArch64_CreateRoundStop();
        run = X86_CreateRun(options, sizeof(options) - 1, error, sizeof(error));
        if (!stop || !run)
            return false;
        setup_check = "create-engines";
        primary = X86_CreateForRun(run);
        candidate = X86_CreateForRun(run);
        if (!primary || !candidate)
            return false;
        AArch64_Reset(primary);
        AArch64_Reset(candidate);
        setup_check = "map-primary";
        if (AArch64_MemMapHostPage(primary, Code, primary_code.data(), 5) != 1)
            return false;
        setup_check = "map-candidate";
        if (AArch64_MemMapHostPage(candidate, CandidateCode, candidate_code.data(), 5) != 1)
            return false;
        AArch64_RegWrite(primary, 0, 0);
        AArch64_RegWrite(primary, 8, 0);
        AArch64_RegWrite(primary, 32, Code);
        AArch64_RegWrite(candidate, 0, 0);
        AArch64_RegWrite(candidate, 8, 9999);
        AArch64_RegWrite(candidate, 32, CandidateCode);
        setup_check = "create-pool";
        pool = ProbeCreateBrowserPool(2);
        if (!pool)
            return false;
        setup_check = "pool-threads";
        if (ProbeLivePthreadCountJs() != 2)
            return false;
        setup_check = "trace-enable";
        if (AArch64_SetBrowserStopTraceV1(pool, 1) != 1)
            return false;
        return true;
    }

    void require(bool ok, const char* check) {
        if (ok)
            return;
        if (terminal) {
            std::printf("[b34] %s-failure check=%s trace=reason:%u,tid:%d,lane:%u,bits:%u "
                        "first_work:%u,next_work:%u slot0:%d "
                        "primary:work:%u,pc:%llu,x0:%llu "
                        "candidate:work:%u,pc:%llu,x0:%llu,service:%d\n",
                        tag, check, trace.reason, trace.logical_tid, trace.observed_lane, trace.observed_stop_bits,
                        plan.first_work[0], plan.next_work[0], plan.slot[0], slices[0].executed_work,
                        static_cast<unsigned long long>(AArch64_RegRead(primary, 32)),
                        static_cast<unsigned long long>(AArch64_RegRead(primary, 0)), candidates[0].executed_work,
                        static_cast<unsigned long long>(AArch64_RegRead(candidate, 32)),
                        static_cast<unsigned long long>(AArch64_RegRead(candidate, 0)), candidates[0].service);
        } else {
            std::printf("[b34] %s-failure check=%s\n", tag, check);
        }
        std::fflush(stdout);
        assert(ok);
    }

    uint64_t begin(ProbeOwnedTaskRoots& roots, uint32_t budget) {
        slices[0].state = primary;
        slices[0].kernel.enabled = 1;
        slices[0].kernel.tid = ProbeOwnedSwitchPrimaryTid;
        slices[0].kernel.cpu = ProbeOwnedSwitchLane;
        slices[0].kernel.allowed_cpus = 1ull << ProbeOwnedSwitchLane;
        candidates[0].state = candidate;
        candidates[0].kernel.enabled = 0;
        candidates[0].kernel.tid = ProbeOwnedSwitchCandidateTid;
        candidates[0].kernel.allowed_cpus = 1ull << ProbeOwnedSwitchLane;
        plan.candidates = candidates;
        plan.candidate_count = 1;
        plan.reserved = 0;
        lease_generation = roots.begin_leases(reinterpret_cast<uintptr_t>(candidate));
        plan.leases = roots.leases;
        plan.generation = lease_generation;
        for (int i = 0; i < 4; ++i)
            plan.slot[i] = -1;
        AArch64_BeginBudgetRound(stop, 0);
        return AArch64_BeginBrowserRound(pool, slices, 1, budget, 0, stop, &plan);
    }

    void finish_terminal(uint64_t ticket) {
        require(AArch64_AdvanceBrowserRound(pool, ticket, 1) == 1, "terminal-advance");
        terminal = true;
        require(AArch64_AdvanceBrowserRound(pool, ticket, 1) == -1, "stale-advance");
        require(AArch64_BrowserStopTraceV1(pool, ticket, &trace, ProbeStopTraceSize) == 1, "trace-snapshot");
    }

    void teardown() {
        AArch64_DestroyBrowserPool(pool);
        require(ProbeLivePthreadCountJs() == 0, "pool-join");
        X86_Destroy(primary);
        X86_Destroy(candidate);
        AArch64_DestroyRoundStop(stop);
        X86_DestroyRun(run);
        pool = nullptr;
        primary = nullptr;
        candidate = nullptr;
        stop = nullptr;
        run = nullptr;
    }
};

void TestBrowserGuestOwnedReadySwitch() {
    ProbeGuestOwnedSwitchFixture fixture;
    fixture.tag = "guest-owned-switch";
    fixture.primary_code = {0x91000400, 0x17ffffff};               // add x0, x0, #1; b -4
    fixture.candidate_code = {0x91001c00, 0xd4000001, 0x17ffffff}; // add x0, x0, #7; svc #0; b -4
    constexpr uint32_t PrimaryBudget = ProbeGuestOwnedSwitchFixture::PrimaryBudget;
    constexpr uint64_t CandidateCode = ProbeGuestOwnedSwitchFixture::CandidateCode;
    const bool started = fixture.start();
    fixture.require(started, fixture.setup_check);
    int32_t claims = -1;
    {
        ProbeOwnedTaskRoots roots(ProbeOwnedSwitchCandidateTid);
        const uint64_t ticket = fixture.begin(roots, PrimaryBudget);
        fixture.require(ticket != 0, "begin");
        uint32_t stop_bits = 0;
        bool service_observed = false;
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        for (;;) {
            stop_bits = fixture.stop->requested.load(std::memory_order_acquire);
            if (stop_bits & fiberish::kGuestRoundServiceStop) {
                service_observed = true;
                break;
            }
            if (std::chrono::steady_clock::now() >= deadline)
                break;
            std::this_thread::yield();
        }
        if (!service_observed || stop_bits != fiberish::kGuestRoundServiceStop) {
            std::printf("[b34] guest-owned-switch-failure check=service-stop bits=%u\n", stop_bits);
            std::fflush(stdout);
            const int drain_rc = AArch64_AdvanceBrowserRound(fixture.pool, ticket, 2);
            if (drain_rc == 0 || drain_rc == 1) {
                fixture.terminal = true;
                (void)AArch64_BrowserStopTraceV1(fixture.pool, ticket, &fixture.trace, ProbeStopTraceSize);
            }
        }
        fixture.require(service_observed && stop_bits == fiberish::kGuestRoundServiceStop, "service-stop");
        fixture.finish_terminal(ticket);
        const ProbeStopTraceV1& trace = fixture.trace;
        const BrowserLeasePlan& plan = fixture.plan;
        fixture.require(trace.size == ProbeStopTraceSize && trace.version == ProbeStopTraceVersion &&
                            trace.phase == ProbeStopTracePhaseTerminal && trace.reason == ProbeStopTraceReasonService &&
                            trace.generation == ticket && trace.initial_active_mask == 1 &&
                            trace.observed_peer_mask == 0 && trace.remaining_ticket_mask == 0 &&
                            trace.terminal_state == ProbeStopTraceTerminalSuccess && trace.failed == 0 &&
                            trace.observed_lane == 0 && trace.logical_tid == ProbeOwnedSwitchCandidateTid &&
                            trace.observed_stop_bits == fiberish::kGuestRoundServiceStop &&
                            trace.failed_lane == ProbeStopTraceLaneNone,
                        "trace-fields");
        fixture.require(plan.slot[0] == 0 && plan.slot[1] == -1 && plan.first_work[1] == 0 && plan.next_work[1] == 0,
                        "plan-slots");
        fixture.require(plan.first_work[0] == PrimaryBudget && plan.next_work[0] == 2, "plan-work");
        fixture.require(
            fixture.slices[0].executed_lane == 1 && fixture.slices[0].executed_work == plan.first_work[0] &&
                fixture.slices[0].service == 0 && fixture.slices[0].kernel.tid == ProbeOwnedSwitchPrimaryTid &&
                fixture.slices[0].kernel.cpu == ProbeOwnedSwitchLane && fixture.slices[0].kernel.enabled == 1,
            "primary-result");
        fixture.require(
            fixture.candidates[0].executed_lane == 1 && fixture.candidates[0].executed_work == plan.next_work[0] &&
                fixture.candidates[0].service == 1 &&
                fixture.candidates[0].kernel.tid == ProbeOwnedSwitchCandidateTid &&
                fixture.candidates[0].kernel.cpu == ProbeOwnedSwitchLane && fixture.candidates[0].kernel.enabled == 0,
            "candidate-result");
        fixture.require(AArch64_RegRead(fixture.primary, 0) == PrimaryBudget / 2 &&
                            AArch64_RegRead(fixture.primary, 32) == Code,
                        "primary-regs");
        fixture.require(AArch64_RegRead(fixture.candidate, 0) == 7 && AArch64_RegRead(fixture.candidate, 8) == 9999 &&
                            AArch64_RegRead(fixture.candidate, 32) == CandidateCode + 8,
                        "candidate-regs");
        claims = roots.end_leases(fixture.lease_generation);
    }
    fixture.require(claims == 1, "claims");
    fixture.teardown();
    std::printf("[b34] browser guest owned ready switch ok claims=1 lane=0 cpu=1 primary_x0=50000 "
                "primary_work=100000 candidate_tid=201 candidate_x0=7 candidate_pc=+8 candidate_service=1 "
                "trace_lane=0 trace_tid=201 owner_pump=none\n");
}

void RunBrowserGuestWaitParkOwnedReadySwitch(bool wake) {
    constexpr uint32_t LoopCount = 100'000;
    constexpr uint32_t WaitBudget = 1'000'000;
    constexpr uint32_t PrimaryWork = 2 + 2 * LoopCount + 1; // movz, movk, loop, SVC
    const uint32_t CandidateWork = wake ? 1u : 2u;          // SVC, or STLR + SVC
    static_assert(PrimaryWork < WaitBudget);
    constexpr uint64_t CandidateCode = ProbeGuestOwnedSwitchFixture::CandidateCode;
    constexpr uint64_t Owner = ProbeOwnedSwitchParkOwner;
    constexpr uint64_t FutexWord = Data;
    constexpr uint64_t FlagAddress = Data + 64;
    constexpr uint32_t FlagIndex = static_cast<uint32_t>((FlagAddress - Data) / sizeof(uint32_t));
    constexpr uint32_t DistinctiveValue = 0x5a5a1234u;
    constexpr uint64_t UnknownSyscall = 777;
    constexpr uint64_t PostWait = Code + 5 * sizeof(uint32_t);
    const uint64_t PostCandidate = CandidateCode + CandidateWork * sizeof(uint32_t);
    const FutexKey futex_key{Owner, Data, 0, 0};
    alignas(4096) std::array<uint32_t, 1024> shared_data{};
    auto* table = fk_futex_new();
    assert(table);
    ProbeGuestOwnedSwitchFixture fixture;
    fixture.tag = wake ? "guest-park-wake" : "guest-park-switch";
    fixture.primary_code = {
        0xd290d409, // movz x9, #0x86a0
        0xf2a00029, // movk x9, #1, lsl #16
        0xf1000529, // subs x9, x9, #1
        0x54ffffe1, // b.ne loop
        0xd4000001, // svc #0 (FUTEX_WAIT_PRIVATE)
        0x17ffffff, // b -4
    };
    if (wake) {
        fixture.candidate_code = {
            0xd4000001, // svc #0 (FUTEX_WAKE_PRIVATE)
        };
    } else {
        fixture.candidate_code = {
            0x889ffd43, // stlr w3, [x10]
            0xd4000001, // svc #0 (unknown syscall)
            0x17ffffff, // b -4
        };
    }
    const bool started = fixture.start();
    fixture.require(started, fixture.setup_check);
    fixture.require(AArch64_MemMapHostPage(fixture.primary, Data, shared_data.data(), 3 | 64) == 1, "map-primary-data");
    fixture.require(AArch64_MemMapHostPage(fixture.candidate, Data, shared_data.data(), 3 | 64) == 1,
                    "map-candidate-data");
    AArch64_RegWrite(fixture.primary, 0, FutexWord);
    AArch64_RegWrite(fixture.primary, 1, 128); // FUTEX_WAIT_PRIVATE
    AArch64_RegWrite(fixture.primary, 2, 0);
    AArch64_RegWrite(fixture.primary, 3, 0);
    AArch64_RegWrite(fixture.primary, 8, 98); // futex
    AArch64_RegWrite(fixture.primary, 9, 0);
    if (wake) {
        AArch64_RegWrite(fixture.candidate, 0, Data);
        AArch64_RegWrite(fixture.candidate, 1, 129); // FUTEX_WAKE_PRIVATE
        AArch64_RegWrite(fixture.candidate, 2, 1);
        AArch64_RegWrite(fixture.candidate, 8, 98); // futex
    } else {
        AArch64_RegWrite(fixture.candidate, 3, DistinctiveValue);
        AArch64_RegWrite(fixture.candidate, 10, FlagAddress);
        AArch64_RegWrite(fixture.candidate, 8, UnknownSyscall);
    }
    fixture.slices[0].kernel.futex_table = reinterpret_cast<uintptr_t>(table);
    fixture.slices[0].kernel.owner = Owner;
    fixture.slices[0].kernel.user_limit = uint64_t{1} << 39;
    if (wake) {
        fixture.candidates[0].kernel.futex_table = fixture.slices[0].kernel.futex_table;
        fixture.candidates[0].kernel.owner = fixture.slices[0].kernel.owner;
        fixture.candidates[0].kernel.user_limit = fixture.slices[0].kernel.user_limit;
    }
    const uint64_t before_epoch = fk_futex_epoch(table, futex_key);
    int32_t claims = -1;
    {
        ProbeOwnedTaskRoots roots(ProbeOwnedSwitchCandidateTid);
        const uint64_t ticket = fixture.begin(roots, WaitBudget);
        fixture.require(ticket != 0, "begin");
        bool progressed = false;
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        for (;;) {
            if (wake) {
                if (fk_futex_epoch(table, futex_key) == before_epoch + 1) {
                    progressed = true;
                    break;
                }
            } else if (__atomic_load_n(&shared_data[FlagIndex], __ATOMIC_ACQUIRE) == DistinctiveValue) {
                progressed = true;
                break;
            }
            if (std::chrono::steady_clock::now() >= deadline)
                break;
            std::this_thread::yield();
        }
        if (!progressed) {
            const int drain_rc = AArch64_AdvanceBrowserRound(fixture.pool, ticket, 2);
            const char* check = wake ? "wake-before-advance" : "handoff-before-advance";
            if (drain_rc == 0 || drain_rc == 1) {
                fixture.terminal = true;
                ProbeStopTraceV1 diag{};
                const int diag_rc = AArch64_BrowserStopTraceV1(fixture.pool, ticket, &diag, ProbeStopTraceSize);
                if (diag_rc == 1)
                    fixture.trace = diag;
                if (wake) {
                    std::printf(
                        "[b34] guest-park-wake-failure check=%s drain=%d trace=%d epoch=%llu expected=%llu "
                        "slot0=%d first_work=%u next_work=%u primary_service=%d primary_lane=%u "
                        "primary_work=%u candidate_service=%d candidate_lane=%u candidate_work=%u "
                        "trace=reason:%u,tid:%d,lane:%u,bits:%u\n",
                        check, drain_rc, diag_rc, static_cast<unsigned long long>(fk_futex_epoch(table, futex_key)),
                        static_cast<unsigned long long>(before_epoch + 1), fixture.plan.slot[0],
                        fixture.plan.first_work[0], fixture.plan.next_work[0], fixture.slices[0].service,
                        fixture.slices[0].executed_lane, fixture.slices[0].executed_work, fixture.candidates[0].service,
                        fixture.candidates[0].executed_lane, fixture.candidates[0].executed_work, fixture.trace.reason,
                        fixture.trace.logical_tid, fixture.trace.observed_lane, fixture.trace.observed_stop_bits);
                } else {
                    std::printf("[b34] guest-park-switch-failure check=%s drain=%d trace=%d flag=0x%x slot0=%d "
                                "first_work=%u next_work=%u primary_service=%d primary_lane=%u primary_work=%u "
                                "candidate_service=%d candidate_lane=%u candidate_work=%u "
                                "trace=reason:%u,tid:%d,lane:%u,bits:%u\n",
                                check, drain_rc, diag_rc, __atomic_load_n(&shared_data[FlagIndex], __ATOMIC_ACQUIRE),
                                fixture.plan.slot[0], fixture.plan.first_work[0], fixture.plan.next_work[0],
                                fixture.slices[0].service, fixture.slices[0].executed_lane,
                                fixture.slices[0].executed_work, fixture.candidates[0].service,
                                fixture.candidates[0].executed_lane, fixture.candidates[0].executed_work,
                                fixture.trace.reason, fixture.trace.logical_tid, fixture.trace.observed_lane,
                                fixture.trace.observed_stop_bits);
                }
            } else {
                std::printf("[b34] %s-failure check=%s drain=%d terminal=0 borrowed=unread\n", fixture.tag, check,
                            drain_rc);
            }
            std::fflush(stdout);
            fixture.require(false, check);
        }
        fixture.finish_terminal(ticket);
        fixture.require(fixture.stop->requested.load(std::memory_order_acquire) == fiberish::kGuestRoundServiceStop,
                        "stop-service");
        const ProbeStopTraceV1& trace = fixture.trace;
        const BrowserLeasePlan& plan = fixture.plan;
        fixture.require(trace.size == ProbeStopTraceSize && trace.version == ProbeStopTraceVersion &&
                            trace.phase == ProbeStopTracePhaseTerminal && trace.reason == ProbeStopTraceReasonWait &&
                            trace.generation == ticket && trace.initial_active_mask == 1 &&
                            trace.observed_peer_mask == 0 && trace.remaining_ticket_mask == 0 &&
                            trace.terminal_state == ProbeStopTraceTerminalSuccess && trace.failed == 0 &&
                            trace.observed_lane == 0 && trace.logical_tid == ProbeOwnedSwitchPrimaryTid &&
                            trace.observed_stop_bits == fiberish::kGuestRoundServiceStop &&
                            trace.failed_lane == ProbeStopTraceLaneNone,
                        "trace-fields");
        fixture.require(plan.slot[0] == 0 && plan.slot[1] == -1 && plan.first_work[1] == 0 && plan.next_work[1] == 0,
                        "plan-slots");
        fixture.require(plan.first_work[0] == PrimaryWork && plan.next_work[0] == CandidateWork, "plan-work");
        fixture.require(
            fixture.slices[0].executed_lane == 1 && fixture.slices[0].executed_work == PrimaryWork &&
                fixture.slices[0].service == 3 && fixture.slices[0].kernel.tid == ProbeOwnedSwitchPrimaryTid &&
                fixture.slices[0].kernel.cpu == ProbeOwnedSwitchLane && fixture.slices[0].kernel.enabled == 1,
            "primary-result");
        const int32_t expected_candidate_service = wake ? 3 : 1;
        fixture.require(
            fixture.candidates[0].executed_lane == 1 && fixture.candidates[0].executed_work == CandidateWork &&
                fixture.candidates[0].service == expected_candidate_service &&
                fixture.candidates[0].kernel.tid == ProbeOwnedSwitchCandidateTid &&
                fixture.candidates[0].kernel.cpu == ProbeOwnedSwitchLane && fixture.candidates[0].kernel.enabled == 0,
            "candidate-result");
        fixture.require(fixture.slices[0].kernel.last_pc == PostWait && fixture.slices[0].kernel.address == FutexWord &&
                            fixture.slices[0].kernel.mask == 0xffffffffu && fixture.slices[0].kernel.ticket != 0 &&
                            fixture.slices[0].kernel.created == 1 && fixture.slices[0].kernel.woken == 0 &&
                            fixture.slices[0].kernel.futexes == 1,
                        "primary-kernel");
        const uint64_t original_ticket = fixture.slices[0].kernel.ticket;
        fixture.require(AArch64_RegRead(fixture.primary, 32) == PostWait &&
                            AArch64_RegRead(fixture.primary, 0) == FutexWord &&
                            AArch64_RegRead(fixture.primary, 1) == 128 && AArch64_RegRead(fixture.primary, 2) == 0 &&
                            AArch64_RegRead(fixture.primary, 3) == 0 && AArch64_RegRead(fixture.primary, 8) == 98 &&
                            AArch64_RegRead(fixture.primary, 9) == 0,
                        "primary-regs");
        if (wake) {
            fixture.require(
                AArch64_RegRead(fixture.candidate, 32) == PostCandidate && AArch64_RegRead(fixture.candidate, 0) == 1 &&
                    AArch64_RegRead(fixture.candidate, 1) == 129 && AArch64_RegRead(fixture.candidate, 2) == 1 &&
                    AArch64_RegRead(fixture.candidate, 8) == 98,
                "candidate-regs");
            fixture.require(fixture.candidates[0].kernel.last_pc == PostCandidate &&
                                fixture.candidates[0].kernel.woken == 1 && fixture.candidates[0].kernel.ticket == 0 &&
                                original_ticket != 0 && fixture.plan.next_work[0] == 1 &&
                                fixture.candidates[0].executed_work == 1,
                            "candidate-wake");
            fixture.require(fk_futex_epoch(table, futex_key) == before_epoch + 1, "wake-epoch");
            fixture.require(fk_futex_count(table, futex_key) == 0, "no-waiters");
            FutexCompletion completion{};
            fixture.require(fk_futex_drain(table, futex_key, &completion, 1) == 1 &&
                                completion.ticket == original_ticket && completion.drained,
                            "original-drain");
            fixture.require(fk_futex_drain(table, futex_key, &completion, 1) == 0, "drain-once");
        } else {
            fixture.require(AArch64_RegRead(fixture.candidate, 32) == PostCandidate &&
                                AArch64_RegRead(fixture.candidate, 0) == 0 &&
                                AArch64_RegRead(fixture.candidate, 3) == DistinctiveValue &&
                                AArch64_RegRead(fixture.candidate, 8) == UnknownSyscall &&
                                AArch64_RegRead(fixture.candidate, 10) == FlagAddress,
                            "candidate-regs");
            fixture.require(__atomic_load_n(&shared_data[FlagIndex], __ATOMIC_ACQUIRE) == DistinctiveValue &&
                                __atomic_load_n(&shared_data[0], __ATOMIC_ACQUIRE) == 0,
                            "flag-memory");
            fixture.require(fk_futex_count(table, futex_key) == 1, "waiter-count");
            fixture.require(fk_futex_next(table, futex_key, 0) == original_ticket, "original-ticket");
            fixture.require(fk_futex_wake_parallel(table, futex_key, 0xffffffffu, 1) == 1, "original-wake");
            fixture.require(fk_futex_count(table, futex_key) == 0 &&
                                fk_futex_wake_parallel(table, futex_key, 0xffffffffu, 1) == 0,
                            "wake-once");
            FutexCompletion completion{};
            fixture.require(fk_futex_drain(table, futex_key, &completion, 1) == 1 &&
                                completion.ticket == original_ticket && completion.drained,
                            "original-drain");
            fixture.require(fk_futex_drain(table, futex_key, &completion, 1) == 0, "drain-once");
        }
        claims = roots.end_leases(fixture.lease_generation);
    }
    fixture.require(claims == 1, "claims");
    fixture.teardown();
    fk_futex_free(table);
    if (wake) {
        std::printf("[b34] browser guest wait park wake ok claims=1 waiter=0 lane=0 cpu=1 "
                    "primary_work=200003 primary_pc=+20 primary_service=3 candidate_tid=201 "
                    "candidate_work=1 candidate_pc=+4 candidate_service=3 candidate_woken=1 "
                    "candidate_ticket=0 epoch=+1 drain=primary_once trace=wait,0,101 stop=service owner_pump=none\n");
    } else {
        std::printf("[b34] browser guest wait park ready switch ok claims=1 waiter=1 lane=0 cpu=1 "
                    "primary_work=200003 primary_pc=+20 primary_service=3 candidate_tid=201 "
                    "candidate_work=2 candidate_pc=+8 candidate_service=1 candidate_flag=0x5a5a1234 "
                    "trace=wait,0,101 stop=service owner_pump=none\n");
    }
}

void TestBrowserGuestWaitParkOwnedReadySwitchGrantRejections() {
    assert(ProbeLivePthreadCountJs() == 0);
    auto* table = fk_futex_new();
    auto* other_table = fk_futex_new();
    auto* primary_engine = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    auto* candidate_engine = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    assert(table && other_table && primary_engine && candidate_engine);
    AArch64_Reset(primary_engine);
    AArch64_Reset(candidate_engine);
    ProbePoolHookState hook_state{};
    hook_state.owner_thread = ProbeThreadId();
    hook_state.custom_result = 1;
    hook_state.custom_exit = 0;
    hook_state.custom_stop_requested = fiberish::kGuestRoundServiceStop;
    hook_state.custom_service = 0;
    hook_state.custom_interrupt_vector = -1;
    auto hooks = ProbePoolHooksFor(&hook_state);
    uint32_t threads[4]{};
    int32_t status = -1;
    void* pool = fk_browser_pool_create(2, &hooks, threads, &status);
    assert(pool && status == 1);
    assert(ProbeLivePthreadCountJs() == 2);
    constexpr uint64_t Owner = ProbeOwnedSwitchParkOwner;
    constexpr uint64_t UserLimit = uint64_t{1} << 39;
    BrowserSmpSlice slices[2]{};
    BrowserSmpSlice candidates[1]{};
    BrowserLeasePlan plan{};
    uint64_t next_generation = 1;
    auto reset_fixture = [&] {
        slices[0] = {};
        slices[1] = {};
        candidates[0] = {};
        auto& primary = slices[ProbeOwnedSwitchLane];
        primary.state = primary_engine;
        primary.kernel.enabled = 1;
        primary.kernel.tid = ProbeOwnedSwitchPrimaryTid;
        primary.kernel.cpu = ProbeOwnedSwitchLane;
        primary.kernel.allowed_cpus = 1ull << ProbeOwnedSwitchLane;
        primary.kernel.futex_table = reinterpret_cast<uintptr_t>(table);
        primary.kernel.owner = Owner;
        primary.kernel.user_limit = UserLimit;
        primary.continuation_limit = 0;
        primary.round_max_us = 0;
        auto& candidate = candidates[0];
        candidate.state = candidate_engine;
        candidate.kernel.enabled = 0;
        candidate.kernel.tid = ProbeOwnedSwitchCandidateTid;
        candidate.kernel.cpu = ProbeOwnedSwitchLane;
        candidate.kernel.allowed_cpus = 1ull << ProbeOwnedSwitchLane;
        candidate.kernel.futex_table = primary.kernel.futex_table;
        candidate.kernel.owner = primary.kernel.owner;
        candidate.kernel.user_limit = primary.kernel.user_limit;
        candidate.continuation_limit = 0;
        candidate.round_max_us = 0;
    };
    auto reset_plan = [&](void* leases, uint64_t lease_generation) {
        plan = {};
        plan.candidates = candidates;
        plan.candidate_count = 1;
        plan.leases = leases;
        plan.reserved = 0;
        plan.generation = lease_generation;
        for (int i = 0; i < 4; ++i)
            plan.slot[i] = -1;
    };
    enum class LeaseKind { Owned, Anonymous, Stale };
    enum class Mutation {
        None,
        TupleTable,
        TupleOwner,
        TupleLimit,
        TuplePartial,
        ForeignWritablePage,
        DirtyResult,
        DisabledPrimary,
    };
    struct RejectCase {
        const char* name;
        LeaseKind lease;
        Mutation mutation;
    };
    const RejectCase cases[] = {
        {"anonymous", LeaseKind::Anonymous, Mutation::None},
        {"stale", LeaseKind::Stale, Mutation::None},
        {"tuple-table", LeaseKind::Owned, Mutation::TupleTable},
        {"tuple-owner", LeaseKind::Owned, Mutation::TupleOwner},
        {"tuple-limit", LeaseKind::Owned, Mutation::TupleLimit},
        {"tuple-partial", LeaseKind::Owned, Mutation::TuplePartial},
        {"foreign-writable-page", LeaseKind::Owned, Mutation::ForeignWritablePage},
        {"dirty-result", LeaseKind::Owned, Mutation::DirtyResult},
        {"disabled-primary", LeaseKind::Owned, Mutation::DisabledPrimary},
    };
    auto reject_begin = [&](const RejectCase& spec) {
        const uint64_t ticket = fk_browser_pool_begin(pool, 1u << ProbeOwnedSwitchLane, 2u,
                                                      reinterpret_cast<size_t>(slices), &plan, next_generation++);
        if (ticket != 0) {
            std::printf("[b34] guest-wake-grant-reject-failure case=%s ticket=%llu\n", spec.name,
                        static_cast<unsigned long long>(ticket));
            std::fflush(stdout);
            (void)fk_browser_pool_advance(pool, ticket, 2);
        }
        assert(ticket == 0);
        assert(hook_state.execute[0] == 0 && hook_state.execute[1] == 0);
    };
    for (const RejectCase& spec : cases) {
        reset_fixture();
        auto& primary = slices[ProbeOwnedSwitchLane];
        auto& candidate = candidates[0];
        switch (spec.mutation) {
        case Mutation::None:
            break;
        case Mutation::TupleTable:
            candidate.kernel.futex_table = reinterpret_cast<uintptr_t>(other_table);
            break;
        case Mutation::TupleOwner:
            candidate.kernel.owner = Owner + 1;
            break;
        case Mutation::TupleLimit:
            candidate.kernel.user_limit = UserLimit << 1;
            break;
        case Mutation::TuplePartial:
            candidate.kernel.owner = 0;
            candidate.kernel.user_limit = 0;
            break;
        case Mutation::ForeignWritablePage:
            candidate.kernel.writable_page = Data;
            break;
        case Mutation::DirtyResult:
            candidate.service = 1;
            candidate.executed_lane = 1;
            candidate.executed_work = 1;
            candidate.kernel.last_pc = Code;
            candidate.kernel.identities = 1;
            candidate.kernel.fallbacks = 1;
            candidate.kernel.queries = 1;
            candidate.kernel.clocks = 1;
            candidate.kernel.address = Data;
            candidate.kernel.ticket = 1;
            candidate.kernel.mask = 1;
            candidate.kernel.created = 1;
            candidate.kernel.woken = 1;
            candidate.kernel.futexes = 1;
            candidate.kernel.fd_calls = 1;
            candidate.kernel.reads = 1;
            candidate.kernel.dups = 1;
            candidate.kernel.closes = 1;
            candidate.kernel.preads = 1;
            candidate.kernel.cross_closes = 1;
            candidate.kernel.page_reads = 1;
            candidate.kernel.deferred_nr = 1;
            candidate.kernel.deferred_reason = 1;
            break;
        case Mutation::DisabledPrimary:
            primary.kernel.enabled = 0;
            break;
        }
        auto candidate_state = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(candidate_engine));
        if (spec.lease == LeaseKind::Owned) {
            ProbeOwnedTaskRoots roots(ProbeOwnedSwitchCandidateTid);
            const uint64_t lease_generation = roots.begin_leases(candidate_state);
            reset_plan(roots.leases, lease_generation);
            reject_begin(spec);
            assert(roots.end_leases(lease_generation) == 0);
        } else if (spec.lease == LeaseKind::Anonymous) {
            void* leases = fk_leases_new();
            assert(leases);
            ProbeLeaseRoute route{1ull << ProbeOwnedSwitchLane, 0, 0};
            const uint64_t lease_generation = fk_leases_begin(leases, &route, 1, 1ull << ProbeOwnedSwitchLane);
            assert(lease_generation != 0);
            reset_plan(leases, lease_generation);
            reject_begin(spec);
            assert(fk_leases_end(leases, lease_generation) == 0);
            fk_leases_drop(leases);
        } else {
            ProbeOwnedTaskRoots roots(ProbeOwnedSwitchCandidateTid);
            const uint64_t stale_generation = roots.begin_leases(candidate_state);
            assert(roots.end_leases(stale_generation) == 0);
            reset_plan(roots.leases, stale_generation);
            reject_begin(spec);
            assert(fk_leases_end(roots.leases, stale_generation) == -1);
        }
    }
    reset_fixture();
    {
        auto candidate_state = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(candidate_engine));
        ProbeOwnedTaskRoots roots(ProbeOwnedSwitchCandidateTid);
        const uint64_t lease_generation = roots.begin_leases(candidate_state);
        reset_plan(roots.leases, lease_generation);
        const uint64_t ticket = fk_browser_pool_begin(pool, 1u << ProbeOwnedSwitchLane, 2u,
                                                      reinterpret_cast<size_t>(slices), &plan, next_generation++);
        if (ticket == 0) {
            std::printf("[b34] guest-wake-grant-reject-failure case=valid-retry ticket=0\n");
            std::fflush(stdout);
        }
        assert(ticket != 0);
        assert(fk_browser_pool_advance(pool, ticket, 1) == 1);
        assert(hook_state.execute[0] == 0 && hook_state.execute[1] == 1);
        assert(roots.end_leases(lease_generation) == 0);
    }
    assert(fk_browser_pool_destroy(pool) == 1);
    assert(ProbeLivePthreadCountJs() == 0);
    X86_Destroy(primary_engine);
    X86_Destroy(candidate_engine);
    fk_futex_free(table);
    fk_futex_free(other_table);
}

void TestBrowserGuestWaitParkOwnedReadySwitch() {
    RunBrowserGuestWaitParkOwnedReadySwitch(true);
    RunBrowserGuestWaitParkOwnedReadySwitch(false);
    TestBrowserGuestWaitParkOwnedReadySwitchGrantRejections();
}

void TestBrowserIndependentLaneJobs() {
    // No lease plan is supplied and the obsolete followup hook is gone: the target
    // lane's second execute_v2 can only be the coordinator's fresh tracked job after
    // the first completion is consumed.
    const int live_before = ProbeLivePthreadCountJs();
    assert(live_before == 0);
    assert(AArch64_CreateBrowserPoolChecked(2, ProbeBrowserAbiVersion, 248,
                                            static_cast<uint32_t>(sizeof(BrowserKernel))) == nullptr);
    assert(ProbeLivePthreadCountJs() == live_before);
    assert(AArch64_CreateBrowserPoolChecked(2, ProbeBrowserAbiVersion - 1,
                                            static_cast<uint32_t>(sizeof(BrowserSmpSlice)),
                                            static_cast<uint32_t>(sizeof(BrowserKernel))) == nullptr);
    assert(ProbeLivePthreadCountJs() == live_before);
    assert(AArch64_CreateBrowserPoolChecked(2, ProbeBrowserAbiVersion, static_cast<uint32_t>(sizeof(BrowserSmpSlice)),
                                            static_cast<uint32_t>(sizeof(BrowserKernel) - 8)) == nullptr);
    assert(ProbeLivePthreadCountJs() == live_before);
    ProbeIndependentGate gate{};
    uint64_t next_generation = 1;
    auto take_generation = [&]() -> uint64_t {
        const uint64_t generation = next_generation++;
        assert(generation != 0);
        return generation;
    };
    auto setup_targets = [](BrowserSmpSlice* targets, uint32_t lanes, uint32_t target) {
        for (uint32_t i = 0; i < 4; ++i)
            targets[i] = {};
        for (uint32_t i = 0; i < lanes; ++i) {
            targets[i].state = reinterpret_cast<EmuState*>(uintptr_t{0x1000} * (i + 1));
            targets[i].kernel.tid = 100 + static_cast<int32_t>(i);
            targets[i].continuation_limit = i == target ? 1u : 0u;
            targets[i].round_max_us = 0;
        }
    };
    uint32_t pairs = 0;
    for (uint32_t lanes = 2; lanes <= 4; ++lanes) {
        ProbePoolHookState state{};
        state.owner_thread = ProbeThreadId();
        state.independent = &gate;
        auto hooks = ProbePoolHooksFor(&state);
        uint32_t threads[4]{};
        int32_t status = -1;
        void* pool = fk_browser_pool_create(lanes, &hooks, threads, &status);
        assert(pool && status == 1);
        assert(ProbeLivePthreadCountJs() == static_cast<int>(lanes));
        const uint32_t active_mask = (1u << lanes) - 1u;
        for (uint32_t held = 0; held < lanes; ++held) {
            for (uint32_t target = 0; target < lanes; ++target) {
                if (target == held)
                    continue;
                gate.reset(lanes, held, target);
                BrowserSmpSlice targets[4]{};
                setup_targets(targets, lanes, target);
                gate.bind_targets(targets, lanes);
                int before_execute[4]{};
                for (uint32_t i = 0; i < lanes; ++i)
                    before_execute[i] = state.execute[i];
                const int ok = ProbePoolRunSync(pool, active_mask, lanes, reinterpret_cast<size_t>(targets), nullptr,
                                                take_generation());
                const uint32_t timeout = gate.timed_out.load(std::memory_order_acquire);
                const uint32_t violation = gate.violation.load(std::memory_order_acquire);
                const uint32_t held_entered = gate.held_entered.load(std::memory_order_acquire);
                const uint32_t held_returned = gate.held_returned.load(std::memory_order_acquire);
                const uint32_t target_second = gate.target_second_entered.load(std::memory_order_acquire);
                const uint32_t saw_blocked = gate.second_saw_held_blocked.load(std::memory_order_acquire);
                const uint32_t after_second = gate.held_after_second.load(std::memory_order_acquire);
                if (ok != 1 || timeout != 0 || violation != 0 || held_entered != 1 || held_returned != 1 ||
                    target_second != 1 || saw_blocked != 1 || after_second != 1) {
                    std::printf("[b28] pair-failure lanes=%u held=%u target=%u ok=%d timeout=%u violation=0x%x "
                                "held_entered=%u held_returned=%u second=%u saw_blocked=%u "
                                "after_second=%u execute=%u,%u,%u,%u\n",
                                lanes, held, target, ok, timeout, violation, held_entered, held_returned, target_second,
                                saw_blocked, after_second, gate.execute[0].load(std::memory_order_acquire),
                                gate.execute[1].load(std::memory_order_acquire),
                                gate.execute[2].load(std::memory_order_acquire),
                                gate.execute[3].load(std::memory_order_acquire));
                }
                assert(ok == 1);
                assert(timeout == 0);
                assert(violation == 0);
                assert(held_entered == 1);
                assert(held_returned == 1);
                assert(target_second == 1);
                assert(saw_blocked == 1);
                assert(after_second == 1);
                for (uint32_t i = 0; i < lanes; ++i) {
                    const uint32_t expected = i == target ? 2u : 1u;
                    assert(gate.execute[i].load(std::memory_order_acquire) == expected);
                    assert(state.execute[i] == before_execute[i] + static_cast<int>(expected));
                    assert(state.execute_thread[i] == threads[i]);
                    assert(gate.thread[i][0].load(std::memory_order_acquire) == threads[i]);
                    if (i == target)
                        assert(gate.thread[i][1].load(std::memory_order_acquire) == threads[i]);
                    assert(targets[i].executed_lane == i + 1);
                    assert(targets[i].executed_work == expected);
                }
                ++pairs;
            }
        }
        uint32_t final_execute[4]{};
        for (uint32_t i = 0; i < lanes; ++i)
            final_execute[i] = gate.execute[i].load(std::memory_order_acquire);
        assert(fk_browser_pool_destroy(pool) == 1);
        for (uint32_t i = 0; i < lanes; ++i) {
            assert(gate.execute[i].load(std::memory_order_acquire) == final_execute[i]);
            assert(state.close[i] == 1 && state.retire[i] == 1);
            assert(state.close_thread[i] == threads[i]);
        }
        assert(ProbeLivePthreadCountJs() == 0);
    }
    assert(pairs == 20);
    std::printf("[b28] browser held-lane pairs=20 ok\n");
    {
        constexpr uint32_t hosted_lanes = 3;
        constexpr uint32_t active_lane = 1;
        ProbePoolHookState state{};
        state.owner_thread = ProbeThreadId();
        state.independent = &gate;
        auto hooks = ProbePoolHooksFor(&state);
        uint32_t threads[4]{};
        int32_t status = -1;
        void* pool = fk_browser_pool_create(hosted_lanes, &hooks, threads, &status);
        assert(pool && status == 1);
        assert(ProbeLivePthreadCountJs() == static_cast<int>(hosted_lanes));
        gate.reset(hosted_lanes, 0xffffffffu, active_lane);
        gate.sparse = true;
        BrowserSmpSlice targets[4]{};
        for (uint32_t i = 0; i < hosted_lanes; ++i) {
            if (i == active_lane) {
                targets[i].state = reinterpret_cast<EmuState*>(uintptr_t{0x4000} * (i + 1));
                targets[i].kernel.tid = 400 + static_cast<int32_t>(i);
                targets[i].continuation_limit = 1;
                targets[i].round_max_us = 0;
            } else {
                targets[i].state = reinterpret_cast<EmuState*>(uintptr_t{0x5000} * (i + 1));
                targets[i].kernel.tid = 500 + static_cast<int32_t>(i);
                targets[i].kernel.cpu = 17 + i;
                targets[i].continuation_limit = 7;
                targets[i].executed_lane = 55 + i;
                targets[i].executed_work = 66 + i;
                targets[i].round_max_us = 123 + i;
                targets[i].service = 9;
            }
        }
        gate.bind_targets(targets, hosted_lanes);
        const int ok = ProbePoolRunSync(pool, 1u << active_lane, hosted_lanes, reinterpret_cast<size_t>(targets),
                                        nullptr, take_generation());
        const uint32_t timeout = gate.timed_out.load(std::memory_order_acquire);
        const uint32_t violation = gate.violation.load(std::memory_order_acquire);
        const uint32_t active_execute = gate.execute[active_lane].load(std::memory_order_acquire);
        const uint32_t active_lane_out = targets[active_lane].executed_lane;
        const uint32_t active_work = targets[active_lane].executed_work;
        if (ok != 1 || timeout != 0 || violation != 0 || active_execute != 2 || active_lane_out != active_lane + 1 ||
            active_work != 2) {
            std::printf("[b28] sparse-failure hosted=%u active=%u ok=%d timeout=%u violation=0x%x "
                        "active_execute=%u lane_out=%u work=%u\n",
                        hosted_lanes, active_lane, ok, timeout, violation, active_execute, active_lane_out,
                        active_work);
        }
        assert(ok == 1);
        assert(timeout == 0);
        assert(violation == 0);
        assert(gate.held_entered.load(std::memory_order_acquire) == 0);
        assert(gate.held_returned.load(std::memory_order_acquire) == 0);
        assert(gate.target_second_entered.load(std::memory_order_acquire) == 0);
        assert(gate.second_saw_held_blocked.load(std::memory_order_acquire) == 0);
        assert(gate.held_after_second.load(std::memory_order_acquire) == 0);
        assert(gate.execute[active_lane].load(std::memory_order_acquire) == 2);
        assert(state.execute[active_lane] == 2);
        assert(state.execute_thread[active_lane] == threads[active_lane]);
        assert(gate.thread[active_lane][0].load(std::memory_order_acquire) == threads[active_lane]);
        assert(gate.thread[active_lane][1].load(std::memory_order_acquire) == threads[active_lane]);
        assert(targets[active_lane].executed_lane == active_lane + 1);
        assert(targets[active_lane].executed_work == 2);
        assert(targets[active_lane].continuation_limit == 1);
        assert(targets[active_lane].round_max_us == 0);
        for (uint32_t i = 0; i < hosted_lanes; ++i) {
            if (i == active_lane)
                continue;
            assert(gate.execute[i].load(std::memory_order_acquire) == 0);
            assert(state.execute[i] == 0);
            assert(state.execute_thread[i] == 0);
            assert(gate.thread[i][0].load(std::memory_order_acquire) == 0);
            assert(gate.thread[i][1].load(std::memory_order_acquire) == 0);
            assert(targets[i].state == reinterpret_cast<EmuState*>(uintptr_t{0x5000} * (i + 1)));
            assert(targets[i].kernel.tid == 500 + static_cast<int32_t>(i));
            assert(targets[i].kernel.cpu == 17 + i);
            assert(targets[i].continuation_limit == 7);
            assert(targets[i].executed_lane == 55 + i);
            assert(targets[i].executed_work == 66 + i);
            assert(targets[i].round_max_us == 123 + i);
            assert(targets[i].service == 9);
        }
        assert(fk_browser_pool_destroy(pool) == 1);
        for (uint32_t i = 0; i < hosted_lanes; ++i) {
            assert(state.bind[i] == 1 && state.bind_thread[i] == threads[i]);
            assert(state.close[i] == 1 && state.retire[i] == 1);
            assert(state.close_thread[i] == threads[i]);
        }
        assert(ProbeLivePthreadCountJs() == 0);
    }
    auto run_mismatch = [&](bool wrong_pinned) {
        ProbePoolHookState state{};
        state.owner_thread = ProbeThreadId();
        state.independent = &gate;
        auto hooks = ProbePoolHooksFor(&state);
        uint32_t threads[4]{};
        int32_t status = -1;
        void* pool = fk_browser_pool_create(2, &hooks, threads, &status);
        assert(pool && status == 1);
        assert(ProbeLivePthreadCountJs() == 2);
        gate.reset(2, 1, 0);
        if (wrong_pinned)
            gate.mismatch_pinned_cpu = true;
        else
            gate.mismatch_tid = 999;
        BrowserSmpSlice targets[4]{};
        setup_targets(targets, 2, 0);
        gate.bind_targets(targets, 2);
        const int ok = ProbePoolRunSync(pool, 3, 2, reinterpret_cast<size_t>(targets), nullptr, take_generation());
        const uint32_t timeout = gate.timed_out.load(std::memory_order_acquire);
        const uint32_t violation = gate.violation.load(std::memory_order_acquire);
        const uint32_t mismatch_returned = gate.mismatch_returned.load(std::memory_order_acquire);
        if (ok != 0 || timeout != 0 || violation != 0 || mismatch_returned != 1) {
            std::printf("[b28] mismatch-failure wrong_pinned=%d ok=%d timeout=%u violation=0x%x "
                        "mismatch_returned=%u execute=%u,%u\n",
                        wrong_pinned ? 1 : 0, ok, timeout, violation, mismatch_returned,
                        gate.execute[0].load(std::memory_order_acquire),
                        gate.execute[1].load(std::memory_order_acquire));
        }
        assert(ok == 0);
        assert(timeout == 0);
        assert(violation == 0);
        assert(mismatch_returned == 1);
        assert(gate.execute[0].load(std::memory_order_acquire) == 1);
        assert(gate.execute[1].load(std::memory_order_acquire) <= 1);
        const uint32_t held_execute = gate.execute[1].load(std::memory_order_acquire);
        assert(fk_browser_pool_destroy(pool) == 1);
        assert(gate.execute[0].load(std::memory_order_acquire) == 1);
        assert(gate.execute[1].load(std::memory_order_acquire) == held_execute);
        assert(state.close[0] == 1 && state.close[1] == 1);
        assert(state.retire[0] == 1 && state.retire[1] == 1);
        assert(ProbeLivePthreadCountJs() == 0);
    };
    run_mismatch(false);
    run_mismatch(true);
    std::printf("[b28] browser independent lane jobs ok lanes=2,3,4 pairs=20 lane0=1\n");
    std::printf("[b28] browser sparse mask ok hosted=3 active=1\n");
    std::printf("[b28] browser independent mismatch ok tid=1 pinned=1 no_redispatch=1\n");
}

static uint32_t ProbeSharedLoad(const uint32_t* address) {
    return __atomic_load_n(address, __ATOMIC_ACQUIRE);
}

void TestBrowserPendingDispatch() {
    // Real production Browser path: guest code holds one physical lane on the
    // promoted backing's PairLock until the owner releases it, while the fast
    // lane finishes after observing the held lane's published shared flag.
    assert(ProbeLivePthreadCountJs() == 0);
    constexpr uint32_t FastBound = 50'000'000;
    constexpr uint32_t HoldBudget = 300'000'000;
    constexpr uint64_t AtomicData = Data + 0x1000;
    constexpr uint64_t PromoteCode = Code + 0x1000;
    constexpr uint64_t ReplayCode = Code + 0x2000;
    constexpr uint64_t WideData = Data + 0x2000;
    // Held guest publishes on the unpromoted flag page, then executes a real
    // LDXP on the separately promoted backing; while the owner holds that
    // backing's PairLock the wide load waits in PairGuard. After release the
    // remaining block (store + SVC) is far below the 16K stop checkpoint.
    alignas(4096) std::array<uint32_t, 1024> hold_code{
        0x52800023, // movz w3, #1
        0x889ffd43, // stlr w3, [x10]         published
        0xc87f0c82, // ldxp x2, x3, [x4]      promoted backing gate
        0x52800025, // movz w5, #1
        0xb9000945, // str w5, [x10, #8]      success sentinel
        0xd4000001, // svc #0
    };
    alignas(4096) std::array<uint32_t, 1024> fast_code{
        0x88dffd44, // ldar w4, [x10]         published
        0x350000c4, // cbnz w4, done
        0xf100056b, // subs x11, x11, #1
        0x54ffffa1, // b.ne loop
        0x52800043, // movz w3, #2
        0xb9000d43, // str w3, [x10, #12]     timeout marker
        0x14000003, // b exit
        0x52800025, // movz w5, #1
        0xb9000d45, // str w5, [x10, #12]     observed marker
        0xd4000001, // svc #0
    };
    auto ldxp_wait_code = fast_code;
    ldxp_wait_code[9] = 0xc87f0d82; // ldxp x2, x3, [x12] real owner replay
    alignas(4096) std::array<uint32_t, 1024> promote_code{
        0xc87f0c82, // ldxp x2, x3, [x4]
        0xd4000001, // svc #0
    };
    uint64_t tickets[16]{};
    uint32_t ticket_count = 0;
    auto note_ticket = [&](uint64_t ticket) {
        assert(ticket != 0);
        for (uint32_t i = 0; i < ticket_count; ++i)
            assert(tickets[i] != ticket);
        assert(ticket_count < 16);
        tickets[ticket_count++] = ticket;
    };
    uint64_t previous_pool_ticket = 0;
    for (uint32_t lane_count : {2u, 4u}) {
        const uint32_t held_lane = lane_count - 1;
        const uint32_t fast_lane = 0;
        const uint32_t pair_mask = (1u << fast_lane) | (1u << held_lane);
        alignas(4096) std::array<uint32_t, 1024> shared{};
        alignas(4096) std::array<uint64_t, 512> atomic_data{};
        alignas(4096) std::array<uint64_t, 512> wide_data{};
        char error[256]{};
        constexpr char options[] = "JitMode=region\0JitHotThreshold=1\0";
        auto* run = X86_CreateRun(options, sizeof(options) - 1, error, sizeof(error));
        auto* fast = X86_CreateForRun(run);
        auto* held = X86_CreateForRun(run);
        auto* stop = AArch64_CreateRoundStop();
        assert(run && fast && held && stop);
        auto map_common = [&](EmuState* engine, std::array<uint32_t, 1024>& code) {
            AArch64_Reset(engine);
            assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));
            assert(AArch64_MemMapHostPage(engine, Data, shared.data(), 3 | 64));
        };
        map_common(fast, fast_code);
        map_common(held, hold_code);
        assert(AArch64_MemMapHostPage(fast, ReplayCode, ldxp_wait_code.data(), 5));
        assert(AArch64_MemMapHostPage(fast, WideData, wide_data.data(), 3 | 64));
        assert(AArch64_MemMapHostPage(held, PromoteCode, promote_code.data(), 5));
        assert(AArch64_MemMapHostPage(held, AtomicData, atomic_data.data(), 3 | 64));
        auto* pool = ProbeCreateBrowserPool(lane_count);
        assert(pool);
        assert(ProbeLivePthreadCountJs() == static_cast<int>(lane_count));
        if (previous_pool_ticket != 0)
            assert(AArch64_AdvanceBrowserRound(pool, previous_pool_ticket, 1) == -1);
        ProbeStopTraceV1 trace = ProbeStopTraceSentinel();
        assert(AArch64_SetBrowserStopTraceV1(pool, 2) == 0);
        assert(AArch64_BrowserStopTraceV1(pool, 1, &trace, ProbeStopTraceSize) == 0);
        assert(ProbeStopTraceUnchanged(trace));
        assert(AArch64_SetBrowserStopTraceV1(pool, 1) == 1);

        // Promote the separate aligned atomic backing via a real LDXP service-2
        // round and owner replay; reset stop before the hold round.
        BrowserSmpSlice promote_slices[4]{};
        promote_slices[held_lane].state = held;
        promote_slices[held_lane].kernel.tid = 300 + static_cast<int32_t>(held_lane);
        AArch64_RegWrite(held, 4, AtomicData);
        AArch64_RegWrite(held, 32, PromoteCode);
        AArch64_BeginBudgetRound(stop, 0);
        const uint64_t promote_ticket =
            AArch64_BeginBrowserRound(pool, promote_slices, static_cast<int>(lane_count), 32, 0, stop, nullptr);
        assert(promote_ticket != 0);
        int promote_rc = 2;
        for (uint32_t calls = 0; (promote_rc == 2 || promote_rc == 3) && calls < 100u; ++calls)
            promote_rc = AArch64_AdvanceBrowserRound(pool, promote_ticket, 1);
        assert(promote_rc == 1);
        assert(promote_slices[held_lane].service == 2);
        assert(AArch64_RegRead(held, 32) == PromoteCode);
        trace = {};
        assert(AArch64_BrowserStopTraceV1(pool, promote_ticket, &trace, ProbeStopTraceSize) == 1);
        assert(trace.size == ProbeStopTraceSize && trace.version == ProbeStopTraceVersion);
        assert(trace.phase == ProbeStopTracePhaseTerminal);
        assert(trace.reason == ProbeStopTraceReasonFaultReplay);
        assert(trace.generation == promote_ticket);
        assert(trace.initial_active_mask == (1u << held_lane));
        assert(trace.observed_peer_mask == 0);
        assert(trace.remaining_ticket_mask == 0);
        assert(trace.terminal_state == ProbeStopTraceTerminalSuccess);
        assert(trace.failed == 0);
        assert(trace.observed_lane == held_lane);
        assert(trace.logical_tid == 300 + static_cast<int32_t>(held_lane));
        assert(trace.observed_stop_bits == 1);
        assert(trace.failed_lane == ProbeStopTraceLaneNone);
        assert(AArch64_RunSliceWithMemoryMode(held, 1, 1, 0) >= 0);
        assert(AArch64_RegRead(held, 32) == PromoteCode + 4);
        assert(AArch64_RegRead(held, 2) == 0 && AArch64_RegRead(held, 3) == 0);
        assert(atomic_data[0] == 0 && atomic_data[1] == 0);
        AArch64_BeginBudgetRound(stop, 0);

        // Hold round setup: flag page remains unpromoted; only atomic_data
        // is promoted so held's LDXP waits on its PairLock.
        AArch64_RegWrite(held, 4, AtomicData);
        AArch64_RegWrite(held, 10, Data);
        AArch64_RegWrite(held, 32, Code);
        AArch64_RegWrite(fast, 10, Data);
        AArch64_RegWrite(fast, 11, FastBound);
        AArch64_RegWrite(fast, 32, Code);
        BrowserSmpSlice slices[4]{};
        slices[fast_lane].state = fast;
        slices[fast_lane].kernel.tid = 100 + static_cast<int32_t>(fast_lane);
        slices[held_lane].state = held;
        slices[held_lane].kernel.tid = 100 + static_cast<int32_t>(held_lane);

        auto& gate_word = fiberish::PairLockFor(atomic_data.data()).held;
        assert(gate_word.load(std::memory_order_relaxed) == 0);
        gate_word.store(1, std::memory_order_release);
        bool gate_held = true;
        auto release_gate = [&] {
            if (gate_held) {
                gate_word.store(0, std::memory_order_release);
                gate_held = false;
            }
        };
        auto require_gate = [&](bool condition, const char* check) {
            if (!condition) {
                release_gate();
                std::printf("[b28] pending-gate-failure lanes=%u check=%s\n", lane_count, check);
                assert(condition);
            }
        };

        AArch64_BeginBudgetRound(stop, 0);
        const uint64_t ticket =
            AArch64_BeginBrowserRound(pool, slices, static_cast<int>(lane_count), HoldBudget, 0, stop, nullptr);
        if (!ticket)
            std::printf("[b28] pending-begin failure lanes=%u\n", lane_count);
        require_gate(ticket != 0, "begin");

        int rc = 2;
        for (uint64_t attempt = 0; attempt < 2'000'000; ++attempt) {
            rc = AArch64_AdvanceBrowserRound(pool, ticket, 0);
            if (rc != 2)
                break;
        }
        if (rc != 3) {
            std::printf("[b28] pending-first-advance lanes=%u rc=%d published=%u marker=%u fast_marker=%u\n",
                        lane_count, rc, ProbeSharedLoad(&shared[0]), ProbeSharedLoad(&shared[2]),
                        ProbeSharedLoad(&shared[3]));
        }
        require_gate(rc == 3, "first-advance");
        // Fast completion processed while held is blocked in PairGuard; only
        // completed fast slice fields and published shared flags are read.
        require_gate(ProbeSharedLoad(&shared[0]) == 1, "published");
        require_gate(ProbeSharedLoad(&shared[2]) == 0, "held-not-finished");
        require_gate(ProbeSharedLoad(&shared[3]) == 1, "fast-marker");
        require_gate(slices[fast_lane].executed_lane == fast_lane + 1, "fast-lane");
        require_gate(slices[fast_lane].executed_work > 0, "fast-work");
        require_gate(slices[fast_lane].service == 1, "fast-service");

        trace = {};
        require_gate(AArch64_BrowserStopTraceV1(pool, ticket, &trace, ProbeStopTraceSize) == 1, "trace-partial");
        require_gate(
            trace.phase == ProbeStopTracePhaseRunning && trace.reason == ProbeStopTraceReasonService &&
                trace.generation == ticket && trace.initial_active_mask == pair_mask &&
                trace.observed_peer_mask == (1u << held_lane) && trace.remaining_ticket_mask == (1u << held_lane) &&
                trace.terminal_state == ProbeStopTraceTerminalNone && trace.failed == 0 &&
                trace.observed_lane == fast_lane && trace.logical_tid == 100 + static_cast<int32_t>(fast_lane) &&
                trace.observed_stop_bits == 1 && trace.failed_lane == ProbeStopTraceLaneNone,
            "trace-partial-fields");
        ProbeStopTraceV1 previous{};
        require_gate(AArch64_BrowserStopTraceV1(pool, promote_ticket, &previous, ProbeStopTraceSize) == 1,
                     "trace-previous");
        require_gate(previous.phase == ProbeStopTracePhaseTerminal &&
                         previous.reason == ProbeStopTraceReasonFaultReplay && previous.generation == promote_ticket &&
                         previous.terminal_state == ProbeStopTraceTerminalSuccess,
                     "trace-previous-fields");
        require_gate(AArch64_SetBrowserStopTraceV1(pool, 0) == 0, "trace-set-active");
        ProbeStopTraceV1 sentinel = ProbeStopTraceSentinel();
        trace = sentinel;
        require_gate(AArch64_BrowserStopTraceV1(pool, ticket, nullptr, ProbeStopTraceSize) == 0, "trace-null-out");
        require_gate(AArch64_BrowserStopTraceV1(pool, 0, &trace, ProbeStopTraceSize) == 0 &&
                         ProbeStopTraceUnchanged(trace),
                     "trace-zero-generation");
        trace = sentinel;
        require_gate(AArch64_BrowserStopTraceV1(pool, ticket + 777777, &trace, ProbeStopTraceSize) == 0 &&
                         ProbeStopTraceUnchanged(trace),
                     "trace-foreign-generation");
        for (uint32_t bad_size : {0u, 1u, 79u, 81u, 128u, 0xffffffffu}) {
            std::array<uint8_t, 128> bytes{};
            bytes.fill(0xA5);
            require_gate(AArch64_BrowserStopTraceV1(pool, ticket, bytes.data(), bad_size) == 0 &&
                             ProbeStopTraceBytesUnchanged(bytes.data(), bytes.size()),
                         "trace-invalid-size");
        }
        alignas(8) std::array<uint8_t, 96> misaligned{};
        misaligned.fill(0xA5);
        require_gate(AArch64_BrowserStopTraceV1(pool, ticket, misaligned.data() + 1, ProbeStopTraceSize) == 0 &&
                         ProbeStopTraceBytesUnchanged(misaligned.data(), misaligned.size()),
                     "trace-misaligned-output");
        ProbeStopTraceV1 still{};
        require_gate(AArch64_BrowserStopTraceV1(pool, ticket, &still, ProbeStopTraceSize) == 1 &&
                         still.phase == ProbeStopTracePhaseRunning && still.reason == ProbeStopTraceReasonService,
                     "trace-still-enabled");

        require_gate(AArch64_AdvanceBrowserRound(pool, ticket, 0) == 2, "no-progress-mode0");
        require_gate(AArch64_AdvanceBrowserRound(pool, 0, 1) == -1, "zero-ticket");
        require_gate(AArch64_AdvanceBrowserRound(pool, ticket + 1, 1) == -1, "wrong-ticket");
        if (previous_pool_ticket != 0)
            require_gate(AArch64_AdvanceBrowserRound(pool, previous_pool_ticket, 0) == -1, "foreign-ticket");
        require_gate(AArch64_AdvanceBrowserRound(pool, ticket, 4) == -1, "invalid-mode4");
        require_gate(AArch64_AdvanceBrowserRound(pool, ticket, 0xffffffffu) == -1, "invalid-mode-max");

        require_gate(AArch64_BeginBrowserRound(pool, slices, static_cast<int>(lane_count), 64, 0, stop, nullptr) == 0,
                     "overlap-same");
        BrowserSmpSlice other[4]{};
        for (uint32_t i = 0; i < 4; ++i) {
            other[i].state = i == fast_lane ? fast : i == held_lane ? held : nullptr;
            other[i].kernel.tid = 700 + static_cast<int32_t>(i);
            other[i].kernel.cpu = 33 + i;
            other[i].continuation_limit = 9;
            other[i].executed_lane = 44 + i;
            other[i].executed_work = 55 + i;
            other[i].round_max_us = 123 + i;
            other[i].service = 8;
        }
        require_gate(AArch64_BeginBrowserRound(pool, other, static_cast<int>(lane_count), 64, 0, stop, nullptr) == 0,
                     "overlap-other");
        for (uint32_t i = 0; i < 4; ++i) {
            require_gate(other[i].state == (i == fast_lane ? fast : i == held_lane ? held : nullptr), "sentinel-state");
            require_gate(other[i].kernel.tid == 700 + static_cast<int32_t>(i), "sentinel-tid");
            require_gate(other[i].kernel.cpu == 33 + i, "sentinel-cpu");
            require_gate(other[i].continuation_limit == 9, "sentinel-limit");
            require_gate(other[i].executed_lane == 44 + i, "sentinel-lane");
            require_gate(other[i].executed_work == 55 + i, "sentinel-work");
            require_gate(other[i].round_max_us == 123 + i, "sentinel-max-us");
            require_gate(other[i].service == 8, "sentinel-service");
        }
        require_gate(ProbeSharedLoad(&shared[0]) == 1, "published-still");
        require_gate(ProbeSharedLoad(&shared[2]) == 0, "held-still");
        require_gate(ProbeSharedLoad(&shared[3]) == 1, "fast-still");

        // Owner opens the promoted backing gate after verifying evidence.
        release_gate();
        note_ticket(ticket);
        std::printf("[b28] browser pending dispatch progress lanes=%u held_lane=%u\n", lane_count, held_lane);
        rc = AArch64_AdvanceBrowserRound(pool, ticket, 1);
        if (rc != 1)
            std::printf("[b28] pending-final-advance lanes=%u rc=%d marker=%u\n", lane_count, rc,
                        ProbeSharedLoad(&shared[2]));
        assert(rc == 1);
        assert(ProbeSharedLoad(&shared[2]) == 1);
        assert(slices[held_lane].executed_lane == held_lane + 1);
        assert(slices[held_lane].executed_work > 0);
        assert(slices[held_lane].service == 1);
        trace = {};
        assert(AArch64_BrowserStopTraceV1(pool, ticket, &trace, ProbeStopTraceSize) == 1);
        assert(trace.size == ProbeStopTraceSize && trace.version == ProbeStopTraceVersion);
        assert(trace.phase == ProbeStopTracePhaseTerminal);
        assert(trace.reason == ProbeStopTraceReasonService);
        assert(trace.generation == ticket);
        assert(trace.initial_active_mask == pair_mask);
        assert(trace.observed_peer_mask == (1u << held_lane));
        assert(trace.remaining_ticket_mask == (1u << held_lane));
        assert(trace.terminal_state == ProbeStopTraceTerminalSuccess);
        assert(trace.failed == 0);
        assert(trace.observed_lane == fast_lane);
        assert(trace.logical_tid == 100 + static_cast<int32_t>(fast_lane));
        assert(trace.observed_stop_bits == 1);
        assert(trace.failed_lane == ProbeStopTraceLaneNone);
        ProbeStopTraceV1 repeat{};
        assert(AArch64_BrowserStopTraceV1(pool, ticket, &repeat, ProbeStopTraceSize) == 1);
        assert(std::memcmp(&trace, &repeat, sizeof(trace)) == 0);
        misaligned.fill(0xA5);
        assert(AArch64_BrowserStopTraceV1(pool, ticket, misaligned.data() + 1, ProbeStopTraceSize) == 0);
        assert(ProbeStopTraceBytesUnchanged(misaligned.data(), misaligned.size()));
        trace = sentinel;
        assert(AArch64_BrowserStopTraceV1(pool, promote_ticket, &trace, ProbeStopTraceSize) == 0);
        assert(ProbeStopTraceUnchanged(trace));
        // Stale/duplicate advance calls are rejected after terminal drain.
        assert(AArch64_AdvanceBrowserRound(pool, ticket, 0) == -1);
        assert(AArch64_AdvanceBrowserRound(pool, ticket, 1) == -1);
        assert(AArch64_AdvanceBrowserRound(pool, ticket, 2) == -1);

        // Zero active mask yields a valid, unique ticket that drains cleanly.
        BrowserSmpSlice holes[4]{};
        AArch64_BeginBudgetRound(stop, 0);
        const uint64_t empty_ticket =
            AArch64_BeginBrowserRound(pool, holes, static_cast<int>(lane_count), 16, 0, stop, nullptr);
        assert(empty_ticket != 0);
        note_ticket(empty_ticket);
        trace = {};
        assert(AArch64_BrowserStopTraceV1(pool, empty_ticket, &trace, ProbeStopTraceSize) == 1);
        assert(trace.phase == ProbeStopTracePhaseRunning && trace.reason == ProbeStopTraceReasonNone &&
               trace.generation == empty_ticket && trace.initial_active_mask == 0 && trace.observed_peer_mask == 0 &&
               trace.remaining_ticket_mask == 0 && trace.duration_ns == 0 &&
               trace.terminal_state == ProbeStopTraceTerminalNone && trace.failed == 0 &&
               trace.observed_lane == ProbeStopTraceLaneNone && trace.logical_tid == ProbeStopTraceTidNone &&
               trace.observed_stop_bits == 0 && trace.failed_lane == ProbeStopTraceLaneNone);
        assert(AArch64_AdvanceBrowserRound(pool, empty_ticket, 1) == 1);
        trace = {};
        assert(AArch64_BrowserStopTraceV1(pool, empty_ticket, &trace, ProbeStopTraceSize) == 1);
        assert(trace.phase == ProbeStopTracePhaseTerminal && trace.reason == ProbeStopTraceReasonNormal &&
               trace.generation == empty_ticket && trace.initial_active_mask == 0 && trace.observed_peer_mask == 0 &&
               trace.remaining_ticket_mask == 0 && trace.duration_ns == 0 &&
               trace.terminal_state == ProbeStopTraceTerminalSuccess && trace.failed == 0 &&
               trace.observed_lane == ProbeStopTraceLaneNone && trace.logical_tid == ProbeStopTraceTidNone &&
               trace.observed_stop_bits == 0 && trace.failed_lane == ProbeStopTraceLaneNone);
        assert(AArch64_AdvanceBrowserRound(pool, empty_ticket, 1) == -1);
        assert(AArch64_AdvanceBrowserRound(pool, ticket, 1) == -1);
        // Real C++ API mode 3 on a valid zero-active ticket is accepted and
        // reaches the same clean drained terminal state as mode 1.
        AArch64_BeginBudgetRound(stop, 0);
        const uint64_t empty_renew_ticket =
            AArch64_BeginBrowserRound(pool, holes, static_cast<int>(lane_count), 16, 0, stop, nullptr);
        assert(empty_renew_ticket != 0);
        note_ticket(empty_renew_ticket);
        assert(AArch64_AdvanceBrowserRound(pool, empty_renew_ticket, 3) == 1);
        assert(AArch64_AdvanceBrowserRound(pool, empty_renew_ticket, 3) == -1);
        assert(AArch64_AdvanceBrowserRound(pool, ticket, 3) == -1);

        // Real deterministic pending-dispatch LDXP replay: the fast lane waits
        // for the held lane's publication, then triggers a real wide-atomic
        // owner-replay fault while the held lane stays in PairGuard.
        shared.fill(0);
        AArch64_RegWrite(held, 4, AtomicData);
        AArch64_RegWrite(held, 10, Data);
        AArch64_RegWrite(held, 32, Code);
        AArch64_RegWrite(fast, 12, WideData);
        AArch64_RegWrite(fast, 10, Data);
        AArch64_RegWrite(fast, 11, FastBound);
        AArch64_RegWrite(fast, 32, ReplayCode);
        assert(gate_word.load(std::memory_order_relaxed) == 0);
        gate_word.store(1, std::memory_order_release);
        gate_held = true;
        AArch64_BeginBudgetRound(stop, 0);
        const uint64_t replay_ticket =
            AArch64_BeginBrowserRound(pool, slices, static_cast<int>(lane_count), HoldBudget, 0, stop, nullptr);
        require_gate(replay_ticket != 0, "trace-replay-begin");
        int replay_rc = 2;
        for (uint64_t attempt = 0; attempt < 2'000'000ull; ++attempt) {
            replay_rc = AArch64_AdvanceBrowserRound(pool, replay_ticket, 0);
            if (replay_rc != 2)
                break;
        }
        require_gate(replay_rc == 3, "trace-replay-first-advance");
        require_gate(ProbeSharedLoad(&shared[0]) == 1, "trace-replay-published");
        require_gate(ProbeSharedLoad(&shared[2]) == 0, "trace-replay-held-blocked");
        require_gate(ProbeSharedLoad(&shared[3]) == 1, "trace-replay-fast-marker");
        require_gate(slices[fast_lane].service == 2, "trace-replay-fast-service");
        trace = {};
        require_gate(AArch64_BrowserStopTraceV1(pool, replay_ticket, &trace, ProbeStopTraceSize) == 1,
                     "trace-replay-partial");
        require_gate(
            trace.phase == ProbeStopTracePhaseRunning && trace.reason == ProbeStopTraceReasonFaultReplay &&
                trace.generation == replay_ticket && trace.initial_active_mask == pair_mask &&
                trace.observed_peer_mask == (1u << held_lane) && trace.remaining_ticket_mask == (1u << held_lane) &&
                trace.terminal_state == ProbeStopTraceTerminalNone && trace.failed == 0 &&
                trace.observed_lane == fast_lane && trace.logical_tid == 100 + static_cast<int32_t>(fast_lane) &&
                trace.observed_stop_bits == 1 && trace.failed_lane == ProbeStopTraceLaneNone,
            "trace-replay-partial-fields");
        release_gate();
        note_ticket(replay_ticket);
        int replay_drain_rc = 2;
        for (uint32_t calls = 0; (replay_drain_rc == 2 || replay_drain_rc == 3) && calls < 100u; ++calls)
            replay_drain_rc = AArch64_AdvanceBrowserRound(pool, replay_ticket, 1);
        require_gate(replay_drain_rc == 1, "trace-replay-drain");
        trace = {};
        assert(AArch64_BrowserStopTraceV1(pool, replay_ticket, &trace, ProbeStopTraceSize) == 1);
        assert(trace.phase == ProbeStopTracePhaseTerminal);
        assert(trace.reason == ProbeStopTraceReasonFaultReplay);
        assert(trace.generation == replay_ticket);
        assert(trace.initial_active_mask == pair_mask);
        assert(trace.observed_peer_mask == (1u << held_lane));
        assert(trace.remaining_ticket_mask == (1u << held_lane));
        assert(trace.terminal_state == ProbeStopTraceTerminalSuccess);
        assert(trace.failed == 0);
        assert(trace.observed_lane == fast_lane);
        assert(trace.logical_tid == 100 + static_cast<int32_t>(fast_lane));
        assert(trace.observed_stop_bits == 1);
        assert(trace.failed_lane == ProbeStopTraceLaneNone);
        trace = sentinel;
        assert(AArch64_BrowserStopTraceV1(pool, ticket, &trace, ProbeStopTraceSize) == 0);
        assert(ProbeStopTraceUnchanged(trace));

        AArch64_BeginBudgetRound(stop, 0);
        const uint64_t empty_mode2 =
            AArch64_BeginBrowserRound(pool, holes, static_cast<int>(lane_count), 16, 0, stop, nullptr);
        assert(empty_mode2 != 0);
        note_ticket(empty_mode2);
        assert(AArch64_AdvanceBrowserRound(pool, empty_mode2, 2) == 1);
        trace = {};
        assert(AArch64_BrowserStopTraceV1(pool, empty_mode2, &trace, ProbeStopTraceSize) == 1);
        assert(trace.phase == ProbeStopTracePhaseTerminal && trace.reason == ProbeStopTraceReasonNormal &&
               trace.generation == empty_mode2 && trace.initial_active_mask == 0 && trace.observed_peer_mask == 0 &&
               trace.remaining_ticket_mask == 0 && trace.duration_ns == 0 &&
               trace.terminal_state == ProbeStopTraceTerminalSuccess && trace.failed == 0 &&
               trace.observed_lane == ProbeStopTraceLaneNone && trace.logical_tid == ProbeStopTraceTidNone &&
               trace.observed_stop_bits == 0 && trace.failed_lane == ProbeStopTraceLaneNone);
        assert(AArch64_SetBrowserStopTraceV1(pool, 0) == 1);
        trace = sentinel;
        assert(AArch64_BrowserStopTraceV1(pool, empty_mode2, &trace, ProbeStopTraceSize) == 0);
        assert(ProbeStopTraceUnchanged(trace));
        assert(AArch64_SetBrowserStopTraceV1(pool, 1) == 1);
        trace = sentinel;
        assert(AArch64_BrowserStopTraceV1(pool, empty_mode2, &trace, ProbeStopTraceSize) == 0);
        assert(ProbeStopTraceUnchanged(trace));
        assert(AArch64_SetBrowserStopTraceV1(pool, 0) == 1);

        AArch64_DestroyBrowserPool(pool);
        assert(ProbeLivePthreadCountJs() == 0);
        previous_pool_ticket = ticket;
        X86_Destroy(fast);
        X86_Destroy(held);
        AArch64_DestroyRoundStop(stop);
        X86_DestroyRun(run);
        std::printf("[b28] browser pending dispatch progress lanes=%u held_lane=%u\n", lane_count, held_lane);
    }
    assert(ticket_count == 10);
    std::printf("[b28] browser cpp mode3 zero-active ok lanes=2,4\n");
    std::printf("[b28] browser pending dispatch ok lanes=2,4\n");
}

void TestBrowserActiveDestroy() {
    assert(ProbeLivePthreadCountJs() == 0);
    constexpr uint32_t DestroyBound = 2'000'000;
    alignas(4096) std::array<uint32_t, 1024> code{
        0x52800023, // movz w3, #1
        0x889ffd43, // stlr w3, [x10]         started
        0xf100056b, // subs x11, x11, #1
        0x54ffffe1, // b.ne loop
        0x52800025, // movz w5, #1
        0xb9000945, // str w5, [x10, #8]      done
        0xd4000001, // svc #0
    };
    for (uint32_t lane_count : {2u, 4u}) {
        alignas(4096) std::array<uint32_t, 1024> shared{};
        char error[256]{};
        constexpr char options[] = "JitMode=region\0JitHotThreshold=1\0";
        auto* run = X86_CreateRun(options, sizeof(options) - 1, error, sizeof(error));
        auto* engine = X86_CreateForRun(run);
        auto* stop = AArch64_CreateRoundStop();
        assert(run && engine && stop);
        AArch64_Reset(engine);
        assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));
        assert(AArch64_MemMapHostPage(engine, Data, shared.data(), 3 | 64));
        AArch64_RegWrite(engine, 10, Data);
        AArch64_RegWrite(engine, 11, DestroyBound);
        AArch64_RegWrite(engine, 32, Code);
        const uint32_t active_lane = lane_count - 1;
        BrowserSmpSlice slices[4]{};
        slices[active_lane].state = engine;
        slices[active_lane].kernel.tid = 200 + static_cast<int32_t>(active_lane);
        auto* pool = ProbeCreateBrowserPool(lane_count);
        assert(pool);
        assert(ProbeLivePthreadCountJs() == static_cast<int>(lane_count));
        AArch64_BeginBudgetRound(stop, 0);
        const uint64_t ticket =
            AArch64_BeginBrowserRound(pool, slices, static_cast<int>(lane_count), 50'000'000, 0, stop, nullptr);
        assert(ticket != 0);
        bool started = false;
        for (uint64_t attempt = 0; attempt < 100'000'000ull; ++attempt) {
            if (ProbeSharedLoad(&shared[0]) == 1) {
                started = true;
                break;
            }
        }
        if (!started)
            std::printf("[b28] active-destroy-start-timeout lanes=%u\n", lane_count);
        assert(started);
        // Destroy while this submission is still active drains and joins;
        // caller-owned slice/stop/code/shared storage stays alive throughout.
        AArch64_DestroyBrowserPool(pool);
        assert(ProbeLivePthreadCountJs() == 0);
        auto* recreated = ProbeCreateBrowserPool(lane_count);
        assert(recreated);
        assert(ProbeLivePthreadCountJs() == static_cast<int>(lane_count));
        assert(AArch64_AdvanceBrowserRound(recreated, ticket, 1) == -1);
        AArch64_DestroyBrowserPool(recreated);
        assert(ProbeLivePthreadCountJs() == 0);
        X86_Destroy(engine);
        AArch64_DestroyRoundStop(stop);
        X86_DestroyRun(run);
    }
    std::printf("[b28] browser active destroy ok lanes=2,4\n");
}

void TestBrowserRenewalPending() {
    // BrowserSabInterop.cs / BrowserExports.cs: the managed waiter mask has
    // input ready + output drained, optionally HTTP RPC, and the tunnel group
    // (IrqTunnel | IrqDerp | IrqControl).
    constexpr uint32_t InputReady = 1u << 0;
    constexpr uint32_t OutputDrained = 1u << 2;
    constexpr uint32_t HttpRpc = 1u << 6;
    constexpr uint32_t Tunnel = 1u << 8;
    constexpr uint32_t Derp = 1u << 10;
    constexpr uint32_t Control = 1u << 12;
    constexpr uint32_t TunnelGroup = Tunnel | Derp | Control;
    constexpr uint32_t BaseMask = InputReady | OutputDrained;
    constexpr uint32_t HttpMask = BaseMask | HttpRpc;
    auto isPending = [](uint32_t mask) { return X86_BrowserRenewalPending(mask) != 0; };
    auto expectIdle = [&] {
        assert(!isPending(InputReady));
        assert(!isPending(OutputDrained));
        assert(!isPending(HttpRpc));
        assert(!isPending(BaseMask));
        assert(!isPending(HttpMask));
        assert(!isPending(TunnelGroup));
        assert(!isPending(BaseMask | TunnelGroup));
        assert(!isPending(HttpMask | TunnelGroup));
    };

    expectIdle();
    X86_BrowserIrqSignal(InputReady);
    assert(isPending(BaseMask));
    assert(isPending(BaseMask));
    assert(X86_BrowserIrqTake(InputReady) == InputReady);
    assert(X86_BrowserIrqTake(InputReady) == 0);
    assert(!isPending(BaseMask));

    X86_BrowserIrqSignal(OutputDrained);
    assert(isPending(BaseMask));
    assert(isPending(BaseMask));
    assert(X86_BrowserIrqTake(OutputDrained) == OutputDrained);
    assert(X86_BrowserIrqTake(OutputDrained) == 0);
    assert(!isPending(BaseMask));

    // HTTP_RPC is sticky, but a waiter mask that excludes it must ignore it.
    X86_BrowserIrqSignal(HttpRpc);
    assert(!isPending(BaseMask));
    assert(!isPending(BaseMask));
    assert(isPending(HttpMask));
    assert(isPending(HttpMask));
    assert(X86_BrowserIrqTake(HttpRpc) == HttpRpc);
    assert(X86_BrowserIrqTake(HttpRpc) == 0);
    assert(!isPending(HttpMask));

    // Sticky HTTP_RPC combined with input: taking input clears only input.
    X86_BrowserIrqSignal(HttpRpc | InputReady);
    assert(isPending(BaseMask));
    assert(isPending(HttpMask));
    assert(X86_BrowserIrqTake(InputReady) == InputReady);
    assert(X86_BrowserIrqTake(InputReady) == 0);
    assert(!isPending(InputReady));
    assert(!isPending(BaseMask));
    assert(isPending(HttpRpc));
    assert(isPending(HttpMask));
    assert(X86_BrowserIrqTake(HttpRpc) == HttpRpc);
    assert(X86_BrowserIrqTake(HttpRpc) == 0);
    expectIdle();

    // Sticky HTTP_RPC combined with output: taking output clears only output.
    X86_BrowserIrqSignal(HttpRpc | OutputDrained);
    assert(isPending(BaseMask));
    assert(isPending(HttpMask));
    assert(X86_BrowserIrqTake(OutputDrained) == OutputDrained);
    assert(X86_BrowserIrqTake(OutputDrained) == 0);
    assert(!isPending(OutputDrained));
    assert(!isPending(BaseMask));
    assert(isPending(HttpRpc));
    assert(isPending(HttpMask));
    assert(X86_BrowserIrqTake(HttpRpc) == HttpRpc);
    assert(X86_BrowserIrqTake(HttpRpc) == 0);
    expectIdle();

    // Sticky HTTP_RPC combined with input and output clears independently.
    X86_BrowserIrqSignal(HttpRpc | InputReady | OutputDrained);
    assert(isPending(BaseMask));
    assert(X86_BrowserIrqTake(InputReady) == InputReady);
    assert(X86_BrowserIrqTake(InputReady) == 0);
    assert(!isPending(InputReady));
    assert(isPending(BaseMask));
    assert(isPending(OutputDrained));
    assert(isPending(HttpRpc));
    assert(X86_BrowserIrqTake(OutputDrained) == OutputDrained);
    assert(X86_BrowserIrqTake(OutputDrained) == 0);
    assert(!isPending(OutputDrained));
    assert(!isPending(BaseMask));
    assert(isPending(HttpRpc));
    assert(X86_BrowserIrqTake(HttpRpc) == HttpRpc);
    assert(X86_BrowserIrqTake(HttpRpc) == 0);
    expectIdle();

    // The tunnel group is included or excluded as one waiter-mask group.
    for (uint32_t bit : {Tunnel, Derp, Control}) {
        X86_BrowserIrqSignal(bit);
        assert(!isPending(BaseMask));
        assert(!isPending(HttpMask));
        assert(isPending(BaseMask | TunnelGroup));
        assert(isPending(BaseMask | TunnelGroup));
        assert(X86_BrowserIrqTake(TunnelGroup) == bit);
        assert(X86_BrowserIrqTake(TunnelGroup) == 0);
        assert(!isPending(BaseMask | TunnelGroup));
    }
    X86_BrowserIrqSignal(TunnelGroup | InputReady);
    assert(isPending(BaseMask));
    assert(X86_BrowserIrqTake(InputReady) == InputReady);
    assert(X86_BrowserIrqTake(InputReady) == 0);
    assert(!isPending(BaseMask));
    assert(isPending(BaseMask | TunnelGroup));
    assert(X86_BrowserIrqTake(TunnelGroup) == TunnelGroup);
    assert(X86_BrowserIrqTake(TunnelGroup) == 0);
    expectIdle();
    assert(X86_BrowserIrqTake(0xffffffffu) == 0);
    std::printf("[b28] browser renewal waiter mask ok base=5 http_rpc=64 tunnel_group=5376\n");
    std::printf("[b28] browser renewal pending ok input=1 output_drained=4\n");
}

void TestBrowserMode3Renewal() {
    assert(ProbeLivePthreadCountJs() == 0);
    constexpr uint32_t FreshCompletionTarget = 12;
    // One initial completion plus the fresh resubmission after the 12th
    // fresh completion must have started; this proves at least 12 fresh
    // completions were consumed by mode 3 owner visits before release.
    constexpr uint32_t FastExecuteThreshold = 1u + FreshCompletionTarget + 1u;
    for (uint32_t lane_count : {2u, 4u}) {
        const uint32_t held_lane = lane_count - 1;
        const uint32_t fast_lane = 0;
        const uint32_t active_mask = (1u << lane_count) - 1u;
        ProbeRenewGate gate;
        ProbePoolHookState state{};
        state.owner_thread = ProbeThreadId();
        state.renew = &gate;
        auto hooks = ProbePoolHooksFor(&state);
        uint32_t threads[4]{};
        int32_t status = -1;
        void* pool = fk_browser_pool_create(lane_count, &hooks, threads, &status);
        assert(pool && status == 1);
        assert(ProbeLivePthreadCountJs() == static_cast<int>(lane_count));
        gate.reset(lane_count, held_lane, fast_lane);
        gate.bind_threads(threads);
        uint32_t owner_calls = 0;
        auto release_gate = [&] { gate.release.store(1, std::memory_order_release); };
        auto require_mode3 = [&](bool condition, const char* check) {
            if (!condition) {
                release_gate();
                std::printf(
                    "[b28] mode3-failure lanes=%u check=%s owner_calls=%u execute=%u,%u,%u,%u "
                    "held_entered=%u held_returned=%u release=%u violation=0x%x timed_out=%u\n",
                    lane_count, check, owner_calls, gate.execute[0].load(std::memory_order_acquire),
                    gate.execute[1].load(std::memory_order_acquire), gate.execute[2].load(std::memory_order_acquire),
                    gate.execute[3].load(std::memory_order_acquire), gate.held_entered.load(std::memory_order_acquire),
                    gate.held_returned.load(std::memory_order_acquire), gate.release.load(std::memory_order_acquire),
                    gate.violation.load(std::memory_order_acquire), gate.timed_out.load(std::memory_order_acquire));
                assert(condition);
            }
        };
        auto init_full = [&](BrowserSmpSlice* target, uintptr_t base, uint32_t continuation_limit,
                             uint32_t round_max_us) {
            for (uint32_t i = 0; i < 4; ++i)
                target[i] = {};
            for (uint32_t i = 0; i < lane_count; ++i) {
                target[i].state = reinterpret_cast<EmuState*>(base * (i + 1));
                target[i].kernel.tid = 100 + static_cast<int32_t>(i);
                target[i].kernel.enabled = 0;
                target[i].continuation_limit = continuation_limit;
                target[i].round_max_us = round_max_us;
            }
        };

        BrowserSmpSlice slices[4]{};
        // Old 2ms continuation horizon expires during the bounded wait below
        // before the first mode 3 owner visit.
        init_full(slices, 0x9000, 1, 1000);
        const uint64_t ticket =
            fk_browser_pool_begin(pool, active_mask, lane_count, reinterpret_cast<size_t>(slices), nullptr, 1);
        if (!ticket)
            std::printf("[b28] mode3-begin-failure lanes=%u\n", lane_count);
        require_mode3(ticket != 0, "begin");
        if (!ticket)
            return;

        const auto held_deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        while (gate.held_entered.load(std::memory_order_acquire) == 0 &&
               std::chrono::steady_clock::now() < held_deadline)
            std::this_thread::yield();
        require_mode3(gate.held_entered.load(std::memory_order_acquire) == 1, "held-entered");
        // Bounded wait (not a timing assertion) to make the legacy 2ms
        // continuation horizon deterministically expired before mode 3.
        std::this_thread::sleep_for(std::chrono::milliseconds(5));

        for (uint32_t step = 0;; ++step) {
            const uint32_t fast_started = gate.execute[fast_lane].load(std::memory_order_acquire);
            bool all_started = true;
            for (uint32_t i = 0; i < lane_count; ++i)
                if (gate.execute[i].load(std::memory_order_acquire) == 0)
                    all_started = false;
            if (fast_started >= FastExecuteThreshold && all_started)
                break;
            if (step >= 1'000'000u) {
                require_mode3(false, "step-bound");
                return;
            }
            const int rc = fk_browser_pool_advance(pool, ticket, 3);
            ++owner_calls;
            if (rc != 3) {
                release_gate();
                std::printf(
                    "[b28] mode3-advance-failure lanes=%u rc=%d owner_calls=%u fast=%u execute=%u,%u,%u,%u\n",
                    lane_count, rc, owner_calls, gate.execute[fast_lane].load(std::memory_order_acquire),
                    gate.execute[0].load(std::memory_order_acquire), gate.execute[1].load(std::memory_order_acquire),
                    gate.execute[2].load(std::memory_order_acquire), gate.execute[3].load(std::memory_order_acquire));
                assert(rc == 3);
            }
            if (gate.violation.load(std::memory_order_acquire) != 0 ||
                gate.timed_out.load(std::memory_order_acquire) != 0) {
                require_mode3(false, "worker-failure");
                return;
            }
        }
        for (uint32_t i = 0; i < lane_count; ++i)
            require_mode3(gate.execute[i].load(std::memory_order_acquire) >= 1, "all-lanes-executed");
        require_mode3(gate.violation.load(std::memory_order_acquire) == 0, "violation");
        require_mode3(gate.timed_out.load(std::memory_order_acquire) == 0, "timed-out");
        require_mode3(gate.held_entered.load(std::memory_order_acquire) == 1, "held-entered-before-release");
        require_mode3(gate.held_returned.load(std::memory_order_acquire) == 0, "held-still-blocked");
        require_mode3(gate.release.load(std::memory_order_acquire) == 0, "release-still-closed");
        require_mode3(gate.execute[held_lane].load(std::memory_order_acquire) == 1, "held-single-execute");
        require_mode3(gate.execute[fast_lane].load(std::memory_order_acquire) >= FastExecuteThreshold,
                      "fast-fresh-completions");
        require_mode3(owner_calls >= 1u + FreshCompletionTarget, "owner-calls");
        require_mode3(gate.thread[held_lane].load(std::memory_order_acquire) == threads[held_lane], "held-thread");
        require_mode3(gate.thread[fast_lane].load(std::memory_order_acquire) == threads[fast_lane], "fast-thread");

        const uint32_t fast_before_release = gate.execute[fast_lane].load(std::memory_order_acquire);
        release_gate();
        uint32_t before_mode2[4]{};
        for (uint32_t i = 0; i < lane_count; ++i)
            before_mode2[i] = gate.execute[i].load(std::memory_order_acquire);
        const int drain_rc = fk_browser_pool_advance(pool, ticket, 2);
        if (drain_rc != 1)
            std::printf("[b28] mode3-drain-failure lanes=%u rc=%d\n", lane_count, drain_rc);
        assert(drain_rc == 1);
        for (uint32_t mode : {0u, 1u, 2u, 3u}) {
            const int stale_rc = fk_browser_pool_advance(pool, ticket, mode);
            assert(stale_rc == -1);
        }

        uint32_t after_mode2[4]{};
        uint32_t total_drain_delta = 0;
        for (uint32_t i = 0; i < lane_count; ++i) {
            after_mode2[i] = gate.execute[i].load(std::memory_order_acquire);
            assert(after_mode2[i] >= before_mode2[i]);
            assert(after_mode2[i] - before_mode2[i] <= 1u);
            total_drain_delta += after_mode2[i] - before_mode2[i];
            assert(gate.held_entered.load(std::memory_order_acquire) == 1);
            assert(gate.held_returned.load(std::memory_order_acquire) == 1);
            assert(gate.violation.load(std::memory_order_acquire) == 0);
            assert(gate.timed_out.load(std::memory_order_acquire) == 0);
            assert(slices[i].state == reinterpret_cast<EmuState*>(uintptr_t{0x9000} * (i + 1)));
            assert(slices[i].kernel.tid == 100 + static_cast<int32_t>(i));
            assert(slices[i].continuation_limit == 1);
            assert(slices[i].executed_lane == i + 1);
            assert(slices[i].executed_work == after_mode2[i]);
            assert(slices[i].service == 0);
            assert(state.execute[i] == static_cast<int>(after_mode2[i]));
            assert(state.execute_thread[i] == threads[i]);
            assert(gate.thread[i].load(std::memory_order_acquire) == threads[i]);
        }
        assert(total_drain_delta <= lane_count);
        assert(after_mode2[fast_lane] >= FastExecuteThreshold);
        assert(after_mode2[fast_lane] >= fast_before_release);
        assert(after_mode2[held_lane] == 1u);
        std::printf("[b28] browser mode3 renew progress lanes=%u fast=%u owner_calls=%u\n", lane_count,
                    after_mode2[fast_lane], owner_calls);

        // Same pool reuse after mode 2 drain.
        int before_reuse[4]{};
        for (uint32_t i = 0; i < lane_count; ++i)
            before_reuse[i] = state.execute[i];
        gate.reset(lane_count, ProbeRenewGate::NoHeldLane, fast_lane);
        gate.bind_threads(threads);
        BrowserSmpSlice reuse[4]{};
        init_full(reuse, 0xa000, 0, 0);
        const int reuse_rc =
            ProbePoolRunSync(pool, active_mask, lane_count, reinterpret_cast<size_t>(reuse), nullptr, 2);
        assert(reuse_rc == 1);
        for (uint32_t i = 0; i < lane_count; ++i) {
            assert(gate.execute[i].load(std::memory_order_acquire) == 1);
            assert(state.execute[i] == before_reuse[i] + 1);
            assert(state.execute_thread[i] == threads[i]);
            assert(gate.thread[i].load(std::memory_order_acquire) == threads[i]);
            assert(gate.violation.load(std::memory_order_acquire) == 0);
            assert(gate.timed_out.load(std::memory_order_acquire) == 0);
            assert(reuse[i].state == reinterpret_cast<EmuState*>(uintptr_t{0xa000} * (i + 1)));
            assert(reuse[i].kernel.tid == 100 + static_cast<int32_t>(i));
            assert(reuse[i].executed_lane == i + 1);
            assert(reuse[i].executed_work == 1);
            assert(reuse[i].service == 0);
        }

        // Ineligible partial active mask (hole): mode 3 uses prior bounded mode
        // 1 policy, renewing once for continuation_limit=1 then draining.
        int before_partial[4]{};
        for (uint32_t i = 0; i < lane_count; ++i)
            before_partial[i] = state.execute[i];
        gate.reset(lane_count, ProbeRenewGate::NoHeldLane, fast_lane);
        gate.bind_threads(threads);
        BrowserSmpSlice partial[4]{};
        partial[0].state = reinterpret_cast<EmuState*>(uintptr_t{0xb000});
        partial[0].kernel.tid = 100;
        partial[0].continuation_limit = 1;
        partial[0].round_max_us = 0;
        const uint64_t partial_ticket =
            fk_browser_pool_begin(pool, 1u, lane_count, reinterpret_cast<size_t>(partial), nullptr, 3);
        assert(partial_ticket != 0);
        assert(fk_browser_pool_advance(pool, partial_ticket, 3) == 3);
        assert(fk_browser_pool_advance(pool, partial_ticket, 3) == 1);
        assert(fk_browser_pool_advance(pool, partial_ticket, 3) == -1);
        for (uint32_t i = 0; i < lane_count; ++i) {
            const uint32_t expected = i == 0 ? 2u : 0u;
            assert(gate.execute[i].load(std::memory_order_acquire) == expected);
            assert(state.execute[i] == before_partial[i] + static_cast<int>(expected));
            assert(gate.violation.load(std::memory_order_acquire) == 0);
            assert(gate.timed_out.load(std::memory_order_acquire) == 0);
            if (i == 0) {
                assert(partial[i].executed_lane == 1);
                assert(partial[i].executed_work == 2);
                assert(partial[i].service == 0);
                assert(state.execute_thread[i] == threads[i]);
                assert(gate.thread[i].load(std::memory_order_acquire) == threads[i]);
            } else {
                assert(partial[i].state == nullptr);
                assert(partial[i].kernel.tid == 0);
                assert(partial[i].executed_lane == 0);
                assert(partial[i].executed_work == 0);
            }
        }

        // Ineligible full pool without positive continuation permission: mode
        // 3 behaves like mode 1, consuming one completion per call without
        // resubmission and returning 1 on the final completion.
        int before_no_perm[4]{};
        for (uint32_t i = 0; i < lane_count; ++i)
            before_no_perm[i] = state.execute[i];
        gate.reset(lane_count, ProbeRenewGate::NoHeldLane, fast_lane);
        gate.bind_threads(threads);
        BrowserSmpSlice no_perm[4]{};
        init_full(no_perm, 0xc000, 0, 0);
        const uint64_t no_perm_ticket =
            fk_browser_pool_begin(pool, active_mask, lane_count, reinterpret_cast<size_t>(no_perm), nullptr, 4);
        assert(no_perm_ticket != 0);
        uint32_t no_perm_calls = 0;
        int no_perm_rc = 3;
        while (no_perm_rc == 3) {
            no_perm_rc = fk_browser_pool_advance(pool, no_perm_ticket, 3);
            ++no_perm_calls;
            assert(no_perm_calls <= lane_count);
            assert(no_perm_rc == 3 || no_perm_rc == 1);
        }
        assert(no_perm_rc == 1);
        assert(no_perm_calls == lane_count);
        for (uint32_t i = 0; i < lane_count; ++i) {
            assert(gate.execute[i].load(std::memory_order_acquire) == 1);
            assert(state.execute[i] == before_no_perm[i] + 1);
            assert(gate.violation.load(std::memory_order_acquire) == 0);
            assert(gate.timed_out.load(std::memory_order_acquire) == 0);
            assert(no_perm[i].state == reinterpret_cast<EmuState*>(uintptr_t{0xc000} * (i + 1)));
            assert(no_perm[i].executed_lane == i + 1);
            assert(no_perm[i].executed_work == 1);
            assert(no_perm[i].service == 0);
            assert(state.execute_thread[i] == threads[i]);
            assert(gate.thread[i].load(std::memory_order_acquire) == threads[i]);
        }

        // One mode 3 renewal must not grant later mode 1 calls extra
        // continuation budget. The first mode 3 visit renews at most one role;
        // subsequent mode 1 calls use the bounded per-slice cap only.
        int before_later[4]{};
        for (uint32_t i = 0; i < lane_count; ++i)
            before_later[i] = state.execute[i];
        gate.reset(lane_count, ProbeRenewGate::NoHeldLane, fast_lane);
        gate.bind_threads(threads);
        BrowserSmpSlice later[4]{};
        init_full(later, 0xd000, 1, 0);
        const uint64_t later_ticket =
            fk_browser_pool_begin(pool, active_mask, lane_count, reinterpret_cast<size_t>(later), nullptr, 5);
        assert(later_ticket != 0);
        assert(fk_browser_pool_advance(pool, later_ticket, 3) == 3);
        uint32_t later_calls = 0;
        int later_rc = 3;
        while (later_rc == 3) {
            later_rc = fk_browser_pool_advance(pool, later_ticket, 1);
            ++later_calls;
            assert(later_calls <= 4u * lane_count + 4u);
            assert(later_rc == 3 || later_rc == 1);
        }
        assert(later_rc == 1);
        uint32_t later_executions = 0;
        for (uint32_t i = 0; i < lane_count; ++i) {
            const uint32_t executions = gate.execute[i].load(std::memory_order_acquire);
            later_executions += executions;
            assert(executions == 2u);
            assert(state.execute[i] == before_later[i] + 2);
            assert(gate.violation.load(std::memory_order_acquire) == 0);
            assert(gate.timed_out.load(std::memory_order_acquire) == 0);
            assert(later[i].state == reinterpret_cast<EmuState*>(uintptr_t{0xd000} * (i + 1)));
            assert(later[i].executed_lane == i + 1);
            assert(later[i].executed_work == 2u);
            assert(later[i].service == 0);
            assert(state.execute_thread[i] == threads[i]);
            assert(gate.thread[i].load(std::memory_order_acquire) == threads[i]);
        }
        assert(later_executions == 2u * lane_count);

        // Live stop hook returns urgent bit 2 while the completed result has
        // stop_requested=0. All full lanes are otherwise renewal-eligible;
        // mode 3 must retire them with zero resubmissions and one execution each.
        int before_stop[4]{};
        for (uint32_t i = 0; i < lane_count; ++i)
            before_stop[i] = state.execute[i];
        gate.reset(lane_count, ProbeRenewGate::NoHeldLane, fast_lane);
        gate.bind_threads(threads);
        BrowserSmpSlice stop_slices[4]{};
        init_full(stop_slices, 0xe000, 1, 0);
        state.stop_requested_value = 2;
        const uint64_t stop_ticket =
            fk_browser_pool_begin(pool, active_mask, lane_count, reinterpret_cast<size_t>(stop_slices), nullptr, 6);
        assert(stop_ticket != 0);
        uint32_t stop_calls = 0;
        int stop_rc = 3;
        while (stop_rc == 3) {
            stop_rc = fk_browser_pool_advance(pool, stop_ticket, 3);
            ++stop_calls;
            assert(stop_calls <= lane_count);
            assert(stop_rc == 3 || stop_rc == 1);
        }
        assert(stop_rc == 1);
        assert(stop_calls == lane_count);
        assert(fk_browser_pool_advance(pool, stop_ticket, 3) == -1);
        for (uint32_t i = 0; i < lane_count; ++i) {
            assert(gate.execute[i].load(std::memory_order_acquire) == 1);
            assert(state.execute[i] == before_stop[i] + 1);
            assert(gate.violation.load(std::memory_order_acquire) == 0);
            assert(gate.timed_out.load(std::memory_order_acquire) == 0);
            assert(stop_slices[i].state == reinterpret_cast<EmuState*>(uintptr_t{0xe000} * (i + 1)));
            assert(stop_slices[i].executed_lane == i + 1);
            assert(stop_slices[i].executed_work == 1);
            assert(stop_slices[i].service == 0);
            assert(state.execute_thread[i] == threads[i]);
            assert(gate.thread[i].load(std::memory_order_acquire) == threads[i]);
        }
        state.stop_requested_value = 0;
        std::printf("[b28] browser mode3 stop progress lanes=%u calls=%u\n", lane_count, stop_calls);

        // Same pool reuse after live-stop drain.
        int before_stop_reuse[4]{};
        for (uint32_t i = 0; i < lane_count; ++i)
            before_stop_reuse[i] = state.execute[i];
        gate.reset(lane_count, ProbeRenewGate::NoHeldLane, fast_lane);
        gate.bind_threads(threads);
        BrowserSmpSlice stop_reuse[4]{};
        init_full(stop_reuse, 0xf000, 0, 0);
        const int stop_reuse_rc =
            ProbePoolRunSync(pool, active_mask, lane_count, reinterpret_cast<size_t>(stop_reuse), nullptr, 7);
        assert(stop_reuse_rc == 1);
        for (uint32_t i = 0; i < lane_count; ++i) {
            assert(gate.execute[i].load(std::memory_order_acquire) == 1);
            assert(state.execute[i] == before_stop_reuse[i] + 1);
            assert(gate.violation.load(std::memory_order_acquire) == 0);
            assert(gate.timed_out.load(std::memory_order_acquire) == 0);
            assert(stop_reuse[i].state == reinterpret_cast<EmuState*>(uintptr_t{0xf000} * (i + 1)));
            assert(stop_reuse[i].executed_lane == i + 1);
            assert(stop_reuse[i].executed_work == 1);
            assert(stop_reuse[i].service == 0);
            assert(state.execute_thread[i] == threads[i]);
            assert(gate.thread[i].load(std::memory_order_acquire) == threads[i]);
        }

        // Once lane 0 retires without renewing (continuation_limit=0) while
        // lane 1 (continuation_limit=1) is held, later mode 3 calls must fall
        // back to bounded mode 1 policy: one ordinary continuation for lane 1.
        if (lane_count == 2) {
            int before_closure[4]{};
            for (uint32_t i = 0; i < lane_count; ++i)
                before_closure[i] = state.execute[i];
            gate.reset(lane_count, 1u, fast_lane);
            gate.held_allowed = 2;
            gate.bind_threads(threads);
            BrowserSmpSlice closure[4]{};
            closure[0].state = reinterpret_cast<EmuState*>(uintptr_t{0x12000});
            closure[0].kernel.tid = 100;
            closure[0].continuation_limit = 0;
            closure[0].round_max_us = 0;
            closure[1].state = reinterpret_cast<EmuState*>(uintptr_t{0x24000});
            closure[1].kernel.tid = 101;
            closure[1].continuation_limit = 1;
            closure[1].round_max_us = 0;
            const uint64_t closure_ticket =
                fk_browser_pool_begin(pool, active_mask, lane_count, reinterpret_cast<size_t>(closure), nullptr, 8);
            assert(closure_ticket != 0);
            const auto closure_deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
            while (gate.held_entered.load(std::memory_order_acquire) == 0 &&
                   std::chrono::steady_clock::now() < closure_deadline)
                std::this_thread::yield();
            assert(gate.held_entered.load(std::memory_order_acquire) == 1);
            const int retire_rc = fk_browser_pool_advance(pool, closure_ticket, 3);
            if (retire_rc != 3)
                std::printf("[b28] mode3-retire-failure rc=%d lane0=%u lane1=%u\n", retire_rc,
                            gate.execute[0].load(std::memory_order_acquire),
                            gate.execute[1].load(std::memory_order_acquire));
            assert(retire_rc == 3);
            assert(gate.execute[0].load(std::memory_order_acquire) == 1);
            assert(gate.execute[1].load(std::memory_order_acquire) == 1);
            assert(gate.held_returned.load(std::memory_order_acquire) == 0);
            assert(gate.violation.load(std::memory_order_acquire) == 0);
            assert(gate.timed_out.load(std::memory_order_acquire) == 0);
            gate.release.store(1, std::memory_order_release);
            const int ordinary_rc = fk_browser_pool_advance(pool, closure_ticket, 3);
            if (ordinary_rc != 3)
                std::printf("[b28] mode3-retire-ordinary-failure rc=%d lane0=%u lane1=%u\n", ordinary_rc,
                            gate.execute[0].load(std::memory_order_acquire),
                            gate.execute[1].load(std::memory_order_acquire));
            assert(ordinary_rc == 3);
            const int closed_rc = fk_browser_pool_advance(pool, closure_ticket, 3);
            if (closed_rc != 1)
                std::printf("[b28] mode3-retire-close-failure rc=%d lane0=%u lane1=%u\n", closed_rc,
                            gate.execute[0].load(std::memory_order_acquire),
                            gate.execute[1].load(std::memory_order_acquire));
            assert(closed_rc == 1);
            assert(fk_browser_pool_advance(pool, closure_ticket, 3) == -1);
            for (uint32_t i = 0; i < lane_count; ++i) {
                const uint32_t expected = i == 0 ? 1u : 2u;
                assert(gate.execute[i].load(std::memory_order_acquire) == expected);
                assert(state.execute[i] == before_closure[i] + static_cast<int>(expected));
                assert(gate.held_entered.load(std::memory_order_acquire) == 1);
                assert(gate.held_returned.load(std::memory_order_acquire) == 1);
                assert(gate.violation.load(std::memory_order_acquire) == 0);
                assert(gate.timed_out.load(std::memory_order_acquire) == 0);
                assert(closure[i].state == reinterpret_cast<EmuState*>(uintptr_t{0x12000} * (i + 1)));
                assert(closure[i].executed_lane == i + 1);
                assert(closure[i].executed_work == expected);
                assert(closure[i].service == 0);
                assert(state.execute_thread[i] == threads[i]);
                assert(gate.thread[i].load(std::memory_order_acquire) == threads[i]);
            }
        }

        assert(fk_browser_pool_destroy(pool) == 1);
        for (uint32_t i = 0; i < lane_count; ++i) {
            assert(state.close[i] == 1 && state.retire[i] == 1);
            assert(state.close_thread[i] == threads[i]);
        }
        assert(ProbeLivePthreadCountJs() == 0);
    }
    std::printf("[b28] browser mode3 renewal ok lanes=2,4 fresh_min=12\n");
    std::printf("[b28] browser mode3 drain reuse ok lanes=2,4\n");
    std::printf("[b28] browser mode3 stop negative ok lanes=2,4\n");
    std::printf("[b28] browser mode3 retire closure ok lanes=2\n");
}

void TestBrowserStopTraceRaw() {
    assert(ProbeLivePthreadCountJs() == 0);
    ProbeStopTraceV1 out = ProbeStopTraceSentinel();
    assert(fk_browser_pool_set_stop_trace_v1(nullptr, 1) == 0);
    assert(fk_browser_pool_stop_trace_v1(nullptr, 1, &out, ProbeStopTraceSize) == 0);
    assert(ProbeStopTraceUnchanged(out));
    assert(AArch64_SetBrowserStopTraceV1(nullptr, 1) == 0);
    out = ProbeStopTraceSentinel();
    assert(AArch64_BrowserStopTraceV1(nullptr, 1, &out, ProbeStopTraceSize) == 0);
    assert(ProbeStopTraceUnchanged(out));

    auto init_targets = [](BrowserSmpSlice* targets, uint32_t lanes) {
        for (uint32_t i = 0; i < 4; ++i)
            targets[i] = {};
        for (uint32_t i = 0; i < lanes; ++i) {
            targets[i].state = reinterpret_cast<EmuState*>(uintptr_t{0x7000} * (i + 1));
            targets[i].kernel.tid = 100 + static_cast<int32_t>(i);
            targets[i].kernel.enabled = 0;
            targets[i].continuation_limit = 0;
            targets[i].round_max_us = 0;
        }
    };
    auto make_raw_pool = [](uint32_t lanes, ProbePoolHookState& state, uint32_t* threads) {
        state.owner_thread = ProbeThreadId();
        auto hooks = ProbePoolHooksFor(&state);
        int32_t status = -1;
        void* pool = fk_browser_pool_create(lanes, &hooks, threads, &status);
        assert(pool && status == 1);
        return pool;
    };
    uint64_t next_generation = 1;
    auto take_generation = [&]() { return next_generation++; };
    auto snapshot = [](void* pool, uint64_t ticket, ProbeStopTraceV1* value) {
        return fk_browser_pool_stop_trace_v1(pool, ticket, value, ProbeStopTraceSize);
    };
    auto expect_running = [&](const ProbeStopTraceV1& s, uint64_t generation, uint64_t active_mask) {
        assert(s.size == ProbeStopTraceSize);
        assert(s.version == ProbeStopTraceVersion);
        assert(s.phase == ProbeStopTracePhaseRunning);
        assert(s.reason == ProbeStopTraceReasonNone);
        assert(s.generation == generation);
        assert(s.initial_active_mask == active_mask);
        assert(s.observed_peer_mask == 0);
        assert(s.remaining_ticket_mask == 0);
        assert(s.duration_ns == 0);
        assert(s.terminal_state == ProbeStopTraceTerminalNone);
        assert(s.failed == 0);
        assert(s.observed_lane == ProbeStopTraceLaneNone);
        assert(s.logical_tid == ProbeStopTraceTidNone);
        assert(s.observed_stop_bits == 0);
        assert(s.failed_lane == ProbeStopTraceLaneNone);
    };
    auto expect_normal_terminal = [&](const ProbeStopTraceV1& s, uint64_t generation, uint64_t active_mask) {
        assert(s.size == ProbeStopTraceSize);
        assert(s.version == ProbeStopTraceVersion);
        assert(s.phase == ProbeStopTracePhaseTerminal);
        assert(s.reason == ProbeStopTraceReasonNormal);
        assert(s.generation == generation);
        assert(s.initial_active_mask == active_mask);
        assert(s.observed_peer_mask == 0);
        assert(s.remaining_ticket_mask == 0);
        assert(s.duration_ns == 0);
        assert(s.terminal_state == ProbeStopTraceTerminalSuccess);
        assert(s.failed == 0);
        assert(s.observed_lane == ProbeStopTraceLaneNone);
        assert(s.logical_tid == ProbeStopTraceTidNone);
        assert(s.observed_stop_bits == 0);
        assert(s.failed_lane == ProbeStopTraceLaneNone);
    };
    auto expect_cause_terminal = [&](const ProbeStopTraceV1& s, uint64_t generation, uint64_t active_mask,
                                     uint32_t reason, uint32_t lane, int32_t tid, uint64_t peer_mask,
                                     uint64_t remaining_mask, uint32_t stop_bits, uint32_t failed = 0,
                                     uint32_t failed_lane = ProbeStopTraceLaneNone) {
        assert(s.size == ProbeStopTraceSize);
        assert(s.version == ProbeStopTraceVersion);
        assert(s.phase == ProbeStopTracePhaseTerminal);
        assert(s.reason == reason);
        assert(s.generation == generation);
        assert(s.initial_active_mask == active_mask);
        assert(s.observed_peer_mask == peer_mask);
        assert(s.remaining_ticket_mask == remaining_mask);
        assert(s.terminal_state == (failed ? ProbeStopTraceTerminalFailed : ProbeStopTraceTerminalSuccess));
        assert(s.failed == failed);
        assert(s.observed_lane == lane);
        assert(s.logical_tid == tid);
        assert(s.observed_stop_bits == stop_bits);
        assert(s.failed_lane == failed_lane);
    };

    for (uint32_t lane_count : {2u, 4u}) {
        ProbePoolHookState state{};
        uint32_t threads[4]{};
        void* pool = make_raw_pool(lane_count, state, threads);
        assert(ProbeLivePthreadCountJs() == static_cast<int>(lane_count));
        BrowserSmpSlice slices[4]{};
        init_targets(slices, lane_count);

        // Disabled pools validate invalid enable values and reject snapshots
        // without touching caller output, including after a completed round.
        assert(fk_browser_pool_set_stop_trace_v1(pool, 2) == 0);
        assert(fk_browser_pool_set_stop_trace_v1(pool, 0xffffffffu) == 0);
        out = ProbeStopTraceSentinel();
        assert(snapshot(pool, 1, &out) == 0);
        assert(ProbeStopTraceUnchanged(out));
        const uint64_t disabled_ticket =
            fk_browser_pool_begin(pool, 1u, lane_count, reinterpret_cast<size_t>(slices), nullptr, take_generation());
        assert(disabled_ticket != 0);
        assert(fk_browser_pool_advance(pool, disabled_ticket, 1) == 1);
        out = ProbeStopTraceSentinel();
        assert(snapshot(pool, disabled_ticket, &out) == 0);
        assert(ProbeStopTraceUnchanged(out));
        assert(fk_browser_pool_set_stop_trace_v1(pool, 1) == 1);
        out = ProbeStopTraceSentinel();
        assert(snapshot(pool, disabled_ticket, &out) == 0);
        assert(ProbeStopTraceUnchanged(out));

        // Active partial, active-only set rejection, invalid pointers/sizes,
        // foreign tickets, and terminal normal fields.
        init_targets(slices, lane_count);
        const uint64_t t1 =
            fk_browser_pool_begin(pool, 1u, lane_count, reinterpret_cast<size_t>(slices), nullptr, take_generation());
        assert(t1 != 0 && t1 != disabled_ticket);
        assert(fk_browser_pool_set_stop_trace_v1(pool, 0) == 0);
        assert(fk_browser_pool_set_stop_trace_v1(pool, 1) == 0);
        out = ProbeStopTraceSentinel();
        assert(fk_browser_pool_stop_trace_v1(pool, t1, nullptr, ProbeStopTraceSize) == 0);
        assert(snapshot(pool, 0, &out) == 0);
        assert(ProbeStopTraceUnchanged(out));
        out = ProbeStopTraceSentinel();
        assert(snapshot(nullptr, t1, &out) == 0);
        assert(ProbeStopTraceUnchanged(out));
        out = ProbeStopTraceSentinel();
        assert(snapshot(pool, t1 + 424242, &out) == 0);
        assert(ProbeStopTraceUnchanged(out));
        std::array<uint8_t, 128> bytes{};
        for (uint32_t bad_size : {0u, 1u, 79u, 81u, 128u, 0xffffffffu}) {
            bytes.fill(0xA5);
            assert(fk_browser_pool_stop_trace_v1(pool, t1, bytes.data(), bad_size) == 0);
            assert(ProbeStopTraceBytesUnchanged(bytes.data(), bytes.size()));
        }
        alignas(8) std::array<uint8_t, 96> misaligned{};
        misaligned.fill(0xA5);
        assert(fk_browser_pool_stop_trace_v1(pool, t1, misaligned.data() + 1, ProbeStopTraceSize) == 0);
        assert(ProbeStopTraceBytesUnchanged(misaligned.data(), misaligned.size()));
        out = {};
        assert(snapshot(pool, t1, &out) == 1);
        expect_running(out, t1, 1);
        assert(fk_browser_pool_advance(pool, t1, 1) == 1);
        out = {};
        assert(snapshot(pool, t1, &out) == 1);
        expect_normal_terminal(out, t1, 1);
        misaligned.fill(0xA5);
        assert(fk_browser_pool_stop_trace_v1(pool, t1, misaligned.data() + 1, ProbeStopTraceSize) == 0);
        assert(ProbeStopTraceBytesUnchanged(misaligned.data(), misaligned.size()));

        // A newer active generation exposes both its partial and the previous
        // last terminal; once the newer generation finishes, the older one is
        // stale. Changing enable state clears the retained terminal.
        init_targets(slices, lane_count);
        const uint64_t t2 =
            fk_browser_pool_begin(pool, 1u, lane_count, reinterpret_cast<size_t>(slices), nullptr, take_generation());
        assert(t2 != 0 && t2 != t1);
        out = {};
        assert(snapshot(pool, t2, &out) == 1);
        expect_running(out, t2, 1);
        out = {};
        assert(snapshot(pool, t1, &out) == 1);
        expect_normal_terminal(out, t1, 1);
        assert(fk_browser_pool_advance(pool, t2, 1) == 1);
        out = ProbeStopTraceSentinel();
        assert(snapshot(pool, t1, &out) == 0);
        assert(ProbeStopTraceUnchanged(out));
        out = {};
        assert(snapshot(pool, t2, &out) == 1);
        expect_normal_terminal(out, t2, 1);
        assert(fk_browser_pool_set_stop_trace_v1(pool, 0) == 1);
        out = ProbeStopTraceSentinel();
        assert(snapshot(pool, t2, &out) == 0);
        assert(ProbeStopTraceUnchanged(out));
        assert(fk_browser_pool_set_stop_trace_v1(pool, 1) == 1);
        out = ProbeStopTraceSentinel();
        assert(snapshot(pool, t2, &out) == 0);
        assert(ProbeStopTraceUnchanged(out));

        // Owner callback reentrancy sees the busy owner gate and rejects
        // snapshot/disable without mutating output or recorded state.
        init_targets(slices, lane_count);
        const uint64_t t3 =
            fk_browser_pool_begin(pool, 1u, lane_count, reinterpret_cast<size_t>(slices), nullptr, take_generation());
        assert(t3 != 0);
        state.stop_trace_handle = pool;
        state.stop_trace_ticket = t3;
        state.stop_trace_armed = 1;
        state.stop_trace_fired = 0;
        state.stop_trace_output = ProbeStopTraceSentinel();
        assert(fk_browser_pool_advance(pool, t3, 1) == 1);
        __atomic_store_n(&state.stop_trace_armed, 0, __ATOMIC_RELEASE);
        assert(state.stop_trace_fired == 1);
        assert(state.stop_trace_snapshot_rc == 0);
        assert(state.stop_trace_set_rc == 0);
        assert(ProbeStopTraceUnchanged(state.stop_trace_output));
        out = {};
        assert(snapshot(pool, t3, &out) == 1);
        expect_normal_terminal(out, t3, 1);
        assert(fk_browser_pool_destroy(pool) == 1);
        assert(ProbeLivePthreadCountJs() == 0);

        // Mode 2 with outstanding work is owner-caused with no lane/TID; an
        // empty active mask remains normal through mode 2 and mode 1 partial.
        {
            ProbePoolHookState mode_state{};
            uint32_t mode_threads[4]{};
            void* mode_pool = make_raw_pool(lane_count, mode_state, mode_threads);
            assert(fk_browser_pool_set_stop_trace_v1(mode_pool, 1) == 1);
            BrowserSmpSlice mode_slices[4]{};
            init_targets(mode_slices, lane_count);
            const uint64_t mode_ticket = fk_browser_pool_begin(
                mode_pool, 1u, lane_count, reinterpret_cast<size_t>(mode_slices), nullptr, take_generation());
            assert(mode_ticket != 0);
            assert(fk_browser_pool_advance(mode_pool, mode_ticket, 2) == 1);
            out = {};
            assert(snapshot(mode_pool, mode_ticket, &out) == 1);
            expect_cause_terminal(out, mode_ticket, 1, ProbeStopTraceReasonMode2, ProbeStopTraceLaneNone,
                                  ProbeStopTraceTidNone, 1, 1, 0);
            BrowserSmpSlice holes[4]{};
            const uint64_t empty_ticket = fk_browser_pool_begin(
                mode_pool, 0u, lane_count, reinterpret_cast<size_t>(holes), nullptr, take_generation());
            assert(empty_ticket != 0 && empty_ticket != mode_ticket);
            out = {};
            assert(snapshot(mode_pool, empty_ticket, &out) == 1);
            expect_running(out, empty_ticket, 0);
            assert(fk_browser_pool_advance(mode_pool, empty_ticket, 2) == 1);
            out = {};
            assert(snapshot(mode_pool, empty_ticket, &out) == 1);
            expect_normal_terminal(out, empty_ticket, 0);
            assert(fk_browser_pool_destroy(mode_pool) == 1);
            assert(ProbeLivePthreadCountJs() == 0);
        }

        // Raw result classification: ambient stop bits never name a lane or
        // TID, while attributed wait/STOP/service exits name the completion.
        {
            ProbePoolHookState custom_state{};
            uint32_t custom_threads[4]{};
            void* custom_pool = make_raw_pool(lane_count, custom_state, custom_threads);
            assert(fk_browser_pool_set_stop_trace_v1(custom_pool, 1) == 1);
            BrowserSmpSlice custom_slices[4]{};
            auto run_custom = [&](uint32_t exit, uint32_t stop_bits, int32_t service, uint64_t deferred_interrupts,
                                  uint64_t deferred_faults, int32_t interrupt_vector, uint32_t expected_reason,
                                  uint32_t expected_lane, int32_t expected_tid, uint64_t expected_peer,
                                  uint32_t expected_bits) {
                custom_state.custom_result = 1;
                custom_state.custom_exit = exit;
                custom_state.custom_stop_requested = stop_bits;
                custom_state.custom_service = service;
                custom_state.custom_deferred_interrupts = deferred_interrupts;
                custom_state.custom_deferred_faults = deferred_faults;
                custom_state.custom_interrupt_vector = interrupt_vector;
                init_targets(custom_slices, lane_count);
                const uint64_t ticket = fk_browser_pool_begin(
                    custom_pool, 1u, lane_count, reinterpret_cast<size_t>(custom_slices), nullptr, take_generation());
                assert(ticket != 0);
                assert(fk_browser_pool_advance(custom_pool, ticket, 1) == 1);
                ProbeStopTraceV1 snap{};
                assert(snapshot(custom_pool, ticket, &snap) == 1);
                expect_cause_terminal(snap, ticket, 1, expected_reason, expected_lane, expected_tid, expected_peer, 0,
                                      expected_bits);
                assert(snap.observed_peer_mask == expected_peer);
            };
            run_custom(0, 1, 0, 0, 0, -1, ProbeStopTraceReasonService, ProbeStopTraceLaneNone, ProbeStopTraceTidNone, 1,
                       1);
            run_custom(0, 2, 0, 0, 0, -1, ProbeStopTraceReasonUrgent, ProbeStopTraceLaneNone, ProbeStopTraceTidNone, 1,
                       2);
            run_custom(3, 0, 0, 0, 0, -1, ProbeStopTraceReasonService, 0, 100, 0, 0);
            run_custom(4, 0, 0, 0, 0, -1, ProbeStopTraceReasonWait, 0, 100, 0, 0);
            run_custom(5, 0, 0, 0, 0, -1, ProbeStopTraceReasonUrgent, 0, 100, 0, 0);
            assert(fk_browser_pool_destroy(custom_pool) == 1);
            assert(ProbeLivePthreadCountJs() == 0);
        }

        // Failure attributes the failed lane/TID and terminal failure state.
        {
            ProbePoolHookState fail_state{};
            fail_state.fail_lane = 1;
            uint32_t fail_threads[4]{};
            void* fail_pool = make_raw_pool(lane_count, fail_state, fail_threads);
            assert(fk_browser_pool_set_stop_trace_v1(fail_pool, 1) == 1);
            BrowserSmpSlice fail_slices[4]{};
            init_targets(fail_slices, lane_count);
            const uint64_t fail_ticket = fk_browser_pool_begin(
                fail_pool, 1u << 1, lane_count, reinterpret_cast<size_t>(fail_slices), nullptr, take_generation());
            assert(fail_ticket != 0);
            assert(fk_browser_pool_advance(fail_pool, fail_ticket, 1) == 0);
            out = {};
            assert(snapshot(fail_pool, fail_ticket, &out) == 1);
            expect_cause_terminal(out, fail_ticket, 2, ProbeStopTraceReasonFailed, 1, 101, 0, 0, 0, 1, 1);
            assert(fk_browser_pool_destroy(fail_pool) == 1);
            assert(ProbeLivePthreadCountJs() == 0);
        }

        // Ordinary pure budget, including mode-3 renewal and bounded
        // continuations, never records a stop cause.
        {
            ProbeRenewGate gate;
            ProbePoolHookState renew_state{};
            renew_state.renew = &gate;
            uint32_t renew_threads[4]{};
            void* renew_pool = make_raw_pool(lane_count, renew_state, renew_threads);
            assert(fk_browser_pool_set_stop_trace_v1(renew_pool, 1) == 1);
            const uint32_t held_lane = lane_count - 1;
            const uint32_t fast_lane = 0;
            const uint32_t active_mask = (1u << lane_count) - 1u;
            gate.reset(lane_count, held_lane, fast_lane);
            gate.bind_threads(renew_threads);
            BrowserSmpSlice renew_slices[4]{};
            for (uint32_t i = 0; i < lane_count; ++i) {
                renew_slices[i].state = reinterpret_cast<EmuState*>(uintptr_t{0x8000} * (i + 1));
                renew_slices[i].kernel.tid = 100 + static_cast<int32_t>(i);
                // Keep the held lane single-shot so ordinary drain continuations
                // cannot produce a second execution while peers still renew.
                renew_slices[i].continuation_limit = i == held_lane ? 0u : 1u;
                renew_slices[i].round_max_us = 0;
            }
            const uint64_t renew_ticket =
                fk_browser_pool_begin(renew_pool, active_mask, lane_count, reinterpret_cast<size_t>(renew_slices),
                                      nullptr, take_generation());
            assert(renew_ticket != 0);
            for (uint32_t spin = 0; spin < 2'000'000u && gate.held_entered.load(std::memory_order_acquire) == 0; ++spin)
                std::this_thread::yield();
            assert(gate.held_entered.load(std::memory_order_acquire) == 1);
            uint32_t calls = 0;
            while (gate.execute[fast_lane].load(std::memory_order_acquire) < 3u) {
                assert(fk_browser_pool_advance(renew_pool, renew_ticket, 3) == 3);
                assert(++calls < 1000u);
                assert(gate.violation.load(std::memory_order_acquire) == 0);
                assert(gate.timed_out.load(std::memory_order_acquire) == 0);
            }
            assert(gate.execute[held_lane].load(std::memory_order_acquire) == 1);
            assert(gate.held_returned.load(std::memory_order_acquire) == 0);
            gate.release.store(1, std::memory_order_release);
            int rc = 2;
            uint32_t drain_calls = 0;
            while (rc == 2 || rc == 3) {
                rc = fk_browser_pool_advance(renew_pool, renew_ticket, 1);
                assert(++drain_calls < 1000u);
            }
            assert(rc == 1);
            assert(gate.violation.load(std::memory_order_acquire) == 0);
            assert(gate.timed_out.load(std::memory_order_acquire) == 0);
            out = {};
            assert(snapshot(renew_pool, renew_ticket, &out) == 1);
            expect_normal_terminal(out, renew_ticket, active_mask);
            assert(fk_browser_pool_destroy(renew_pool) == 1);
            assert(ProbeLivePthreadCountJs() == 0);
        }
    }
}

void TestBrowserStopTrace() {
    TestBrowserStopTraceRaw();
    std::printf("[b29] browser stop trace ok lanes=2,4\n");
}
#endif

void Measure(bool memory) {
    alignas(4096) std::array<uint64_t, 512> data{};
    alignas(4096) std::array<uint32_t, 1024> code{0x91000400, 0x17ffffff}; // add; b
    if (memory)
        code = {0xf9400060, 0x91000400, 0xf9000060, 0x17fffffd}; // ldr; add; str; b
    auto* stop = AArch64_CreateRoundStop();
    char error[256]{};
    constexpr char options[] = "JitMode=region\0JitHotThreshold=2\0"
#ifndef __EMSCRIPTEN__
                               "JitWorkers=0\0"
#endif
        ;
    auto* run = X86_CreateRun(options, sizeof(options) - 1, error, sizeof(error));
    if (!run)
        std::fprintf(stderr, "%s\n", error);
    assert(run && stop);
    EmuState* engines[Lanes]{};
    for (auto& engine : engines) {
        engine = X86_CreateForRun(run);
        assert(engine);
        AArch64_Reset(engine);
    }
    assert(AArch64_MemMapHostPage(engines[0], Code, code.data(), 5));
    assert(AArch64_MemMapHostPage(engines[0], Data, data.data(), 3 | 64));
    auto* mmu = X86_EngineGetMmu(engines[0]);
    for (int i = 1; i < Lanes; ++i)
        assert(X86_EngineAttachMmu(engines[i], mmu));
    X86_MmuRelease(mmu);

#ifdef __EMSCRIPTEN__
    BrowserSmpSlice slices[Lanes]{};
    unsigned installs[Lanes]{};
    auto* pool = ProbeCreateBrowserPool(Lanes);
    assert(pool);
    for (int i = 0; i < Lanes; ++i)
        slices[i].state = engines[i];
    // Warm just one lane before its peers see this PC. The other tables
    // must instantiate the already compiled module on their own Workers.
    for (int i = 0; i < Lanes; ++i) {
        AArch64_RegWrite(engines[i], 3, Data + 128 * i);
        AArch64_RegWrite(engines[i], 32, Code);
    }
    AArch64_BeginBudgetRound(stop, 0);
    assert(ProbeRunBrowserRoundSync(pool, slices, 1, Budget, 0, stop, nullptr));
    assert(slices[0].jit_installs && !slices[0].jit_peer_reuses);
    installs[0] += slices[0].jit_installs;
    AArch64_BeginBudgetRound(stop, 0);
    assert(ProbeRunBrowserRoundSync(pool, slices, Lanes, Budget, 0, stop, nullptr));
    for (int i = 1; i < Lanes; ++i) {
        std::printf("lane %d peer modules %u\n", i, slices[i].jit_peer_reuses);
        assert(slices[i].jit_peer_reuses && !slices[i].jit_evictions);
        installs[i] += slices[i].jit_installs;
    }
    auto parallel = [&](int count) {
        assert(ProbeRunBrowserRoundSync(pool, slices, count, Budget, 0, stop, nullptr));
        for (int i = 0; i < count; ++i) {
            assert(!slices[i].service);
            installs[i] += slices[i].jit_installs;
        }
    };
#else
    struct Sync {
        std::binary_semaphore start{0}, done{0};
    } gates[Lanes];
    std::thread threads[Lanes];
    bool finish = false;
    auto execute = [&](int i) { assert(AArch64_RunCooperativeSlice(engines[i], Budget, 0, i, Lanes, 0, stop)); };
    for (int i = 1; i < Lanes; ++i)
        threads[i] = std::thread([&, i] {
            for (;;) {
                gates[i].start.acquire();
                if (finish)
                    return;
                execute(i);
                gates[i].done.release();
            }
        });
    auto parallel = [&](int count) {
        AArch64_PrepareParallelCodeCache(engines[0], Lanes, 0);
        for (int i = 1; i < count; ++i)
            gates[i].start.release();
        execute(0);
        for (int i = 1; i < count; ++i)
            gates[i].done.acquire();
    };
#endif
    const auto measure = [&](int count) {
        for (int i = 0; i < Lanes; ++i) {
            data[16 * i] = 0;
            AArch64_RegWrite(engines[i], 0, 0);
            AArch64_RegWrite(engines[i], 3, Data + 128 * i);
            AArch64_RegWrite(engines[i], 32, Code);
        }
        const auto begin = Clock::now();
        for (int r = 0; r < Rounds * Lanes / count; ++r) {
            AArch64_BeginBudgetRound(stop, 0);
            if (count == 1)
                assert(AArch64_RunInterruptibleSoloSlice(engines[0], Budget, stop));
            else
                parallel(count);
        }
        const auto ms = std::chrono::duration<double, std::milli>(Clock::now() - begin).count();
        const uint64_t expected = Budget * Rounds * Lanes / count / (memory ? 4 : 2);
        for (int i = 0; i < count; ++i) {
            assert(AArch64_RegRead(engines[i], 32) == Code);
            assert(AArch64_RegRead(engines[i], 0) == expected);
            assert(data[16 * i] == (memory ? expected : 0));
        }
        return ms;
    };
    for (int trial = 0; trial <= Trials; ++trial) {
        double ms[3];
        for (int i = 0; i < 3; ++i) {
            int slot = (trial + i) % 3;
            ms[slot] = measure(1 << slot);
        }
        if (trial)
            std::printf("sample %s %.3f %.3f %.3f\n", memory ? "memory" : "register", ms[0], ms[1], ms[2]);
    }
#ifdef __EMSCRIPTEN__
    for (int i = 0; i < Lanes; ++i) {
        std::printf("lane %d installs %u\n", i, installs[i]);
        assert(installs[i] != 0);
    }
    // Reuse PC and backing with different instructions. Warm on a pthread
    // this time, then transfer directly to a peer while the owner is blocked.
    AArch64_MemUnmap(engines[0], Code, 4096);
    code = {0x91000800, 0x17ffffff}; // add x0, x0, #2; b
    assert(AArch64_MemMapHostPage(engines[0], Code, code.data(), 5));
    for (int i : {1, 2, 0}) {
        BrowserSmpSlice one[Lanes]{};
        one[i].state = engines[i];
        AArch64_RegWrite(engines[i], 0, 0);
        AArch64_RegWrite(engines[i], 32, Code);
        AArch64_BeginBudgetRound(stop, 0);
        assert(ProbeRunBrowserRoundSync(pool, one, Lanes, Budget, 0, stop, nullptr));
        assert(AArch64_RegRead(engines[i], 0) == Budget);
        assert(one[i].jit_installs == 1 && one[i].jit_peer_reuses == unsigned(i != 1));
    }
    std::printf("[b25b] browser lane-zero module reuse ok\n");
    // Shoot down a JIT block, reuse the very same backing and exercise
    // contended LSE on all lanes. Old entries must be unreachable.
    AArch64_MemUnmap(engines[0], Code, 4096);
    code = {0xf8e1006a, 0x17ffffff}; // ldaddal x1, x10, [x3]; b
    assert(AArch64_MemMapHostPage(engines[0], Code, code.data(), 5));
    data[0] = 0;
    for (auto* engine : engines) {
        AArch64_RegWrite(engine, 1, 1);
        AArch64_RegWrite(engine, 3, Data);
        AArch64_RegWrite(engine, 32, Code);
    }
    AArch64_BeginBudgetRound(stop, 0);
    parallel(Lanes);
    assert(data[0] == Lanes * Budget / 2);
    AArch64_DestroyBrowserPool(pool);
#else
    finish = true;
    for (int i = 1; i < Lanes; ++i) {
        gates[i].start.release();
        threads[i].join();
    }
#endif
    for (auto* engine : engines)
        X86_Destroy(engine);
    AArch64_DestroyRoundStop(stop);
    X86_DestroyRun(run);
}
} // namespace

#ifdef __EMSCRIPTEN__
int RunArmMemoryTests(int argc, char** argv);
extern "C" int fiber_smp_probe_run();
extern "C" int SmpProbe() {
    FkTlbBootstrap();
    std::printf("[b32] tlb installed before engines\n");
    TestBrowserRenewalPending();
    assert(RunArmMemoryTests(0, nullptr) == 0);
    TestWorkerSyscalls();
    TestWorkerWrites();
    TestWorkerFutex();
    TestWorkerExits();
    TestPairAliases();
#else
int main() {
    FkTlbBootstrap();
#endif
    Measure(false);
    Measure(true);
#ifdef __EMSCRIPTEN__
    // Do not pre-fill the reused pthread's table before timing the kernels.
    TestWorkerClock("JitMode=region\0JitHotThreshold=2\0", 1024);
    // Grow a reused worker's table and exercise non-power-of-two wraparound.
    TestWorkerClock("JitMode=region\0JitHotThreshold=2\0WasmJitBatch=1\0WasmJitBatchSlots=1031\0", 1031);
    TestWorkerLoop();
#ifdef TEST_ANDROID_BOOT_CACHE
    TestLinkedWorkerBlocks();
#endif
    TestBrowserPoolRustAbi();
    TestBrowserPoolRawRejectionAndReentrant();
    TestBrowserPoolProductionLifecycle();
    TestBrowserLeases();
    TestBrowserGuestWaitParkOwnedReadySwitch();
    TestBrowserWorkerOwnedReadySwitch();
    TestBrowserGuestOwnedReadySwitch();
    TestBrowserIndependentLaneJobs();
    TestBrowserPendingDispatch();
    TestBrowserActiveDestroy();
    TestBrowserMode3Renewal();
    TestBrowserStopTrace();
    FkTlbApiV1Test();
    std::printf("[b32] tlb api v1 ok\n");
    const int rust_probe = fiber_smp_probe_run();
    std::printf("Rust thread probe returned %d\n", rust_probe);
    assert(rust_probe == 0);
#endif
    return 0;
}
