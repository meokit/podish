#include "browser_smp.h"

#if FIBERCPU_BROWSER_SMP
#include <emscripten/atomic.h>
#include <emscripten/emscripten.h>
#include <pthread.h>
#include <cstddef>
#include <memory>
#include <new>
#include "aarch64/block.h"
#include "aarch64/browser_decode_cache.h"
#include "bindings.h"
#include "guest_round_stop.h"
#include "jit/arm_direct_jit.h"
#include "state.h"

namespace fiberish {
#if FIBERCPU_BROWSER_BOOT_PROFILE
namespace {
struct CacheRecord {
    uint64_t pc, digest;
    uint32_t mmu, generation, value, tag;
};
static_assert(sizeof(CacheRecord) == 32);
thread_local CacheRecord records[512];
thread_local unsigned record_count;
}  // namespace

void FlushCacheTrace() {
    if (!record_count) return;
    EM_ASM(
        { console.debug("[cache-trace] " + btoa(String.fromCharCode.apply(null, HEAPU8.subarray($0, $0 + $1)))); },
        records, record_count * sizeof(CacheRecord));
    record_count = 0;
}

void TraceCache(CacheEvent kind, unsigned mmu, uint64_t generation, uint64_t pc, uint64_t digest, unsigned value,
                int lane) {
    if (browser_lane) lane = browser_lane->index;
    records[record_count++] = {pc, digest, mmu, uint32_t(generation), value, uint32_t(kind) * 256 + unsigned(lane + 1)};
    if (record_count == std::size(records)) FlushCacheTrace();
}

uint64_t TraceBlockDigest(const aarch64::detail::BasicBlock& block) {
    uint64_t hash = 14695981039346656037ull;
    for (unsigned i = 0; i < block.inst_count(); ++i) hash = (hash ^ block.Word(i)) * 1099511628211ull;
    return hash;
}
#endif

void BrowserDefer(int service) {
    browser_lane->slice->service = service;
    GuestSmp_RequestServiceStop(browser_lane->stop);
}

// Rust checks the owner's writable-page grant before calling. Only borrow
// the disjoint state field here, as Rust still holds &mut BrowserKernel.
// The MMU validates all permissions before storing and ArmSharedStore takes
// the same pair locks as guest accesses to promoted Wasm backing pages.
extern "C" int32_t fk_browser_write(uint64_t address, const uint8_t* data, size_t size) {
    if (!browser_lane || !browser_lane->slice) return 0;
    return AArch64_TryWriteGuestMemoryNoFault(browser_lane->slice->state, address, data, size);
}

extern "C" int32_t fk_browser_word(uint64_t address, uint32_t* word) {
    if (!browser_lane || !browser_lane->slice || (address & 3)) return 0;
    auto& mmu = browser_lane->slice->state->mmu;
    if (!word) return mmu.copy_arm_guest_no_fault<false>(address, 1, nullptr);
    // An aligned guest address alone does not guarantee an atomic host
    // load. Do not let a misaligned host backing split the comparison.
    if (!mem::ArmAddressRangeValid(address, sizeof(*word))) return 0;
    const auto* mapping = mmu.find_arm_page(address);
    if (!mapping || (reinterpret_cast<uintptr_t>(mapping->page) & 3)) return 0;
    return mmu.copy_arm_guest_no_fault<false>(address, sizeof(*word), word);
}

bool BrowserLane::Expired() const { return max_us && emscripten_get_now() >= deadline; }

bool BrowserLane::Execute(BrowserSmpSlice* target, uint64_t task, uint64_t dispatch_generation, uint32_t pinned_cpu,
                          BrowserStepResult* out) {
    if (!out) return false;
    *out = {};
    if (!target || !target->state || !stop) {
        out->exit = FIBER_CPU_SLICE_EXIT_FAILURE;
        return false;
    }
    BrowserSmpSlice* previous = slice;
    slice = target;
    browser_lane = this;
    const auto start = emscripten_get_now();
    deadline = start + max_us * 0.001;
    // Browser cooperative slices use strict CPU v1 flags: shared-memory
    // cooperative mode with no Native services, mixed-owner, stepping or
    // local-futex-resume capabilities.
    constexpr uint32_t kBrowserSliceFlags = 0;
    const uintptr_t address_space = target->state->mmu.page_directory_identity();
    FiberCpuSliceRequestV1 request{};
    request.size = static_cast<uint32_t>(sizeof(FiberCpuSliceRequestV1));
    request.version = FIBER_CPU_SLICE_ABI_VERSION;
    request.kind = FIBER_CPU_SLICE_AARCH64_COOPERATIVE;
    request.flags = kBrowserSliceFlags;
    request.cpu = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(target->state));
    request.stop = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(stop));
    request.task = task;
    request.dispatch_generation = dispatch_generation;
    request.address_space_generation = static_cast<uint64_t>(address_space);
    request.budget = budget;
    request.lane = static_cast<uint32_t>(index);
    request.lane_count = static_cast<uint32_t>(lanes);
    request.cache_lane = static_cast<uint32_t>(index);
    request.pinned_cpu = pinned_cpu;
    FiberCpuSliceResultV1 result{};
    const bool request_valid = task != 0 && dispatch_generation != 0 && address_space != 0;
    const int ok = request_valid ? FiberCpu_RunSliceV1(&request, &result) : 0;
    constexpr uint32_t kMaxElapsed = ~uint32_t{0};
    const double elapsed_now = (emscripten_get_now() - start) * 1000.0;
    const uint32_t elapsed =
        !(elapsed_now > 0.0)
            ? 0u
            : (elapsed_now >= static_cast<double>(kMaxElapsed) ? kMaxElapsed : static_cast<uint32_t>(elapsed_now));
    target->elapsed_us = elapsed > kMaxElapsed - target->elapsed_us ? kMaxElapsed : target->elapsed_us + elapsed;
    const bool accepted = ok == 1 && result.size == sizeof(FiberCpuSliceResultV1) &&
                          result.version == FIBER_CPU_SLICE_ABI_VERSION && result.exit <= FIBER_CPU_SLICE_EXIT_STOP &&
                          result.task == request.task && result.dispatch_generation == request.dispatch_generation &&
                          result.address_space_generation == request.address_space_generation &&
                          result.lane == request.lane && result.pinned_cpu == request.pinned_cpu;
    out->accepted = accepted ? 1u : 0u;
    out->exit = accepted ? result.exit : static_cast<uint32_t>(FIBER_CPU_SLICE_EXIT_FAILURE);
    out->consumed_work = result.consumed_work;
    out->stop_requested = result.stop_requested;
    out->deferred_interrupts = result.deferred_interrupts;
    out->deferred_faults = result.deferred_faults;
    out->interrupt_vector = result.interrupt_vector;
    out->promoted = promote ? 1u : 0u;
    out->tid = target->kernel.tid;
    out->pinned_cpu = pinned_cpu;
    out->reserved = 0;
    if (!accepted) BrowserDefer(-1);
    out->service = target->service;
    browser_lane = nullptr;
    slice = previous;
    return accepted;
}

void BrowserLane::Retire() {
#if FIBERCPU_BROWSER_BOOT_PROFILE
    EM_ASM(
        {
            console.log("[browser-smp] lane=" + $0 + " read_faults=" + $1 + " write_faults=" + $2 + " exec_faults=" +
                        $3 + " wide_atomics=" + $4 + " unaligned_backings=" + $5 + " emit_ms=" + $6.toFixed(1) +
                        " install_ms=" + $7.toFixed(1) + " fused_reads=" + $8 + " fused_writes=" + $9);
        },
        index, read_faults, write_faults, exec_faults, wide_atomics, unaligned_backings, emit_ms, install_ms,
        fused_pairs[0], fused_pairs[1]);
#endif
#if FIBERCPU_AARCH64_WASM_JIT
    for (auto*& block : slots) {
        if (block) ArmWasmJitOnBlockInvalidate(*block);
    }
#endif
}
}  // namespace fiberish

namespace {
constexpr int MaxLanes = 4;

// Only standalone SMP modules travel over this per-pool channel. Instances,
// tables and the decoded block cache stay private to each execution lane.
// The pending counts also bound messages when a lane is idle or its worker
// has not yet pumped its JS event loop.
// clang-format off
EM_JS(void, ReportTemplates, (int index, unsigned lookups, unsigned local, unsigned peer), {
    console.log('[browser-smp] lane=' + index + ' template_lookups=' + lookups +
                ' template_local=' + local + ' template_peer=' + peer);
});

#if FIBERCPU_AARCH64_LINKED_BLOCK_CACHE
EM_JS(int, WorkerBlockCacheEnabled, (), {
    return !globalThis.location?.href || new URL(globalThis.location.href).searchParams.get('workerBlockCache') !== '0';
});

EM_JS(void, ReportLinkedCache, (int index, unsigned lookups, unsigned installs), {
    if (globalThis.location?.href && new URL(globalThis.location.href).searchParams.get('smpProfile') === '1')
        console.log('[browser-smp] lane=' + index + ' linked_lookups=' + lookups + ' linked_installs=' + installs);
});
#endif

EM_JS(int, DecodeCacheEnabled, (), {
    return globalThis.location?.href && new URL(globalThis.location.href).searchParams.get('decodeCache') === '1';
});


EM_JS(int, LocalModuleCacheEnabled, (), {
    return !globalThis.location?.href || new URL(globalThis.location.href).searchParams.get('moduleCache') !== '0';
});

EM_JS(void, OpenModuleChannel, (unsigned* pending, int index, int count, int localEnabled), {
    var modules = new Map();
    // Key is the complete emitted byte sequence. Both bounds exclude Wasm
    // engine memory, which is opaque, but bound our retained keys and modules.
    var maxEntries = localEnabled ? 4096 : 256;
    var maxBytes = localEnabled ? 16 * 1024 * 1024 : 256 * 16384;
    var keyBytes = 0;
    var bus = { modules, ports: [], localEnabled, get(key) {
        var entry = modules.get(key);
        if (entry && localEnabled) {
            modules.delete(key);
            modules.set(key, entry);
        }
        return entry;
    }, remember(key, mod, origin) {
        if (!key || key.length > maxBytes) return;
        var old = modules.get(key);
        // Retain locally constructed modules when the peer sends a duplicate.
        if (old && old.origin === 3 && origin === 2) return;
        if (old && !localEnabled) {
            modules.set(key, {mod, origin});
            return;
        }
        if (old) {
            modules.delete(key);
            keyBytes -= key.length;
        }
        while (modules.size >= maxEntries || keyBytes + key.length > maxBytes) {
            var oldest = modules.keys().next().value;
            modules.delete(oldest);
            keyBytes -= oldest.length;
        }
        modules.set(key, {mod, origin});
        keyBytes += key.length;
    }, publish(key, mod) {
        for (var [i, port] of bus.ports.entries()) {
            var pos = (pending >>> 2) + i;
            if (!port || Atomics.load(HEAPU32, pos) >= 64) continue;
            Atomics.add(HEAPU32, pos, 1);
            try { port.postMessage({key, mod}); } catch (_) { Atomics.sub(HEAPU32, pos, 1); }
        }
    }, close() {
        if (typeof removeEventListener !== 'undefined') removeEventListener('message', connect, true);
        for (var port of bus.ports) if (port) {
            port.onmessage = port.onmessageerror = null;
            port.close();
        }
        modules.clear();
        keyBytes = 0;
    }};
    function received() {
        Atomics.sub(HEAPU32, (pending >>> 2) + index, 1);
        if (bus.resume && !--bus.remaining) bus.resume();
    }
    function receive(e) {
        if (e.data && e.data.mod instanceof WebAssembly.Module) {
            var key = e.data.key;
            bus.remember(key, e.data.mod, 2);
        }
        received();
    }
    bus.attach = function(ports) {
        for (var i = 0, j = 0; i < count; ++i) {
            if (i == index) continue;
            var port = bus.ports[i] = ports[j++];
            port.onmessage = port.onmessageerror = receive;
        }
    };
    function connect(e) {
        if (e.data?.fiberJitPool != pending) return;
        e.stopImmediatePropagation();
        if (typeof removeEventListener !== 'undefined') removeEventListener('message', connect, true);
        bus.attach(e.ports);
        received();
    }
    if (typeof addEventListener !== 'undefined') addEventListener('message', connect, true);
    if (!globalThis.__fiberJitBuses) globalThis.__fiberJitBuses = new Map();
    globalThis.__fiberJitBuses.set(pending, bus);
});

// Only bootstrap uses the Emscripten pthread registry. All vCPUs are
// pthreads, so every lane receives its channel bootstrap while the host
// thread waits outside Wasm. Each pair then exchanges structured clones
// directly, even while the host is blocked in a round.
EM_JS(void, ConnectModuleChannels, (unsigned* pending, pthread_t* threads, int count), {
    if (typeof MessageChannel == 'undefined' || typeof PThread == 'undefined' || !PThread.pthreads) return;
    var ports = Array.from({length:count}, () => []);
    var workers = [];
    for (var i = 0; i < count; ++i) {
        workers[i] = PThread.pthreads[HEAPU32[(threads >>> 2) + i]];
        if (!workers[i]) return;
    }
    for (var i = 0; i < count; ++i) {
        for (var j = i + 1; j < count; ++j) {
            var pair = new MessageChannel();
            ports[i].push(pair.port1);
            ports[j].push(pair.port2);
        }
    }
    for (var i = 0; i < count; ++i) {
        Atomics.add(HEAPU32, (pending >>> 2) + i, 1);
        workers[i].postMessage({fiberJitPool:pending}, ports[i]);
    }
});

// Keep the pthread alive while receiving the current batch. A missing
// message or unavailable channel can never indefinitely block a guest.
EM_JS_DEPS(fiber_module_deps, "$runtimeKeepalivePush,$runtimeKeepalivePop,$callUserCallback");
using ResumeCallback = void (*)(void*);
EM_JS(int, PumpModules, (unsigned* pending, unsigned count, ResumeCallback cb, void* worker), {
    var buses = globalThis.__fiberJitBuses;
    var bus = buses && buses.get(pending);
    if (!bus) return 0;
    var table = typeof wasmTable !== 'undefined' ? wasmTable : __indirect_function_table;
    var resume = table.get(cb);
    runtimeKeepalivePush();
    bus.remaining = count;
    var fired = false;
    bus.resume = function() {
        if (fired) return;
        fired = true;
        clearTimeout(timer);
        bus.resume = null;
        runtimeKeepalivePop();
        callUserCallback(() => resume(worker));
    };
    var timer = setTimeout(bus.resume, 4);
    return 1;
});

EM_JS(void, CloseModuleChannel, (unsigned* pending), {
    var buses = globalThis.__fiberJitBuses;
    if (buses && buses.has(pending)) {
        buses.get(pending).close();
        buses.delete(pending);
    }
});
// clang-format on

}  // namespace

struct BrowserPoolHandle;

struct BrowserPoolHooks {
    void* context;
    int (*bind)(void* context, uint32_t lane);
    int (*pump)(void* context, uint32_t lane, uint32_t resume_id);
    void (*close)(void* context, uint32_t lane);
    void (*retire)(void* context, uint32_t lane);
    int (*pending)(void* context, uint32_t lane);
    int (*execute_v2)(void* context, uint32_t lane, size_t payload, BrowserStepResult* out);
    int (*stop_requested)(void* context, uint32_t lane);
};
static_assert(sizeof(BrowserPoolHooks) == 8 * sizeof(void*));

extern "C" BrowserPoolHandle* fk_browser_pool_create(uint32_t lanes, const BrowserPoolHooks* hooks, uint32_t* threads,
                                                     int32_t* status);
extern "C" int32_t fk_browser_pool_destroy(BrowserPoolHandle* handle);
extern "C" uint64_t fk_browser_pool_begin(BrowserPoolHandle* handle, uint32_t active_mask, uint32_t count,
                                          size_t payload, BrowserLeasePlan* plan, uint64_t dispatch_generation);
// mode: 0 try one completion, 1 wait one completion, 2 drain all started jobs,
// 3 WaitRenewOne (wait one completion and permit one same-primary renewal in an
// eligible full hosted pure-budget round). Modes 4+ are rejected. Returns -1
// invalid/stale/busy, 0 failure drained, 1 success drained, 2 pending no
// progress, 3 pending after one completion (possibly resubmitted).
extern "C" int fk_browser_pool_advance(BrowserPoolHandle* handle, uint64_t ticket, uint32_t mode);
extern "C" void fk_browser_pool_resume(uint32_t resume_id);
extern "C" int fk_browser_pool_failed_lane(BrowserPoolHandle* handle);
extern "C" uint32_t fk_browser_pool_lanes(BrowserPoolHandle* handle);
extern "C" int fk_browser_pool_set_stop_trace_v1(BrowserPoolHandle* handle, uint32_t enabled);
extern "C" int fk_browser_pool_stop_trace_v1(BrowserPoolHandle* handle, uint64_t ticket, void* out, uint32_t size);

// Pool-owned active submission. The owner writes the input references while
// Preparing and publishes Beginning before the Rust begin call. Hooks are
// synchronous inside tracked jobs: Rust publishes terminal completion only
// after hooks return, owner clearing follows terminal/drain, and destroy joins
// workers before deleting this pool. Hooks therefore only need an acquire
// state check before reading the active input references.
struct BrowserActiveSubmission {
    enum State : uint32_t {
        Idle = 0,
        Preparing = 1,
        Beginning = 2,
        Active = 3,
        Advancing = 4,
        Draining = 5,
        Finalizing = 6,
    };

    std::atomic<uint32_t> state{Idle};
    std::atomic<uint64_t> ticket{0};
    BrowserSmpSlice* slices = nullptr;
    BrowserLeasePlan* plan = nullptr;
    uint32_t count = 0;
};

struct BrowserSmpPool {
    fiberish::BrowserPairPages pages;
    std::unique_ptr<fiberish::aarch64::detail::BrowserDecodeCache> templates;
    fiberish::BrowserLane lanes[MaxLanes];
    unsigned pending[MaxLanes]{};
    int lane_count = 0;
    BrowserPoolHandle* rust = nullptr;
    BrowserActiveSubmission active;
    uintptr_t owner_thread = 0;
    bool orphaned = false;
    std::atomic<uint64_t> dispatch_generation{0};
};

namespace {
bool BrowserOwnerThread(const BrowserSmpPool* pool) {
    return reinterpret_cast<uintptr_t>(pthread_self()) == pool->owner_thread;
}

bool BrowserHookStateAllowed(uint32_t state) {
    return state == BrowserActiveSubmission::Beginning || state == BrowserActiveSubmission::Active ||
           state == BrowserActiveSubmission::Advancing || state == BrowserActiveSubmission::Draining;
}

void BrowserPumpResume(void* opaque) {
    fk_browser_pool_resume(static_cast<uint32_t>(reinterpret_cast<uintptr_t>(opaque)));
}

int BrowserHookBind(void* context, uint32_t lane) {
    auto* pool = static_cast<BrowserSmpPool*>(context);
    if (!pool || lane >= static_cast<uint32_t>(pool->lane_count)) return 0;
    const auto& browser_lane = pool->lanes[lane];
    OpenModuleChannel(pool->pending, browser_lane.index, browser_lane.lanes, browser_lane.local_module_cache);
    return 1;
}

int BrowserHookPending(void* context, uint32_t lane) {
    auto* pool = static_cast<BrowserSmpPool*>(context);
    if (!pool || lane >= static_cast<uint32_t>(pool->lane_count)) return 0;
    const auto& browser_lane = pool->lanes[lane];
    return __atomic_load_n(&pool->pending[browser_lane.index], __ATOMIC_ACQUIRE) != 0;
}

int BrowserHookPump(void* context, uint32_t lane, uint32_t resume_id) {
    auto* pool = static_cast<BrowserSmpPool*>(context);
    if (!pool || lane >= static_cast<uint32_t>(pool->lane_count)) return -1;
    const auto& browser_lane = pool->lanes[lane];
    const auto count = __atomic_load_n(&pool->pending[browser_lane.index], __ATOMIC_ACQUIRE);
    if (!count) return 0;
    if (!PumpModules(pool->pending, count, BrowserPumpResume,
                     reinterpret_cast<void*>(static_cast<uintptr_t>(resume_id))))
        return 0;
    return 1;
}

namespace {
constexpr uint32_t kBrowserJobKindMask = 3u;
constexpr uint32_t kBrowserJobPrimary = 0u;
constexpr uint32_t kBrowserJobLease = 1u;

uint32_t DecodeJobIndex(size_t payload) { return static_cast<uint32_t>((payload >> 2) & 0xfu); }
uint32_t DecodeJobPinnedCpu(size_t payload) { return static_cast<uint32_t>((payload >> 6) & 0x3fu); }
uint64_t NextDispatchGeneration(BrowserSmpPool* pool) {
    uint64_t current = pool->dispatch_generation.load(std::memory_order_relaxed);
    for (;;) {
        uint64_t next = current + 1;
        if (next == 0) next = 1;
        if (pool->dispatch_generation.compare_exchange_weak(current, next, std::memory_order_acq_rel,
                                                            std::memory_order_acquire))
            return next;
    }
}
}  // namespace

int BrowserHookExecuteV2(void* context, uint32_t lane, size_t payload, BrowserStepResult* out) {
    if (out) *out = {};
    auto* pool = static_cast<BrowserSmpPool*>(context);
    if (!pool || lane >= static_cast<uint32_t>(pool->lane_count) || !out) return 0;
    if (!BrowserHookStateAllowed(pool->active.state.load(std::memory_order_acquire))) return 0;
    const uint32_t count = pool->active.count;
    BrowserSmpSlice* slices = pool->active.slices;
    BrowserLeasePlan* plan = pool->active.plan;
    if (count == 0 || count > static_cast<uint32_t>(pool->lane_count) || lane >= count) return 0;
    auto& browser_lane = pool->lanes[lane];
    const uint32_t kind = static_cast<uint32_t>(payload) & kBrowserJobKindMask;
    const uint32_t index = DecodeJobIndex(payload);
    const uint32_t encoded_pinned = DecodeJobPinnedCpu(payload);
    BrowserSmpSlice* target = nullptr;
    uint32_t pinned_cpu = 0;
    if (kind == kBrowserJobPrimary) {
        if (!slices || index != lane || index >= count) return 0;
        target = &slices[index];
        if (!target->state) return 0;
        const uint32_t computed = target->kernel.enabled != 0 ? target->kernel.cpu : lane;
        if (computed >= 64 || encoded_pinned != computed) return 0;
        if (target->kernel.enabled != 0 && target->kernel.allowed_cpus != 0 &&
            (target->kernel.allowed_cpus & (uint64_t{1} << computed)) == 0)
            return 0;
        pinned_cpu = computed;
    } else if (kind == kBrowserJobLease) {
        // Only this slot's candidate/kernel may be read on a worker. The owner
        // validated distinct states and tids across primaries and candidates
        // before dispatch, and the Rust coordinator checks cached identities.
        if (!plan || !plan->candidates || index >= plan->candidate_count) return 0;
        target = &plan->candidates[index];
        if (!target->state || target->kernel.tid <= 0 || target->kernel.enabled != 0 || target->service != 0) return 0;
        if (target->executed_lane != 0 && target->executed_lane != lane + 1) return 0;
        if (encoded_pinned >= 64 ||
            (target->kernel.allowed_cpus != 0 && (target->kernel.allowed_cpus & (uint64_t{1} << encoded_pinned)) == 0))
            return 0;
        pinned_cpu = encoded_pinned;
        target->kernel.cpu = pinned_cpu;
    } else {
        return 0;
    }
    const uint64_t task = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(target->state));
    const uint64_t generation = NextDispatchGeneration(pool);
    return browser_lane.Execute(target, task, generation, pinned_cpu, out) ? 1 : 0;
}

int BrowserHookStopRequested(void* context, uint32_t lane) {
    auto* pool = static_cast<BrowserSmpPool*>(context);
    if (!pool || lane >= static_cast<uint32_t>(pool->lane_count)) return 0;
    if (!BrowserHookStateAllowed(pool->active.state.load(std::memory_order_acquire))) return 0;
    auto* stop = pool->lanes[lane].stop;
    return stop ? static_cast<int>(stop->requested.load(std::memory_order_relaxed)) : 0;
}

void BrowserHookClose(void* context, uint32_t lane) {
    auto* pool = static_cast<BrowserSmpPool*>(context);
    if (!pool || lane >= static_cast<uint32_t>(pool->lane_count)) return;
#if FIBERCPU_BROWSER_BOOT_PROFILE
    fiberish::FlushCacheTrace();
#endif
    CloseModuleChannel(pool->pending);
}

void BrowserHookRetire(void* context, uint32_t lane) {
    auto* pool = static_cast<BrowserSmpPool*>(context);
    if (!pool || lane >= static_cast<uint32_t>(pool->lane_count)) return;
    pool->lanes[lane].Retire();
}
}  // namespace

namespace {
constexpr uint32_t kBrowserAbiVersion = 2;

BrowserSmpPool* CreateBrowserPool(int lanes) {
    if (lanes < 2 || lanes > MaxLanes || fiberish::browser_lane) return nullptr;
    static_assert(sizeof(pthread_t) == sizeof(uint32_t), "wasm32 pthread_t must fit u32");
    auto* pool = new (std::nothrow) BrowserSmpPool;
    if (!pool) return nullptr;
    pool->lane_count = lanes;
    pool->owner_thread = reinterpret_cast<uintptr_t>(pthread_self());
    const bool local_cache = LocalModuleCacheEnabled() != 0;
    if (DecodeCacheEnabled()) pool->templates.reset(new (std::nothrow) fiberish::aarch64::detail::BrowserDecodeCache);
    for (int i = 0; i < lanes; ++i) {
        auto& lane = pool->lanes[i];
        lane.pages = &pool->pages;
        lane.templates = pool->templates.get();
        lane.index = i;
        lane.lanes = lanes;
        lane.pending = pool->pending;
        lane.local_module_cache = local_cache;
#if FIBERCPU_AARCH64_LINKED_BLOCK_CACHE
        lane.linked_cache = WorkerBlockCacheEnabled();
#endif
    }
    BrowserPoolHooks hooks{pool,
                           BrowserHookBind,
                           BrowserHookPump,
                           BrowserHookClose,
                           BrowserHookRetire,
                           BrowserHookPending,
                           BrowserHookExecuteV2,
                           BrowserHookStopRequested};
    pthread_t threads[MaxLanes]{};
    int32_t status = 0;
    pool->rust =
        fk_browser_pool_create(static_cast<uint32_t>(lanes), &hooks, reinterpret_cast<uint32_t*>(threads), &status);
    if (!pool->rust) {
        if (status != 2) {
            delete pool;
        } else {
            EM_ASM({ console.error('[browser-smp] pool startup left an unjoined lane; context retained'); });
        }
        return nullptr;
    }
    ConnectModuleChannels(pool->pending, threads, lanes);
    return pool;
}
}  // namespace

BrowserSmpPool* AArch64_CreateBrowserPoolChecked(int lanes, uint32_t version, uint32_t slice_bytes,
                                                 uint32_t kernel_bytes) {
    if (version != kBrowserAbiVersion || slice_bytes != sizeof(BrowserSmpSlice) ||
        kernel_bytes != sizeof(BrowserKernel))
        return nullptr;
    return CreateBrowserPool(lanes);
}

static void ResetBrowserLanePointers(BrowserSmpPool* pool) {
    for (int i = 0; i < MaxLanes; ++i) {
        auto& lane = pool->lanes[i];
        lane.slice = nullptr;
        lane.stop = nullptr;
        lane.budget = 0;
        lane.max_us = 0;
        lane.deadline = 0;
        lane.promote = nullptr;
    }
}

static void FinalizeBrowserSubmission(BrowserSmpPool* pool, bool success) {
    auto& active = pool->active;
    const uint32_t count = active.count;
    if (success) {
        for (uint32_t i = 0; i < count && i < static_cast<uint32_t>(MaxLanes); ++i) {
            auto& host = pool->lanes[i].promote;
            if (!host) continue;
            static std::atomic<uint64_t> generation{0};
            pool->pages.marked[reinterpret_cast<uintptr_t>(host) >> fiberish::BrowserPairPages::Shift] = 1;
            pool->pages.generation = generation.fetch_add(1, std::memory_order_relaxed) + 1;
        }
    }
    ResetBrowserLanePointers(pool);
    active.slices = nullptr;
    active.plan = nullptr;
    active.count = 0;
    active.ticket.store(0, std::memory_order_release);
    active.state.store(BrowserActiveSubmission::Idle, std::memory_order_release);
}

void AArch64_DestroyBrowserPool(BrowserSmpPool* pool) {
    if (!pool) return;
    if (!BrowserOwnerThread(pool)) {
        EM_ASM({ console.error('[browser-smp] foreign pool destroy rejected'); });
        return;
    }
    if (fiberish::browser_lane) {
        EM_ASM({ console.error('[browser-smp] reentrant pool destroy rejected'); });
        return;
    }
    if (pool->orphaned) {
        EM_ASM({ console.error('[browser-smp] pool destroy already retained an unjoined lane'); });
        return;
    }
    const uint32_t initialState = pool->active.state.load(std::memory_order_acquire);
    if (initialState != BrowserActiveSubmission::Idle && initialState != BrowserActiveSubmission::Active) {
        EM_ASM({ console.error('[browser-smp] pool destroy rejected during active transition'); });
        return;
    }
    uint32_t expected = initialState;
    if (!pool->active.state.compare_exchange_strong(expected, BrowserActiveSubmission::Draining,
                                                    std::memory_order_acq_rel, std::memory_order_acquire)) {
        EM_ASM({ console.error('[browser-smp] pool destroy lost active transition'); });
        return;
    }
    if (pool->rust) {
        const int destroyed = fk_browser_pool_destroy(pool->rust);
        if (destroyed != 1) {
            pool->orphaned = true;
            pool->rust = nullptr;
            EM_ASM({ console.error('[browser-smp] pool destroy left an unjoined lane; context retained'); });
            return;
        }
        pool->rust = nullptr;
    }
    pool->active.state.store(BrowserActiveSubmission::Finalizing, std::memory_order_release);
    // Destroy aborts any active submission after Rust drains and joins.
    FinalizeBrowserSubmission(pool, false);
#if FIBERCPU_BROWSER_BOOT_PROFILE
    fiberish::FlushCacheTrace();
#endif
#if FIBERCPU_AARCH64_LINKED_BLOCK_CACHE
    for (int i = 0; i < pool->lane_count; ++i) {
        const auto& lane = pool->lanes[i];
        ReportLinkedCache(i, lane.linked_lookups, lane.linked_installs);
    }
#endif
    if (pool->templates) {
        for (int i = 0; i < pool->lane_count; ++i) {
            const auto& lane = pool->lanes[i];
            ReportTemplates(i, lane.template_lookups, lane.template_local, lane.template_peer);
        }
    }
    delete pool;
}

static bool BrowserStateEligible(EmuState* state) {
    return state && state->arm && state->mmu.has_arm_address_space() && !state->mmu.has_arm_mem_hook() &&
           !state->mem_hook && !state->native_execution_active && state->mmu.page_directory_identity() != 0;
}

static bool ValidateBrowserLeasePlan(BrowserSmpPool* pool, BrowserSmpSlice* slices, int count,
                                     const BrowserLeasePlan* plan) {
    if (!plan) return true;
    if (count < 1 || count > pool->lane_count || plan->reserved != 0 || !plan->candidates || !plan->leases ||
        !plan->generation || plan->candidate_count < 1 || plan->candidate_count > static_cast<uint32_t>(count) ||
        plan->candidate_count > static_cast<uint32_t>(MaxLanes))
        return false;
    for (int lane = 0; lane < MaxLanes; ++lane)
        if (plan->slot[lane] != -1) return false;
    for (int i = 0; i < count; ++i) {
        auto* state = slices[i].state;
        if (!state || slices[i].kernel.enabled == 0 || !BrowserStateEligible(state) || slices[i].kernel.tid <= 0)
            return false;
        for (int j = 0; j < i; ++j) {
            if (state == slices[j].state || slices[i].kernel.tid == slices[j].kernel.tid) return false;
        }
    }
    for (uint32_t slot = 0; slot < plan->candidate_count; ++slot) {
        const auto& candidate = plan->candidates[slot];
        auto* state = candidate.state;
        if (!state || candidate.kernel.enabled != 0 || !BrowserStateEligible(state) || candidate.kernel.tid <= 0 ||
            candidate.executed_lane != 0 || candidate.executed_work != 0)
            return false;
        for (int i = 0; i < count; ++i) {
            if (state == slices[i].state || candidate.kernel.tid == slices[i].kernel.tid) return false;
        }
        for (uint32_t prior = 0; prior < slot; ++prior) {
            if (state == plan->candidates[prior].state || candidate.kernel.tid == plan->candidates[prior].kernel.tid)
                return false;
        }
    }
    return true;
}

static bool ValidateBrowserRoundSlices(BrowserSmpPool* pool, BrowserSmpSlice* slices, int count) {
    if (!slices || count < 1 || count > pool->lane_count) return false;
    for (int i = 0; i < count; ++i) {
        auto* state = slices[i].state;
        if (!state) continue;
        if (!BrowserStateEligible(state)) return false;
        for (int j = 0; j < i; ++j)
            if (state == slices[j].state) return false;
    }
    return true;
}

uint64_t AArch64_BeginBrowserRound(BrowserSmpPool* pool, BrowserSmpSlice* slices, int count, uint32_t budget,
                                   uint32_t max_us, AArch64_RoundStop* stop, BrowserLeasePlan* plan) {
    if (!pool) return 0;
    if (!BrowserOwnerThread(pool)) return 0;
    if (fiberish::browser_lane) return 0;
    if (!pool->rust || pool->orphaned) return 0;
    auto& submission = pool->active;
    uint32_t expected = BrowserActiveSubmission::Idle;
    if (!submission.state.compare_exchange_strong(expected, BrowserActiveSubmission::Preparing,
                                                  std::memory_order_acq_rel, std::memory_order_acquire))
        return 0;
    auto reject = [&]() -> uint64_t {
        submission.state.store(BrowserActiveSubmission::Idle, std::memory_order_release);
        return 0;
    };
    if (!slices || !stop || !budget || !ValidateBrowserRoundSlices(pool, slices, count) ||
        !ValidateBrowserLeasePlan(pool, slices, count, plan))
        return reject();
    uint32_t active_mask = 0;
    for (int i = 0; i < count; ++i) {
        auto* state = slices[i].state;
        if (!state) continue;
        // The scheduler lent this lane a kernel snapshot for the round.
        // Preserve its inputs even when reusing the result buffer.
        auto kernel = slices[i].kernel;
        kernel.last_pc = 0;
        kernel.deferred_nr = kernel.deferred_reason = 0;
        kernel.identities = kernel.fallbacks = kernel.queries = kernel.clocks = 0;
        kernel.address = kernel.ticket = 0;
        kernel.mask = kernel.futexes = kernel.fd_calls = 0;
        kernel.reads = 0;
        kernel.fd_hint = -1;
        kernel.dups = kernel.closes = kernel.preads = 0;
        kernel.cross_closes = kernel.page_reads = 0;
        kernel.created = kernel.woken = 0;
        const uint32_t continuation_limit = slices[i].continuation_limit;
        slices[i] = {state, 0, 0, 0, 0, 0, 0, kernel, continuation_limit, 0, 0, max_us};
        AArch64_PrepareParallelCodeCache(state, pool->lane_count, 0);
        active_mask |= 1u << i;
    }
    ResetBrowserLanePointers(pool);
    submission.slices = slices;
    submission.plan = plan;
    submission.count = static_cast<uint32_t>(count);
    submission.ticket.store(0, std::memory_order_release);
    for (int i = 0; i < count; ++i) {
        if (!slices[i].state) continue;
        auto& lane = pool->lanes[i];
        lane.slice = &slices[i];
        lane.stop = stop;
        lane.budget = budget;
        lane.max_us = max_us;
    }
    if (plan) {
        for (int i = 0; i < MaxLanes; ++i) {
            plan->first_work[i] = 0;
            plan->next_work[i] = 0;
        }
        for (uint32_t slot = 0; slot < plan->candidate_count; ++slot) plan->candidates[slot].round_max_us = max_us;
    }
    uint64_t dispatch_generation = pool->dispatch_generation.load(std::memory_order_relaxed) + 1;
    if (dispatch_generation == 0) dispatch_generation = 1;
    pool->dispatch_generation.store(dispatch_generation, std::memory_order_release);
    submission.state.store(BrowserActiveSubmission::Beginning, std::memory_order_release);
    const uint64_t ticket = fk_browser_pool_begin(pool->rust, active_mask, static_cast<uint32_t>(count),
                                                  reinterpret_cast<size_t>(slices), plan, dispatch_generation);
    if (!ticket) {
        submission.state.store(BrowserActiveSubmission::Finalizing, std::memory_order_release);
        FinalizeBrowserSubmission(pool, false);
        return 0;
    }
    submission.ticket.store(ticket, std::memory_order_release);
    submission.state.store(BrowserActiveSubmission::Active, std::memory_order_release);
    return ticket;
}

// mode: 0 nonblocking try one completion, 1 wait for one completion, 2 drain
// all started jobs (always terminal), 3 WaitRenewOne (like mode 1, consuming at
// most one completion via level wait, with one fresh same-lane primary renewal
// only for an eligible full hosted pure-budget round). Modes 4+ are invalid.
// Returns -1 invalid/stale/busy, 0 failure drained, 1 success drained, 2 pending
// no progress, 3 pending after one completion (possibly resubmitted).
int AArch64_AdvanceBrowserRound(BrowserSmpPool* pool, uint64_t ticket, uint32_t mode) {
    if (!pool) return -1;
    if (!BrowserOwnerThread(pool)) return -1;
    if (fiberish::browser_lane) return -1;
    if (!pool->rust || pool->orphaned || ticket == 0 || mode > 3) return -1;
    auto& submission = pool->active;
    if (submission.state.load(std::memory_order_acquire) != BrowserActiveSubmission::Active ||
        submission.ticket.load(std::memory_order_acquire) != ticket)
        return -1;
    uint32_t expected = BrowserActiveSubmission::Active;
    if (!submission.state.compare_exchange_strong(expected, BrowserActiveSubmission::Advancing,
                                                  std::memory_order_acq_rel, std::memory_order_acquire))
        return -1;
    const int result = fk_browser_pool_advance(pool->rust, ticket, mode);
    if (result == 0 || result == 1) {
        submission.state.store(BrowserActiveSubmission::Finalizing, std::memory_order_release);
        FinalizeBrowserSubmission(pool, result == 1);
        return result;
    }
    if (result == 2 || result == 3 || result == -1) {
        submission.state.store(BrowserActiveSubmission::Active, std::memory_order_release);
        return result;
    }
    submission.state.store(BrowserActiveSubmission::Active, std::memory_order_release);
    return -1;
}

int AArch64_SetBrowserStopTraceV1(BrowserSmpPool* pool, uint32_t enabled) {
    if (!pool) return 0;
    if (!BrowserOwnerThread(pool)) return 0;
    if (pool->active.state.load(std::memory_order_acquire) != BrowserActiveSubmission::Idle) return 0;
    if (fiberish::browser_lane) return 0;
    if (!pool->rust || pool->orphaned) return 0;
    return fk_browser_pool_set_stop_trace_v1(pool->rust, enabled);
}

int AArch64_BrowserStopTraceV1(BrowserSmpPool* pool, uint64_t ticket, void* out, uint32_t size) {
    if (!pool) return 0;
    if (!BrowserOwnerThread(pool)) return 0;
    const uint32_t state = pool->active.state.load(std::memory_order_acquire);
    if (state != BrowserActiveSubmission::Idle && state != BrowserActiveSubmission::Active) return 0;
    if (fiberish::browser_lane) return 0;
    if (!pool->rust || pool->orphaned) return 0;
    return fk_browser_pool_stop_trace_v1(pool->rust, ticket, out, size);
}
#endif
