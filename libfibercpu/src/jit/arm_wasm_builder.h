#pragma once

#include <cstdint>
#include <span>
#include <string_view>
#include <vector>

#include "aarch64/aarch64.h"

namespace fiberish::arm_jit {

struct ArmWasmCompileStats {
    // Bits are indexed by guest instruction ordinal.
    uint32_t emitted_mask = 0;
    uint32_t dead_nzcv_mask = 0;
#if FIBERCPU_AARCH64_HOT_PROFILE
    // 0 = complete/terminal, 1 = non-retained page, 2 = unsupported
    // emitter, 3 = missing sentinel. Prefix stop need not be reached.
    unsigned stop = 0;
    uint32_t stop_word = 0;
#endif
};

std::vector<uint8_t> CompileArmWasmBlock(const aarch64::detail::BasicBlock& block, aarch64::detail::HandlerFunc leave,
                                         std::string_view debug_name = {}, bool allow_self_loop = false,
                                         ArmWasmCompileStats* stats = nullptr, bool shared = false);

// A single module with a body for each eligible block and one exported dispatcher.
struct ArmWasmBatch {
    std::vector<uint8_t> bytes;
    std::vector<aarch64::detail::BasicBlock*> members;
};
ArmWasmBatch CompileArmWasmBatch(std::span<aarch64::detail::BasicBlock* const> candidates,
                                 aarch64::detail::HandlerFunc leave, bool allow_self_loop);

}  // namespace fiberish::arm_jit
