#pragma once

#include <cstdint>
#if FIBERCPU_AARCH64_SMP
#include <atomic>
#endif
namespace fiberish {
struct EmuState;
int RunArmEngine(EmuState& engine, uint64_t end_pc, uint64_t budget, bool step, bool block_budget,
                 bool shared_memory);
#if FIBERCPU_AARCH64_SMP
inline constexpr uint64_t kArmRoundCheckpoint = 4096;
inline constexpr uint64_t kArmRoundPollInterval = 1024;
int RunCooperativeArmRound(EmuState& state, uint64_t budget, const std::atomic<bool>& stop, bool mixed_owner,
                           std::atomic<unsigned>* initial_lanes);
#endif
}  // namespace fiberish
