#pragma once
#include <ankerl/unordered_dense.h>
#include <algorithm>
#include <atomic>
#include <bitset>
#include <cstring>
#include <iostream>
#include <memory>
#include <memory_resource>
#include <new>
#include <optional>
#include <span>
#include <type_traits>
#include <vector>
#include "common.h"
#include "i386/decoder.h"
#include "indirect_branch_cache.h"
#include "mem/block_page_hash_index.h"
#if FIBERCPU_GUEST_AARCH64
#include "aarch64/indirect_branch_cache.h"
#include "mem/arm_mmu.h"
#include "mem/arm_page_table.h"
#endif
#if FIBERCPU_AARCH64_SMP
#include <bit>
#include <mutex>
#include <unordered_map>
#include <unordered_set>
#endif
#include "mem/page_region.h"
#include "mem/tlb.h"
#include "mem/types.h"
#include "runtime_options.h"

namespace fiberish {
namespace mem {
struct CodeCacheState;
}
#if FIBERCPU_BLOCK_CACHE_PROFILE
void RetireBlockCacheProfile(const mem::CodeCacheState& cache);
#endif
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
void RetireArmNativeJit(mem::CodeCacheState& cache);
#endif
#if FIBERCPU_I386_NATIVE_JIT
void RetireI386NativeJit(mem::CodeCacheState& cache);
#endif

struct ArmDirectJit;
struct I386NativeJit;
struct CpuRunOptions;
#if FIBERCPU_WASM_JIT
void WasmJitRetireCodeCache(const mem::CodeCacheState& cache);
#endif
}  // namespace fiberish

namespace fiberish::mem {

// Each L2 chunk describes up to 4 MiB of caller-owned backing.
struct PageTableChunk {
    std::array<HostAddr, 1024> pages{};
    std::array<Property, 1024> permissions{};
};

// Callback Signatures
// We use the same signatures as the original SoftMMU to allow easy integration
using FaultHandler = int (*)(void* opaque, uint32_t addr, int is_write);
using MemHook = void (*)(void* opaque, uint32_t addr, uint32_t size, int is_write, uint64_t val);

// Shared Memory State (Page Tables)
struct PageDirectory {
    std::array<std::unique_ptr<PageTableChunk>, 1024> l1_directory;
};

inline void InitializeInvalidBasicBlock(BasicBlock& block) {
    block.set_start_eip(0);
    block.set_valid(false);
    block.set_inst_count(0);
    block.entry = nullptr;
}

struct BlockCacheKey {
    uintptr_t host_page_base = 0;
    uint32_t guest_eip = 0;

    bool operator==(const BlockCacheKey& other) const = default;
};

struct BlockCacheKeyHash {
    using is_avalanching = void;

    size_t operator()(const BlockCacheKey& key) const noexcept {
        uint64_t hash = static_cast<uint64_t>(key.host_page_base);
        hash ^= static_cast<uint64_t>(key.guest_eip) + 0x9e3779b97f4a7c15ULL;
        hash ^= hash >> 30;
        hash *= 0xbf58476d1ce4e5b9ULL;
        hash ^= hash >> 27;
        hash *= 0x94d049bb133111ebULL;
        hash ^= hash >> 31;
        return static_cast<size_t>(hash);
    }
};

struct HostPageSet {
    static constexpr uint32_t InlineCapacity = 4;

    union Storage {
        std::array<uintptr_t, InlineCapacity> inline_pages;
        uintptr_t* spill;

        Storage() : inline_pages{} {}
    } storage;

    ankerl::unordered_dense::set<uintptr_t> spill_lookup;
    uint32_t count = 0;
    uint32_t capacity = InlineCapacity;

    HostPageSet() = default;

    HostPageSet(const HostPageSet& other) { copy_from(other); }

    HostPageSet& operator=(const HostPageSet& other) {
        if (this != &other) {
            reset();
            copy_from(other);
        }
        return *this;
    }

    HostPageSet(HostPageSet&& other) noexcept { move_from(std::move(other)); }

    HostPageSet& operator=(HostPageSet&& other) noexcept {
        if (this != &other) {
            reset();
            move_from(std::move(other));
        }
        return *this;
    }

    ~HostPageSet() { reset(); }

    [[nodiscard]] bool empty() const { return count == 0; }

    [[nodiscard]] uint32_t size() const { return count; }

    [[nodiscard]] bool contains(uintptr_t page) const {
        if (!is_inline()) return spill_lookup.contains(page);

        const uintptr_t* pages = data();
        for (uint32_t i = 0; i < count; ++i) {
            if (pages[i] == page) return true;
        }
        return false;
    }

    bool push_unique(uintptr_t page) {
        if (page == 0) return false;
        if (!is_inline()) {
            auto [_, inserted] = spill_lookup.emplace(page);
            if (!inserted) return false;
            push_back(page);
            return true;
        }

        if (contains(page)) return false;
        if (count == capacity) {
            grow();
            spill_lookup.emplace(page);
        }
        push_back(page);
        return true;
    }

    [[nodiscard]] uintptr_t operator[](uint32_t index) const { return data()[index]; }

    [[nodiscard]] const uintptr_t* begin() const { return data(); }
    [[nodiscard]] const uintptr_t* end() const { return data() + count; }

private:
    [[nodiscard]] bool is_inline() const { return capacity == InlineCapacity; }

    [[nodiscard]] uintptr_t* data() { return is_inline() ? storage.inline_pages.data() : storage.spill; }

    [[nodiscard]] const uintptr_t* data() const { return is_inline() ? storage.inline_pages.data() : storage.spill; }

    void push_back(uintptr_t page) {
        if (count == capacity) grow();
        data()[count++] = page;
    }

    void grow() {
        const bool was_inline = is_inline();
        const uint32_t new_capacity = capacity * 2;
        const uintptr_t* old_pages = data();
        auto* new_pages = new uintptr_t[new_capacity];
        std::copy_n(old_pages, count, new_pages);
        if (!was_inline) {
            delete[] storage.spill;
        }
        storage.spill = new_pages;
        capacity = new_capacity;
        if (!was_inline) return;

        spill_lookup.clear();
        spill_lookup.reserve(new_capacity);
        for (uint32_t i = 0; i < count; ++i) {
            spill_lookup.emplace(new_pages[i]);
        }
    }

    void reset() {
        if (!is_inline()) delete[] storage.spill;
        storage.inline_pages = {};
        spill_lookup = {};
        count = 0;
        capacity = InlineCapacity;
    }

    void copy_from(const HostPageSet& other) {
        count = other.count;
        capacity = other.capacity;
        if (other.is_inline()) {
            storage.inline_pages = other.storage.inline_pages;
            spill_lookup = {};
            return;
        }

        spill_lookup = other.spill_lookup;
        storage.spill = new uintptr_t[capacity];
        std::copy_n(other.storage.spill, count, storage.spill);
    }

    void move_from(HostPageSet&& other) {
        count = other.count;
        capacity = other.capacity;
        spill_lookup = std::move(other.spill_lookup);
        if (other.is_inline()) {
            storage.inline_pages = other.storage.inline_pages;
        } else {
            storage.spill = other.storage.spill;
        }

        other.storage.inline_pages = {};
        other.spill_lookup = {};
        other.count = 0;
        other.capacity = InlineCapacity;
    }
};

inline constexpr size_t BlockLookupCacheSize = 128;

inline size_t BlockLookupCacheSlot(uintptr_t host_page_base, uint32_t guest_eip) {
    uint64_t hash = static_cast<uint64_t>(host_page_base);
    hash ^= static_cast<uint64_t>(guest_eip) * 0x9e3779b97f4a7c15ULL;
    hash ^= hash >> 32;
    return static_cast<size_t>(hash) & (BlockLookupCacheSize - 1);
}

template <typename BlockT, typename GuestAddress, typename Handler>
class PageRegionCache {
    using Region = PageRegion<BlockT>;
    static_assert(offsetof(Region, members) == 0 && alignof(Region) == Region::MemberMask + 1);

    using Regions = std::vector<std::unique_ptr<Region>>;
    ankerl::unordered_dense::map<GuestAddress, Regions> live_;

    static GuestAddress Start(const BlockT& block) {
        if constexpr (requires { block.start_pc(); })
            return block.start_pc();
        else
            return block.start_eip();
    }

    static GuestAddress End(const BlockT& block) {
        if constexpr (requires { block.end_pc(); })
            return block.end_pc();
        else
            return block.end_eip;
    }

    static bool Overlaps(const Regions& regions, const BlockT& block) {
        const auto start = Start(block);
        const auto end = End(block);
        for (const auto& region : regions) {
            for (const auto* member : std::span(region->members, region->count)) {
                if (start < End(*member) && Start(*member) < end) return true;
            }
        }
        return false;
    }

    static void Restore(const Region& region) {
        for (auto* block : std::span(region.members, region.count)) {
            block->EntryHandler() = block->FirstOp()->handler;
            block->SetRegionContext(nullptr);
        }
    }

public:
    struct Entry {
        GuestAddress address;
        BlockT* block;
        uint16_t revision;
        Handler handler;
    };

    uint64_t invalidation_epoch = 0;

    bool Overlaps(GuestAddress guest_page, const BlockT& block) const {
        const auto page = live_.find(guest_page);
        return page != live_.end() && Overlaps(page->second, block);
    }

    template <typename Validate>
    bool Install(GuestAddress guest_page, std::span<const Entry> members, Validate&& validate) {
        if (members.size() < 2 || members.size() > Region::MaxMembers) return false;
        const auto page = live_.find(guest_page);
        GuestAddress previous = 0;
        size_t count = 0;
        for (const auto& member : members) {
            if ((member.address & ~GuestAddress(PAGE_MASK)) != guest_page || (count && member.address <= previous) ||
                !member.block || !member.handler || !validate(member))
                return false;
            const auto& block = *member.block;
            if (block.invalidation_revision != member.revision || !block.HasRegionContext() || !block.inst_count() ||
                block.RegionContext() || (page != live_.end() && Overlaps(page->second, block)))
                return false;
            previous = member.address;
            ++count;
        }

        // Keep the table address stable when the map reallocates. The scheduler owns
        // publication, so no guest code or callback runs between these stores.
        auto region = std::make_unique<Region>();
        region->guest_page = guest_page;
        for (const auto& member : members) region->members[region->count++] = member.block;
        const auto* table = region.get();
        live_[guest_page].push_back(std::move(region));
        for (const auto& member : members) {
            member.block->SetRegionContext(table);
            member.block->EntryHandler() = member.handler;
        }
        return true;
    }

    void Invalidate(GuestAddress guest_page) {
        const auto region = live_.find(guest_page);
        if (region == live_.end()) return;
        for (const auto& item : region->second) Restore(*item);
        live_.erase(region);
    }

    // All entry points of a compiled region share one executable allocation.
    template <typename Retired>
    void InvalidateRetired(Retired retired) {
        ++invalidation_epoch;
        for (auto it = live_.begin(); it != live_.end();) {
            std::erase_if(it->second, [&](const auto& region) {
                if (!retired(*region->members[0])) return false;
                Restore(*region);
                return true;
            });
            if (it->second.empty())
                it = live_.erase(it);
            else
                ++it;
        }
    }

    void InvalidateAll() {
        ++invalidation_epoch;
        for (const auto& [page, regions] : live_)
            for (const auto& region : regions) Restore(*region);
        live_.clear();
    }
};

struct CodeCacheState {
#if FIBERCPU_AARCH64_SMP
    // Written by this arena's sole executor, read only after the round joins.
    uint64_t last_arm_use = 0;
#endif
    static constexpr size_t kDefaultBlockBudgetBytes = 64ull * 1024ull * 1024ull;

    struct BlockHostPageRef {
        uintptr_t host_page_base = 0;
        uint32_t page_slot = 0;
    };

    struct PageBlockRef {
        uint32_t block_index = 0;
        uint32_t host_page_index = 0;
    };

    struct BlockCacheEntry {
        BlockCacheKey cache_key{};
        BasicBlock* block = nullptr;
        std::vector<BlockHostPageRef> host_pages;
    };

    using PageRegions = PageRegionCache<BasicBlock, uint32_t, HandlerFunc>;
    using PageRegionEntry = PageRegions::Entry;

#if FIBERCPU_GUEST_I386
    using IndirectBranchCache =
        fiberish::IndirectBranchCache<BasicBlock, uint32_t, [](uint32_t eip) { return eip ^ (eip >> 12); }, nullptr>;
#endif

#if FIBERCPU_GUEST_AARCH64
    struct ArmBlockCacheKey {
        uintptr_t host_page_base = 0;
        uint64_t guest_pc = 0;
        bool operator==(const ArmBlockCacheKey&) const = default;
    };

    struct ArmBlocks {
        using BasicBlock = aarch64::detail::BasicBlock;
        // Reuse the host-backing and offset index for each four-GiB slice.
        // Allocate a slice only when it contains a translated block.
        std::array<std::unique_ptr<BlockPageHashIndex<BlockCacheKey>>, (ArmTaskSize >> 32)> index;
        std::vector<BasicBlock*> entries;
        ankerl::unordered_dense::map<uintptr_t, std::vector<BasicBlock*>> pages;
#if FIBERCPU_AARCH64_JIT
        using Regions = PageRegionCache<BasicBlock, uint64_t, aarch64::detail::HandlerFunc>;
        using RegionEntry = Regions::Entry;
        Regions regions;

        bool InstallRegion(uint64_t guest_page, uintptr_t backing, std::span<const RegionEntry> members) {
            if (!regions.Install(guest_page, members, [&](const RegionEntry& member) {
                    if (Find({backing, member.address}) != member.block) return false;
                    const auto& block = *member.block;
                    return block.IsValid() && member.address + 4 * block.inst_count() - 1 <= (guest_page | PAGE_MASK);
                }))
                return false;
            for (const auto& member : members) {
                member.block->header.chain.jit_hot_count = 0;
                member.block->flags &= ~BasicBlock::FastJitFlag;
            }
            return true;
        }
#endif
        struct RecentEntry {
            ArmBlockCacheKey key{};
            BasicBlock* block = nullptr;
        };
        mutable std::array<RecentEntry, BlockLookupCacheSize> recent{};

        static size_t RecentSlot(const ArmBlockCacheKey& key) {
            uint64_t hash = static_cast<uint64_t>(key.host_page_base);
            hash ^= key.guest_pc * 0x9e3779b97f4a7c15ULL;
            hash ^= hash >> 32;
            return static_cast<size_t>(hash) & (BlockLookupCacheSize - 1);
        }

        BasicBlock* Find(const ArmBlockCacheKey& key) const {
            auto& cached = recent[RecentSlot(key)];
            if (cached.block && cached.key == key) return cached.block;
            const auto* slice = index[key.guest_pc >> 32].get();
            if (!slice) return nullptr;
            const auto* entry = slice->find({key.host_page_base, static_cast<uint32_t>(key.guest_pc)});
            if (!entry) return nullptr;
            auto* block = entries[*entry];
            cached = {key, block};
            return block;
        }

        void Insert(BasicBlock* block, const ArmBlockCacheKey& key) {
            auto& slice = index[key.guest_pc >> 32];
            if (!slice) slice = std::make_unique<BlockPageHashIndex<BlockCacheKey>>();
            auto [entry, inserted] = slice->try_emplace({key.host_page_base, static_cast<uint32_t>(key.guest_pc)},
                                                        static_cast<uint32_t>(entries.size()));
            if (inserted)
                entries.push_back(block);
            else
                entries[*entry] = block;
            pages[key.host_page_base].push_back(block);
            recent[RecentSlot(key)] = {key, block};
        }

        bool Invalidate(uintptr_t host_page) {
            const auto page = pages.find(host_page);
            if (page == pages.end()) return false;
#if FIBERCPU_AARCH64_JIT
            ++regions.invalidation_epoch;
#endif
            for (auto* block : page->second) {
#if FIBERCPU_AARCH64_JIT
                if (block->RegionContext()) regions.Invalidate(block->start_pc() & ~PAGE_MASK);
#endif
                block->Invalidate();
            }
            pages.erase(page);
            return true;
        }

        void InvalidateAll() {
#if FIBERCPU_AARCH64_JIT
            regions.InvalidateAll();
#endif
            for (auto* block : entries) block->Invalidate();
        }
    };
#endif

    size_t AllocatedBlockCount() const {
#if FIBERCPU_GUEST_AARCH64
        return all_blocks.size() + arm_block_allocations;
#else
        return all_blocks.size();
#endif
    }

    size_t CachedPageCount() const {
#if FIBERCPU_GUEST_AARCH64
        if (arm_blocks) return page_to_blocks.size() + arm_blocks->pages.size();
#endif
        return page_to_blocks.size();
    }

    // Destroy the accounting charge after the block pool and its indexes,
    // so concurrent allocations cannot spend bytes still in a retired pool.
    struct GlobalCharge {
        std::shared_ptr<GlobalBlockCacheBudget> budget;
        size_t bytes = 0;
        ~GlobalCharge() {
            if (budget && bytes) budget->Release(bytes);
        }
    } global_charge;
    std::pmr::monotonic_buffer_resource block_pool;
    BlockPageHashIndex<BlockCacheKey> block_cache;
    std::vector<BlockCacheEntry> block_entries;
    std::vector<BasicBlock*> all_blocks;
    BasicBlock dummy_invalid_block;
    ankerl::unordered_dense::map<uintptr_t, std::vector<PageBlockRef>> page_to_blocks;
    std::unique_ptr<PageRegions> page_regions;
    size_t requested_block_bytes = 0;
    size_t block_budget_bytes = kDefaultBlockBudgetBytes;
    uint64_t flush_count = 0;
    uint64_t generation = 0;
    uint64_t reset_request_epoch = 0;
    uint64_t native_jit_generation = 0;
    bool pending_flush = false;
    bool pending_budget_flush = false;
    bool has_weighted_profile = false;
    std::shared_ptr<const CpuRunOptions> run_options;
#if FIBERCPU_I386_NATIVE_JIT
    std::shared_ptr<I386NativeJit> i386_native_jit;
#endif
#if FIBERCPU_GUEST_I386
    std::unique_ptr<IndirectBranchCache> indirect_targets;
#endif
#if FIBERCPU_GUEST_AARCH64
    std::unique_ptr<ArmBlocks> arm_blocks;
    std::unique_ptr<aarch64::detail::IndirectBranchCache> arm_indirect_targets;
    size_t arm_block_allocations = 0;
#if FIBERCPU_BROWSER_BOOT_PROFILE
    unsigned last_block_size = 0;
#endif
#if FIBERCPU_AARCH64_JIT
    std::shared_ptr<ArmDirectJit> arm_direct_jit;
#endif
#endif

#if FIBERCPU_BROWSER_SMP
    const BrowserLane* browser_owner = nullptr;
#endif
    CodeCacheState() { InitializeInvalidBasicBlock(dummy_invalid_block); }
    ~CodeCacheState() {
#if FIBERCPU_BROWSER_SMP && FIBERCPU_AARCH64_WASM_JIT
        // Worker table ownership must end before the decoded block pool goes away.
        if (arm_blocks) arm_blocks->InvalidateAll();
#endif
#if FIBERCPU_BLOCK_CACHE_PROFILE
        if (has_weighted_profile) RetireBlockCacheProfile(*this);
#endif
#if FIBERCPU_WASM_JIT && FIBERCPU_GUEST_I386
        WasmJitRetireCodeCache(*this);
#endif
    }

    void InvalidateBlock(BasicBlock& block) {
        if (page_regions) page_regions->Invalidate(block.start_eip() & ~uint32_t(PAGE_MASK));
        block.Invalidate();
    }

    void InvalidateAll() {
#if FIBERCPU_GUEST_I386
        indirect_targets.reset();
#endif
#if FIBERCPU_GUEST_AARCH64
        // A reset requested during execution still has a live RunFrame.
        if (arm_indirect_targets) arm_indirect_targets->Clear();
        if (arm_blocks) {
            arm_blocks->InvalidateAll();
            arm_blocks.reset();
        }
#endif
        if (page_regions) page_regions->InvalidateAll();
        for (auto& entry : block_entries) {
            if (entry.block != nullptr) entry.block->Invalidate();
        }
        block_cache.clear();
        block_entries.clear();
        page_to_blocks.clear();
    }

    void ResetReachability() { InvalidateAll(); }

    void HardResetReleaseAll(uint64_t generation_increment = 1, uint64_t flush_count_increment = 0) {
        const size_t preserved_budget_bytes = block_budget_bytes;
        const uint64_t next_flush_count = flush_count + flush_count_increment;
        const uint64_t next_generation = generation + generation_increment;
        const uint64_t next_reset_request_epoch = reset_request_epoch;
        auto preserved_run_options = run_options;
#if FIBERCPU_BROWSER_SMP
        const auto* preserved_owner = browser_owner;
#endif

        this->~CodeCacheState();
        new (this) CodeCacheState();
        block_budget_bytes = preserved_budget_bytes;
        flush_count = next_flush_count;
        generation = next_generation;
        reset_request_epoch = next_reset_request_epoch;
        run_options = std::move(preserved_run_options);
#if FIBERCPU_BROWSER_SMP
        browser_owner = preserved_owner;
#endif
    }

    void SetBlockBudgetBytes(size_t bytes) { block_budget_bytes = bytes == 0 ? kDefaultBlockBudgetBytes : bytes; }

    [[nodiscard]] bool ShouldFlushForAllocation(size_t alloc_size) const {
        if (block_budget_bytes == 0) return false;
        return alloc_size > std::numeric_limits<size_t>::max() - requested_block_bytes ||
               requested_block_bytes + alloc_size > block_budget_bytes;
    }

    void NoteAllocatedBlockBytes(size_t alloc_size) {
        if (alloc_size > std::numeric_limits<size_t>::max() - requested_block_bytes) {
            requested_block_bytes = std::numeric_limits<size_t>::max();
            return;
        }

        requested_block_bytes += alloc_size;
    }

    // Caller has already checked the per-cache budget. A failed global
    // reservation never allocates; the interpreter takes its scalar fallback
    // and returns CachePressure so the owner can reclaim at a safe point.
    void* AllocateBlockStorage(size_t size, size_t alignment) {
        auto global = run_options ? run_options->global_block_cache : nullptr;
        if (global && !global->TryReserve(size)) return nullptr;
        GlobalCharge reservation{global, global ? size : 0};
        void* storage = block_pool.allocate(size, alignment);
        if (global) {
            global_charge.budget = std::move(global);
            global_charge.bytes += size;
            reservation.bytes = 0;
        }
        NoteAllocatedBlockBytes(size);
        return storage;
    }

    void RememberAllocatedBlock(BasicBlock* block) {
        if (block != nullptr) all_blocks.push_back(block);
    }

    BasicBlock* LookupBlock(const BlockCacheKey& key) {
        return const_cast<BasicBlock*>(std::as_const(*this).LookupBlock(key));
    }

    const BasicBlock* LookupBlock(const BlockCacheKey& key) const {
        const auto* index = block_cache.find(key);
        return index ? block_entries[*index].block : nullptr;
    }

#if FIBERCPU_BLOCK_COMPILATION
    bool InstallPageRegion(uint32_t guest_page, uintptr_t host_page, std::span<const PageRegionEntry> members) {
        if (!page_regions) return false;
        return page_regions->Install(guest_page, members, [&](const PageRegionEntry& member) {
            const auto* index = block_cache.find(BlockCacheKey{host_page, member.address});
            if (!index) return false;
            const auto& entry = block_entries[*index];
            if (entry.block != member.block || entry.host_pages.size() != 1 ||
                entry.host_pages.front().host_page_base != host_page)
                return false;
            const auto& block = *entry.block;
            return block.IsValid() && block.start_eip() == member.address && block.entry &&
                   block.end_eip > member.address && ((block.end_eip - 1) & ~PAGE_MASK) == guest_page;
        });
    }
#endif

    void EnsureBlockHostPagesRegistered(const BlockCacheKey& cache_key, const HostPageSet& host_page_bases,
                                        HostPageSet* affected_host_pages = nullptr) {
        const auto* index = block_cache.find(cache_key);
        if (!index) return;
        auto& entry = block_entries[*index];
        if (!entry.host_pages.empty()) return;
        RegisterBlockHostPages(*index, host_page_bases);
        if (affected_host_pages) {
            for (uintptr_t host_page_base : host_page_bases) {
                affected_host_pages->push_unique(host_page_base);
            }
        }
    }

    void RegisterBlockHostPages(uint32_t block_index, const HostPageSet& host_page_bases) {
        auto& entry = block_entries[block_index];
        entry.host_pages.resize(host_page_bases.size());
        for (uint32_t i = 0; i < host_page_bases.size(); ++i) {
            const uintptr_t host_page_base = host_page_bases[i];
            auto& page_refs = page_to_blocks[host_page_base];
            const uint32_t page_slot = static_cast<uint32_t>(page_refs.size());
            page_refs.push_back(PageBlockRef{block_index, i});
            entry.host_pages[i] = BlockHostPageRef{host_page_base, page_slot};
        }
    }

    void RemoveBlockHostPagesByIndex(uint32_t block_index, HostPageSet* affected_host_pages = nullptr) {
        auto& entry = block_entries[block_index];
        for (int32_t i = static_cast<int32_t>(entry.host_pages.size()) - 1; i >= 0; --i) {
            const auto host_page_ref = entry.host_pages[static_cast<size_t>(i)];
            if (affected_host_pages) {
                affected_host_pages->push_unique(host_page_ref.host_page_base);
            }
            auto page_it = page_to_blocks.find(host_page_ref.host_page_base);
            if (page_it == page_to_blocks.end()) continue;

            auto& page_refs = page_it->second;
            const uint32_t remove_slot = host_page_ref.page_slot;
            if (remove_slot >= page_refs.size()) continue;

            const uint32_t last_slot = static_cast<uint32_t>(page_refs.size() - 1);
            if (remove_slot != last_slot) {
                const PageBlockRef moved_ref = page_refs[last_slot];
                page_refs[remove_slot] = moved_ref;
                block_entries[moved_ref.block_index].host_pages[moved_ref.host_page_index].page_slot = remove_slot;
            }

            page_refs.pop_back();
            if (page_refs.empty()) {
                page_to_blocks.erase(page_it);
            }
        }

        entry.host_pages.clear();
    }

    void RemoveBlockHostPages(const BlockCacheKey& cache_key, HostPageSet* affected_host_pages = nullptr) {
        if (const auto* index = block_cache.find(cache_key)) {
            RemoveBlockHostPagesByIndex(*index, affected_host_pages);
        }
    }

    void FixupMovedBlockIndex(uint32_t block_index) {
        auto& entry = block_entries[block_index];
        for (uint32_t i = 0; i < entry.host_pages.size(); ++i) {
            const auto host_page_ref = entry.host_pages[i];
            auto page_it = page_to_blocks.find(host_page_ref.host_page_base);
            if (page_it == page_to_blocks.end()) continue;

            auto& page_refs = page_it->second;
            if (host_page_ref.page_slot >= page_refs.size()) continue;

            auto& page_ref = page_refs[host_page_ref.page_slot];
            page_ref.block_index = block_index;
            page_ref.host_page_index = i;
        }
    }

    BasicBlock* CacheDecodedBlock(const BlockCacheKey& cache_key, const HostPageSet& host_page_bases, BasicBlock* block,
                                  HostPageSet* affected_host_pages = nullptr) {
        auto [index, inserted] = block_cache.try_emplace(cache_key, static_cast<uint32_t>(block_entries.size()));
        if (inserted) {
            block_entries.push_back(BlockCacheEntry{cache_key, block, {}});
        } else {
            auto& entry = block_entries[*index];
            BasicBlock* existing = entry.block;
            if (existing != nullptr && existing->IsValid() && existing != block) {
                if (affected_host_pages) {
                    for (uintptr_t host_page_base : host_page_bases) {
                        affected_host_pages->push_unique(host_page_base);
                    }
                }
                return existing;
            }

            entry.block = block;
            RemoveBlockHostPagesByIndex(*index, affected_host_pages);
        }

        RegisterBlockHostPages(*index, host_page_bases);
        if (affected_host_pages) {
            for (uintptr_t host_page_base : host_page_bases) {
                affected_host_pages->push_unique(host_page_base);
            }
        }
        return block;
    }

    void EraseBlock(const BlockCacheKey& cache_key, HostPageSet* affected_host_pages = nullptr) {
        const auto* index = block_cache.find(cache_key);
        if (!index) return;

        const uint32_t block_index = *index;
        auto& entry = block_entries[block_index];
        if (entry.block != nullptr) {
            if (page_regions) ++page_regions->invalidation_epoch;
            InvalidateBlock(*entry.block);
        }

        RemoveBlockHostPagesByIndex(block_index, affected_host_pages);
        block_cache.erase(cache_key);

        const uint32_t last_index = static_cast<uint32_t>(block_entries.size() - 1);
        if (block_index != last_index) {
            const BlockCacheKey moved_key = block_entries[last_index].cache_key;
            block_entries[block_index] = std::move(block_entries[last_index]);
            if (auto* moved_index = block_cache.find(moved_key)) {
                *moved_index = block_index;
            }
            FixupMovedBlockIndex(block_index);
        }

        block_entries.pop_back();
    }

    void InvalidateHostPage(uintptr_t host_page_base, HostPageSet* affected_host_pages = nullptr) {
#if FIBERCPU_GUEST_AARCH64
        if (arm_blocks && arm_blocks->Invalidate(host_page_base) && affected_host_pages)
            affected_host_pages->push_unique(host_page_base);
#endif
        if (page_regions && page_to_blocks.contains(host_page_base)) ++page_regions->invalidation_epoch;
        while (true) {
            auto it = page_to_blocks.find(host_page_base);
            if (it == page_to_blocks.end() || it->second.empty()) return;

            const PageBlockRef block_ref = it->second.back();
            auto& entry = block_entries[block_ref.block_index];
            if (entry.block != nullptr) {
                InvalidateBlock(*entry.block);
            }
            RemoveBlockHostPagesByIndex(block_ref.block_index, affected_host_pages);
        }
    }

    void InvalidateHostPages(const HostPageSet& host_page_bases, HostPageSet* affected_host_pages = nullptr) {
        for (uintptr_t host_page_base : host_page_bases) {
            InvalidateHostPage(host_page_base, affected_host_pages);
        }
    }

    size_t CountValidBlocks() const {
        size_t count = 0;
#if FIBERCPU_GUEST_AARCH64
        if (arm_blocks)
            for (const auto* block : arm_blocks->entries) count += block->IsValid();
#endif
        for (const auto& entry : block_entries) {
            if (entry.block && entry.block->IsValid()) {
                count++;
            }
        }
        return count;
    }
};

struct MmuCore {
    struct GuestPageSet {
        static constexpr uint32_t InlineCapacity = 2;

        union Storage {
            std::array<uint32_t, InlineCapacity> inline_pages;
            uint32_t* spill;

            Storage() : inline_pages{} {}
        } storage;

        uint32_t size = 0;
        uint32_t capacity = InlineCapacity;

        GuestPageSet() = default;

        GuestPageSet(const GuestPageSet& other) { copy_from(other); }

        GuestPageSet& operator=(const GuestPageSet& other) {
            if (this != &other) {
                reset();
                copy_from(other);
            }
            return *this;
        }

        GuestPageSet(GuestPageSet&& other) noexcept { move_from(std::move(other)); }

        GuestPageSet& operator=(GuestPageSet&& other) noexcept {
            if (this != &other) {
                reset();
                move_from(std::move(other));
            }
            return *this;
        }

        ~GuestPageSet() { reset(); }

        [[nodiscard]] bool empty() const { return size == 0; }

        [[nodiscard]] bool contains(uint32_t page) const {
            const uint32_t* pages = data();
            for (uint32_t i = 0; i < size; ++i) {
                if (pages[i] == page) return true;
            }
            return false;
        }

        bool push_unique(uint32_t page) {
            if (contains(page)) return false;
            push_back(page);
            return true;
        }

        bool erase(uint32_t page) {
            uint32_t* pages = data();
            for (uint32_t i = 0; i < size; ++i) {
                if (pages[i] != page) continue;
                pages[i] = pages[size - 1];
                --size;
                return true;
            }
            return false;
        }

        [[nodiscard]] const uint32_t* begin() const { return data(); }
        [[nodiscard]] const uint32_t* end() const { return data() + size; }

    private:
        [[nodiscard]] bool is_inline() const { return capacity == InlineCapacity; }

        [[nodiscard]] uint32_t* data() { return is_inline() ? storage.inline_pages.data() : storage.spill; }

        [[nodiscard]] const uint32_t* data() const { return is_inline() ? storage.inline_pages.data() : storage.spill; }

        void push_back(uint32_t page) {
            if (size == capacity) grow();
            data()[size++] = page;
        }

        void grow() {
            const uint32_t new_capacity = capacity * 2;
            auto* new_pages = new uint32_t[new_capacity];
            std::copy_n(data(), size, new_pages);
            if (!is_inline()) delete[] storage.spill;
            storage.spill = new_pages;
            capacity = new_capacity;
        }

        void reset() {
            if (!is_inline()) delete[] storage.spill;
            storage.inline_pages = {};
            size = 0;
            capacity = InlineCapacity;
        }

        void copy_from(const GuestPageSet& other) {
            size = other.size;
            capacity = other.capacity;
            if (other.is_inline()) {
                storage.inline_pages = other.storage.inline_pages;
                return;
            }

            storage.spill = new uint32_t[capacity];
            std::copy_n(other.storage.spill, size, storage.spill);
        }

        void move_from(GuestPageSet&& other) {
            size = other.size;
            capacity = other.capacity;
            if (other.is_inline()) {
                storage.inline_pages = other.storage.inline_pages;
            } else {
                storage.spill = other.storage.spill;
            }

            other.storage.inline_pages = {};
            other.size = 0;
            other.capacity = InlineCapacity;
        }
    };

    std::atomic<uint32_t> ref_count{1};
    std::unique_ptr<PageDirectory> page_directory;
    uintptr_t identity = 0;
    uint32_t state_flags = 0;
    CodeCacheState code_cache;
    std::atomic<uint64_t> last_block_cache_use{0};
    // Execution is serialized by the host scheduler. Callback-time cache resets
    // may invalidate reachability, but must not release this core's block pool.
    bool execution_active = false;
#if FIBERCPU_I386_SMP
    std::atomic<unsigned> i386_executors{0};
    static constexpr int kMaxI386VirtualCpus = 64;
    struct I386LaneCodeCache {
        std::unique_ptr<CodeCacheState> cache;
        std::atomic_flag owned{};
    };
    std::array<I386LaneCodeCache, kMaxI386VirtualCpus> i386_lane_code_caches;
    int i386_lane_count = 0;  // Configured only while the owner has joined all slices.
#endif
#if FIBERCPU_AARCH64_SMP
    std::atomic<unsigned> arm_executors{0};
    static constexpr int kMaxArmVirtualCpus = 64;
    struct ArmLaneCodeCache {
        std::unique_ptr<CodeCacheState> state;
        uint64_t seen = 0;
    };
    std::array<ArmLaneCodeCache, kMaxArmVirtualCpus> arm_lane_code_caches;
    int arm_parallel_cache_lanes = 0;
    std::size_t arm_parallel_cache_budget = 0;
    std::size_t arm_exclusive_lane_budget = 0;
    struct ArmCodeShootdowns {
        // Each summary covers one complete revolution of the precise ring.
        // Rotate them so a long-lived address space cannot saturate forever.
        std::array<uintptr_t, 4096> backings{};
        static constexpr size_t SummarySegments = 8;
        using Summary = std::array<std::array<uint64_t, 512>, SummarySegments>;
        std::unique_ptr<Summary> summary;
        uint64_t last_full_reset = 0;
        bool has_full_reset = false;

        static uint64_t Hash(uintptr_t backing) {
            uint64_t value = static_cast<uint64_t>(backing) >> PAGE_SHIFT;
            value ^= value >> 30;
            value *= 0xbf58476d1ce4e5b9ULL;
            value ^= value >> 27;
            value *= 0x94d049bb133111ebULL;
            return value ^ (value >> 31);
        }

        static void AddToSummary(std::array<uint64_t, 512>& segment, uintptr_t backing) {
            if (!backing) return;
            const uint64_t hash = Hash(backing);
            for (unsigned shift : {0u, 16u, 32u, 48u}) {
                const auto bit = (hash >> shift) & 32767;
                segment[bit >> 6] |= uint64_t{1} << (bit & 63);
            }
        }

        void Record(uintptr_t backing) {
            if (!backing) {
                last_full_reset = sequence;
                has_full_reset = true;
            }
            // No reader can overflow until the first wrap. Seed the first
            // summary from the exact ring at that point.
            if (!summary && sequence < backings.size()) return;
            if (!summary) {
                summary = std::make_unique<Summary>();
                for (auto page : backings) AddToSummary((*summary)[0], page);
            }
            auto& segment = (*summary)[(sequence / backings.size()) % SummarySegments];
            if (sequence % backings.size() == 0) segment.fill(0);
            AddToSummary(segment, backing);
        }

        bool MayContain(uintptr_t backing, uint64_t first, uint64_t last) const {
            const uint64_t hash = Hash(backing);
            for (uint64_t n = first; n <= last; ++n) {
                const auto& segment = (*summary)[n % SummarySegments];
                bool match = true;
                for (unsigned shift : {0u, 16u, 32u, 48u}) {
                    const auto bit = (hash >> shift) & 32767;
                    if (!(segment[bit >> 6] & (uint64_t{1} << (bit & 63)))) {
                        match = false;
                        break;
                    }
                }
                if (match) return true;
            }
            return false;
        }
#if FIBERCPU_BROWSER_BOOT_PROFILE
        // Shadow history is diagnostic only. It never changes the real invalidation decision.
        static constexpr size_t HistoryLimit = 32768;
        std::vector<uintptr_t> history;
#endif
        uint64_t sequence = 0;
        uint64_t serial_seen = 0;
    } arm_code_shootdowns;
    struct ArmFaultPages {
        static constexpr size_t kCapacity = 1024;
        std::atomic<bool> pending{false};
        std::mutex lock;
        size_t reserved_alias_capacity = 0;
        std::unique_ptr<ArmPageTable> prepared_paths;
        // References to entries survive growth. Only the owner erases them,
        // after joining every lane that could have borrowed an entry.
        std::unordered_map<uint64_t, ArmPageTable::Entry> entries;
        // Promotion has alias-index capacity for one VA per staged backing.
        std::unordered_set<HostAddr> resident_file_backings;
    } arm_fault_pages;
#endif
    bool IsExecutionActive() const {
#if FIBERCPU_I386_SMP
        if (i386_executors.load(std::memory_order_relaxed)) return true;
#endif
#if FIBERCPU_AARCH64_SMP
        if (arm_executors.load(std::memory_order_relaxed)) return true;
#endif
        return execution_active;
    }
    struct HostPageAliases {
        uint32_t exec_count = 0;
#if FIBERCPU_AARCH64_SMP || FIBERCPU_I386_SMP
        uint32_t write_count = 0;
#endif
        GuestPageSet guest_pages;
    };
    struct RuntimeTlbShootdownRing {
        static constexpr size_t kCapacity = 1024;

        std::array<uint32_t, kCapacity> guest_pages{};
        uint64_t write_seq = 0;
    };
    ankerl::unordered_dense::map<uintptr_t, HostPageAliases> host_page_aliases;
#if FIBERCPU_I386_PRIVATE_CLAIMS
    // Owner-created sparse table. Zero denotes a permanently shared address.
    // Retirements survive remapping and pool address reuse in this core.
    static constexpr size_t kI386ClaimLimit = 16'384;
    ankerl::unordered_dense::map<uintptr_t, uint64_t> i386_private_claims;
    size_t i386_live_claims = 0;
    size_t i386_unaligned_views = 0;
    [[nodiscard]] bool HasI386Claim(uintptr_t backing) const {
        const auto it = i386_private_claims.find(backing);
        return it != i386_private_claims.end() && it->second != 0;
    }
#endif
    RuntimeTlbShootdownRing runtime_tlb_shootdown_ring;
#if FIBERCPU_GUEST_AARCH64
    // When page_directory is active, retain only the ARM-only high mappings.
    std::unique_ptr<ArmPageTable> arm_pages;
#endif
};

class Mmu {
public:
#if defined(__clang__) || defined(__GNUC__)
#pragma GCC diagnostic push
#pragma GCC diagnostic ignored "-Winvalid-offsetof"
#endif
    static constexpr size_t ReadTlbOffset() { return offsetof(Mmu, tlb) + offsetof(SoftTlb, read_tlb); }
    static constexpr size_t WriteTlbOffset() { return offsetof(Mmu, tlb) + offsetof(SoftTlb, write_tlb); }
#if defined(__clang__) || defined(__GNUC__)
#pragma GCC diagnostic pop
#endif

    // Fast non-owning alias for access paths.
    PageDirectory* page_dir = nullptr;

private:
    MmuCore* core_ = nullptr;
    // Core that an execve replaced while a native run was active. Kept alive
    // (and marked non-executing) until that run unwinds, so translated blocks
    // still on the host stack remain readable.
    MmuCore* deferred_exec_core_ = nullptr;
    SoftTlb tlb;
    struct BlockLookupCacheEntry {
        uintptr_t host_page_base = 0;
        uint32_t guest_eip = 0;
        BasicBlock* block = nullptr;
    };
    mutable std::array<BlockLookupCacheEntry, BlockLookupCacheSize> block_lookup_cache{};
    mutable uint64_t seen_code_cache_generation_ = 0;
    uint64_t runtime_tlb_read_seq = 0;
    uint64_t runtime_tlb_publish_begin_seq = 0;
    uint32_t runtime_tlb_publish_batch_depth = 0;

    // Callbacks
    FaultHandler fault_handler = nullptr;
    void* fault_opaque = nullptr;

    MemHook mem_hook = nullptr;
    void* mem_hook_opaque = nullptr;

    // SMC Callback: Called when writing to an Executable Page
    using SmcHandler = void (*)(void* opaque, uint32_t addr);
    SmcHandler smc_handler = nullptr;
    void* smc_opaque = nullptr;

#if FIBERCPU_I386_SMP
    MmuCore::I386LaneCodeCache* i386_lane_cache_ = nullptr;
    bool i386_tlb_is_parallel_ = false;
    bool i386_direct_data_ = false;

    [[nodiscard]] bool i386_raw_data_tag(GuestAddr address, bool write) const {
        const size_t idx = (address >> PAGE_SHIFT) & TLB_INDEX_MASK;
        const auto& entry = write ? tlb.write_tlb[idx] : tlb.read_tlb[idx];
        return (write ? entry.WriteTag() : entry.ReadTag()) == (address & ~PAGE_MASK);
    }

    void invalidate_i386_parallel_code(const HostPageSet& backings) {
        if (!core_ || !core_->i386_lane_count || backings.empty()) return;
        assert(!i386_lane_cache_ && !core_->i386_executors.load(std::memory_order_relaxed));
        for (int lane = 0; lane < core_->i386_lane_count; ++lane)
            if (auto& cache = core_->i386_lane_code_caches[lane].cache) cache->InvalidateHostPages(backings);
    }

    void invalidate_i386_parallel_code(uintptr_t backing) {
        if (!core_ || !core_->i386_lane_count) return;
        HostPageSet backings;
        backings.push_unique(backing);
        invalidate_i386_parallel_code(backings);
    }
#endif

#if FIBERCPU_AARCH64_SMP
    // Parallel slices use a cache owned by their host vCPU lane. Embedders
    // without a scheduler lane can still run with a private engine cache.
    // Solo slices can share the core's cache while all other vCPUs are idle.
    std::unique_ptr<CodeCacheState> arm_cache_;
    std::unique_ptr<CodeCacheState> deferred_arm_cache_;
    MmuCore* active_arm_core_ = nullptr;
    uintptr_t arm_cache_identity_ = 0;
    uint64_t arm_code_seen_ = 0;
    bool arm_private_code_cache_ = true;
    int arm_cache_lane_ = -1;
    int arm_cache_lane_count_ = 0;

    CodeCacheState& arm_code_cache();
    [[nodiscard]] size_t arm_lane_block_budget(int lane, int lane_count) const;
    uint64_t& arm_code_shootdown_cursor();
    void sync_arm_code_shootdowns();
    void publish_arm_code_shootdown(uintptr_t backing);
    void invalidate_arm_code_backings(const HostPageSet& backings);
#endif

public:
    class RuntimeTlbPublishBatchScope {
    public:
        explicit RuntimeTlbPublishBatchScope(Mmu* mmu) : mmu_(mmu) {
            if (mmu_ != nullptr) mmu_->begin_runtime_tlb_publish_batch();
        }

        RuntimeTlbPublishBatchScope(const RuntimeTlbPublishBatchScope&) = delete;
        RuntimeTlbPublishBatchScope& operator=(const RuntimeTlbPublishBatchScope&) = delete;

        RuntimeTlbPublishBatchScope(RuntimeTlbPublishBatchScope&& other) noexcept : mmu_(other.mmu_) {
            other.mmu_ = nullptr;
        }

        RuntimeTlbPublishBatchScope& operator=(RuntimeTlbPublishBatchScope&& other) noexcept {
            if (this == &other) return *this;
            if (mmu_ != nullptr) mmu_->end_runtime_tlb_publish_batch();
            mmu_ = other.mmu_;
            other.mmu_ = nullptr;
            return *this;
        }

        ~RuntimeTlbPublishBatchScope() {
            if (mmu_ != nullptr) mmu_->end_runtime_tlb_publish_batch();
        }

    private:
        Mmu* mmu_ = nullptr;
    };

    void remove_host_page_alias(GuestAddr guest_page, HostAddr page, Property perms
#if FIBERCPU_I386_PRIVATE_CLAIMS
                                ,
                                bool keep_i386_claim = false
#endif
    ) {
        if (!core_ || !page) return;

        auto it = core_->host_page_aliases.find(reinterpret_cast<uintptr_t>(page));
        if (it == core_->host_page_aliases.end()) return;

        auto& guest_pages = it->second.guest_pages;
        guest_pages.erase(guest_page);
        if (has_property(perms, Property::Exec) && it->second.exec_count > 0) it->second.exec_count--;
#if FIBERCPU_AARCH64_SMP || FIBERCPU_I386_SMP
        if (has_property(perms, Property::Write) && it->second.write_count > 0) it->second.write_count--;
#endif
#if FIBERCPU_I386_PRIVATE_CLAIMS
        if (core_->page_directory && (reinterpret_cast<uintptr_t>(page) & PAGE_MASK)) --core_->i386_unaligned_views;
        if (guest_pages.empty() && !keep_i386_claim) retire_i386_claim(page);
#endif
        if (guest_pages.empty()) core_->host_page_aliases.erase(it);
    }

    void add_host_page_alias(GuestAddr guest_page, HostAddr page, Property perms) {
        if (!core_ || !page) return;

        auto& state = core_->host_page_aliases[reinterpret_cast<uintptr_t>(page)];
#if FIBERCPU_I386_PRIVATE_CLAIMS
        if (core_->page_directory && (reinterpret_cast<uintptr_t>(page) & PAGE_MASK)) ++core_->i386_unaligned_views;
#endif
        state.guest_pages.push_unique(guest_page);
        if (has_property(perms, Property::Exec)) state.exec_count++;
#if FIBERCPU_AARCH64_SMP || FIBERCPU_I386_SMP
        if (has_property(perms, Property::Write)) state.write_count++;
#endif
    }

    [[nodiscard]] bool host_page_has_live_blocks(HostAddr page) const {
        if (!core_ || page == nullptr) return false;

        const auto base = reinterpret_cast<uintptr_t>(page);
#if FIBERCPU_GUEST_AARCH64
        if (core_->code_cache.arm_blocks && core_->code_cache.arm_blocks->pages.contains(base)) return true;
#endif
        auto it = core_->code_cache.page_to_blocks.find(base);
        return it != core_->code_cache.page_to_blocks.end() && !it->second.empty();
    }

    void refresh_smc_armed_for_host_page(HostAddr page) {
        if (!core_ || page == nullptr) return;

#if FIBERCPU_GUEST_AARCH64
        if (has_arm_address_space()) {
            refresh_arm_smc_armed_for_host_page(page);
            return;
        }
#endif
        auto* dir = current_page_directory();
        if (!dir) return;

        auto it = core_->host_page_aliases.find(reinterpret_cast<uintptr_t>(page));
        if (it == core_->host_page_aliases.end()) return;

        const bool arm_write_slow = it->second.exec_count != 0 &&
#if FIBERCPU_I386_SMP
                                    (core_->i386_lane_count || host_page_has_live_blocks(page));
#else
                                    host_page_has_live_blocks(page);
#endif
        // Keep the page-table bit as the single source of truth for write-fast-path
        // eligibility so read-path refill never needs to consult alias metadata.
        for (uint32_t guest_page : it->second.guest_pages) {
            const uint32_t l1_idx = guest_page >> 22;
            const uint32_t l2_idx = (guest_page >> 12) & 0x3FF;
            auto& chunk = dir->l1_directory[l1_idx];
            if (!chunk || chunk->pages[l2_idx] != page) continue;

            const auto old_perms = chunk->permissions[l2_idx];
            auto perms = old_perms & ~Property::ForceWriteSlow;
            const bool is_write_alias = has_property(perms, Property::Write);
            if (arm_write_slow && is_write_alias) perms = perms | Property::ForceWriteSlow;

            if (old_perms == perms) continue;
            chunk->permissions[l2_idx] = perms;
            if (!is_write_alias) continue;
            tlb.flush_page(guest_page);
            publish_runtime_tlb_flush_deduped(guest_page);
        }
    }

    void refresh_smc_armed_for_host_pages(const HostPageSet& host_page_bases) {
        for (uintptr_t host_page_base : host_page_bases) {
            refresh_smc_armed_for_host_page(reinterpret_cast<HostAddr>(host_page_base));
        }
    }

    void refresh_smc_armed_for_requested_and_affected_host_pages(const HostPageSet& requested_host_pages,
                                                                 const HostPageSet& affected_host_pages) {
        for (uintptr_t host_page_base : requested_host_pages) {
            refresh_smc_armed_for_host_page(reinterpret_cast<HostAddr>(host_page_base));
        }

        for (uintptr_t host_page_base : affected_host_pages) {
            if (requested_host_pages.contains(host_page_base)) continue;
            refresh_smc_armed_for_host_page(reinterpret_cast<HostAddr>(host_page_base));
        }
    }

    void invalidate_code_before_permission_change([[maybe_unused]] HostAddr page, [[maybe_unused]] Property old_perms,
                                                  [[maybe_unused]] Property new_perms) {
#if FIBERCPU_I386_SMP
        if (page && core_->i386_lane_count && has_property(old_perms, Property::Exec) &&
            (old_perms & (Property::Exec | Property::Write)) != (new_perms & (Property::Exec | Property::Write))) {
            const auto backing = reinterpret_cast<uintptr_t>(page);
            invalidate_code_cache_host_pages(&backing, 1);
            return;
        }
#endif
#if FIBERCPU_GUEST_AARCH64 || FIBERCPU_BLOCK_COMPILATION
        if (!page || !has_property(old_perms, Property::Exec)) return;
        const auto backing = reinterpret_cast<uintptr_t>(page);
#if FIBERCPU_GUEST_AARCH64
#if FIBERCPU_AARCH64_SMP
        if (has_arm_address_space() &&
            (old_perms & (Property::Exec | Property::Write)) != (new_perms & (Property::Exec | Property::Write))) {
            invalidate_code_cache_host_pages(&backing, 1);
            return;
        }
#endif
        if (code_cache().arm_blocks && code_cache().arm_blocks->pages.contains(backing) &&
#if FIBERCPU_AARCH64_JIT
            (old_perms & (Property::Exec | Property::Write)) != (new_perms & (Property::Exec | Property::Write))) {
#else
            !has_property(new_perms, Property::Exec)) {
#endif
            invalidate_code_cache_host_pages(&backing, 1);
            return;
        }
#endif
#if FIBERCPU_BLOCK_COMPILATION
        constexpr auto region_permissions = Property::Exec | Property::Write;
        if (code_cache().page_regions && (old_perms & region_permissions) != (new_perms & region_permissions))
            invalidate_code_cache_host_pages(&backing, 1);
#endif
#endif
    }

    void update_host_page_alias(GuestAddr guest_page, HostAddr old_page, Property old_perms, HostAddr new_page,
                                Property new_perms) {
#if FIBERCPU_I386_PRIVATE_CLAIMS
        remove_host_page_alias(guest_page, old_page, old_perms, old_page == new_page);
#else
        remove_host_page_alias(guest_page, old_page, old_perms);
#endif
        add_host_page_alias(guest_page, new_page, new_perms);
#if FIBERCPU_I386_PRIVATE_CLAIMS
        if (new_page && core_->i386_live_claims && core_->HasI386Claim(reinterpret_cast<uintptr_t>(new_page))) {
            if (has_property(new_perms, Property::Exec)) {
                retire_i386_claim(new_page);
            } else {
                auto* dir = current_page_directory();
                dir->l1_directory[guest_page >> 22]->permissions[(guest_page >> 12) & 0x3ff] =
                    new_perms | Property::I386PrivateClaim;
            }
        }
#endif
        refresh_smc_armed_for_host_page(old_page);
        refresh_smc_armed_for_host_page(new_page);
    }

private:
    EmuState* get_state();
    [[nodiscard]] bool owning_engine_is_executing();

    // Updated signal_fault to take context
    [[nodiscard]] EmuStatus signal_fault(uint32_t addr, Property access);
    void sync_dirty(GuestAddr vaddr);

    void clear_block_lookup_cache() const {
        for (auto& entry : block_lookup_cache) {
            entry = {};
        }
    }

    void sync_code_cache_generation() const {
        const uint64_t current_generation =
            core_
#if FIBERCPU_I386_SMP
                ? (i386_lane_cache_ ? code_cache().generation : core_->code_cache.generation)
#else
                ? core_->code_cache.generation
#endif
                : 0;
        if (seen_code_cache_generation_ == current_generation) return;
        clear_block_lookup_cache();
        seen_code_cache_generation_ = current_generation;
    }

    void on_code_cache_hard_reset();

    void invalidate_block_lookup_cache_entry(uintptr_t host_page_base, uint32_t guest_eip) const {
        auto& entry = block_lookup_cache[BlockLookupCacheSlot(host_page_base, guest_eip)];
        if (entry.host_page_base == host_page_base && entry.guest_eip == guest_eip) {
            entry = {};
        }
    }

    void invalidate_block_lookup_cache_page(uintptr_t host_page_base) const {
        for (auto& entry : block_lookup_cache) {
            if (entry.host_page_base == host_page_base) {
                entry = {};
            }
        }
    }

    void remember_block_lookup_cache(uintptr_t host_page_base, uint32_t guest_eip, BasicBlock* block) const {
        if (block == nullptr) return;
        sync_code_cache_generation();
        block_lookup_cache[BlockLookupCacheSlot(host_page_base, guest_eip)] =
            BlockLookupCacheEntry{host_page_base, guest_eip, block};
    }

    BasicBlock* try_lookup_block_cache(uintptr_t host_page_base, uint32_t guest_eip) const {
        sync_code_cache_generation();
        const auto& entry = block_lookup_cache[BlockLookupCacheSlot(host_page_base, guest_eip)];
        if (entry.host_page_base != host_page_base || entry.guest_eip != guest_eip) return nullptr;
        return entry.block;
    }

    // Slow Path: Resolve address, permissions and faults
    [[nodiscard]] MemResult<HostAddr> resolve_slow(GuestAddr addr, Property req_perm);

#if FIBERCPU_GUEST_AARCH64
    ArmMmuRuntime& arm_runtime();
    void sync_arm_tlb_shootdowns(ArmMmuRuntime& runtime);
    void invalidate_arm_tlb_page(uint64_t address);
    void invalidate_arm_tlb_range(uint64_t address, uint64_t size);
    void invalidate_arm_tlb_pages(uint32_t first, uint32_t count);
#if FIBERCPU_AARCH64_SMP
    bool can_publish_arm_fault_mapping(uint64_t address, bool shared);
    bool stage_arm_fault_page(uint64_t address, HostAddr page, Property perms, bool resident_file) noexcept;
#endif
    void invalidate_arm_tlb_all();
    void refresh_arm_smc_armed_for_host_page(HostAddr page);
    EmuStatus signal_arm_fault(uint64_t address, Property access);
    MemResult<HostAddr> resolve_arm_slow(uint64_t address, Property permission);
    void call_arm_mem_hook(uint64_t address, const void* value, size_t size, bool write);
#endif

    [[nodiscard]] PageDirectory* current_page_directory() {
        page_dir = core_ ? core_->page_directory.get() : nullptr;
        return page_dir;
    }

    [[nodiscard]] const PageDirectory* current_page_directory() const {
        return core_ ? core_->page_directory.get() : nullptr;
    }

    static uintptr_t next_identity() {
        static std::atomic<uintptr_t> identity{1};
        return identity.fetch_add(1, std::memory_order_relaxed);
    }

    static void IndexI386HostPages(MmuCore& core) {
        auto* dir = core.page_directory.get();
        for (uint32_t l1_idx = 0; l1_idx < dir->l1_directory.size(); ++l1_idx) {
            const auto& chunk = dir->l1_directory[l1_idx];
            if (!chunk) continue;

            for (uint32_t l2_idx = 0; l2_idx < chunk->permissions.size(); ++l2_idx) {
                const auto perms = chunk->permissions[l2_idx];
                auto* page = chunk->pages[l2_idx];
                if (!page) continue;

                chunk->permissions[l2_idx] = perms & ~Property::ForceWriteSlow;
#if FIBERCPU_I386_PRIVATE_CLAIMS
                chunk->permissions[l2_idx] = chunk->permissions[l2_idx] & ~Property::I386PrivateClaim;
                if (reinterpret_cast<uintptr_t>(page) & PAGE_MASK) ++core.i386_unaligned_views;
#endif

                const uint32_t guest_page = (l1_idx << 22) | (l2_idx << 12);
                auto& state = core.host_page_aliases[reinterpret_cast<uintptr_t>(page)];
                state.guest_pages.push_unique(guest_page);
                if (has_property(perms, Property::Exec)) state.exec_count++;
#if FIBERCPU_AARCH64_SMP || FIBERCPU_I386_SMP
                if (has_property(perms, Property::Write)) state.write_count++;
#endif
            }
        }
    }

    static MmuCore* create_core(std::unique_ptr<PageDirectory> page_directory, const MmuCore* parent = nullptr) {
        auto* core = new MmuCore();
        core->page_directory = std::move(page_directory);
        core->identity = next_identity();
        core->state_flags = 0;
        if (parent) {
            core->code_cache.block_budget_bytes = parent->code_cache.block_budget_bytes;
            core->code_cache.run_options = parent->code_cache.run_options;
        }
        return core;
    }

    static void retain_core(MmuCore* core) {
        if (!core) return;
        core->ref_count.fetch_add(1, std::memory_order_relaxed);
    }

    static void release_core(MmuCore* core) {
        if (!core) return;
        if (core->ref_count.fetch_sub(1, std::memory_order_acq_rel) == 1) {
            delete core;
        }
    }

    void reset_runtime_tlb_tracking() {
        const uint64_t write_seq = core_ ? core_->runtime_tlb_shootdown_ring.write_seq : 0;
        runtime_tlb_read_seq = write_seq;
        runtime_tlb_publish_begin_seq = write_seq;
        runtime_tlb_publish_batch_depth = 0;
    }

    void begin_runtime_tlb_publish_batch() {
        if (runtime_tlb_publish_batch_depth++ == 0) {
            runtime_tlb_publish_begin_seq = core_ ? core_->runtime_tlb_shootdown_ring.write_seq : 0;
        }
    }

    void end_runtime_tlb_publish_batch() {
        if (runtime_tlb_publish_batch_depth == 0) return;
        runtime_tlb_publish_batch_depth--;
        if (runtime_tlb_publish_batch_depth == 0) {
            runtime_tlb_publish_begin_seq = core_ ? core_->runtime_tlb_shootdown_ring.write_seq : 0;
        }
    }

    void publish_runtime_tlb_flush_deduped(uint32_t guest_page) {
        if (!core_) return;

        // Apply sibling engines' pending translations before publishing this
        // one. Otherwise the read cursor below skips them and this engine can
        // keep using a stale translation for the rest of the current Run.
        sync_runtime_tlb_shootdowns();

        auto& ring = core_->runtime_tlb_shootdown_ring;
        const uint64_t write_seq = ring.write_seq;
        const uint64_t capacity = MmuCore::RuntimeTlbShootdownRing::kCapacity;
        if (runtime_tlb_publish_batch_depth != 0) {
            uint64_t window_begin = runtime_tlb_publish_begin_seq;
            const uint64_t ring_begin = write_seq > capacity ? write_seq - capacity : 0;
            if (window_begin < ring_begin) window_begin = ring_begin;

            for (uint64_t seq = window_begin; seq < write_seq; ++seq) {
                if (ring.guest_pages[seq % capacity] == guest_page) return;
            }
        }

        ring.guest_pages[write_seq % capacity] = guest_page;
        ring.write_seq = write_seq + 1;
        runtime_tlb_read_seq = ring.write_seq;
    }

    void publish_runtime_tlb_flush_all() {
        if (!core_) return;

        // See publish_runtime_tlb_flush_deduped: do not skip sibling events.
        sync_runtime_tlb_shootdowns();

        auto& ring = core_->runtime_tlb_shootdown_ring;
        ring.write_seq += MmuCore::RuntimeTlbShootdownRing::kCapacity + 1;
        runtime_tlb_read_seq = ring.write_seq;
        if (runtime_tlb_publish_batch_depth == 0) {
            runtime_tlb_publish_begin_seq = ring.write_seq;
        }
    }

    void publish_runtime_tlb_flush_range_or_all(uint32_t start, uint64_t end_addr) {
        if (!core_ || end_addr <= start) return;

        constexpr size_t capacity = MmuCore::RuntimeTlbShootdownRing::kCapacity;
        const uint64_t span_pages = (end_addr - start) / PAGE_SIZE;
        if (span_pages > capacity) {
            publish_runtime_tlb_flush_all();
            return;
        }
        if (span_pages == 1) {
            publish_runtime_tlb_flush_deduped(start);
            return;
        }

        // Apply sibling invalidations before advancing the local read cursor.
        // The range itself is unique. Mark overlaps with any earlier alias
        // invalidations once instead of rescanning the ring for every page.
        sync_runtime_tlb_shootdowns();
        auto& ring = core_->runtime_tlb_shootdown_ring;
        auto write_seq = ring.write_seq;
        std::bitset<capacity> already_published;
        if (runtime_tlb_publish_batch_depth != 0) {
            const auto ring_begin = write_seq > capacity ? write_seq - capacity : 0;
            const auto begin = std::max(runtime_tlb_publish_begin_seq, ring_begin);
            for (auto seq = begin; seq < write_seq; ++seq) {
                const auto page = ring.guest_pages[seq % capacity];
                if (page >= start && page < end_addr) already_published[(page - start) / PAGE_SIZE] = true;
            }
        }

        // If these entries overwrite a marked event, siblings that have not
        // consumed it are more than capacity entries behind and flush all.
        for (size_t index = 0; index < span_pages; ++index) {
            if (!already_published[index]) {
                ring.guest_pages[write_seq % capacity] = start + static_cast<uint32_t>(index) * PAGE_SIZE;
                ++write_seq;
            }
        }
        ring.write_seq = write_seq;
        runtime_tlb_read_seq = write_seq;
    }

    void bind_core(MmuCore* core, bool add_ref) {
        if (core && add_ref) {
            retain_core(core);
        }

        auto* old_core = core_;
        core_ = core;
        page_dir = core_ ? core_->page_directory.get() : nullptr;
        release_core(old_core);
        tlb.flush();
        clear_block_lookup_cache();
        seen_code_cache_generation_ = core_ ? core_->code_cache.generation : 0;
        reset_runtime_tlb_tracking();
    }

public:
    void sync_runtime_tlb_shootdowns() {
        if (!core_) return;

        const auto& ring = core_->runtime_tlb_shootdown_ring;
        const uint64_t write_seq = ring.write_seq;
        if (runtime_tlb_read_seq == write_seq) return;

        const uint64_t capacity = MmuCore::RuntimeTlbShootdownRing::kCapacity;
        if (write_seq - runtime_tlb_read_seq > capacity) {
            tlb.flush();
            runtime_tlb_read_seq = write_seq;
            return;
        }

        for (uint64_t seq = runtime_tlb_read_seq; seq < write_seq; ++seq) {
            tlb.flush_page(ring.guest_pages[seq % capacity]);
        }
        runtime_tlb_read_seq = write_seq;
    }

    [[nodiscard]] RuntimeTlbPublishBatchScope scoped_runtime_tlb_publish_batch() {
#if FIBERCPU_I386_SMP
        if (i386_lane_cache_) return RuntimeTlbPublishBatchScope(nullptr);
#endif
        return RuntimeTlbPublishBatchScope(this);
    }

    // Safe resolution without faulting
    [[nodiscard]] HostAddr resolve_safe_for_read(GuestAddr addr, Property access = Property::Read) {
        auto* dir = current_page_directory();
        if (!dir) return nullptr;

        const uint32_t l1_idx = addr >> 22;
        const uint32_t l2_idx = (addr >> 12) & 0x3FF;
        const uint32_t offset = addr & 0xFFF;

        // 1. Check L1
        auto& chunk = dir->l1_directory[l1_idx];
        if (!chunk) return nullptr;

        // 2. Check Permissions
        Property current_perm = chunk->permissions[l2_idx];
        if (!has_property(current_perm, access)) return nullptr;
#if FIBERCPU_I386_SMP
        if (i386_lane_cache_ && has_property(access, Property::Exec) &&
            !has_property(current_perm, Property::StableBacking))
            return nullptr;
#endif

        // 3. Return existing page only (no lazy allocation for safe resolution)
        if (!chunk->pages[l2_idx]) {
            return nullptr;  // Page not populated, caller should trigger fault handling
        }

        HostAddr page_base = chunk->pages[l2_idx];
        return page_base + offset;
    }

    [[nodiscard]] HostAddr resolve_safe_for_write(GuestAddr addr) {
        auto* dir = current_page_directory();
        if (!dir) return nullptr;

        const uint32_t l1_idx = addr >> 22;
        const uint32_t l2_idx = (addr >> 12) & 0x3FF;
        const uint32_t offset = addr & 0xFFF;

        auto& chunk = dir->l1_directory[l1_idx];
        if (!chunk) return nullptr;

        Property current_perm = chunk->permissions[l2_idx];
        if (!has_property(current_perm, Property::Write)) return nullptr;

        if (!has_property(current_perm, Property::Dirty)) {
            current_perm = current_perm | Property::Dirty;
            chunk->permissions[l2_idx] = current_perm;
        }

        auto* page_base = chunk->pages[l2_idx];
        if (!page_base) return nullptr;

        if (has_property(current_perm, Property::ForceWriteSlow)) invalidate_code_cache_page(addr);

        return page_base + offset;
    }

public:
    Mmu() {
        core_ = create_core(std::make_unique<PageDirectory>());
        page_dir = core_->page_directory.get();
        clear_block_lookup_cache();
        seen_code_cache_generation_ = core_->code_cache.generation;
        reset_runtime_tlb_tracking();
    }

    Mmu(const Mmu& other) {
        core_ = other.core_;
        page_dir = core_ ? core_->page_directory.get() : nullptr;
        retain_core(core_);
        clear_block_lookup_cache();
        seen_code_cache_generation_ = core_ ? core_->code_cache.generation : 0;
        reset_runtime_tlb_tracking();
    }

    Mmu(Mmu&& other) noexcept {
        core_ = other.core_;
        page_dir = core_ ? core_->page_directory.get() : nullptr;
        other.core_ = nullptr;
        other.page_dir = nullptr;
        clear_block_lookup_cache();
        seen_code_cache_generation_ = core_ ? core_->code_cache.generation : 0;
        reset_runtime_tlb_tracking();
        other.clear_block_lookup_cache();
        other.seen_code_cache_generation_ = 0;
        other.reset_runtime_tlb_tracking();
    }

    Mmu& operator=(const Mmu& other) {
        if (this == &other) return *this;
        retain_core(other.core_);
        auto* old_core = core_;
        core_ = other.core_;
        page_dir = core_ ? core_->page_directory.get() : nullptr;
        release_core(old_core);
        tlb.flush();
        clear_block_lookup_cache();
        seen_code_cache_generation_ = core_ ? core_->code_cache.generation : 0;
        reset_runtime_tlb_tracking();
        return *this;
    }

    Mmu& operator=(Mmu&& other) noexcept {
        if (this == &other) return *this;
        release_core(core_);
        core_ = other.core_;
        page_dir = core_ ? core_->page_directory.get() : nullptr;
        other.core_ = nullptr;
        other.page_dir = nullptr;
        tlb.flush();
        clear_block_lookup_cache();
        seen_code_cache_generation_ = core_ ? core_->code_cache.generation : 0;
        reset_runtime_tlb_tracking();
        other.clear_block_lookup_cache();
        other.seen_code_cache_generation_ = 0;
        other.reset_runtime_tlb_tracking();
        return *this;
    }

    ~Mmu() {
#if FIBERCPU_AARCH64_SMP
        arm_cache_.reset();
#endif
        release_core(core_);
        core_ = nullptr;
        page_dir = nullptr;
    }

    static MmuCore* CreateEmptyCore() { return create_core(std::make_unique<PageDirectory>()); }

    static MmuCore* RetainCore(MmuCore* core) {
        retain_core(core);
        return core;
    }

    static void ReleaseCore(MmuCore* core) { release_core(core); }

    static MmuCore* CloneCoreMappings(MmuCore* core) {
        if (!core) return CreateEmptyCore();
#if FIBERCPU_GUEST_AARCH64
        if (!core->page_directory && core->arm_pages) return CloneArmCoreMappings(*core);
#endif
        if (!core->page_directory) return CreateEmptyCore();

        auto cloned = std::make_unique<PageDirectory>();
        const auto& source = core->page_directory->l1_directory;
        for (size_t i = 0; i < source.size(); ++i) {
            if (source[i]) cloned->l1_directory[i] = std::make_unique<PageTableChunk>(*source[i]);
        }

#if FIBERCPU_GUEST_AARCH64
        auto arm_pages = core->arm_pages ? std::make_unique<ArmPageTable>(*core->arm_pages) : nullptr;
#endif
        auto* cloned_core = create_core(std::move(cloned), core);
#if FIBERCPU_GUEST_AARCH64
        cloned_core->arm_pages = std::move(arm_pages);
#endif
        IndexI386HostPages(*cloned_core);
        return cloned_core;
    }

    [[nodiscard]] MmuCore* core_handle() const { return core_; }

    [[nodiscard]] CodeCacheState& code_cache() {
#if FIBERCPU_I386_SMP
        if (i386_lane_cache_) return *i386_lane_cache_->cache;
#endif
#if FIBERCPU_AARCH64_SMP
        if (has_arm_address_space()) return arm_code_cache();
#endif
        return core_->code_cache;
    }

    [[nodiscard]] const CodeCacheState& code_cache() const {
#if FIBERCPU_I386_SMP
        if (i386_lane_cache_) return *i386_lane_cache_->cache;
#endif
#if FIBERCPU_AARCH64_SMP
        if (has_arm_address_space()) return const_cast<Mmu*>(this)->arm_code_cache();
#endif
        return core_->code_cache;
    }

#if FIBERCPU_I386_SMP
    [[nodiscard]] bool can_run_i386_parallel() const {
#if FIBERCPU_I386_PRIVATE_CLAIMS
        return core_ && core_->page_directory && !mem_hook &&
               (!core_->i386_unaligned_views || !core_->i386_live_claims);
#else
        return core_ && core_->page_directory && !mem_hook;
#endif
    }
    [[nodiscard]] bool can_enter_i386_parallel(GuestAddr eip) const {
        if (!can_run_i386_parallel()) return false;
        const auto permissions = get_property(eip);
        if (!has_property(permissions, Property::Exec)) return true;  // The owner can resolve a missing fetch.
        const auto backing = try_get_host_page_base(eip);
        return has_property(permissions, Property::StableBacking) && backing && (*backing & 15) == 0;
    }
    [[nodiscard]] bool i386_parallel_selected() const { return i386_lane_cache_ != nullptr; }
    [[nodiscard]] bool prepare_i386_parallel_code_cache(int lane_count);
    [[nodiscard]] bool select_i386_parallel_cache(int lane, int lane_count, bool direct_data);
    void deselect_i386_parallel_cache();
    [[nodiscard]] HostAddr resolve_i386_atomic_ptr(GuestAddr address);
#if FIBERCPU_I386_PRIVATE_CLAIMS
    [[nodiscard]] bool reconcile_i386_claim(GuestAddr addr, uintptr_t backing, bool revoke, bool eligible);
    void retire_i386_claim(HostAddr page);
    void publish_i386_claim(HostAddr page, bool active);
    [[nodiscard]] bool owns_i386_claim(GuestAddr addr, HostAddr page);
    void request_i386_unsupported_transfer(GuestAddr addr, HostAddr pointer, size_t size);
#endif
#endif

    [[nodiscard]] PageDirectory* page_directory() { return current_page_directory(); }

    [[nodiscard]] const PageDirectory* page_directory() const { return current_page_directory(); }

    [[nodiscard]] std::optional<uintptr_t> try_get_host_page_base(GuestAddr addr) const {
        auto* dir = current_page_directory();
        if (!dir) return std::nullopt;

        const uint32_t l1_idx = addr >> 22;
        const uint32_t l2_idx = (addr >> 12) & 0x3FF;
        const auto& chunk = dir->l1_directory[l1_idx];
        if (!chunk) return std::nullopt;

        auto* page_ptr = chunk->pages[l2_idx];
        if (!page_ptr) return std::nullopt;
        return reinterpret_cast<uintptr_t>(page_ptr);
    }

    [[nodiscard]] std::optional<BlockCacheKey> make_block_cache_key(uint32_t guest_eip) const {
        auto host_page_base = try_get_host_page_base(guest_eip);
        if (!host_page_base) return std::nullopt;
        return BlockCacheKey{*host_page_base, guest_eip};
    }

#if FIBERCPU_BLOCK_COMPILATION
    struct PageRegionStamp {
        uintptr_t mmu_identity;
        uintptr_t host_page;
        uint32_t guest_page;
        uint64_t cache_generation;
        uint64_t invalidation_epoch;
        bool operator==(const PageRegionStamp&) const = default;
    };

    [[nodiscard]] std::optional<PageRegionStamp> page_region_stamp(uint32_t eip) {
        if (!core_ || code_cache_flush_pending()) return std::nullopt;
        const auto perms = get_property(eip);
        if (!has_property(perms, Property::Exec) || has_property(perms, Property::Write)) return std::nullopt;
        const auto backing = try_get_host_page_base(eip);
        if (!backing) return std::nullopt;
        auto& cache = code_cache();
        if (!cache.page_regions) cache.page_regions = std::make_unique<CodeCacheState::PageRegions>();
        return PageRegionStamp{core_->identity, *backing, eip & ~uint32_t(PAGE_MASK), cache.generation,
                               cache.page_regions->invalidation_epoch};
    }

    [[nodiscard]] bool publish_page_region(const PageRegionStamp& snapshot,
                                           std::span<const CodeCacheState::PageRegionEntry> members) {
        if (page_region_stamp(snapshot.guest_page) != snapshot) return false;
        return code_cache().InstallPageRegion(snapshot.guest_page, snapshot.host_page, members);
    }
#endif

    [[nodiscard]] HostPageSet collect_host_page_bases_for_guest_range(uint32_t addr, uint32_t size) const {
        HostPageSet host_page_bases;
        if (size == 0) return host_page_bases;

        const uint64_t start_page = static_cast<uint64_t>(addr) & ~static_cast<uint64_t>(PAGE_MASK);
        const uint64_t last_addr = std::min(uint64_t{addr} + size, uint64_t{1} << 32) - 1;
        const uint64_t end_page = last_addr & ~static_cast<uint64_t>(PAGE_MASK);
        for (uint64_t page = start_page;; page += PAGE_SIZE) {
            if (auto host_page_base = try_get_host_page_base(static_cast<uint32_t>(page))) {
                host_page_bases.push_unique(*host_page_base);
            }
            if (page == end_page) break;
        }
        return host_page_bases;
    }

    [[nodiscard]] BasicBlock* invalid_code_block() { return &code_cache().dummy_invalid_block; }

    [[nodiscard]] const BasicBlock* invalid_code_block() const { return &code_cache().dummy_invalid_block; }

    [[nodiscard]] void* try_allocate_block_bytes(size_t size, uint32_t guest_eip);

    [[nodiscard]] bool code_cache_flush_pending() const { return code_cache().pending_flush; }

    void begin_execution() {
        if (const auto& options = core_->code_cache.run_options; options && options->global_block_cache) {
            const auto stamp = options->global_block_cache->Touch();
#if FIBERCPU_AARCH64_SMP
            if (has_arm_address_space()) arm_code_cache().last_arm_use = stamp;
#endif
            auto previous = core_->last_block_cache_use.load(std::memory_order_relaxed);
            while (previous < stamp &&
                   !core_->last_block_cache_use.compare_exchange_weak(previous, stamp, std::memory_order_relaxed)) {
            }
        }
#if FIBERCPU_I386_SMP
        if (i386_lane_cache_) {
            core_->i386_executors.fetch_add(1, std::memory_order_relaxed);
            return;
        }
#endif
#if FIBERCPU_AARCH64_SMP
        if (has_arm_address_space()) {
            active_arm_core_ = core_;
            core_->arm_executors.fetch_add(1, std::memory_order_relaxed);
            return;
        }
#endif
        core_->execution_active = true;
    }
    void end_execution() {
#if FIBERCPU_I386_SMP
        if (i386_lane_cache_) {
            core_->i386_executors.fetch_sub(1, std::memory_order_relaxed);
            return;
        }
#endif
#if FIBERCPU_AARCH64_SMP
        if (active_arm_core_) {
            active_arm_core_->arm_executors.fetch_sub(1, std::memory_order_relaxed);
            active_arm_core_ = nullptr;
            deferred_arm_cache_.reset();
            release_core(std::exchange(deferred_exec_core_, nullptr));
            return;
        }
#endif
        if (core_) core_->execution_active = false;
        if (deferred_exec_core_ != nullptr) {
            // The run that borrowed the old core's blocks is over.
            deferred_exec_core_->execution_active = false;
            release_core(deferred_exec_core_);
            deferred_exec_core_ = nullptr;
        }
    }

    // execve replaces the address space from inside a guest syscall. The old
    // core cannot be released yet because the currently executing block chain
    // still lives in its code cache, so keep it referenced until end_execution.
    [[nodiscard]] bool attach_core_for_exec(MmuCore* core, bool add_ref = true) {
        if (core == nullptr) return false;
        if (core == core_) return true;

        MmuCore* old_core = core_;
        if (old_core != nullptr && (old_core->execution_active
#if FIBERCPU_AARCH64_SMP
                                    || old_core == active_arm_core_
#endif
                                    )) {
            retain_core(old_core);
            if (deferred_exec_core_ != nullptr && deferred_exec_core_ != old_core) release_core(deferred_exec_core_);
            deferred_exec_core_ = old_core;
        }

        bind_core(core, add_ref);
        return true;
    }

    void flush_pending_code_cache_before_run() {
#if FIBERCPU_AARCH64_SMP
        if (has_arm_address_space()) sync_arm_code_shootdowns();
        if (active_arm_core_ == core_) return;
#endif
        auto& cache = code_cache();
        if (core_->execution_active) return;
        if (!cache.pending_flush) return;
        cache.HardResetReleaseAll(1, cache.pending_budget_flush ? 1 : 0);
        on_code_cache_hard_reset();
    }

    // Called by the owner before executing a selected cache, with a lease on
    // the run's new executable generation. No old generation is still running.
    void sync_native_jit_generation(uint64_t generation) {
        if (!generation) return;
        auto& cache = code_cache();
        if (cache.native_jit_generation == generation) return;
        if (cache.native_jit_generation) {
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
            RetireArmNativeJit(cache);
#endif
#if FIBERCPU_I386_NATIVE_JIT
            RetireI386NativeJit(cache);
#endif
        }
        cache.native_jit_generation = generation;
    }

    void remember_allocated_block(BasicBlock* block) { code_cache().RememberAllocatedBlock(block); }

    [[nodiscard]] BasicBlock* lookup_cached_block(uint32_t eip) {
        sync_code_cache_generation();
        auto host_page_base = try_get_host_page_base(eip);
        if (!host_page_base) return nullptr;

        if (BasicBlock* cached = try_lookup_block_cache(*host_page_base, eip)) {
            return cached;
        }

        BasicBlock* block = code_cache().LookupBlock(BlockCacheKey{*host_page_base, eip});
        remember_block_lookup_cache(*host_page_base, eip, block);
        return block;
    }

    [[nodiscard]] const BasicBlock* lookup_cached_block(uint32_t eip) const {
        sync_code_cache_generation();
        auto host_page_base = try_get_host_page_base(eip);
        if (!host_page_base) return nullptr;

        if (BasicBlock* cached = try_lookup_block_cache(*host_page_base, eip)) {
            return cached;
        }

        const BasicBlock* block = code_cache().LookupBlock(BlockCacheKey{*host_page_base, eip});
        remember_block_lookup_cache(*host_page_base, eip, const_cast<BasicBlock*>(block));
        return block;
    }

    [[nodiscard]] BasicBlock* cache_decoded_block(uint32_t cache_eip, BasicBlock* block) {
        sync_code_cache_generation();
        [[maybe_unused]] auto runtime_tlb_batch = scoped_runtime_tlb_publish_batch();
        auto cache_key = make_block_cache_key(cache_eip);
        if (!cache_key) return block;

        const uint32_t last_guest_addr =
            block && block->end_eip > cache_eip ? static_cast<uint32_t>(block->end_eip - 1) : cache_eip;
        auto host_page_bases = collect_host_page_bases_for_guest_range(cache_eip, last_guest_addr - cache_eip + 1);
        HostPageSet affected_host_pages;
        BasicBlock* const candidate = block;
        block = code_cache().CacheDecodedBlock(*cache_key, host_page_bases, block, &affected_host_pages);
        // InvalidateHostPage unregisters a block's pages but leaves its pointer
        // in the cache entry. A later decode can revalidate that same block and
        // then publish a different replacement block; the replacement path
        // returns the existing block without touching registrations. Restore
        // them from the returned block's own range, or later writes to its code
        // pages would never invalidate it again. Cold decode path only, and
        // not taken when the new candidate was published normally.
        if (block != nullptr && block != candidate) {
            const uint32_t block_last = block->end_eip > cache_eip ? block->end_eip - 1 : cache_eip;
            auto block_pages = collect_host_page_bases_for_guest_range(cache_eip, block_last - cache_eip + 1);
            code_cache().EnsureBlockHostPagesRegistered(*cache_key, block_pages, &affected_host_pages);
        }
        remember_block_lookup_cache(cache_key->host_page_base, cache_key->guest_eip, block);
#if FIBERCPU_I386_SMP
        if (i386_lane_cache_) return block;
#endif
        refresh_smc_armed_for_host_pages(affected_host_pages);
        return block;
    }

    void reset_code_cache() {
#if FIBERCPU_I386_SMP
        if (core_->i386_lane_count) {
            assert(!i386_lane_cache_ && !core_->i386_executors.load(std::memory_order_relaxed));
            for (int lane = 0; lane < core_->i386_lane_count; ++lane) core_->i386_lane_code_caches[lane].cache.reset();
        }
#endif
#if FIBERCPU_AARCH64_SMP
        if (has_arm_address_space()) {
            sync_arm_code_shootdowns();
            publish_arm_code_shootdown(0);
            arm_code_shootdown_cursor() = core_->arm_code_shootdowns.sequence;
        }
#endif
        [[maybe_unused]] auto runtime_tlb_batch = scoped_runtime_tlb_publish_batch();
        clear_block_lookup_cache();
        if (core_->execution_active
#if FIBERCPU_AARCH64_SMP
            || active_arm_core_ == core_
#endif
        ) {
            auto& cache = code_cache();
            cache.InvalidateAll();
            ++cache.reset_request_epoch;
            cache.pending_flush = true;
            return;
        }
        code_cache().HardResetReleaseAll(1, 0);
        on_code_cache_hard_reset();
    }

    // The scheduler enumerates shared arenas once per MMU and private ones
    // once per engine. A zero expected stamp queries the oldest candidate.
    // Passing a returned stamp releases that candidate and returns bytes.
    uint64_t oldest_block_cache_at_safe_point(bool shared, uint64_t expected) {
        if (!core_ || core_->IsExecutionActive() || owning_engine_is_executing()) return 0;
        const auto& options = core_->code_cache.run_options;
        if (!options || !options->global_block_cache) return 0;
#if FIBERCPU_AARCH64_SMP
        if (has_arm_address_space()) {
            if (active_arm_core_) return 0;
            CodeCacheState* oldest = nullptr;
            uint64_t* cursor = nullptr;
            [[maybe_unused]] int lane = -1;
            const auto consider = [&](CodeCacheState* cache, uint64_t& seen, int index) {
                if (!cache || !cache->requested_block_bytes) return;
                if (oldest && oldest->last_arm_use <= cache->last_arm_use) return;
                oldest = cache;
                cursor = &seen;
                lane = index;
            };
            if (shared) {
                consider(&core_->code_cache, core_->arm_code_shootdowns.serial_seen, -1);
                // Direct slice callers can select a lane without preparing
                // a topology through the scheduler.
                for (int i = 0; i < MmuCore::kMaxArmVirtualCpus; ++i) {
                    auto& slot = core_->arm_lane_code_caches[i];
                    consider(slot.state.get(), slot.seen, i);
                }
            }
            consider(arm_cache_.get(), arm_code_seen_, -1);
            if (!oldest) return 0;
            const auto stamp = std::max<uint64_t>(1, oldest->last_arm_use);
            if (!expected) return stamp;
            if (expected != stamp) return 0;
            const auto bytes = oldest->requested_block_bytes;
#if FIBERCPU_BROWSER_BOOT_PROFILE
            if (browser_cache_trace)
                TraceCache(CacheEvent::Reclaim, core_->identity, oldest->generation, oldest->arm_block_allocations,
                           oldest->CountValidBlocks(), bytes, lane);
#endif
            // No guest mapping changed. A reset marker would unnecessarily
            // invalidate every other lane on its next dispatch.
            select_arm_code_cache(false);
            oldest->HardResetReleaseAll(1, 0);
            *cursor = core_->arm_code_shootdowns.sequence;
            on_code_cache_hard_reset();
            return bytes;
        }
#endif
        if (!shared) return 0;
        const auto stamp = core_->last_block_cache_use.load(std::memory_order_relaxed);
        if (!expected) return stamp;
        return stamp == expected ? reclaim_block_cache_at_safe_point() : 0;
    }

    // Scheduler-owner safe point only: no guest lane may still borrow any
    // of the selected core's decoded blocks. Reclaim serial as well as all
    // resident parallel arenas, preserving generation and run options.
    size_t reclaim_block_cache_at_safe_point() {
        if (!core_ || core_->IsExecutionActive() || owning_engine_is_executing()) return 0;
        const auto& options = core_->code_cache.run_options;
        if (!options || !options->global_block_cache) return 0;
        auto budget = options->global_block_cache;
        const auto before = budget->used.load(std::memory_order_relaxed);
        bool has_blocks = core_->code_cache.requested_block_bytes != 0;
#if FIBERCPU_I386_SMP
        if (i386_lane_cache_) return 0;
        for (const auto& lane : core_->i386_lane_code_caches)
            has_blocks |= lane.cache && lane.cache->requested_block_bytes != 0;
#endif
#if FIBERCPU_AARCH64_SMP
        if (active_arm_core_) return 0;
        if (has_arm_address_space()) {
            for (const auto& lane : core_->arm_lane_code_caches)
                has_blocks |= lane.state && lane.state->requested_block_bytes != 0;
            has_blocks |= arm_cache_ && arm_cache_->requested_block_bytes != 0;
        }
#endif
        if (!has_blocks) return 0;
#if FIBERCPU_BROWSER_BOOT_PROFILE
        if (browser_cache_trace && has_arm_address_space()) {
            const auto trace = [&](const CodeCacheState& cache, int lane) {
                if (cache.requested_block_bytes)
                    TraceCache(CacheEvent::Reclaim, core_->identity, cache.generation, cache.arm_block_allocations,
                               cache.CountValidBlocks(), cache.requested_block_bytes, lane);
            };
            trace(core_->code_cache, -1);
            for (int i = 0; i < core_->arm_parallel_cache_lanes; ++i)
                if (const auto& slot = core_->arm_lane_code_caches[i]; slot.state) trace(*slot.state, i);
        }
#endif
#if FIBERCPU_AARCH64_SMP
        if (has_arm_address_space()) select_arm_code_cache(false);
#endif
        reset_code_cache();
#if FIBERCPU_AARCH64_SMP
        if (has_arm_address_space()) {
            for (auto& lane : core_->arm_lane_code_caches) {
                if (lane.state && lane.state->requested_block_bytes) lane.state->HardResetReleaseAll(1, 0);
                lane.seen = core_->arm_code_shootdowns.sequence;
            }
            // A separate engine-local arena can remain after switching from
            // shared to serial execution. It is not owned by another thread.
            if (arm_cache_ && arm_cache_->requested_block_bytes) arm_cache_->HardResetReleaseAll(1, 0);
            arm_code_seen_ = core_->arm_code_shootdowns.sequence;
        }
#endif
        const auto after = budget->used.load(std::memory_order_relaxed);
        return before > after ? before - after : 0;
    }

    void erase_cached_block(uint32_t guest_eip) {
        [[maybe_unused]] auto runtime_tlb_batch = scoped_runtime_tlb_publish_batch();
        auto cache_key = make_block_cache_key(guest_eip);
        if (cache_key) {
#if FIBERCPU_I386_SMP
            invalidate_i386_parallel_code(cache_key->host_page_base);
#endif
            invalidate_block_lookup_cache_entry(cache_key->host_page_base, cache_key->guest_eip);
            HostPageSet affected_host_pages;
            code_cache().EraseBlock(*cache_key, &affected_host_pages);
            refresh_smc_armed_for_host_pages(affected_host_pages);
        }
    }

    void invalidate_code_cache_page(uint32_t guest_addr) {
        [[maybe_unused]] auto runtime_tlb_batch = scoped_runtime_tlb_publish_batch();
        auto host_page_base = try_get_host_page_base(guest_addr);
        if (host_page_base) {
#if FIBERCPU_I386_SMP
            invalidate_i386_parallel_code(*host_page_base);
#endif
            HostPageSet requested_host_pages;
            requested_host_pages.push_unique(*host_page_base);
            invalidate_block_lookup_cache_page(*host_page_base);
            HostPageSet affected_host_pages;
            code_cache().InvalidateHostPage(*host_page_base, &affected_host_pages);
            refresh_smc_armed_for_requested_and_affected_host_pages(requested_host_pages, affected_host_pages);
        }
    }

    void invalidate_code_cache_range(uint32_t addr, uint32_t size) {
        [[maybe_unused]] auto runtime_tlb_batch = scoped_runtime_tlb_publish_batch();
        auto host_page_bases = collect_host_page_bases_for_guest_range(addr, size);
#if FIBERCPU_I386_SMP
        invalidate_i386_parallel_code(host_page_bases);
#endif
        for (uintptr_t host_page_base : host_page_bases) {
            invalidate_block_lookup_cache_page(host_page_base);
        }
        HostPageSet affected_host_pages;
        code_cache().InvalidateHostPages(host_page_bases, &affected_host_pages);
        refresh_smc_armed_for_requested_and_affected_host_pages(host_page_bases, affected_host_pages);
    }

    void invalidate_code_cache_host_pages(const HostPageSet& host_page_bases) {
#if FIBERCPU_AARCH64_SMP
        if (has_arm_address_space()) {
            invalidate_arm_code_backings(host_page_bases);
            return;
        }
#endif
#if FIBERCPU_I386_SMP
        invalidate_i386_parallel_code(host_page_bases);
#endif
        [[maybe_unused]] auto runtime_tlb_batch = scoped_runtime_tlb_publish_batch();
        for (uintptr_t host_page_base : host_page_bases) {
            invalidate_block_lookup_cache_page(host_page_base);
        }
        HostPageSet affected_host_pages;
        code_cache().InvalidateHostPages(host_page_bases, &affected_host_pages);
        refresh_smc_armed_for_requested_and_affected_host_pages(host_page_bases, affected_host_pages);
    }

    void invalidate_code_cache_host_pages(const uintptr_t* host_page_bases, size_t count) {
#if !FIBERCPU_AARCH64_SMP && !FIBERCPU_I386_SMP
        [[maybe_unused]] auto runtime_tlb_batch = scoped_runtime_tlb_publish_batch();
#endif
        if (!host_page_bases || count == 0) return;
        HostPageSet requested_host_pages;
        for (size_t i = 0; i < count; ++i) {
            if (host_page_bases[i] == 0) continue;
#if !FIBERCPU_AARCH64_SMP && !FIBERCPU_I386_SMP
            invalidate_block_lookup_cache_page(host_page_bases[i]);
#endif
            requested_host_pages.push_unique(host_page_bases[i]);
        }
        if (requested_host_pages.empty()) return;
#if FIBERCPU_AARCH64_SMP || FIBERCPU_I386_SMP
        invalidate_code_cache_host_pages(requested_host_pages);
#else
        HostPageSet affected_host_pages;
        code_cache().InvalidateHostPages(requested_host_pages, &affected_host_pages);
        refresh_smc_armed_for_requested_and_affected_host_pages(requested_host_pages, affected_host_pages);
#endif
    }

    // Callback Setup
    void set_fault_callback(FaultHandler handler, void* opaque) {
        fault_handler = handler;
        fault_opaque = opaque;
    }

    void set_mem_hook(MemHook hook, void* opaque) {
        mem_hook = hook;
        mem_hook_opaque = opaque;
        // Flush TLB to ensure hooks are caught immediately (forcing slow path)
        tlb.flush();
    }

    void set_smc_callback(SmcHandler handler, void* opaque) {
        smc_handler = handler;
        smc_opaque = opaque;
    }

    [[nodiscard]] Property get_property(GuestAddr addr) const {
        auto* dir = current_page_directory();
        if (!dir) return Property::None;
        const uint32_t l1_idx = addr >> 22;
        const uint32_t l2_idx = (addr >> 12) & 0x3FF;
        auto& chunk = dir->l1_directory[l1_idx];
        if (!chunk) return Property::None;
        return chunk->permissions[l2_idx];
    }

    void protect_mapped_range(GuestAddr addr, uint32_t size, uint8_t perms_raw) {
        if (size == 0) return;
        [[maybe_unused]] auto runtime_tlb_batch = scoped_runtime_tlb_publish_batch();
        auto* dir = current_page_directory();
        const auto perms = static_cast<Property>(perms_raw) & Property::RWX;
#if FIBERCPU_I386_SMP
        constexpr auto preserve = Property::Dirty | Property::StableBacking | Property::I386AnonymousBacking;
#else
        constexpr auto preserve = Property::Dirty | Property::StableBacking;
#endif
        const uint32_t start = addr & ~PAGE_MASK;
        const uint64_t limit = std::min(uint64_t{addr} + size, uint64_t{1} << 32);
        const uint64_t end = (limit + PAGE_MASK) & ~uint64_t{PAGE_MASK};

        for (uint64_t curr = start; curr < end; curr += PAGE_SIZE) {
            const auto guest_page = static_cast<GuestAddr>(curr);
            auto& chunk = dir->l1_directory[guest_page >> 22];
            const uint32_t slot = (guest_page >> 12) & 0x3FF;
            if (!chunk || !chunk->pages[slot]) continue;

            auto* page = chunk->pages[slot];
            auto& entry_perms = chunk->permissions[slot];
            const auto old_perms = entry_perms;
            const auto new_perms = perms | (old_perms & preserve);
            invalidate_code_before_permission_change(page, old_perms, new_perms);
            entry_perms = new_perms;
            update_host_page_alias(guest_page, page, old_perms, page, entry_perms);
        }
        tlb.flush();
        publish_runtime_tlb_flush_range_or_all(start, end);
    }

    bool map_host_page(GuestAddr addr, HostAddr host_page, uint8_t perms_raw) {
        if ((addr & PAGE_MASK) || !host_page) return false;
        [[maybe_unused]] auto runtime_tlb_batch = scoped_runtime_tlb_publish_batch();
        auto* dir = current_page_directory();
#if FIBERCPU_I386_SMP
        constexpr auto allowed = Property::RWX | Property::StableBacking | Property::I386AnonymousBacking;
#else
        constexpr auto allowed = Property::RWX | Property::StableBacking;
#endif
        auto perms = static_cast<Property>(perms_raw) & allowed;
        auto& chunk = dir->l1_directory[addr >> 22];
        const uint32_t slot = (addr >> 12) & 0x3FF;
        if (!chunk) chunk = std::make_unique<PageTableChunk>();

        auto* old_page = chunk->pages[slot];
        const auto old_perms = chunk->permissions[slot];
        if (old_page == host_page) {
            perms = perms | (old_perms & Property::Dirty);
            invalidate_code_before_permission_change(old_page, old_perms, perms);
        } else if (old_page && has_property(old_perms, Property::Exec)) {
#if FIBERCPU_I386_SMP
            invalidate_i386_parallel_code(reinterpret_cast<uintptr_t>(old_page));
#endif
            HostPageSet affected_host_pages;
            code_cache().InvalidateHostPage(reinterpret_cast<uintptr_t>(old_page), &affected_host_pages);
            refresh_smc_armed_for_host_pages(affected_host_pages);
        }

        chunk->pages[slot] = host_page;
        chunk->permissions[slot] = perms;
        update_host_page_alias(addr, old_page, old_perms, host_page, perms);
        tlb.flush_page(addr);
        publish_runtime_tlb_flush_deduped(addr);
        return true;
    }

    void munmap(GuestAddr addr, uint32_t size) {
        if (size == 0) return;
        [[maybe_unused]] auto runtime_tlb_batch = scoped_runtime_tlb_publish_batch();
        auto* dir = current_page_directory();
        const uint32_t start = addr & ~PAGE_MASK;
        const uint64_t limit = std::min(uint64_t{addr} + size, uint64_t{1} << 32);
        const uint64_t end = (limit + PAGE_MASK) & ~uint64_t{PAGE_MASK};

        for (uint64_t curr = start; curr < end; curr += PAGE_SIZE) {
            const auto guest_page = static_cast<GuestAddr>(curr);
            auto& chunk = dir->l1_directory[guest_page >> 22];
            const uint32_t slot = (guest_page >> 12) & 0x3FF;
            if (!chunk || !chunk->pages[slot]) continue;

            auto* old_page = chunk->pages[slot];
            const auto old_perms = chunk->permissions[slot];
#if FIBERCPU_I386_SMP
            invalidate_code_before_permission_change(old_page, old_perms, Property::None);
#elif FIBERCPU_GUEST_AARCH64
            if (code_cache().arm_blocks) invalidate_code_before_permission_change(old_page, old_perms, Property::None);
#endif
            chunk->pages[slot] = nullptr;
            chunk->permissions[slot] = Property::None;
            remove_host_page_alias(guest_page, old_page, old_perms);
            refresh_smc_armed_for_host_page(old_page);
        }
        tlb.flush();
        publish_runtime_tlb_flush_range_or_all(start, end);
    }

    // API: reset_memory - Replace page directory contents with a fresh empty one.
    // Discards the guest mappings while callers retain their backing pages.
    // Keep core identity stable so C# MMU handles remain valid.
    [[nodiscard]] bool reset_memory() {
        if (core_ && core_->IsExecutionActive()) return false;
        [[maybe_unused]] auto runtime_tlb_batch = scoped_runtime_tlb_publish_batch();
        if (!core_) {
            bind_core(CreateEmptyCore(), false);
            return true;
        }
#if FIBERCPU_GUEST_AARCH64
        if (has_arm_address_space()) {
#if FIBERCPU_AARCH64_SMP
            reset_code_cache();
#endif
            core_->arm_pages = std::make_unique<ArmPageTable>();
            invalidate_arm_tlb_all();
        } else
#endif
        {
            core_->page_directory = std::make_unique<PageDirectory>();
            page_dir = core_->page_directory.get();
#if FIBERCPU_GUEST_AARCH64
            core_->arm_pages.reset();
#endif
        }
#if FIBERCPU_AARCH64_SMP
        if (!has_arm_address_space())
#endif
            core_->code_cache.HardResetReleaseAll(1, 0);
        on_code_cache_hard_reset();
        core_->host_page_aliases.clear();
#if FIBERCPU_I386_PRIVATE_CLAIMS
        core_->i386_private_claims.clear();
        core_->i386_live_claims = 0;
        core_->i386_unaligned_views = 0;
#endif
        tlb.flush();
        publish_runtime_tlb_flush_all();
        return true;
    }

    void set_code_cache_budget_bytes(size_t bytes) {
#if FIBERCPU_AARCH64_SMP
        if (has_arm_address_space()) {
            core_->code_cache.SetBlockBudgetBytes(bytes);
            if (arm_cache_ && arm_cache_identity_ == core_->identity) arm_cache_->SetBlockBudgetBytes(bytes);
            return;
        }
#endif
        code_cache().SetBlockBudgetBytes(bytes);
    }

    [[nodiscard]] uintptr_t page_directory_identity() const { return core_ ? core_->identity : 0; }

    void flush_tlb_only() { tlb.flush(); }

    [[nodiscard]] MmuCore* detach_core() {
        if (owning_engine_is_executing()) return nullptr;
        if (!core_) {
            bind_core(CreateEmptyCore(), false);
        }

        auto* detached = RetainCore(core_);
        bind_core(create_core(std::make_unique<PageDirectory>(), core_), false);
        return detached;
    }

    [[nodiscard]] bool attach_core(MmuCore* core, bool add_ref = true) {
        if (owning_engine_is_executing()) return false;
        if (!core) {
            bind_core(CreateEmptyCore(), false);
            return true;
        }
        bind_core(core, add_ref);
        return true;
    }

    // Internal helper for resolution (TLB or Slow) without hooks
    [[nodiscard]] FORCE_INLINE MemResult<HostAddr> resolve_ptr(GuestAddr addr, Property req_perm);

    template <typename T>
    [[nodiscard]] FORCE_INLINE MemResult<T> read_no_utlb(GuestAddr addr);

    template <typename T>
    [[nodiscard]] FORCE_INLINE MemResult<void> write_no_utlb(GuestAddr addr, T val);

    // Returns a page-local span without running fault or memory hooks.
    // The caller must ensure its entire span stays inside this page.
    template <bool Write>
    [[nodiscard]] HostAddr try_bulk_page(GuestAddr address) {
#if FIBERCPU_I386_SMP
        if (i386_lane_cache_) return nullptr;
#endif
        if (mem_hook) return nullptr;
        const auto index = (address >> PAGE_SHIFT) & TLB_INDEX_MASK;
        const auto& entry = Write ? tlb.write_tlb[index] : tlb.read_tlb[index];
        if ((Write ? entry.WriteTag() : entry.ReadTag()) == (address & ~PAGE_MASK))
            return reinterpret_cast<HostAddr>(entry.addend + address);

        // Source and destination can occupy the same direct-mapped TLB
        // slot. Inspect the current page table without filling either slot.
        const auto* directory = current_page_directory();
        if (!directory) return nullptr;
        const auto& chunk = directory->l1_directory[address >> 22];
        const auto page_index = (address >> PAGE_SHIFT) & 0x3ff;
        if (!chunk || !chunk->pages[page_index]) return nullptr;
        const auto permissions = chunk->permissions[page_index];
        if constexpr (Write) {
            if (!has_property(permissions, Property::Write | Property::Dirty) ||
                has_property(permissions, Property::ForceWriteSlow))
                return nullptr;
        } else if (!has_property(permissions, Property::Read)) {
            return nullptr;
        }
        return chunk->pages[page_index] + (address & PAGE_MASK);
    }

#if FIBERCPU_GUEST_AARCH64
    [[nodiscard]] bool has_arm_address_space() const { return core_ && !core_->page_directory && core_->arm_pages; }
#if FIBERCPU_AARCH64_SMP
    bool prepare_arm_parallel_code_cache(int lane_count, bool exclusive);

    void select_arm_code_cache(bool parallel, int lane = -1, int lane_count = 0) {
        arm_private_code_cache_ = parallel;
        arm_cache_lane_ = lane;
        arm_cache_lane_count_ = lane_count;
        if (lane >= 0) {
            auto& cache = arm_code_cache();
#if FIBERCPU_BROWSER_SMP
            if (cache.browser_owner != browser_lane) {
                if (cache.requested_block_bytes) cache.HardResetReleaseAll();
                cache.browser_owner = browser_lane;
            }
#endif
            cache.block_budget_bytes = arm_lane_block_budget(lane, lane_count);
            return;
        }
        if (parallel && arm_cache_ && arm_cache_identity_ == core_->identity)
            arm_cache_->block_budget_bytes = core_->code_cache.block_budget_bytes;
    }
#endif
    void enable_arm_address_space();
#if FIBERCPU_GUEST_I386
    void enable_i386_address_space();
#endif
    static MmuCore* CloneArmCoreMappings(MmuCore& core);
    void set_arm_fault_callback(ArmFaultHandler handler, void* userdata);
    void set_arm_mem_hook(ArmMemHook handler, void* userdata);
    [[nodiscard]] bool has_arm_mem_hook() const;
    void flush_arm_tlb_for_hook();

    [[nodiscard]] ArmPageTable::Entry* find_arm_page(uint64_t address) const {
        auto* entry = core_->arm_pages->Find(address);
#if FIBERCPU_AARCH64_SMP
        if ((!entry || !entry->page) && core_->arm_fault_pages.pending.load(std::memory_order_acquire))
            return find_staged_arm_fault_page(address);
#endif
        return entry;
    }

    [[nodiscard]] const SoftTlb* arm_data_tlb(bool shared_memory, bool flat = false, bool shared_flat = false);
    [[nodiscard]] HostAddr resolve_arm_safe_for_read(uint64_t address, Property permission = Property::Read);
    [[nodiscard]] HostAddr resolve_arm_safe_for_write(uint64_t address);
    [[nodiscard]] Property get_arm_property(uint64_t address) const;
    [[nodiscard]] MemResult<HostAddr> resolve_arm_ptr(uint64_t address, Property permission);
#if FIBERCPU_AARCH64_HOST_ATOMICS
    void trace_arm_atomic(uint64_t address, const void* value, size_t size, bool write) {
        if (has_arm_mem_hook()) call_arm_mem_hook(address, value, size, write);
    }
#endif
#if FIBERCPU_AARCH64_SMP
    template <bool Write>
    bool copy_arm_guest_no_fault(uint64_t address, size_t size, std::conditional_t<Write, const void*, void*> buffer);
#endif
#if FIBERCPU_AARCH64_JIT
#if FIBERCPU_AARCH64_SMP
    [[nodiscard]] bool arm_block_can_compile(uint64_t guest_page, const uint8_t* backing) const {
        if (arm_cache_lane_ < 0 || !core_->arm_fault_pages.pending.load(std::memory_order_acquire)) return true;
        const auto* entry = core_->arm_pages->Find(guest_page);
        return entry && reinterpret_cast<const uint8_t*>(entry->page) == backing;
    }
#endif
    [[nodiscard]] const std::byte* try_arm_region_page(uint64_t address) const {
        if (!has_arm_address_space() || has_arm_mem_hook()) return nullptr;
        const auto* mapping = core_->arm_pages->Find(address);
        if (!mapping) return nullptr;
        const auto permissions = mapping->GetPermissions();
        if (!has_property(permissions, Property::Exec) || has_property(permissions, Property::Write)) return nullptr;
#if FIBERCPU_AARCH64_SMP
        if (has_property(permissions, Property::ArmCodeMutable)) return nullptr;
#endif
        return mapping->page;
    }
#endif

#if FIBERCPU_AARCH64_JIT
    struct ArmPageRegionStamp {
        uintptr_t mmu_identity;
        uintptr_t backing;
        uint64_t guest_page;
        uint64_t generation;
        uint64_t invalidation_epoch;

        bool operator==(const ArmPageRegionStamp&) const = default;
    };

    [[nodiscard]] std::optional<ArmPageRegionStamp> arm_page_region_stamp(uint64_t guest_page) const {
        if (!core_ || code_cache_flush_pending() || !code_cache().arm_blocks) return std::nullopt;
        const auto* backing = try_arm_region_page(guest_page);
        if (!backing) return std::nullopt;
        const auto& cache = code_cache();
        return ArmPageRegionStamp{core_->identity, reinterpret_cast<uintptr_t>(backing), guest_page, cache.generation,
                                  cache.arm_blocks->regions.invalidation_epoch};
    }

    bool publish_arm_page_region(const ArmPageRegionStamp& snapshot,
                                 std::span<const CodeCacheState::ArmBlocks::RegionEntry> members) {
        if (arm_page_region_stamp(snapshot.guest_page) != snapshot) return false;
        return code_cache().arm_blocks->InstallRegion(snapshot.guest_page, snapshot.backing, members);
    }
#endif
    [[nodiscard]] const std::byte* try_arm_executable_page(uint64_t address);
    [[nodiscard]] const std::byte* translate_arm_exec(EmuState* state, uint64_t address);
    template <bool Write>
    [[nodiscard]] HostAddr try_arm_cached_data_page(uint64_t address, bool* needs_atomic = nullptr);
    template <typename T>
    [[nodiscard]] MemResult<T> read_arm_no_utlb(uint64_t address);
    template <typename T>
    [[nodiscard]] MemResult<void> write_arm_no_utlb(uint64_t address, T value);

    bool map_arm_host_page(uint64_t address, HostAddr host_page, uint8_t permissions);
#if FIBERCPU_AARCH64_SMP
    ArmPageTable::Entry* find_staged_arm_fault_page(uint64_t address) const;
    bool can_install_arm_fault_page(uint64_t address, bool shared);
    bool reuse_arm_fault_page(uint64_t address, bool write) const;
    bool reuse_arm_fault_page_for_callback(uint64_t address);
    bool install_arm_fault_page(uint64_t address, HostAddr host_page, uint8_t permissions, bool shared) noexcept;
    bool install_resident_arm_file_fault_page(uint64_t address, HostAddr host_page, uint8_t permissions,
                                              bool shared) noexcept;
    void prepare_staged_arm_fault_pages() noexcept;
    void commit_staged_arm_fault_pages() noexcept;
#endif
    void protect_arm_mapped_range(uint64_t address, uint64_t size, uint8_t permissions);
    void unmap_arm_range(uint64_t address, uint64_t size);
    void invalidate_arm_code_cache_range(uint64_t address, uint64_t size);
    void invalidate_arm_code_cache_page(uint64_t address);
    template <class Visitor>
    void visit_arm_mappings(uint64_t address, uint64_t size, Visitor visitor) {
        if (!has_arm_address_space()) return;
        core_->arm_pages->VisitMapped(address, size, [&](uint64_t page, const ArmPageTable::Entry& entry) {
            return visitor(page, entry.page, entry.GetPermissions());
        });
    }

    [[nodiscard]] aarch64::detail::BasicBlock* lookup_arm_block(uint64_t pc, const uint8_t* executable) const {
        const auto& cache = code_cache();
        const auto base = reinterpret_cast<uintptr_t>(executable);
        return cache.arm_blocks && pc < ArmTaskSize ? cache.arm_blocks->Find({base, pc}) : nullptr;
    }

    void cache_arm_block(aarch64::detail::BasicBlock* block) {
        auto& cache = code_cache();
        if (!cache.arm_blocks) cache.arm_blocks = std::make_unique<CodeCacheState::ArmBlocks>();
        const auto base = reinterpret_cast<uintptr_t>(block->executable_page);
        cache.arm_blocks->Insert(block, {base, block->start_pc()});
        ++cache.arm_block_allocations;
#if FIBERCPU_BROWSER_BOOT_PROFILE
        // Sample a stable subset of guest PCs across all caches, not every Nth allocation.
        if (browser_cache_trace && (uint32_t(block->start_pc() >> 2) * 2654435761u >> 26) == 0) {
            // Compare both layouts on identical decoded instructions, including
            // sentinel slots and the allocator's 16-byte header alignment.
            const unsigned units = block->sentinel_slot_index + unsigned(block->HasSentinel());
            TraceCache(CacheEvent::CompactDecode, core_->identity, cache.generation, block->start_pc(),
                       TraceBlockDigest(*block), (units << 16) | cache.last_block_size);
        }
#endif
#if !FIBERCPU_AARCH64_SMP
        refresh_smc_armed_for_host_page(reinterpret_cast<HostAddr>(base));
#endif
    }

    [[nodiscard]] void* try_allocate_arm_block_bytes(size_t size, uint64_t pc);

#endif

    template <typename T>
    [[nodiscard]] FORCE_INLINE MemResult<T> read_tlb_only(GuestAddr addr, MicroTLB* utlb);

    template <typename T>
    [[nodiscard]] FORCE_INLINE MemResult<HostAddr> try_write_target_tlb(GuestAddr addr, MicroTLB* utlb);

    template <typename T, bool Store, bool FlushOnMiss = true>
    [[nodiscard]] FORCE_INLINE MemResult<std::conditional_t<Store, void, HostAddr>> write_tlb_impl(GuestAddr addr,
                                                                                                   T val,
                                                                                                   MicroTLB* utlb);

    template <typename T>
    [[nodiscard]] FORCE_INLINE MemResult<void> write_tlb_only(GuestAddr addr, T val, MicroTLB* utlb);

    template <typename T, bool fail_on_tlb_miss = false>
    [[nodiscard]] FORCE_INLINE MemResult<T> read(GuestAddr addr, MicroTLB* utlb, const DecodedOp* cur_op);

    template <typename T, bool fail_on_tlb_miss = false>
    [[nodiscard]] FORCE_INLINE MemResult<void> write(GuestAddr addr, T val, MicroTLB* utlb, const DecodedOp* cur_op);

    template <typename T, bool fail_on_tlb_miss = false>
    [[nodiscard]] FORCE_INLINE MemResult<T> read(GuestAddr addr, MicroTLB* utlb, std::nullptr_t) = delete;

    template <typename T, bool fail_on_tlb_miss = false>
    [[nodiscard]] FORCE_INLINE MemResult<void> write(GuestAddr addr, T val, MicroTLB* utlb, std::nullptr_t) = delete;

    // Slow Path: Hooks, Resolution, Faults
    template <typename T>
    [[nodiscard]] MemResult<T> read_slow(GuestAddr addr);

    template <typename T>
    [[nodiscard]] MemResult<void> write_slow(GuestAddr addr, T val);

    // Replay-only access when both pages already have valid L2 entries.
    template <bool Store>
    [[nodiscard]] bool try_cross_page_dword_tlb(GuestAddr addr, std::byte* value);

    // Optimized Cross-Page Access
    template <typename T>
    [[nodiscard]] MemResult<T> read_cross_page(GuestAddr addr);

    template <typename T>
    [[nodiscard]] MemResult<void> write_cross_page(GuestAddr addr, T val);

    // Fetch Instruction Pointer
    [[nodiscard]] inline const std::byte* translate_exec(EmuState* state, GuestAddr addr);
    // The caller supplies a page-aligned address. A miss must not invoke fault callbacks.
    [[nodiscard]] inline const std::byte* try_executable_page(GuestAddr page);

    // Read for Execution (Instruction Fetch)
    template <typename T>
    [[nodiscard]] inline T read_for_exec(EmuState* state, GuestAddr addr);

    // Probe Execution (Check if address is executable without faulting)
    [[nodiscard]] inline bool probe_exec(GuestAddr addr) {
        auto* dir = current_page_directory();
        if (!dir) return false;
        const uint32_t l1_idx = addr >> 22;
        const uint32_t l2_idx = (addr >> 12) & 0x3FF;
        auto& chunk = dir->l1_directory[l1_idx];
        if (!chunk) return false;

        // Check only permissions. The page might be mapped but not yet populated (demand paging).
        // If it's mapped as Exec, we allow the decoder to "see" it speculatively.
        Property current_perm = chunk->permissions[l2_idx];
        return has_property(current_perm, Property::Exec);
    }

#ifdef ENABLE_TLB_STATS
public:
    TlbStats stats;
    DispatchStats dispatch_stats;
#endif
};
}  // namespace fiberish::mem
