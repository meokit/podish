#pragma once

// Opt-in, per-emulator-state measurement. An ordinary build has no
// counter checks in dispatch. The caller enables it only for the fixture.
#include <array>
#include <chrono>
#include <cstdint>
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

inline void ProfileEntry(State& state, const detail::BasicBlock& block, HotProfile* profile) {
    (void)state;
    if (!profile) return;
    const bool jit = (block.flags & detail::BasicBlock::FastJitFlag) != 0;
    profile->jit_entries += jit;
    // Dynamic first-ordinal entry samples, not a static histogram of all
    // decoded members (taken edges and faults may bypass later ordinals).
    if ((++profile->entries & 255) == 0) {
        const auto kind = unsigned(detail::DecodeFields(block.Word(0)).kind);
        ++profile->first_samples[kind];
        if (jit) ++profile->jit_first_samples[kind];
    }
}
}  // namespace fiberish::aarch64
