#pragma once

#include "jit/block_cache_format.h"

#include <map>
#include <mutex>
#include <set>

namespace fiberish {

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
};

bool WriteBlockCacheProfile(BlockCacheProfile& profile, const std::string& path, std::string& error);
void CollectHotBlockRecipe(EmuState& state, BasicBlock& block);
void RetireBlockCacheProfile(const mem::CodeCacheState& cache);

}  // namespace fiberish
