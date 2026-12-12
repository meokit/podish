#include "jit/block_cache_profile.h"
#include "runtime_options.h"
#include "state.h"
#if FIBERCPU_BLOCK_CACHE_PROFILE
#include "jit/block_cache_format.h"
#endif
#if FIBERCPU_AARCH64_BLOCK_CACHE_PROFILE
#include "jit/arm_block_cache_format.h"
#endif

#include <atomic>
#include <limits>

namespace fiberish {
namespace {

void AddWeight(uint64_t& total, uint64_t count) {
    total += std::min(count, std::numeric_limits<uint64_t>::max() - total);
}

#if FIBERCPU_BLOCK_CACHE_PROFILE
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
        cache.generation != generation || !block.IsValid() || block.invalidation_revision != revision ||
        state.mmu.code_cache_flush_pending())
        return {};

    auto key = block_recipe::EncodeKey(plan.Key());
    std::lock_guard lock(profile.mutex);
    profile.live.try_emplace(&block, BlockCacheProfile::Entry{key, &block.ExecCountStorage()});
    cache.has_weighted_profile = true;
    return key;
}
#endif

}  // namespace

#if FIBERCPU_BLOCK_CACHE_PROFILE
void CountBlockCacheProfileEntry(EmuState* state, BasicBlock* block, BasicBlockChainPrefix chain) {
    std::atomic_ref(block->ExecCountStorage()).fetch_add(1, std::memory_order_relaxed);
    if (chain.jit_hot_count > 1) {
        block->chain.jit_hot_count = chain.jit_hot_count - 1;
    } else if (chain.jit_hot_count == 1 && !state->jit_hot_block) {
        block->chain.jit_hot_count = 0;
        state->jit_hot_block = block;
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
            member->end_eip - 1 - guest_page <= mem::PAGE_MASK && member->IsValid())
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
#endif

#if FIBERCPU_AARCH64_BLOCK_CACHE_PROFILE
void CollectHotBlockRecipe(EmuState& state, aarch64::detail::BasicBlock& block, uint16_t weight) {
    namespace arm = aarch64::detail::block_recipe;
    auto& mmu = state.mmu;
    const auto page = block.start_pc() & ~uint64_t{mem::PAGE_MASK};
    const auto stamp = mmu.arm_page_region_stamp(page);
    if (!stamp || stamp->backing != reinterpret_cast<uintptr_t>(block.executable_page)) return;
    auto& profile = *mmu.code_cache().run_options->profile;
    const auto collect = [](const aarch64::detail::BasicBlock& member) -> std::string {
        std::array<char, 2 + arm::kStepBytes * aarch64::detail::BlockMax> key;
        if (!member.IsValid() || !arm::EncodeKey(member, key)) return {};
        return {key.data(), 2 + arm::kStepBytes * member.inst_count()};
    };
    auto key = collect(block);
    if (key.empty()) return;

    block_recipe::PageRecipe members;
    if (profile.same_page) {
        const auto& blocks = *mmu.code_cache().arm_blocks;
        if (const auto found = blocks.pages.find(stamp->backing); found != blocks.pages.end()) {
            // Offset order gives a stable key when the same page loads at another guest VA.
            for (const auto* member : found->second) {
                if (member->start_pc() - page >= mem::PAGE_SIZE ||
                    blocks.Find({stamp->backing, member->start_pc()}) != member)
                    continue;
                if (auto recipe = collect(*member); !recipe.empty())
                    members.emplace_back(member->start_pc() - page, std::move(recipe));
            }
            std::ranges::sort(members);
            const auto duplicate = std::ranges::unique(members, {}, &block_recipe::PageRecipe::value_type::first);
            members.erase(duplicate.begin(), duplicate.end());
            if (members.size() > aarch64::detail::BasicBlock::MaxRegionMembers)
                members.resize(aarch64::detail::BasicBlock::MaxRegionMembers);
        }
    }
    std::lock_guard lock(profile.mutex);
    AddWeight(profile.arm_weights[std::move(key)], weight);
    if (members.size() >= 2) profile.arm_pages.insert(std::move(members));
}
#endif

bool WriteBlockCacheProfile(BlockCacheProfile& profile, const std::string& path, std::string& error) {
    std::map<std::string, uint64_t> weights;
    std::set<block_recipe::PageRecipe> pages;
    std::string header;
    {
        std::lock_guard lock(profile.mutex);
#if FIBERCPU_AARCH64_BLOCK_CACHE_PROFILE
        if (!profile.arm_weights.empty()) {
            weights = profile.arm_weights;
            pages = profile.arm_pages;
            header = aarch64::detail::block_recipe::kProfileVersion;
        }
#endif
#if FIBERCPU_BLOCK_CACHE_PROFILE
        if (!header.empty() && (!profile.retired.empty() || !profile.live.empty())) {
            error = "weighted block profiles require a single guest architecture";
            return false;
        }
        if (header.empty()) {
            header = std::string(block_recipe::kProfileVersion) + ' ' + std::string(block_recipe::kOpIdFingerprint);
            weights = profile.retired;
            for (const auto& [block, entry] : profile.live) AddWeight(weights[entry.recipe], ReadWeight(entry));
            pages = profile.pages;
        }
#else
        if (header.empty()) header = aarch64::detail::block_recipe::kProfileVersion;
#endif
    }

    return block_recipe::WriteCacheFile(
        path,
        [&](std::ostream& out) {
            out << header << '\n';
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
