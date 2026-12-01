#pragma once

#include <memory>
#include <span>
#include <vector>

#include "aarch64/aarch64.h"
#include "jit/executable_arena.h"

namespace fiberish::arm_jit {

class X64ArmArena {
    std::vector<std::unique_ptr<ExecutableArena::Region>> slabs_;
    size_t used_ = 0;

    uint8_t* Install(std::span<const uint8_t> code);
    std::vector<aarch64::detail::HandlerFunc> CompileMembers(std::span<const aarch64::detail::BasicBlock* const> blocks,
                                                             bool link_members);

public:
    aarch64::detail::HandlerFunc Compile(const aarch64::detail::BasicBlock& block, bool region);
    std::vector<aarch64::detail::HandlerFunc> CompileRegion(std::span<const aarch64::detail::BasicBlock* const> blocks);
};

}  // namespace fiberish::arm_jit
