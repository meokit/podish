#pragma once

#include "block.h"

namespace fiberish::aarch64::detail {

// Owned by the MMU's code cache. Blocks stay allocated until a hard reset.
// Their headers provide the full PC tag, validity and current entry handler.
struct IndirectBranchCache {
    static constexpr unsigned IndexBits = 8;

    IndirectBranchCache() { Clear(); }

    void Clear() { targets_.fill(&BasicBlock::Invalid); }
    const BasicBlock* Find(uint64_t pc) const { return targets_[Index(pc)]; }
    void Insert(uint64_t pc, const BasicBlock* block) { targets_[Index(pc)] = block; }

private:
    static constexpr size_t Capacity = size_t{1} << IndexBits;
    static constexpr size_t Index(uint64_t pc) { return (pc >> 2) & (Capacity - 1); }
    std::array<const BasicBlock*, Capacity> targets_;
};

// A callback can change the MMU or install a memory hook in mid-run.
void DisableIndirectBranchCache(State& state);

}  // namespace fiberish::aarch64::detail
