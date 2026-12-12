#pragma once

#include "jit/block_cache_output.h"

#include <map>
#include <mutex>
#include <set>

namespace fiberish {

struct EmuState;
struct BasicBlock;
namespace mem {
struct CodeCacheState;
}
namespace aarch64::detail {
struct BasicBlock;
}

struct BlockCacheProfile {
    explicit BlockCacheProfile(bool sample_same_page) : same_page(sample_same_page) {}

    struct Entry {
        std::string recipe;
        uint64_t* counter;
    };

    const bool same_page;
    std::mutex mutex;
    std::map<const BasicBlock*, Entry> live;
    std::map<std::string, uint64_t> retired;
    std::set<block_recipe::PageRecipe> pages;
#if FIBERCPU_AARCH64_BLOCK_CACHE_PROFILE
    std::map<std::string, uint64_t> arm_weights;
    std::set<block_recipe::PageRecipe> arm_pages;
#endif
};

bool WriteBlockCacheProfile(BlockCacheProfile& profile, const std::string& path, std::string& error);
void CollectHotBlockRecipe(EmuState& state, BasicBlock& block);
void CollectHotBlockRecipe(EmuState& state, aarch64::detail::BasicBlock& block, uint16_t weight);
void RetireBlockCacheProfile(const mem::CodeCacheState& cache);

}  // namespace fiberish
