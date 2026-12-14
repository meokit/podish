#include "browser_smp.h"

#if FIBERCPU_BROWSER_SMP
#include <emscripten/atomic.h>
#include <emscripten/emscripten.h>
#include <pthread.h>
#include <memory>
#include <new>
#include "aarch64/block.h"
#include "aarch64/browser_decode_cache.h"
#include "bindings.h"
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

void BrowserLane::Execute() {
    browser_lane = this;
    const auto start = emscripten_get_now();
    deadline = start + max_us * 0.001;
    const int ok = AArch64_RunCooperativeSlice(slice->state, budget, 0, index, lanes, 0, stop);
    slice->elapsed_us = static_cast<uint32_t>((emscripten_get_now() - start) * 1000);
    if (!ok) BrowserDefer(-1);
    browser_lane = nullptr;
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

// A signal is consumed once. The sequence cannot wrap past a sleeping
// consumer since each producer waits for the opposite handoff.
struct alignas(64) Gate {
    uint32_t sequence = 0;

    void Signal() {
        __atomic_add_fetch(&sequence, 1, __ATOMIC_RELEASE);
        emscripten_atomic_notify(&sequence, 1);
    }
    void Wait(uint32_t previous) {
        // Most workers reach a hot loop barrier together. Avoid parking for
        // short handoffs but always sleep on longer waits and idle pools.
        for (unsigned spin = 0; spin < 16384; ++spin)
            if (__atomic_load_n(&sequence, __ATOMIC_ACQUIRE) != previous) return;
        while (__atomic_load_n(&sequence, __ATOMIC_ACQUIRE) == previous)
            emscripten_atomic_wait_u32(&sequence, previous, 100'000'000);
    }
};

// Only standalone SMP modules travel over this per-pool channel. Instances,
// tables and the decoded block cache stay private to each execution lane.
// The pending counts also bound messages when a lane is idle or the owner
// is running synchronously for many rounds without pumping its event loop.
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
    if (index && typeof addEventListener !== 'undefined') addEventListener('message', connect, true);
    if (!globalThis.__fiberJitBuses) globalThis.__fiberJitBuses = new Map();
    globalThis.__fiberJitBuses.set(pending, bus);
});

// Only bootstrap uses the Emscripten pthread registry. Each pair then
// exchanges structured clones directly, even while the owner is in Wasm.
EM_JS(void, ConnectModuleChannels, (unsigned* pending, pthread_t* threads, int count), {
    var bus = globalThis.__fiberJitBuses?.get(pending);
    if (!bus || typeof MessageChannel == 'undefined' || typeof PThread == 'undefined' || !PThread.pthreads) return;
    var ports = Array.from({length:count}, () => []);
    var workers = [];
    for (var i = 1; i < count; ++i) {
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
    bus.attach(ports[0]);
    for (var i = 1; i < count; ++i) {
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
    bus.resume = function() {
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

struct Worker {
    fiberish::BrowserLane lane;
    pthread_t thread{};
    Gate ready, start, done;
    uint32_t submitted = 0, received = 0;

    static void Resume(void* opaque) {
        auto& worker = *static_cast<Worker*>(opaque);
        auto& lane = worker.lane;
        for (;;) {
            worker.start.Wait(worker.received++);
            if (!lane.slice) {
#if FIBERCPU_BROWSER_BOOT_PROFILE
                fiberish::FlushCacheTrace();
#endif
                CloseModuleChannel(lane.pending);
                return;
            }
            // A blocking pthread normally never pumps JS messages. Yield
            // only for peer traffic, at a boundary with no guest state live.
            const auto count = __atomic_load_n(&lane.pending[lane.index], __ATOMIC_ACQUIRE);
            if (count && PumpModules(lane.pending, count, ExecutePending, opaque)) return;
            lane.Execute();
            worker.done.Signal();
        }
    }

    static void ExecutePending(void* opaque) {
        auto& worker = *static_cast<Worker*>(opaque);
        worker.lane.Execute();
        worker.done.Signal();
        Resume(opaque);
    }

    static void* Run(void* opaque) {
        auto& worker = *static_cast<Worker*>(opaque);
        auto& lane = worker.lane;
        OpenModuleChannel(lane.pending, lane.index, lane.lanes, lane.local_module_cache);
        worker.ready.Signal();
        Resume(opaque);
        return nullptr;
    }
};
}  // namespace

struct BrowserSmpPool {
    fiberish::BrowserPairPages pages;
    std::unique_ptr<fiberish::aarch64::detail::BrowserDecodeCache> templates;
    Worker workers[MaxLanes];
    unsigned pending[MaxLanes]{};
    int started = 1;
};

BrowserSmpPool* AArch64_CreateBrowserPool(int lanes) {
    if (lanes < 2 || lanes > MaxLanes || fiberish::browser_lane) return nullptr;
    auto* pool = new (std::nothrow) BrowserSmpPool;
    if (!pool) return nullptr;
    const bool local_cache = LocalModuleCacheEnabled() != 0;
    if (DecodeCacheEnabled()) pool->templates.reset(new (std::nothrow) fiberish::aarch64::detail::BrowserDecodeCache);
    for (int i = 0; i < lanes; ++i) {
        auto& worker = pool->workers[i];
        worker.lane.pages = &pool->pages;
        worker.lane.templates = pool->templates.get();
        worker.lane.index = i;
        worker.lane.lanes = lanes;
        worker.lane.pending = pool->pending;
        worker.lane.local_module_cache = local_cache;
#if FIBERCPU_AARCH64_LINKED_BLOCK_CACHE
        worker.lane.linked_cache = WorkerBlockCacheEnabled();
#endif
        if (!i) {
            OpenModuleChannel(pool->pending, 0, lanes, local_cache);
            continue;
        }
        if (pthread_create(&worker.thread, nullptr, Worker::Run, &worker)) {
            AArch64_DestroyBrowserPool(pool);
            return nullptr;
        }
        ++pool->started;
    }
    pthread_t threads[MaxLanes]{};
    for (int i = 1; i < lanes; ++i) {
        pool->workers[i].ready.Wait(0);
        threads[i] = pool->workers[i].thread;
    }
    ConnectModuleChannels(pool->pending, threads, lanes);
    return pool;
}

void AArch64_DestroyBrowserPool(BrowserSmpPool* pool) {
    if (!pool) return;
    for (int i = 1; i < pool->started; ++i) {
        auto& worker = pool->workers[i];
        worker.lane.slice = nullptr;
        worker.start.Signal();
        pthread_join(worker.thread, nullptr);
    }
    for (int i = 0; i < pool->started; ++i) pool->workers[i].lane.Retire();
#if FIBERCPU_BROWSER_BOOT_PROFILE
    fiberish::FlushCacheTrace();
#endif
#if FIBERCPU_AARCH64_LINKED_BLOCK_CACHE
    for (int i = 0; i < pool->started; ++i) {
        const auto& lane = pool->workers[i].lane;
        ReportLinkedCache(i, lane.linked_lookups, lane.linked_installs);
    }
#endif
    if (pool->templates) {
        for (int i = 0; i < pool->started; ++i) {
            const auto& lane = pool->workers[i].lane;
            ReportTemplates(i, lane.template_lookups, lane.template_local, lane.template_peer);
        }
    }
    CloseModuleChannel(pool->pending);
    delete pool;
}

int AArch64_RunBrowserRound(BrowserSmpPool* pool, BrowserSmpSlice* slices, int count, uint32_t budget, uint32_t max_us,
                            AArch64_RoundStop* stop) {
    if (!pool || !slices || !stop || !budget || count < 1 || count > pool->started || fiberish::browser_lane) return 0;
    for (int i = 0; i < count; ++i) {
        auto* state = slices[i].state;
        if (!state) continue;
        if (!state->arm || !state->mmu.has_arm_address_space() || state->mmu.has_arm_mem_hook() || state->mem_hook ||
            state->native_execution_active)
            return 0;
        for (int j = 0; j < i; ++j)
            if (state == slices[j].state) return 0;
        // The scheduler lent this lane a kernel snapshot for the round.
        // Preserve its inputs even when reusing the result buffer.
        auto kernel = slices[i].kernel;
        kernel.last_pc = 0;
        kernel.deferred_nr = kernel.deferred_reason = 0;
        kernel.identities = kernel.fallbacks = kernel.queries = kernel.clocks = 0;
        kernel.address = kernel.ticket = 0;
        kernel.mask = kernel.futexes = kernel.fd_calls = 0;
        kernel.fd_hint = -1;
        kernel.dups = kernel.closes = kernel.preads = 0;
        kernel.cross_closes = kernel.page_reads = 0;
        kernel.created = kernel.woken = 0;
        slices[i] = {state, 0, 0, 0, 0, 0, 0, kernel};
        AArch64_PrepareParallelCodeCache(state, pool->started, 0);
    }
    for (int i = 0; i < count; ++i) {
        if (!slices[i].state) continue;
        auto& worker = pool->workers[i];
        worker.lane.slice = &slices[i];
        worker.lane.stop = stop;
        worker.lane.budget = budget;
        worker.lane.max_us = max_us;
        if (i) worker.start.Signal();
    }
    if (slices[0].state) pool->workers[0].lane.Execute();
    for (int i = 1; i < count; ++i) {
        if (!slices[i].state) continue;
        auto& worker = pool->workers[i];
        worker.done.Wait(worker.submitted++);
    }
    // Publish promotions only after the final unguarded access has retired.
    // A new generation invalidates warm translations, even on dormant tasks.
    for (int i = 0; i < count; ++i) {
        pool->workers[i].lane.slice = nullptr;
        auto& host = pool->workers[i].lane.promote;
        if (!host) continue;
        static std::atomic<uint64_t> generation{0};
        pool->pages.marked[reinterpret_cast<uintptr_t>(host) >> fiberish::BrowserPairPages::Shift] = 1;
        pool->pages.generation = generation.fetch_add(1, std::memory_order_relaxed) + 1;
        host = nullptr;
    }
    return 1;
}
#endif
