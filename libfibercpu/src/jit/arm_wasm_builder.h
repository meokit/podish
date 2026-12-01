#pragma once

#include <string_view>
#include <vector>

#include "aarch64/aarch64.h"

namespace fiberish::arm_jit {

std::vector<uint8_t> CompileArmWasmBlock(const aarch64::detail::BasicBlock& block, aarch64::detail::HandlerFunc leave,
                                         std::string_view debug_name = {}, bool allow_self_loop = false);

}  // namespace fiberish::arm_jit
