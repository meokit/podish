#pragma once

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

namespace fiberish {

enum class JitMode { Off, Exact, Region, Profile };
struct BlockCacheProfile;
class NativeJitPool;

struct ArmInstructionProfile {
    std::mutex mutex;
    std::map<uint32_t, uint64_t> words;
    std::map<uint64_t, uint64_t> pairs;
    std::map<std::vector<uint32_t>, uint64_t> sequences;
    std::map<std::vector<uint32_t>, uint64_t> blocks;
    std::string path;
};

// Run-local cap on requested decoded-block storage, not the guest RAM quota
// or the separately managed executable JIT arena. Reservations precede any
// allocation; only the scheduler owner may reclaim quiescent address spaces.
struct GlobalBlockCacheBudget {
    explicit GlobalBlockCacheBudget(size_t bytes) : limit(bytes) {}
    const size_t limit;
    std::atomic<size_t> used{0};
    std::atomic<size_t> pressure_bytes{0};
    std::atomic<uint64_t> use_clock{0};

    bool TryReserve(size_t bytes) {
        auto current = used.load(std::memory_order_relaxed);
        while (bytes <= limit - current) {
            if (used.compare_exchange_weak(current, current + bytes, std::memory_order_relaxed)) return true;
        }
        // Keep the largest denied allocation until the next owner safe point.
        // An intrinsically oversized block uses the existing scalar fallback.
        if (bytes <= limit) {
            auto pending = pressure_bytes.load(std::memory_order_relaxed);
            while (pending < bytes &&
                   !pressure_bytes.compare_exchange_weak(pending, bytes, std::memory_order_relaxed)) {
            }
        }
        return false;
    }

    void Release(size_t bytes) { used.fetch_sub(bytes, std::memory_order_relaxed); }
    uint64_t Touch() { return use_clock.fetch_add(1, std::memory_order_relaxed) + 1; }
};

struct CpuRunOptions {
    std::shared_ptr<ArmInstructionProfile> arm_profile;
    size_t block_cache_bytes = 0;
    std::shared_ptr<GlobalBlockCacheBudget> global_block_cache;
    std::optional<JitMode> jit_mode;
    std::optional<uint16_t> hot_threshold;
    bool wasm_jit_batch = false;
    uint32_t wasm_jit_batch_slots = 1024;
    std::shared_ptr<BlockCacheProfile> profile;
    std::shared_ptr<NativeJitPool> native_jit;
};

}  // namespace fiberish

struct X86_RunContext {
    std::shared_ptr<const fiberish::CpuRunOptions> options;
    std::string profile_path;
};
