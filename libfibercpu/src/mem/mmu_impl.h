#pragma once
#include <cstring>
#include <limits>
#include "../logger.h"
#include "../state.h"  // Ensure EmuState is defined
#include "arm_shared_memory.h"
#if FIBERCPU_I386_SMP
#include "i386_shared_memory.h"
#endif
#include "mmu.h"

namespace fiberish::mem {

static FORCE_INLINE bool ShouldInterceptExecWriteForSmc(EmuState* state) {
    // Only called for ForceWriteSlow pages. That bit is armed by backing-page
    // identity, including distant writable aliases of executable mappings.
    // Invalidation alone cannot stop the already executing decoded-op chain.
    return state->intercept_exec_write_for_smc && !state->allow_write_exec_page;
}

inline EmuState* Mmu::get_state() {
    const intptr_t offset = reinterpret_cast<intptr_t>(&(static_cast<EmuState*>(nullptr)->mmu));
    return reinterpret_cast<EmuState*>(reinterpret_cast<char*>(this) - offset);
}

inline bool Mmu::owning_engine_is_executing() { return get_state()->native_execution_active; }

#if FIBERCPU_I386_SMP
inline bool Mmu::prepare_i386_parallel_code_cache(int lane_count) {
    if (!can_run_i386_parallel() || lane_count < 2 || lane_count > MmuCore::kMaxI386VirtualCpus ||
        core_->IsExecutionActive())
        return false;
    if (core_->i386_lane_count == lane_count) return true;

    const bool first_parallel_use = core_->i386_lane_count == 0;
    for (auto& lane : core_->i386_lane_code_caches) lane.cache.reset();
    core_->i386_lane_count = lane_count;
    if (first_parallel_use) {
        const auto batch = scoped_runtime_tlb_publish_batch();
        // Writes to any executable backing must be replayed by the owner,
        // including code never decoded by the serial cache.
        for (const auto& [backing, aliases] : core_->host_page_aliases)
            if (aliases.exec_count) refresh_smc_armed_for_host_page(reinterpret_cast<HostAddr>(backing));
    }
    return true;
}

inline bool Mmu::select_i386_parallel_cache(int lane, int lane_count, bool direct_data) {
    if (!can_run_i386_parallel() || lane < 0 || lane >= lane_count || lane_count != core_->i386_lane_count ||
        i386_lane_cache_)
        return false;
    auto& slot = core_->i386_lane_code_caches[lane];
    if (slot.owned.test_and_set(std::memory_order_acquire)) return false;
    if (!slot.cache) {
        slot.cache = std::make_unique<CodeCacheState>();
        slot.cache->block_budget_bytes = std::max(size_t{1}, core_->code_cache.block_budget_bytes / size_t(lane_count));
        slot.cache->run_options = core_->code_cache.run_options;
#if FIBERCPU_LLVM_JIT
        slot.cache->llvm_cache_epoch = LLVMJitCacheEpoch();
#endif
    }
    i386_lane_cache_ = &slot;
    if (!i386_tlb_is_parallel_ || i386_direct_data_ != direct_data) tlb.flush();
    i386_tlb_is_parallel_ = true;
    i386_direct_data_ = direct_data;
    clear_block_lookup_cache();
    seen_code_cache_generation_ = slot.cache->generation;
    return true;
}

inline void Mmu::deselect_i386_parallel_cache() {
    auto* slot = std::exchange(i386_lane_cache_, nullptr);
    if (!slot) return;
    clear_block_lookup_cache();
    seen_code_cache_generation_ = core_->code_cache.generation;
    auto* state = get_state();
    state->last_block = &core_->code_cache.dummy_invalid_block;
#if FIBERCPU_BLOCK_COMPILATION || FIBERCPU_WASM_JIT
    state->llvm_hot_block = nullptr;
#endif
    slot->owned.clear(std::memory_order_release);
}

#if FIBERCPU_I386_PRIVATE_CLAIMS
inline void Mmu::publish_i386_claim(HostAddr page, bool active) {
    const auto backing = reinterpret_cast<uintptr_t>(page);
    const auto entry = core_->host_page_aliases.find(backing);
    if (entry == core_->host_page_aliases.end() || !core_->page_directory) return;
    auto batch = scoped_runtime_tlb_publish_batch();
    const auto* dir = current_page_directory();
    // The owner joins the lanes before this change. Each engine consumes the
    // shootdown before either ordinary or compiled execution reuses its TLB.
    for (auto address : entry->second.guest_pages) {
        auto& perm = dir->l1_directory[address >> 22]->permissions[(address >> 12) & 0x3ff];
        perm = active ? perm | Property::I386PrivateClaim : perm & ~Property::I386PrivateClaim;
        tlb.flush_page(address);
        publish_runtime_tlb_flush_deduped(address);
    }
}

inline void Mmu::retire_i386_claim(HostAddr page) {
    if (!core_->i386_live_claims) return;
    const auto it = core_->i386_private_claims.find(reinterpret_cast<uintptr_t>(page));
    if (it == core_->i386_private_claims.end() || !it->second) return;
    it->second = 0;
    --core_->i386_live_claims;
    publish_i386_claim(page, false);
}

inline bool Mmu::reconcile_i386_claim(GuestAddr addr, uintptr_t backing, bool revoke, bool eligible) {
    if (!core_ || !core_->page_directory || core_->IsExecutionActive() ||
        try_get_host_page_base(addr) != backing) return false;
    if (revoke) {
        if (!core_->HasI386Claim(backing)) return false;
        retire_i386_claim(reinterpret_cast<HostAddr>(backing));
        return true;
    }
    constexpr auto required = Property::RW | Property::Dirty | Property::StableBacking | Property::I386AnonymousBacking;
    if (!eligible || core_->i386_unaligned_views || (backing & PAGE_MASK) ||
        !has_property(get_property(addr), required) || core_->i386_private_claims.size() >= MmuCore::kI386ClaimLimit)
        return false;
    const auto found = core_->host_page_aliases.find(backing);
    if (found == core_->host_page_aliases.end() || found->second.exec_count) return false;
    auto* state = get_state();
    if (!state->i386_claim_identity) state->i386_claim_identity = next_identity();
    if (!core_->i386_private_claims.try_emplace(backing, state->i386_claim_identity).second) return false;
    ++core_->i386_live_claims;
    publish_i386_claim(reinterpret_cast<HostAddr>(backing), true);
    return true;
}

inline bool Mmu::owns_i386_claim(GuestAddr addr, HostAddr page) {
    auto* state = get_state();
    const auto backing = reinterpret_cast<uintptr_t>(page);
    const auto it = core_->i386_private_claims.find(backing);
    if (it != core_->i386_private_claims.end() && it->second && it->second == state->i386_claim_identity)
        return true;
    state->i386_claim_request = {core_->identity, backing, addr, true};
    state->RequestI386OwnerRetry();
    return false;
}

inline void Mmu::request_i386_unsupported_transfer(GuestAddr addr, HostAddr pointer, size_t width) {
    auto* state = get_state();
    state->RequestI386OrdinaryMemoryRetry(pointer, width);
    // Only an ordinary in-page transfer lacking a host atomic granule can
    // initiate a claim. Guest faults and locked replays take their old path.
    if (!state->i386_cross16_owner_replay || width > 8 || (addr & 63) + width > 64 ||
        core_->i386_unaligned_views || core_->i386_private_claims.size() >= MmuCore::kI386ClaimLimit ||
        !has_property(get_property(addr), Property::I386AnonymousBacking)) return;
    const auto backing = reinterpret_cast<uintptr_t>(pointer) & ~uintptr_t(PAGE_MASK);
    if (!core_->i386_private_claims.contains(backing))
        state->i386_claim_request = {core_->identity, backing, addr, false};
}
#endif

inline HostAddr Mmu::resolve_i386_atomic_ptr(GuestAddr address) {
    constexpr auto required = Property::Read | Property::Write | Property::Dirty | Property::StableBacking;
    if (!i386_lane_cache_ || !has_property(get_property(address), required) ||
        has_property(get_property(address), Property::ForceWriteSlow))
        return nullptr;
#if FIBERCPU_I386_PRIVATE_CLAIMS
    if (has_property(get_property(address), Property::I386PrivateClaim)) {
        const auto backing = try_get_host_page_base(address);
        if (backing) (void)owns_i386_claim(address, reinterpret_cast<HostAddr>(*backing));
        return nullptr;  // A claimed backing still takes precise owner LOCK replay.
    }
#endif
    return resolve_safe_for_read(address, required);
}
#endif

inline void Mmu::on_code_cache_hard_reset() {
#if FIBERCPU_LLVM_JIT && FIBERCPU_GUEST_I386
    if (auto& async = i386_llvm_async_state()) CancelPendingLLVMBlockCompilations(*async);
#endif
    clear_block_lookup_cache();
    seen_code_cache_generation_ = core_
#if FIBERCPU_I386_SMP
                                      ? (i386_lane_cache_ ? code_cache().generation : core_->code_cache.generation)
#else
                                      ? core_->code_cache.generation
#endif
                                      : 0;
    if (auto* state = get_state()) {
        state->last_block = invalid_code_block();
#if FIBERCPU_BLOCK_COMPILATION || FIBERCPU_WASM_JIT
        state->llvm_hot_block = nullptr;
#endif
    }
}

inline void* Mmu::try_allocate_block_bytes(size_t size, uint32_t guest_eip) {
    sync_code_cache_generation();

    auto& cache = code_cache();
    if (code_cache_flush_pending()) return nullptr;
    if (cache.ShouldFlushForAllocation(size)) {
        // A block allocation must never reclaim storage borrowed by a decoder
        // or a running native operation chain.
        if (cache.requested_block_bytes == 0) return nullptr;
        cache.pending_flush = true;
        cache.pending_budget_flush = true;
        const size_t bytes_before_flush = cache.requested_block_bytes;
        const size_t valid_blocks_before_flush = cache.CountValidBlocks();
        const size_t total_blocks_before_flush = cache.AllocatedBlockCount();
        const uint64_t next_flush_count = cache.flush_count + 1;
        const uintptr_t mmu_identity = core_ ? core_->identity : 0;

        LogMsgState(get_state(), LogWarning,
                    "[CodeCacheBudgetFlush] mmu=0x%zx budget=%zu bytes_before=%zu alloc=%zu valid_blocks=%zu "
                    "all_blocks=%zu flush_count=%llu guest_eip=0x%08x pending=1",
                    static_cast<size_t>(mmu_identity), cache.block_budget_bytes, bytes_before_flush, size,
                    valid_blocks_before_flush, total_blocks_before_flush,
                    static_cast<unsigned long long>(next_flush_count), guest_eip);

        return nullptr;
    }

    void* block_mem = cache.block_pool.allocate(size, alignof(BasicBlock));
    cache.NoteAllocatedBlockBytes(size);
#ifdef ENABLE_TLB_STATS
    ++dispatch_stats.block_allocations;
    dispatch_stats.block_allocated_bytes += size;
#endif
    return block_mem;
}

// Signal Fault
[[nodiscard]] FORCE_INLINE EmuStatus Mmu::signal_fault(uint32_t addr, Property access) {
    // Always Trigger Precise Fault mechanism to stop current block execution
    // and allow retry (if handled) or stop (if not).

    bool handled = false;
    if (fault_handler) {
        handled = (bool)fault_handler(fault_opaque, addr, static_cast<int>(access));
    }

    if (!handled) {
        get_state()->status = EmuStatus::Fault;
    }

    // Caller MUST check status; if not Running, exit from DecodedOp chain
    return get_state()->status;
}

FORCE_INLINE void Mmu::sync_dirty(GuestAddr vaddr) {
    const uint32_t l1_idx = vaddr >> 22;
    const uint32_t l2_idx = (vaddr >> 12) & 0x3FF;
    auto* dir = current_page_directory();
    if (!dir) return;
    auto& chunk = dir->l1_directory[l1_idx];
    if (chunk) {
        chunk->permissions[l2_idx] = chunk->permissions[l2_idx] | Property::Dirty;
    }
}

// Resolve Slow
[[nodiscard]] FORCE_INLINE MemResult<HostAddr> Mmu::resolve_slow(GuestAddr addr, Property req_perm) {
    auto* dir = current_page_directory();
    if (!dir) return std::unexpected(FaultCode::PageFault);

    const uint32_t l1_idx = addr >> 22;
    const uint32_t l2_idx = (addr >> 12) & 0x3FF;
    const uint32_t offset = addr & PAGE_MASK;
    auto* chunk = dir->l1_directory[l1_idx].get();
    if (!chunk || !chunk->pages[l2_idx] || !has_property(chunk->permissions[l2_idx], req_perm)) {
        if (signal_fault(addr, req_perm) != EmuStatus::Running) return std::unexpected(FaultCode::PageFault);

        // A fault callback may replace the mapping or its entire MMU.
        dir = current_page_directory();
        chunk = dir ? dir->l1_directory[l1_idx].get() : nullptr;
        if (!chunk || !chunk->pages[l2_idx] || !has_property(chunk->permissions[l2_idx], req_perm))
            return std::unexpected(FaultCode::PageFault);
    }

    auto current_perm = chunk->permissions[l2_idx];
    auto* page_base = chunk->pages[l2_idx];
#if FIBERCPU_I386_SMP
    if (i386_lane_cache_) {
        const bool stable = has_property(current_perm, Property::StableBacking) &&
                            (reinterpret_cast<uintptr_t>(page_base) & 15) == 0;
        const bool write_ready = has_property(current_perm, Property::Dirty) &&
                                 !has_property(current_perm, Property::ForceWriteSlow) && stable;
        if ((!stable && (has_property(req_perm, Property::Read) || has_property(req_perm, Property::Exec))) ||
            (!write_ready && has_property(req_perm, Property::Write))) {
            get_state()->RequestI386OwnerRetry();
            return std::unexpected(FaultCode::PageFault);
        }
        if (!write_ready) current_perm = current_perm & ~Property::Write;
#if FIBERCPU_I386_PRIVATE_CLAIMS
        if (has_property(current_perm, Property::I386PrivateClaim)) {
            if (!owns_i386_claim(addr, page_base)) return std::unexpected(FaultCode::PageFault);
            tlb.fill(addr, page_base, current_perm & ~Property::Exec, false);
            return page_base + offset;
        }
#endif
        const bool shared_data = !i386_direct_data_ ||
                                 !has_property(current_perm, Property::I386AnonymousBacking);
        tlb.fill(addr, page_base, current_perm, shared_data);
        return page_base + offset;
    }
    if (i386_tlb_is_parallel_) {
        tlb.flush();
        i386_tlb_is_parallel_ = false;
    }
#endif
    if (has_property(req_perm, Property::Write) && !has_property(current_perm, Property::Dirty)) {
        current_perm = current_perm | Property::Dirty;
        chunk->permissions[l2_idx] = current_perm;
    }

    if (!mem_hook) tlb.fill(addr, page_base, current_perm);

    return page_base + offset;
}

// Resolve Ptr
[[nodiscard]] FORCE_INLINE MemResult<HostAddr> Mmu::resolve_ptr(GuestAddr addr, Property req_perm) {
    const size_t idx = (addr >> PAGE_SHIFT) & TLB_INDEX_MASK;
    const uint32_t tag = addr & ~PAGE_MASK;

    const bool read = req_perm == Property::Read;
    const auto& tlb_array = read ? tlb.read_tlb : tlb.write_tlb;
    const auto entry = tlb_array[idx];

    const auto entry_tag = read ? entry.ReadTag() : entry.WriteTag();
    if (entry_tag == tag) [[likely]] {
        return reinterpret_cast<HostAddr>(entry.addend + addr);
    }
#if FIBERCPU_I386_SMP
    if (i386_lane_cache_ && entry_tag == (tag | I386SharedTlbBit))
        return reinterpret_cast<HostAddr>(entry.addend + addr);
#endif

    return resolve_slow(addr, req_perm);
}

// Read No UTLB
template <typename T>
[[nodiscard]] FORCE_INLINE MemResult<T> Mmu::read_no_utlb(GuestAddr addr) {
    const GuestAddr end_addr = addr + sizeof(T) - 1;
    const uint32_t target_tag = addr & ~PAGE_MASK;
    const uint32_t cross_page_mask = (addr ^ end_addr) & ~PAGE_MASK;

    const size_t idx = (addr >> PAGE_SHIFT) & TLB_INDEX_MASK;
    const auto entry = tlb.read_tlb[idx];

    if (((entry.ReadTag() ^ target_tag) | cross_page_mask) == 0) [[likely]] {
#ifdef ENABLE_TLB_STATS
        stats.l2_read_hits++;
        stats.total_reads++;
#endif
        T val;
        std::memcpy(&val, (const void*)(entry.addend + addr), sizeof(T));
        return val;
    }

#ifdef ENABLE_TLB_STATS
    stats.read_misses++;
    stats.total_reads++;
#endif
    return read_slow<T>(addr);
}

// Write No UTLB
template <typename T>
[[nodiscard]] FORCE_INLINE MemResult<void> Mmu::write_no_utlb(GuestAddr addr, T val) {
    const GuestAddr end_addr = addr + sizeof(T) - 1;
    const uint32_t target_tag = addr & ~PAGE_MASK;
    const uint32_t cross_page_mask = (addr ^ end_addr) & ~PAGE_MASK;

    const size_t idx = (addr >> PAGE_SHIFT) & TLB_INDEX_MASK;
    const auto entry = tlb.write_tlb[idx];

    if (((entry.WriteTag() ^ target_tag) | cross_page_mask) == 0) [[likely]] {
#ifdef ENABLE_TLB_STATS
        stats.l2_write_hits++;
        stats.total_writes++;
#endif
        std::memcpy((void*)(entry.addend + addr), &val, sizeof(T));
        return {};
    }

#ifdef ENABLE_TLB_STATS
    stats.write_misses++;
    stats.total_writes++;
#endif
    return write_slow<T>(addr, val);
}

// Both pages must already be accessible. Write hits also guarantee Dirty
// and exclude ForceWriteSlow. Memory hooks flush and disable TLB fills.
template <bool Store>
bool Mmu::try_cross_page_dword_tlb(GuestAddr addr, std::byte* value) {
    constexpr size_t Width = sizeof(uint32_t);
    const uint32_t first_size = PAGE_SIZE - (addr & PAGE_MASK);
    if (first_size >= Width) return false;

    const uint32_t first_tag = addr & ~PAGE_MASK;
    const uint32_t second_tag = first_tag + PAGE_SIZE;
    const auto& entries = Store ? tlb.write_tlb : tlb.read_tlb;
    const auto& first = entries[(first_tag >> PAGE_SHIFT) & TLB_INDEX_MASK];
    const auto& second = entries[(second_tag >> PAGE_SHIFT) & TLB_INDEX_MASK];
    if ((Store ? first.WriteTag() : first.ReadTag()) != first_tag ||
        (Store ? second.WriteTag() : second.ReadTag()) != second_tag) {
        return false;
    }

    auto* first_ptr = reinterpret_cast<std::byte*>(first.addend + addr);
    auto* second_ptr = reinterpret_cast<std::byte*>(second.addend + second_tag);
    auto transfer = [&]<size_t First>() {
        if constexpr (Store) {
            std::memcpy(first_ptr, value, First);
            std::memcpy(second_ptr, value + First, Width - First);
        } else {
            std::memcpy(value, first_ptr, First);
            std::memcpy(value + First, second_ptr, Width - First);
        }
    };
    switch (first_size) {
        case 1:
            transfer.template operator()<1>();
            break;
        case 2:
            transfer.template operator()<2>();
            break;
        case 3:
            transfer.template operator()<3>();
            break;
        default:
            return false;
    }
#ifdef ENABLE_TLB_STATS
    if constexpr (Store) {
        stats.l2_write_hits++;
        stats.total_writes++;
    } else {
        stats.l2_read_hits++;
        stats.total_reads++;
    }
#endif
    return true;
}

template <typename T>
struct MicroTlbAccessGuard {
    static_assert(sizeof(T) <= PAGE_SIZE);
    GuestAddr addr;
    GuestAddr tag = addr & ~PAGE_MASK;

    FORCE_INLINE bool can_probe() const {
        // Check the offset once, independently of either cached tag.
        return (addr & PAGE_MASK) <= PAGE_SIZE - sizeof(T);
    }

    FORCE_INLINE bool matches(GuestAddr cached_tag) const {
        // Compare all bits so the unaligned invalid tag cannot match.
        return cached_tag == tag;
    }

#if FIBERCPU_I386_SMP
    FORCE_INLINE bool matches_shared(GuestAddr cached_tag) const {
        return cached_tag == (tag | I386SharedTlbBit);
    }
#endif
};

#ifdef FIBERCPU_LLVM_BLOCK_TEMPLATE
extern "C" [[gnu::const]] HostAddr FiberLLVMGuestAddress(uintptr_t address);
#if FIBERCPU_I386_SMP
extern "C" [[gnu::const]] bool FiberLLVMSharedI386Memory();
#endif
#endif

static FORCE_INLINE HostAddr GuestTlbHostAddress(uintptr_t address) {
#ifdef FIBERCPU_LLVM_BLOCK_TEMPLATE
    return FiberLLVMGuestAddress(address);
#else
    return reinterpret_cast<HostAddr>(address);
#endif
}

#if FIBERCPU_I386_SMP
// Keep native scalar handlers in tail-dispatch form on ordinary TLB hits.
// Unaligned shared scalar accesses use the existing blocking transfer on the
// same worker. The LLVM block template already has its own call frame.
#if defined(FIBERCPU_LLVM_BLOCK_TEMPLATE)
static constexpr bool InlineI386UnalignedTlb = true;
#else
static constexpr bool InlineI386UnalignedTlb = false;
#endif
#endif

template <typename T>
MemResult<T> Mmu::read_tlb_only(GuestAddr addr, MicroTLB* utlb) {
    const MicroTlbAccessGuard<T> guard{addr};
    if (guard.can_probe()) [[likely]] {
        if (guard.matches(utlb->ReadTag())) [[likely]] {
#ifdef ENABLE_TLB_STATS
            stats.l1_read_hits++;
            stats.total_reads++;
#endif
            T val;
            std::memcpy(&val, GuestTlbHostAddress(utlb->addend + addr), sizeof(T));
            return val;
        }
#if FIBERCPU_I386_SMP && defined(FIBERCPU_LLVM_BLOCK_TEMPLATE)
        if (guard.matches_shared(utlb->ReadTag())
#ifdef FIBERCPU_LLVM_BLOCK_TEMPLATE
            && FiberLLVMSharedI386Memory()
#endif
            && i386_lane_cache_) {
            T value;
            // Read and write tags from the same entry share one backing.
            // The write tag excludes clean and write-intercepted pages.
            const bool can_host_rmw = I386HasHostMisalignedRmw && guard.matches_shared(utlb->WriteTag());
            if (TryI386SharedTransfer<false, InlineI386UnalignedTlb>(addr, GuestTlbHostAddress(utlb->addend + addr),
                                                                   value, can_host_rmw))
                return value;
        }
#endif

        const size_t idx = (addr >> PAGE_SHIFT) & TLB_INDEX_MASK;
        const auto entry = tlb.read_tlb[idx];

        if (guard.matches(entry.ReadTag())) [[likely]] {
#ifdef ENABLE_TLB_STATS
            stats.l2_read_hits++;
            stats.total_reads++;
#endif
            T val;
            std::memcpy(&val, GuestTlbHostAddress(entry.addend + addr), sizeof(T));

            *utlb = entry;
            return val;
        }
#if FIBERCPU_I386_SMP && defined(FIBERCPU_LLVM_BLOCK_TEMPLATE)
        if (guard.matches_shared(entry.ReadTag())
#ifdef FIBERCPU_LLVM_BLOCK_TEMPLATE
            && FiberLLVMSharedI386Memory()
#endif
            && i386_lane_cache_) {
            T value;
            const bool can_host_rmw = I386HasHostMisalignedRmw && guard.matches_shared(entry.WriteTag());
            if (TryI386SharedTransfer<false, InlineI386UnalignedTlb>(addr, GuestTlbHostAddress(entry.addend + addr),
                                                                   value, can_host_rmw)) {
                *utlb = entry;
                return value;
            }
        }
#endif
#if FIBERCPU_I386_SMP && !defined(FIBERCPU_LLVM_BLOCK_TEMPLATE)
        if (i386_lane_cache_) {
            const bool shared_l1 = guard.matches_shared(utlb->ReadTag());
            if (shared_l1 || guard.matches_shared(entry.ReadTag())) {
                const auto addend = shared_l1 ? utlb->addend : entry.addend;
                T value;
                if (TryI386SharedTransfer<false, false>(addr, GuestTlbHostAddress(addend + addr), value)) {
                    if (!shared_l1) *utlb = entry;
                    return value;
                }
            }
        }
#endif
    }

    InvalidateMicroTLB(utlb);

#ifdef ENABLE_TLB_STATS
    stats.read_misses++;
    stats.total_reads++;
#endif

    return std::unexpected(FaultCode::PageFault);
}

template <typename T>
FORCE_INLINE void StoreGuestValue(const EmuState* state, HostAddr host, const T& value) {
#if defined(__has_builtin)
#if __has_builtin(__builtin_assume_separate_storage)
    // Callers allocate guest backing separately from the engine.
    __builtin_assume_separate_storage(state, host);
#endif
#endif
    (void)state;
    std::memcpy(host, &value, sizeof(T));
}

template <typename T, bool Store, bool FlushOnMiss>
MemResult<std::conditional_t<Store, void, HostAddr>> Mmu::write_tlb_impl(GuestAddr addr, T val, MicroTLB* utlb) {
    const MicroTlbAccessGuard<T> guard{addr};
    if (guard.can_probe()) [[likely]] {
        if (guard.matches(utlb->WriteTag())) [[likely]] {
#ifdef ENABLE_TLB_STATS
            stats.l1_write_hits++;
            stats.total_writes++;
#endif
            auto* host = GuestTlbHostAddress(utlb->addend + addr);
            if constexpr (Store) {
                StoreGuestValue(get_state(), host, val);
                return {};
            } else {
                return host;
            }
        }
#if FIBERCPU_I386_SMP && defined(FIBERCPU_LLVM_BLOCK_TEMPLATE)
        if constexpr (Store) {
            if (guard.matches_shared(utlb->WriteTag())
#ifdef FIBERCPU_LLVM_BLOCK_TEMPLATE
                && FiberLLVMSharedI386Memory()
#endif
                && i386_lane_cache_ && TryI386SharedTransfer<true, InlineI386UnalignedTlb>(
                                          addr, GuestTlbHostAddress(utlb->addend + addr), val))
                return {};
        }
#endif

        const size_t idx = (addr >> PAGE_SHIFT) & TLB_INDEX_MASK;
        const auto entry = tlb.write_tlb[idx];

        if (guard.matches(entry.WriteTag())) [[likely]] {
#ifdef ENABLE_TLB_STATS
            stats.l2_write_hits++;
            stats.total_writes++;
#endif
            // Preserve ordinary-store ordering. The RMW specialization only
            // obtains the target; Store is compile-time.
            auto* host = GuestTlbHostAddress(entry.addend + addr);
            if constexpr (Store) StoreGuestValue(get_state(), host, val);

            *utlb = entry;
            if constexpr (Store)
                return {};
            else
                return host;
        }
#if FIBERCPU_I386_SMP && defined(FIBERCPU_LLVM_BLOCK_TEMPLATE)
        if constexpr (Store) {
            if (guard.matches_shared(entry.WriteTag())
#ifdef FIBERCPU_LLVM_BLOCK_TEMPLATE
                && FiberLLVMSharedI386Memory()
#endif
                && i386_lane_cache_ && TryI386SharedTransfer<true, InlineI386UnalignedTlb>(
                                          addr, GuestTlbHostAddress(entry.addend + addr), val)) {
                *utlb = entry;
                return {};
            }
        }
#endif
#if FIBERCPU_I386_SMP && !defined(FIBERCPU_LLVM_BLOCK_TEMPLATE)
        if constexpr (Store) {
            if (i386_lane_cache_) {
                const bool shared_l1 = guard.matches_shared(utlb->WriteTag());
                if (shared_l1 || guard.matches_shared(entry.WriteTag())) {
                    const auto addend = shared_l1 ? utlb->addend : entry.addend;
                    if (TryI386SharedTransfer<true, false>(addr, GuestTlbHostAddress(addend + addr), val)) {
                        if (!shared_l1) *utlb = entry;
                        return {};
                    }
                }
            }
        }
#endif
    }

    // A write miss can be followed by a slow-path COW remap on this page.
    // Invalidate both read/write micro-TLB tags to avoid stale read hits
    // against the pre-remap addend in the same translated block.
    InvalidateMicroTLB(utlb);
    // Nonblocking instruction writes tail-dispatch to MemoryOpGeneric. Its
    // blocking write repeats this miss check and flushes before any remap.
    // Blocking writes, direct TLB users and carry-RMW keep immediate flushing.
    if constexpr (FlushOnMiss) tlb.flush_page(addr);
#ifdef ENABLE_TLB_STATS
    stats.write_misses++;
    stats.total_writes++;
#endif

    return std::unexpected(FaultCode::PageFault);
}

template <typename T>
MemResult<HostAddr> Mmu::try_write_target_tlb(GuestAddr addr, MicroTLB* utlb) {
    return write_tlb_impl<T, false>(addr, T{}, utlb);
}

template <typename T>
MemResult<void> Mmu::write_tlb_only(GuestAddr addr, T val, MicroTLB* utlb) {
    return write_tlb_impl<T, true>(addr, val, utlb);
}

// Read
template <typename T, bool fail_on_tlb_miss>
[[nodiscard]] FORCE_INLINE MemResult<T> Mmu::read(GuestAddr addr, MicroTLB* utlb, const DecodedOp* cur_op) {
    if (auto result = read_tlb_only<T>(addr, utlb)) return result;
    // Nonblocking callers pass the op to the replay handler. Only blocking
    // accesses can invoke observers before returning to the opcode.
    if constexpr (fail_on_tlb_miss) {
        return std::unexpected(FaultCode::PageFault);
    } else {
        get_state()->sync_eip_to_op_start(cur_op);
        return read_slow<T>(addr);
    }
}

// Write
template <typename T, bool fail_on_tlb_miss>
[[nodiscard]] FORCE_INLINE MemResult<void> Mmu::write(GuestAddr addr, T val, MicroTLB* utlb, const DecodedOp* cur_op) {
    if (auto result = write_tlb_impl<T, true, !fail_on_tlb_miss>(addr, val, utlb)) return result;
    if constexpr (fail_on_tlb_miss) {
        return std::unexpected(FaultCode::PageFault);
    } else {
        get_state()->sync_eip_to_op_start(cur_op);
        return write_slow<T>(addr, val);
    }
}

// Read Slow
template <typename T>
[[nodiscard]] MemResult<T> Mmu::read_slow(GuestAddr addr) {
    T val;
    if (((addr & PAGE_MASK) + sizeof(T)) > PAGE_SIZE) {
        auto res = read_cross_page<T>(addr);
        if (!res) return res;
        val = *res;
    } else {
        auto res = resolve_slow(addr, Property::Read);
        if (!res) return std::unexpected(res.error());
#if FIBERCPU_I386_SMP
#if FIBERCPU_I386_PRIVATE_CLAIMS
        if (i386_lane_cache_ && !i386_raw_data_tag(addr, false)) {
#else
        if (i386_lane_cache_ && (!i386_direct_data_ || !i386_raw_data_tag(addr, false))) {
#endif
            const bool can_host_rmw = I386HasHostMisalignedRmw && resolve_i386_atomic_ptr(addr) == *res;
            if (TryI386SharedTransfer<false>(addr, *res, val, can_host_rmw)) return val;
#if FIBERCPU_I386_PRIVATE_CLAIMS
            request_i386_unsupported_transfer(addr, *res, sizeof(T));
#else
            get_state()->RequestI386OrdinaryMemoryRetry(*res, sizeof(T));
#endif
            return std::unexpected(FaultCode::PageFault);
        }
#endif
        // Safe copy for unaligned slow-path access
        std::memcpy(&val, *res, sizeof(T));
    }

    if (mem_hook) {
        uint64_t hook_val = 0;
        if constexpr (sizeof(T) <= 8) {
            std::memcpy(&hook_val, &val, sizeof(T));
            mem_hook(mem_hook_opaque, addr, sizeof(T), 0, hook_val);
        } else {
            std::memcpy(&hook_val, &val, 8);
            mem_hook(mem_hook_opaque, addr, 8, 0, hook_val);

            std::memcpy(&hook_val, reinterpret_cast<const void*>(reinterpret_cast<uintptr_t>(&val) + 8), sizeof(T) - 8);
            mem_hook(mem_hook_opaque, addr + 8, sizeof(T) - 8, 0, hook_val);
        }
    }

    return val;
}

// Write Slow
template <typename T>
[[nodiscard]] MemResult<void> Mmu::write_slow(GuestAddr addr, T val) {
#if FIBERCPU_I386_SMP
    if (i386_lane_cache_) {
        if (((addr & PAGE_MASK) + sizeof(T)) > PAGE_SIZE) return write_cross_page<T>(addr, val);
        auto resolved = resolve_slow(addr, Property::Write);
        if (!resolved) return std::unexpected(resolved.error());
#if FIBERCPU_I386_PRIVATE_CLAIMS
        if (i386_raw_data_tag(addr, true)) {
#else
        if (i386_direct_data_ && i386_raw_data_tag(addr, true)) {
#endif
            std::memcpy(*resolved, &val, sizeof(T));
            return {};
        }
        if (TryI386SharedTransfer<true>(addr, *resolved, val)) return {};
#if FIBERCPU_I386_PRIVATE_CLAIMS
        request_i386_unsupported_transfer(addr, *resolved, sizeof(T));
#else
        get_state()->RequestI386OrdinaryMemoryRetry(*resolved, sizeof(T));
#endif
        return std::unexpected(FaultCode::PageFault);
    }
#endif
    if (smc_handler) {
        Property p = get_property(addr);
        if (has_property(p, Property::ForceWriteSlow)) {
            EmuState* state = get_state();
            if (ShouldInterceptExecWriteForSmc(state)) {
                state->smc_write_to_exec = true;
                return std::unexpected(FaultCode::PageFault);
            }
            smc_handler(smc_opaque, addr);
        }
    }

    if (mem_hook) {
        uint64_t hook_val = 0;
        if constexpr (sizeof(T) <= 8) {
            std::memcpy(&hook_val, &val, sizeof(T));
            mem_hook(mem_hook_opaque, addr, sizeof(T), 1, hook_val);
        } else {
            std::memcpy(&hook_val, &val, 8);
            mem_hook(mem_hook_opaque, addr, 8, 1, hook_val);

            std::memcpy(&hook_val, reinterpret_cast<const void*>(reinterpret_cast<uintptr_t>(&val) + 8), sizeof(T) - 8);
            mem_hook(mem_hook_opaque, addr + 8, sizeof(T) - 8, 1, hook_val);
        }
    }

    if (((addr & PAGE_MASK) + sizeof(T)) > PAGE_SIZE) {
        return write_cross_page<T>(addr, val);
    }

    auto res = resolve_slow(addr, Property::Write);
    if (!res) return std::unexpected(res.error());
    HostAddr ptr = *res;

    if (ptr) {
        // Safe copy for unaligned slow-path access
        std::memcpy(ptr, &val, sizeof(T));
    }
    return {};
}

// Read Cross Page
template <typename T>
[[nodiscard]] MemResult<T> Mmu::read_cross_page(GuestAddr addr) {
    static_assert(sizeof(T) <= PAGE_SIZE, "Access too large for read_cross_page");

    uint32_t page_offset = addr & PAGE_MASK;
    uint32_t len1 = PAGE_SIZE - page_offset;
    uint32_t len2 = sizeof(T) - len1;

    GuestAddr addr2 = addr + len1;

    auto res1 = resolve_ptr(addr, Property::Read);
    if (!res1) return std::unexpected(res1.error());

    auto res2 = resolve_ptr(addr2, Property::Read);
    if (!res2) return std::unexpected(res2.error());

    T val;
    std::byte* dest = reinterpret_cast<std::byte*>(&val);
#if FIBERCPU_I386_SMP
    if (i386_lane_cache_) {
        I386SharedTransferParts<false>(*res1, dest, len1);
        I386SharedTransferParts<false>(*res2, dest + len1, len2);
        return val;
    }
#endif
    std::memcpy(dest, *res1, len1);
    std::memcpy(dest + len1, *res2, len2);

    return val;
}

// Write Cross Page
template <typename T>
[[nodiscard]] MemResult<void> Mmu::write_cross_page(GuestAddr addr, T val) {
    static_assert(sizeof(T) <= PAGE_SIZE, "Access too large for write_cross_page");

    uint32_t page_offset = addr & PAGE_MASK;
    uint32_t len1 = PAGE_SIZE - page_offset;
    uint32_t len2 = sizeof(T) - len1;

    GuestAddr addr2 = addr + len1;

#if FIBERCPU_I386_SMP
    if (i386_lane_cache_) {
        auto first = resolve_ptr(addr, Property::Write);
        if (!first) return std::unexpected(first.error());
        auto second = resolve_ptr(addr2, Property::Write);
        if (!second) return std::unexpected(second.error());
        auto* source = reinterpret_cast<std::byte*>(&val);
        I386SharedTransferParts<true>(*first, source, len1);
        I386SharedTransferParts<true>(*second, source + len1, len2);
        return {};
    }
#endif
    if (smc_handler) {
        Property prop1 = get_property(addr);
        Property prop2 = get_property(addr2);
        const bool touches_exec =
            has_property(prop1, Property::ForceWriteSlow) || has_property(prop2, Property::ForceWriteSlow);
        if (touches_exec) {
            EmuState* state = get_state();
            if (ShouldInterceptExecWriteForSmc(state)) {
                state->smc_write_to_exec = true;
                return std::unexpected(FaultCode::PageFault);
            }
        }
    }

    auto res1 = resolve_ptr(addr, Property::Write);
    if (!res1) return std::unexpected(res1.error());

    auto res2 = resolve_ptr(addr2, Property::Write);
    if (!res2) return std::unexpected(res2.error());

    if (smc_handler) {
        Property prop1 = get_property(addr);
        if (has_property(prop1, Property::ForceWriteSlow)) smc_handler(smc_opaque, addr);

        Property prop2 = get_property(addr2);
        if (has_property(prop2, Property::ForceWriteSlow)) smc_handler(smc_opaque, addr2);
    }

    std::byte* src = reinterpret_cast<std::byte*>(&val);
    std::memcpy(*res1, src, len1);
    std::memcpy(*res2, src + len1, len2);
    return {};
}

// Read For Exec
template <typename T>
[[nodiscard]] inline T Mmu::read_for_exec(EmuState* state, GuestAddr addr) {
    const auto& entry = tlb.exec_tlb[ExecTlbIndex(addr)];
    const uint32_t tag = addr & ~PAGE_MASK;

    HostAddr ptr = nullptr;
    if (entry.tag == tag) {
        ptr = reinterpret_cast<HostAddr>(entry.addend + addr);
    } else {
        auto res = resolve_slow(addr, Property::Exec);
        ptr = res.value_or(nullptr);
    }

    if (!ptr) return T{};

    T val;
    // Use memcpy for safety, assuming exec reads could also be unaligned
    std::memcpy(&val, ptr, sizeof(T));
    return val;
}

// Translate Exec
[[nodiscard]] inline const std::byte* Mmu::translate_exec(EmuState* state, GuestAddr addr) {
    const auto& entry = tlb.exec_tlb[ExecTlbIndex(addr)];
    const uint32_t tag = addr & ~PAGE_MASK;

    if (entry.tag == tag) {
        return reinterpret_cast<const std::byte*>(entry.addend + addr);
    }

    auto res = resolve_slow(addr, Property::Exec);
    return reinterpret_cast<const std::byte*>(res.value_or(nullptr));
}

[[nodiscard]] inline const std::byte* Mmu::try_executable_page(GuestAddr page) {
    auto& entry = tlb.exec_tlb[ExecTlbIndex(page)];
    if (entry.tag == page) [[likely]]
        return reinterpret_cast<const std::byte*>(entry.addend + page);

    const auto* bytes = resolve_safe_for_read(page, Property::Exec);
    if (bytes && !mem_hook) entry = {page, Property::Exec, reinterpret_cast<std::uintptr_t>(bytes) - page};
    return bytes;
}

#if FIBERCPU_GUEST_AARCH64
template <bool Write>
HostAddr Mmu::try_arm_cached_data_page(uint64_t address, [[maybe_unused]] bool* needs_atomic) {
    if (!has_arm_address_space() || !ArmAddressRangeValid(address, 1) || has_arm_mem_hook()) return nullptr;
    auto& runtime = arm_runtime();
    sync_arm_tlb_shootdowns(runtime);
    const auto tag = ArmPageTag(address);
    const auto& entry = (Write ? runtime.tlb.write_tlb : runtime.tlb.read_tlb)[tag & TLB_INDEX_MASK];
    const auto cached_tag = Write ? entry.WriteTag() : entry.ReadTag();
    if (ArmTlbPageTag(cached_tag) == tag) {
#if FIBERCPU_AARCH64_SMP
        if (needs_atomic) *needs_atomic = ArmSharedAccess(cached_tag);
#endif
        return reinterpret_cast<HostAddr>(entry.addend + static_cast<uintptr_t>(address));
    }

    const auto* mapping = find_arm_page(address);
    const auto required = Write ? Property::Write | Property::Dirty : Property::Read;
    if (!mapping || !mapping->page) return nullptr;
    const auto permissions = mapping->GetPermissions();
    if (!has_property(permissions, required) || (Write && has_property(permissions, Property::ForceWriteSlow)))
        return nullptr;
    runtime.tlb.fill_arm(address, mapping->page, mapping->GetTlbPermissions(permissions), runtime.shared_memory);
#if FIBERCPU_AARCH64_SMP
    if (needs_atomic) *needs_atomic = runtime.shared_memory || !has_property(permissions, Property::StableBacking);
#endif
    return mapping->page + (address & PAGE_MASK);
}

template <typename T>
MemResult<T> Mmu::read_arm_no_utlb(uint64_t address) {
    static_assert(sizeof(T) <= PAGE_SIZE);
    if (!ArmAddressRangeValid(address, sizeof(T))) return std::unexpected(FaultCode::PageFault);

    auto first = resolve_arm_ptr(address, Property::Read);
    if (!first) return std::unexpected(first.error());
    T value;
    const auto first_count = std::min(sizeof(T), PAGE_SIZE - static_cast<size_t>(address & PAGE_MASK));
    ArmSharedLoad(&value, *first, first_count, address);
    if (first_count < sizeof(T)) {
        auto second = resolve_arm_ptr(address + first_count, Property::Read);
        if (!second) return std::unexpected(second.error());
        ArmSharedLoad(reinterpret_cast<std::byte*>(&value) + first_count, *second, sizeof(T) - first_count,
                      address + first_count);
    }
    if (has_arm_mem_hook()) call_arm_mem_hook(address, &value, sizeof(T), false);
    return value;
}

template <typename T>
MemResult<void> Mmu::write_arm_no_utlb(uint64_t address, T value) {
    static_assert(sizeof(T) <= PAGE_SIZE);
    if (!ArmAddressRangeValid(address, sizeof(T))) return std::unexpected(FaultCode::PageFault);
    if (has_arm_mem_hook()) call_arm_mem_hook(address, &value, sizeof(T), true);

    const auto first_count = std::min(sizeof(T), PAGE_SIZE - static_cast<size_t>(address & PAGE_MASK));
    auto first = resolve_arm_ptr(address, Property::Write);
    if (!first) return std::unexpected(first.error());
    if (first_count < sizeof(T)) {
        auto second = resolve_arm_ptr(address + first_count, Property::Write);
        if (!second) return std::unexpected(second.error());
        // A fault on the second page may also replace the first mapping.
        auto* first_page = resolve_arm_safe_for_write(address);
        if (!first_page) return std::unexpected(FaultCode::PageFault);
        first = first_page;
        ArmSharedStore(*second, reinterpret_cast<const std::byte*>(&value) + first_count, sizeof(T) - first_count,
                       address + first_count);
    }
    ArmSharedStore(*first, &value, first_count, address);
    return {};
}
#endif

}  // namespace fiberish::mem
