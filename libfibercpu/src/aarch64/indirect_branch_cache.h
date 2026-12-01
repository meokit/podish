#pragma once

#include <type_traits>

#include <indirect_branch_cache.h>
#include "aarch64/block.h"

namespace fiberish::aarch64::detail {

struct IndirectBranchCache : fiberish::IndirectBranchCache<const BasicBlock, uint64_t,
                                                           [](uint64_t pc) { return pc >> 2; }, &BasicBlock::Invalid> {
};

// The native emitter indexes the array directly starting at the cache pointer.
static_assert(std::is_standard_layout_v<IndirectBranchCache>);
static_assert(sizeof(IndirectBranchCache) == IndirectBranchCache::Capacity * sizeof(const BasicBlock*));

// A callback can change the MMU or install a memory hook in mid-run.
void DisableIndirectBranchCache(State& state);

}  // namespace fiberish::aarch64::detail
