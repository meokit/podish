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
inline constexpr uint64_t kArmSoloUrgentPollInterval = 16 * 1024;
inline constexpr unsigned kArmRoundServiceStop = 1;
inline constexpr unsigned kArmRoundUrgentIngress = 2;
int RunCooperativeArmRound(EmuState& state, uint64_t budget, bool shared_memory, const std::atomic<unsigned>& stop,
                           bool mixed_owner,
                           std::atomic<unsigned>* initial_lanes, uint64_t extra_limit);
#endif
}  // namespace fiberish
