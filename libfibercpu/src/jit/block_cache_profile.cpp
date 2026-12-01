#include "jit/block_cache_profile.h"
#include "jit/block_cache_output.h"
#include "runtime_options.h"

#include <atomic>
#include <limits>

namespace fiberish {
namespace {

void AddWeight(uint64_t& total, uint64_t count) {
    total += std::min(count, std::numeric_limits<uint64_t>::max() - total);
}

uint64_t ReadWeight(const BlockCacheProfile::Entry& entry) {
    // The profile mutex protects the lifetime of the counter, and executors
    // increment it without taking the profile mutex.
    return std::atomic_ref(*entry.counter).load(std::memory_order_relaxed);
}

std::string CollectRecipe(EmuState& state, BasicBlock& block) {
    if (!block.chain.weighted_profile || !block_recipe::CanPromoteBlock(state, block)) return {};
    auto& cache = state.mmu.code_cache();
    auto& profile = *cache.run_options->profile;
    {
        std::lock_guard lock(profile.mutex);
        if (auto found = profile.live.find(&block); found != profile.live.end()) return found->second.recipe;
    }
    const auto generation = cache.generation;
    const auto revision = block.invalidation_revision;
    block_recipe::Plan plan;
    if (!block_recipe::PlanBlock(state, block, plan) || &state.mmu.code_cache() != &cache ||
        cache.generation != generation || !block.is_valid() || block.invalidation_revision != revision ||
        state.mmu.code_cache_flush_pending())
        return {};

    auto key = block_recipe::EncodeKey(plan.Key());
    std::lock_guard lock(profile.mutex);
    profile.live.try_emplace(&block, BlockCacheProfile::Entry{key, &block.ExecCountStorage()});
    cache.has_weighted_profile = true;
    return key;
}

}  // namespace

void CountBlockCacheProfileEntry(EmuState* state, BasicBlock* block, BasicBlockChainPrefix chain) {
    std::atomic_ref(block->ExecCountStorage()).fetch_add(1, std::memory_order_relaxed);
    if (chain.llvm_hot_count > 1) {
        block->chain.llvm_hot_count = chain.llvm_hot_count - 1;
    } else if (chain.llvm_hot_count == 1 && !state->llvm_hot_block) {
        block->chain.llvm_hot_count = 0;
        state->llvm_hot_block = block;
    }
}

void CollectHotBlockRecipe(EmuState& state, BasicBlock& block) {
    auto key = CollectRecipe(state, block);
    if (key.empty()) return;
    auto& cache = state.mmu.code_cache();
    auto& profile = *cache.run_options->profile;
    if (!profile.same_page) return;

    const auto guest_page = block.start_eip() & ~uint32_t(mem::PAGE_MASK);
    const auto stamp = state.mmu.page_region_stamp(guest_page);
    if (!stamp) return;
    const auto found = cache.page_to_blocks.find(stamp->host_page);
    if (found == cache.page_to_blocks.end()) return;

    // Snapshot candidates before re-decoding can call back into memory services.
    std::vector<std::pair<BasicBlock*, uint16_t>> members;
    for (const auto& ref : found->second) {
        const auto& entry = cache.block_entries[ref.block_index];
        auto* member = entry.block;
        if (member && entry.cache_key.host_page_base == stamp->host_page && entry.host_pages.size() == 1 &&
            (member->start_eip() & ~uint32_t(mem::PAGE_MASK)) == guest_page && member->end_eip > member->start_eip() &&
            member->end_eip - 1 - guest_page <= mem::PAGE_MASK && member->is_valid())
            members.emplace_back(member, member->invalidation_revision);
    }

    block_recipe::PageRecipe page;
    for (const auto& [member, revision] : members) {
        if (state.mmu.page_region_stamp(guest_page) != stamp) return;
        if (member->invalidation_revision != revision) continue;
        if (auto recipe = CollectRecipe(state, *member); !recipe.empty())
            page.emplace_back(member->start_eip() - guest_page, std::move(recipe));
    }
    if (state.mmu.page_region_stamp(guest_page) != stamp || page.size() < 2) return;
    std::ranges::sort(page);
    if (page.size() > BasicBlock::MaxRegionMembers) page.resize(BasicBlock::MaxRegionMembers);
    std::lock_guard lock(profile.mutex);
    profile.pages.insert(std::move(page));
}

void RetireBlockCacheProfile(const mem::CodeCacheState& cache) {
    auto& profile = *cache.run_options->profile;
    std::lock_guard lock(profile.mutex);
    for (const auto* block : cache.all_blocks) {
        const auto found = profile.live.find(block);
        if (found == profile.live.end()) continue;
        AddWeight(profile.retired[found->second.recipe], ReadWeight(found->second));
        profile.live.erase(found);
    }
}

bool WriteBlockCacheProfile(BlockCacheProfile& profile, const std::string& path, std::string& error) {
    std::map<std::string, uint64_t> weights;
    std::set<block_recipe::PageRecipe> pages;
    {
        std::lock_guard lock(profile.mutex);
        weights = profile.retired;
        for (const auto& [block, entry] : profile.live) AddWeight(weights[entry.recipe], ReadWeight(entry));
        pages = profile.pages;
    }

    return block_recipe::WriteCacheFile(
        path,
        [&](std::ostream& out) {
            out << block_recipe::kProfileVersion << ' ' << block_recipe::kOpIdFingerprint << '\n';
            for (const auto& [key, weight] : weights) {
                out << "block " << std::max(uint64_t{1}, weight) << ' ';
                block_recipe::WriteHex(out, key);
                out << '\n';
            }
            for (const auto& page : pages) {
                out << "page";
                for (const auto& [offset, key] : page) {
                    out << ' ' << offset << ' ';
                    block_recipe::WriteHex(out, key);
                }
                out << '\n';
            }
        },
        error);
}

}  // namespace fiberish
