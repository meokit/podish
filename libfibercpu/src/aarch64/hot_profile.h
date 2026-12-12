#pragma once

// Opt-in, per-emulator-state measurement. An ordinary build has no
// counter checks in dispatch. The caller enables it only for the fixture.
#include <array>
#include <chrono>
#include <cstdint>
#include <limits>
#include "aarch64/aarch64.h"
#include "aarch64/block.h"
#include "aarch64/decoder.h"

namespace fiberish::aarch64 {

struct HotProfile {
    static constexpr unsigned KindCount = unsigned(Kind::Count);
    uint64_t retired = 0;
    uint64_t entries = 0, jit_entries = 0;
    std::array<uint64_t, KindCount> first_samples{}, jit_first_samples{}, ineligible{};
    uint64_t decode_hits = 0, decode_misses = 0, decode_timing_samples = 0, decode_sample_ns = 0;
    uint64_t eligible_blocks = 0, ineligible_blocks = 0;
    uint64_t attempts = 0, empty = 0, denied = 0, installs = 0, install_failure = 0, bytes = 0;
    uint64_t build_ns = 0, denied_build_ns = 0, install_ns = 0;
    std::array<uint64_t, 4> stops{}, empty_stops{};
    std::array<uint64_t, KindCount> unsupported_prefix{};

    // Bounded Space-Saving heavy-hitter sample. The key contains the
    // actual code words so remapping/SMC cannot be mistaken for reuse.
    struct Sample {
        uint64_t pc = 0, hash = 0, count = 0, error = 0;
        uint64_t first_generation = 0, last_generation = 0;
        uint32_t last_epoch = 0, epochs = 0;
    };
    std::array<Sample, 128> blocks{};
    uint64_t generation = 0;
    uint32_t epoch = 1;
    void SampleBlock(const detail::BasicBlock& block) {
        uint64_t hash = 0xcbf29ce484222325ULL;
        for (unsigned i = 0; i < block.inst_count(); ++i) {
            hash ^= block.Word(i);
            hash *= 0x100000001b3ULL;
        }
        hash ^= block.inst_count();
        auto* minimum = &blocks[0];
        for (auto& entry : blocks) {
            if (entry.count && entry.pc == block.start_pc() && entry.hash == hash) {
                ++entry.count;
                if (entry.last_epoch != epoch) {
                    ++entry.epochs;
                    entry.last_epoch = epoch;
                }
                entry.last_generation = generation;
                return;
            }
            if (entry.count < minimum->count) minimum = &entry;
        }
        const auto error = minimum->count;
        *minimum = {block.start_pc(), hash, error + 1, error, generation, generation, epoch, 1};
    }
};

using ProfileClock = std::chrono::steady_clock;
inline uint64_t ProfileNs(ProfileClock::time_point start) {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(ProfileClock::now() - start).count();
}

struct DecodeTimingSample {
    HotProfile* profile;
    ProfileClock::time_point start;
    explicit DecodeTimingSample(HotProfile* p) : profile(p && (p->decode_misses & 63) == 0 ? p : nullptr) {
        if (profile) start = ProfileClock::now();
    }
    ~DecodeTimingSample() {
        if (profile) {
            ++profile->decode_timing_samples;
            profile->decode_sample_ns += ProfileNs(start);
        }
    }
};

#if FIBERCPU_AARCH64_WASM_JIT
void ProfileGlobalWasmEntry(uintptr_t slot);
inline uint32_t global_wasm_sample_tick = 0;

struct WasmBranchProfile {
    uint64_t attempts = 0, budget_exits = 0, linked = 0, jit_linked = 0;
    uint64_t same_module = 0, other_module_same_page = 0;
};
inline WasmBranchProfile wasm_direct_branches, wasm_indirect_branches;
#endif
inline void ProfileEntry(State& state, const detail::BasicBlock& block, HotProfile* profile) {
    (void)state;
    const bool jit = (block.flags & detail::BasicBlock::FastJitFlag) != 0;
#if FIBERCPU_AARCH64_WASM_JIT
    if (jit && (++global_wasm_sample_tick & 63) == 0)
        ProfileGlobalWasmEntry(reinterpret_cast<uintptr_t>(block.header.entry));
#endif
    if (!profile) return;
    profile->jit_entries += jit;
    // Dynamic first-ordinal entry samples, not a static histogram of all
    // decoded members (taken edges and faults may bypass later ordinals).
    if ((++profile->entries & 255) == 0) {
        const auto kind = unsigned(detail::DecodeFields(block.Word(0)).kind);
        ++profile->first_samples[kind];
        if (jit) ++profile->jit_first_samples[kind];
        profile->SampleBlock(block);
    }
}
}  // namespace fiberish::aarch64
