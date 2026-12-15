#pragma once

#include <atomic>
#include <cstdint>

namespace fiberish {

inline constexpr unsigned kGuestRoundServiceStop = 1;
inline constexpr unsigned kGuestRoundUrgentIngress = 2;

}  // namespace fiberish

// Shared by the lane entries and the C slice ABI. Created and destroyed only
// by the scheduler; producers may set flags while lanes run.
struct AArch64_RoundStop {
    std::atomic<unsigned> requested{0};
    std::atomic<unsigned> initial_lanes{0};
    std::atomic<uint64_t> continuation_limit{0};
};
