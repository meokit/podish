#pragma once

#if FIBERCPU_BROWSER_SMP
#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <vector>
struct BrowserSmpSlice;
struct AArch64_RoundStop;

struct BrowserStepResult {
    uint32_t accepted;
    uint32_t exit;
    uint32_t consumed_work;
    uint32_t stop_requested;
    uint64_t deferred_interrupts;
    uint64_t deferred_faults;
    int32_t service;
    int32_t interrupt_vector;
    uint32_t promoted;
    int32_t tid;
    uint32_t pinned_cpu;
    uint32_t reserved;
};
static_assert(sizeof(BrowserStepResult) == 56);
static_assert(offsetof(BrowserStepResult, deferred_interrupts) == 16);
static_assert(offsetof(BrowserStepResult, service) == 32);
static_assert(offsetof(BrowserStepResult, promoted) == 40);
static_assert(offsetof(BrowserStepResult, pinned_cpu) == 48);

// Wasm32 shared plan layout. Keep in sync with Fiberish.Cpu.Native.AArch64Native.BrowserLeasePlan.
struct BrowserLeasePlan {
    BrowserSmpSlice* candidates;
    uint32_t candidate_count;
    void* leases;
    uint32_t reserved;
    uint64_t generation;
    uint32_t first_work[4];
    int32_t slot[4];
    uint32_t next_work[4];
};
#if defined(__wasm32__)
static_assert(sizeof(BrowserLeasePlan) == 72);
static_assert(offsetof(BrowserLeasePlan, candidate_count) == 4);
static_assert(offsetof(BrowserLeasePlan, leases) == 8);
static_assert(offsetof(BrowserLeasePlan, reserved) == 12);
static_assert(offsetof(BrowserLeasePlan, generation) == 16);
static_assert(offsetof(BrowserLeasePlan, first_work) == 24);
static_assert(offsetof(BrowserLeasePlan, slot) == 40);
static_assert(offsetof(BrowserLeasePlan, next_work) == 56);
#endif

namespace fiberish {
namespace aarch64::detail {
struct BasicBlock;
struct BrowserDecodeCache;
}  // namespace aarch64::detail

// Indexed by Wasm backing address, including aliases in other guest MMUs.
// Only the owner changes this table, between rounds with all workers stopped.
struct BrowserPairPages {
    static constexpr unsigned Shift = 12;
    std::array<uint8_t, 1u << (32 - Shift)> marked{};
    uint64_t generation = 0;
    bool Has(const void* host) const { return marked[reinterpret_cast<uintptr_t>(host) >> Shift]; }
};

struct alignas(64) BrowserPairLock {
    std::atomic<uint32_t> held{0};
};
inline constexpr unsigned PairLockCount = 4096;
inline BrowserPairLock pair_locks[PairLockCount];
inline BrowserPairLock& PairLockFor(const void* host) {
    const auto key = reinterpret_cast<uintptr_t>(host) >> 4;
    return pair_locks[(key ^ (key >> 12)) & (PairLockCount - 1)];
}

// Each Wasm instance has its own indirect-call table. A cache lane stays on
// the same instance until its pool is retired. Do not share dynamic indices.
struct BrowserLane {
    BrowserPairPages* pages = nullptr;
    aarch64::detail::BrowserDecodeCache* templates = nullptr;
    unsigned template_lookups = 0, template_local = 0, template_peer = 0;
    const void* promote = nullptr;
    BrowserSmpSlice* slice = nullptr;
    AArch64_RoundStop* stop = nullptr;
    unsigned budget = 0;
    unsigned max_us = 0;
    double deadline = 0;
    bool Expired() const;
    unsigned* pending = nullptr;
    bool local_module_cache = true;
    bool linked_cache = true;
    unsigned linked_lookups = 0, linked_installs = 0;
    int index = 0;
    int lanes = 0;
    // Sized once per pool lane. Live blocks hold pointers into this storage.
    std::vector<aarch64::detail::BasicBlock*> slots;
    int table_base = -1;
    unsigned cursor = 0;
#if FIBERCPU_BROWSER_BOOT_PROFILE
    // Updated by this lane only and read by the owner after pthread_join.
    unsigned read_faults = 0, write_faults = 0, exec_faults = 0;
    unsigned wide_atomics = 0, unaligned_backings = 0;
    uint32_t fused_pairs[2]{};
    double emit_ms = 0, install_ms = 0;
#endif
    bool Execute(BrowserSmpSlice* target, uint64_t task, uint64_t dispatch_generation, uint32_t pinned_cpu,
                 BrowserStepResult* out);
    void Retire();
};
inline thread_local BrowserLane* browser_lane = nullptr;

#if FIBERCPU_BROWSER_BOOT_PROFILE
// Diagnostic stream, not used as a cache key. See tests/browser/smp/cache_trace.py.
enum class CacheEvent : uint32_t {
    Decode,
    Compile,
    Peer,
    BatchMember,
    Reclaim,
    Batch,
    Overflow,
    ResetMarker,
    LocalReuse,
    Incremental,
    CompactDecode
};
inline std::atomic<bool> browser_cache_trace{false};
void FlushCacheTrace();
void TraceCache(CacheEvent kind, unsigned mmu, uint64_t generation, uint64_t pc, uint64_t digest, unsigned value,
                int lane = -1);
uint64_t TraceBlockDigest(const aarch64::detail::BasicBlock& block);
#endif
void BrowserDefer(int service);
}  // namespace fiberish
#endif
