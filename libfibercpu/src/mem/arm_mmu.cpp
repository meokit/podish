#if FIBERCPU_GUEST_AARCH64
#include "mem/arm_mmu.h"

#include <bitset>

#include "mem/mmu.h"

#include "logger.h"
#include "state.h"
#include "worker_defer.h"

namespace fiberish::mem {

#if FIBERCPU_AARCH64_SMP
size_t Mmu::arm_lane_block_budget(int lane, int lane_count) const {
    const auto budget = core_->code_cache.block_budget_bytes;
    if (lane == 0 && core_->arm_exclusive_lane_budget && core_->arm_parallel_cache_lanes == lane_count &&
        core_->arm_parallel_cache_budget == budget)
        return core_->arm_exclusive_lane_budget;
    return std::max(size_t{1}, budget / size_t(lane_count));
}

bool Mmu::prepare_arm_parallel_code_cache(int lane_count, bool exclusive) {
    if (!has_arm_address_space() || lane_count < 2 || lane_count > MmuCore::kMaxArmVirtualCpus ||
        core_->IsExecutionActive())
        return false;

    auto& core = *core_;
    const auto budget = core.code_cache.block_budget_bytes;
    exclusive = exclusive && budget >= size_t(lane_count);
    if (core.arm_parallel_cache_lanes == lane_count && core.arm_parallel_cache_budget == budget &&
        (core.arm_exclusive_lane_budget != 0) == exclusive)
        return exclusive;

    // All guest lanes using the core have returned. Compiler workers own copied
    // instruction inputs. Hard reset cancels publication and advances generation.
    const auto set_budget = [&](MmuCore::ArmLaneCodeCache& lane, size_t limit) {
        if (!lane.state) return;
        if (lane.state->requested_block_bytes > limit) {
            lane.state->HardResetReleaseAll(1, 1);
            lane.seen = core.arm_code_shootdowns.sequence;
        }
        lane.state->block_budget_bytes = limit;
    };
    const auto share = std::max(size_t{1}, budget / size_t(lane_count));
    auto available = budget;
    for (int lane = 0; lane < MmuCore::kMaxArmVirtualCpus; ++lane) {
        auto& slot = core.arm_lane_code_caches[lane];
        if (!slot.state) continue;
        if (lane >= lane_count) {
            slot.state.reset();
        } else if (lane != 0 || !exclusive) {
            set_budget(slot, share);
            // At most lane_count - 1 retained slots are each bounded by share.
            if (exclusive) available -= slot.state->requested_block_bytes;
        }
    }
    if (exclusive) set_budget(core.arm_lane_code_caches[0], available);
    core.arm_parallel_cache_lanes = lane_count;
    core.arm_parallel_cache_budget = budget;
    core.arm_exclusive_lane_budget = exclusive ? available : 0;
    return exclusive;
}

CodeCacheState& Mmu::arm_code_cache() {
    if (!arm_private_code_cache_) return core_->code_cache;
    const auto make_cache = [&](size_t budget) {
        auto cache = std::make_unique<CodeCacheState>();
        cache->block_budget_bytes = budget;
        cache->run_options = core_->code_cache.run_options;
        return cache;
    };
    if (arm_cache_lane_ >= 0) {
        auto& cache = core_->arm_lane_code_caches[arm_cache_lane_];
        if (!cache.state) {
            const auto budget = arm_lane_block_budget(arm_cache_lane_, arm_cache_lane_count_);
            cache.state = make_cache(budget);
            cache.seen = core_->arm_code_shootdowns.sequence;
        }
        return *cache.state;
    }
    if (!arm_cache_ || arm_cache_identity_ != core_->identity) {
        // An exec performed by the guest can attach a new address space
        // while old decoded blocks are still referenced by the run.
        if (active_arm_core_ && arm_cache_identity_ == active_arm_core_->identity)
            deferred_arm_cache_ = std::move(arm_cache_);
        arm_cache_ = make_cache(core_->code_cache.block_budget_bytes);
        arm_cache_identity_ = core_->identity;
        arm_code_seen_ = core_->arm_code_shootdowns.sequence;
    }
    return *arm_cache_;
}

uint64_t& Mmu::arm_code_shootdown_cursor() {
    if (arm_cache_lane_ >= 0) return core_->arm_lane_code_caches[arm_cache_lane_].seen;
    return arm_private_code_cache_ ? arm_code_seen_ : core_->arm_code_shootdowns.serial_seen;
}

void Mmu::sync_arm_code_shootdowns() {
    auto& cache = arm_code_cache();
    const auto& ring = core_->arm_code_shootdowns;
    auto& seen = arm_code_shootdown_cursor();
    if (seen == ring.sequence) return;
    if (ring.sequence - seen <= ring.backings.size()) {
        while (seen != ring.sequence) {
            const auto backing = ring.backings[seen % ring.backings.size()];
            if (!backing) break;
            cache.InvalidateHostPage(backing);
            ++seen;
        }
        if (seen == ring.sequence) return;
    }
    // The exact ring wrapped. The bounded summaries have no false negatives,
    // though a hash collision may invalidate an unrelated page. A full reset
    // marker still requires clearing the entire cache. Likewise, retain the
    // existing conservative fallback if a reader outlives the summary window.
    const auto first_segment = seen / ring.backings.size();
    const auto last_segment = (ring.sequence - 1) / ring.backings.size();
    const bool contains_reset = ring.has_full_reset && ring.last_full_reset >= seen;
    if (!contains_reset && ring.summary && last_segment - first_segment < ring.SummarySegments) {
        HostPageSet affected;
        [[maybe_unused]] size_t scanned = 0;
        if (cache.arm_blocks) {
            for (const auto& [backing, blocks] : cache.arm_blocks->pages) {
                (void)blocks;
                ++scanned;
                if (ring.MayContain(backing, first_segment, last_segment)) affected.push_unique(backing);
            }
        }
        // Include generic indexed blocks if the cache ever contains both
        // architectures. Collect first since invalidation erases map entries.
        for (const auto& [backing, blocks] : cache.page_to_blocks) {
            (void)blocks;
            ++scanned;
            if (ring.MayContain(backing, first_segment, last_segment)) affected.push_unique(backing);
        }
#if FIBERCPU_BROWSER_BOOT_PROFILE
        if (browser_cache_trace && !cache.pending_flush && cache.requested_block_bytes)
            TraceCache(CacheEvent::Incremental, core_->identity, cache.generation, ring.sequence - seen,
                       (uint64_t{static_cast<uint32_t>(scanned)} << 32) | affected.size(), cache.requested_block_bytes,
                       arm_private_code_cache_ ? arm_cache_lane_ : -1);
#endif
        cache.InvalidateHostPages(affected);
        seen = ring.sequence;
        return;
    }
#if FIBERCPU_BROWSER_BOOT_PROFILE
    if (browser_cache_trace && !cache.pending_flush && cache.requested_block_bytes) {
        const auto gap = ring.sequence - seen;
        const bool overflow = gap > ring.backings.size();
        // 0 = no cached backing touched, 1 = at least one match,
        // 2 = incomplete shadow history, 3 = explicit full reset.
        unsigned overlap = 2;
        if (gap <= ring.history.size()) {
            overlap = 0;
            for (auto n = seen; n != ring.sequence; ++n) {
                const auto backing = ring.history[n % ring.HistoryLimit];
                if (!backing) {
                    overlap = 3;
                    break;
                }
                if (cache.arm_blocks && cache.arm_blocks->pages.contains(backing)) overlap = 1;
            }
        }
        TraceCache(overflow ? CacheEvent::Overflow : CacheEvent::ResetMarker, core_->identity, cache.generation, gap,
                   overlap, cache.requested_block_bytes, arm_private_code_cache_ ? arm_cache_lane_ : -1);
    }
#endif
    cache.InvalidateAll();
    cache.pending_flush = true;
    seen = ring.sequence;
}

void Mmu::publish_arm_code_shootdown(uintptr_t backing) {
    auto& ring = core_->arm_code_shootdowns;
    ring.Record(backing);
#if FIBERCPU_BROWSER_BOOT_PROFILE
    if (browser_cache_trace) {
        const auto index = ring.sequence % ring.HistoryLimit;
        if (index == ring.history.size())
            ring.history.push_back(backing);
        else if (index < ring.history.size())
            ring.history[index] = backing;
    }
#endif
    ring.backings[ring.sequence++ % ring.backings.size()] = backing;
}

void Mmu::invalidate_arm_code_backings(const HostPageSet& backings) {
    sync_arm_code_shootdowns();
    arm_code_cache().InvalidateHostPages(backings);
    for (const auto backing : backings) publish_arm_code_shootdown(backing);
    arm_code_shootdown_cursor() = core_->arm_code_shootdowns.sequence;
}

template <bool Write>
bool Mmu::copy_arm_guest_no_fault(uint64_t address, size_t size, std::conditional_t<Write, const void*, void*> buffer) {
    if (!has_arm_address_space() || !ArmAddressRangeValid(address, size) || has_arm_mem_hook()) return false;

    // Existing mappings remain in place throughout the slice. Probe the
    // entire range before touching either the caller's buffer or the guest.
    const auto end = address + size;
    for (auto current = address; current < end; current = (current & ~uint64_t{PAGE_MASK}) + PAGE_SIZE) {
        const auto* mapping = find_arm_page(current);
        if (!mapping || !mapping->page) return false;
        const auto permissions = mapping->GetPermissions();
        if constexpr (Write) {
            constexpr auto required = Property::Write | Property::Dirty | Property::StableBacking;
            if (!has_property(permissions, required) || has_property(permissions, Property::ForceWriteSlow) ||
                has_property(permissions, Property::ArmCodeMutable))
                return false;
            if (!mapping->staged_fault_page) {
                const auto aliases = core_->host_page_aliases.find(reinterpret_cast<uintptr_t>(mapping->page));
                if (aliases == core_->host_page_aliases.end() || aliases->second.exec_count != 0) return false;
            }
        } else {
            if (!has_property(permissions, Property::Read | Property::StableBacking)) return false;
        }
    }

    if (!buffer) return true;
    using Byte = std::conditional_t<Write, const std::byte, std::byte>;
    auto* bytes = static_cast<Byte*>(buffer);
    for (auto current = address; current < end;) {
        const auto offset = static_cast<size_t>(current & PAGE_MASK);
        const auto count = std::min(static_cast<size_t>(end - current), PAGE_SIZE - offset);
        auto* host = find_arm_page(current)->page + offset;
        if constexpr (Write)
            ArmSharedStore(host, bytes, count, current);
        else
            ArmSharedLoad(bytes, host, count, current);
        bytes += count;
        current += count;
    }
    return true;
}

template bool Mmu::copy_arm_guest_no_fault<false>(uint64_t, size_t, void*);
template bool Mmu::copy_arm_guest_no_fault<true>(uint64_t, size_t, const void*);
#endif

void Mmu::enable_arm_address_space() {
    if (!core_ || has_arm_address_space()) return;
    auto pages = std::make_unique<ArmPageTable>();
    if (const auto* directory = current_page_directory()) {
        for (uint32_t i = 0; i < directory->l1_directory.size(); ++i) {
            const auto& chunk = directory->l1_directory[i];
            if (!chunk) continue;
            for (uint32_t j = 0; j < chunk->pages.size(); ++j) {
                if (auto* page = chunk->pages[j])
                    pages->Ensure((i << 22) | (j << PAGE_SHIFT)) = {page,
                                                                    chunk->permissions[j] & ~Property::ForceWriteSlow};
            }
        }
    }

    if (core_->code_cache.requested_block_bytes
#if FIBERCPU_I386_SMP
        || core_->i386_lane_count
#endif
    )
        reset_code_cache();
#if FIBERCPU_I386_SMP
    core_->i386_lane_count = 0;
#endif
    // While i386 runs, the ARM table retains only mappings outside its range.
    if (core_->arm_pages) {
        core_->arm_pages->ReplaceCompatMappings(*pages);
    } else {
        core_->arm_pages = std::move(pages);
    }
    core_->page_directory.reset();
    page_dir = nullptr;
    core_->host_page_aliases.clear();
#if FIBERCPU_I386_PRIVATE_CLAIMS
    core_->i386_private_claims.clear();
    core_->i386_live_claims = 0;
    core_->i386_unaligned_views = 0;
#endif
    core_->arm_pages->VisitMapped(0, ArmTaskSize, [&](uint64_t address, const ArmPageTable::Entry& entry) {
        add_host_page_alias(ArmPageTag(address), entry.page, entry.permissions);
        return true;
    });
#if FIBERCPU_AARCH64_SMP
    for (const auto& [backing, aliases] : core_->host_page_aliases)
        if (aliases.exec_count && aliases.write_count)
            refresh_arm_smc_armed_for_host_page(reinterpret_cast<HostAddr>(backing));
#endif
    tlb.flush();
    invalidate_arm_tlb_all();
}

#if FIBERCPU_GUEST_I386
void Mmu::enable_i386_address_space() {
    if (!has_arm_address_space()) return;
    auto directory = std::make_unique<PageDirectory>();
    core_->arm_pages->VisitMapped(0, uint64_t{1} << 32, [&](uint64_t address, const ArmPageTable::Entry& entry) {
        const auto guest_page = static_cast<GuestAddr>(address);
        auto& chunk = directory->l1_directory[guest_page >> 22];
        if (!chunk) chunk = std::make_unique<PageTableChunk>();
        const auto slot = (guest_page >> PAGE_SHIFT) & 0x3ff;
        chunk->pages[slot] = entry.page;
        chunk->permissions[slot] = entry.permissions;
        return true;
    });

#if FIBERCPU_AARCH64_SMP
    if (arm_private_code_cache_ && core_->code_cache.requested_block_bytes) core_->code_cache.HardResetReleaseAll(1, 0);
    reset_code_cache();
#else
    if (code_cache().requested_block_bytes) reset_code_cache();
#endif
    core_->arm_pages->DropCompatMappings();
    core_->page_directory = std::move(directory);
    page_dir = core_->page_directory.get();
    core_->host_page_aliases.clear();
#if FIBERCPU_I386_PRIVATE_CLAIMS
    core_->i386_private_claims.clear();
    core_->i386_live_claims = 0;
    core_->i386_unaligned_views = 0;
#endif
    IndexI386HostPages(*core_);
    tlb.flush();
    // Each ISA uses a different tag representation for its shootdowns.
    publish_runtime_tlb_flush_all();
}
#endif

MmuCore* Mmu::CloneArmCoreMappings(MmuCore& core) {
    auto pages = std::make_unique<ArmPageTable>(*core.arm_pages);
    auto* clone = create_core(nullptr, &core);
    pages->VisitMapped(0, ArmTaskSize, [&](uint64_t address, ArmPageTable::Entry& entry) {
        entry.permissions = entry.permissions & ~Property::ForceWriteSlow;
        auto& aliases = clone->host_page_aliases[reinterpret_cast<uintptr_t>(entry.page)];
        aliases.guest_pages.push_unique(ArmPageTag(address));
        if (has_property(entry.permissions, Property::Exec)) ++aliases.exec_count;
#if FIBERCPU_AARCH64_SMP
        if (has_property(entry.permissions, Property::Write)) ++aliases.write_count;
#endif
        return true;
    });
    clone->arm_pages = std::move(pages);
    return clone;
}

ArmMmuRuntime& Mmu::arm_runtime() {
    auto& runtime = get_state()->arm_mmu;
    if (!runtime) runtime = std::make_unique<ArmMmuRuntime>();
    return *runtime;
}

void Mmu::sync_arm_tlb_shootdowns(ArmMmuRuntime& runtime) {
    const auto& ring = core_->runtime_tlb_shootdown_ring;
    const auto write_seq = ring.write_seq;
    constexpr auto capacity = MmuCore::RuntimeTlbShootdownRing::kCapacity;
    if (runtime.identity != core_->identity || write_seq - runtime.tlb_read_seq > capacity) {
        runtime.tlb.flush();
        runtime.identity = core_->identity;
    } else {
        for (auto seq = runtime.tlb_read_seq; seq < write_seq; ++seq)
            runtime.tlb.flush_arm_page(ring.guest_pages[seq % capacity]);
    }
    runtime.tlb_read_seq = write_seq;
}

void Mmu::invalidate_arm_tlb_page(uint64_t address) { invalidate_arm_tlb_pages(ArmPageTag(address), 1); }

void Mmu::invalidate_arm_tlb_range(uint64_t address, uint64_t size) {
    // VisitMapped clamps the last page to the same address-space boundary.
    const auto first = ArmPageTag(address);
    const auto last = ArmPageTag(address + std::min(size, ArmTaskSize - address) - 1);
    invalidate_arm_tlb_pages(first, last - first + 1);
}

void Mmu::invalidate_arm_tlb_pages(uint32_t first, uint32_t count) {
    constexpr auto capacity = MmuCore::RuntimeTlbShootdownRing::kCapacity;
    if (count > capacity) {
        invalidate_arm_tlb_all();
        return;
    }

    auto& runtime = arm_runtime();
    sync_arm_tlb_shootdowns(runtime);
    if (count == 1)
        runtime.tlb.flush_arm_page(first);
    else
        runtime.tlb.flush();

    auto& ring = core_->runtime_tlb_shootdown_ring;
    auto write_seq = ring.write_seq;
    std::bitset<capacity> already_published;
    if (runtime_tlb_publish_batch_depth != 0) {
        // Alias permission updates can publish tags in this range before we
        // get here. Scan the retained part of the batch only once.
        const auto ring_begin = write_seq > capacity ? write_seq - capacity : 0;
        const auto begin = std::max(runtime_tlb_publish_begin_seq, ring_begin);
        for (auto seq = begin; seq < write_seq; ++seq) {
            const auto tag = ring.guest_pages[seq % capacity];
            if (tag >= first && tag - first < count) already_published[tag - first] = true;
        }
    }
    for (uint32_t index = 0; index < count; ++index)
        if (!already_published[index]) ring.guest_pages[write_seq++ % capacity] = first + index;
    ring.write_seq = write_seq;
    runtime.tlb_read_seq = write_seq;
}

void Mmu::invalidate_arm_tlb_all() {
    auto& runtime = arm_runtime();
    runtime.tlb.flush();
    auto& ring = core_->runtime_tlb_shootdown_ring;
    ring.write_seq += ring.guest_pages.size() + 1;
    // The gap forces a flush on every reader. Deduplication must ignore the
    // old ring contents when publishing new entries in the same batch.
    runtime_tlb_publish_begin_seq = ring.write_seq;
    runtime.identity = core_->identity;
    runtime.tlb_read_seq = ring.write_seq;
}

void Mmu::set_arm_fault_callback(ArmFaultHandler handler, void* userdata) {
    auto& runtime = arm_runtime();
    runtime.fault_handler = handler;
    runtime.fault_userdata = userdata;
}

void Mmu::set_arm_mem_hook(ArmMemHook handler, void* userdata) {
    auto& runtime = arm_runtime();
    runtime.mem_hook = handler;
    runtime.mem_userdata = userdata;
    runtime.tlb.flush();
}

bool Mmu::has_arm_mem_hook() const {
    const auto& runtime = const_cast<Mmu*>(this)->get_state()->arm_mmu;
    return mem_hook || (runtime && runtime->mem_hook);
}

void Mmu::flush_arm_tlb_for_hook() {
    if (const auto& runtime = get_state()->arm_mmu) runtime->tlb.flush();
}

const SoftTlb* Mmu::arm_data_tlb([[maybe_unused]] bool shared_memory, [[maybe_unused]] bool flat,
                                 [[maybe_unused]] bool shared_flat) {
    auto& runtime = arm_runtime();
    sync_arm_tlb_shootdowns(runtime);
#if FIBERCPU_AARCH64_SMP
    // Direct-access tags are valid only in the mode that filled them.
    // The register micro-TLB starts empty on every native invocation.
#if FIBERCPU_BROWSER_SMP
#if FIBERCPU_BROWSER_BOOT_PROFILE
    runtime.tlb.fused_pairs = browser_lane ? browser_lane->fused_pairs : nullptr;
#endif
    const auto* pages = browser_lane ? browser_lane->pages : nullptr;
    if (runtime.wasm_atomic_tags != (browser_lane != nullptr) ||
        (pages &&
         (runtime.tlb.pair_generation != pages->generation || runtime.tlb.pair_pages != pages->marked.data()))) {
        runtime.tlb.pair_pages = pages ? pages->marked.data() : nullptr;
        runtime.tlb.pair_generation = pages ? pages->generation : 0;
        runtime.wasm_atomic_tags = browser_lane != nullptr;
        runtime.tlb.flush();
    }
#endif
    if (runtime.shared_memory != shared_memory) {
        runtime.shared_memory = shared_memory;
        runtime.tlb.flush();
    }
#endif
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
    if (!flat) {
        if (runtime.tlb.arm_flat) runtime.tlb.arm_flat->Clear();
        runtime.tlb.arm_flat = nullptr;
    }
    if (flat && !runtime.tlb.arm_flat) {
        runtime.flat_tlb.Enable();
        runtime.flat_tlb.shared_native = shared_flat;
        if (runtime.flat_tlb.addends) runtime.tlb.arm_flat = &runtime.flat_tlb;
    }
#endif
    return has_arm_mem_hook() ? nullptr : &runtime.tlb;
}

EmuStatus Mmu::signal_arm_fault(uint64_t address, Property permission) {
    auto* state = get_state();
    auto& runtime = arm_runtime();
#if FIBERCPU_BROWSER_SMP
    if (browser_lane) {
        const bool write = has_property(permission, Property::Write);
        const bool execute = has_property(permission, Property::Exec);
#if FIBERCPU_BROWSER_BOOT_PROFILE
        if (execute)
            ++browser_lane->exec_faults;
        else if (write)
            ++browser_lane->write_faults;
        else
            ++browser_lane->read_faults;
#endif
        BrowserDefer(2);
        state->arm_fault_address = address;
        state->fault_vector = 14;
        if (WorkerDeferActive(state)) {
            const uint32_t access = (write ? 1u : 0u) | (execute ? 2u : 0u) |
                                    ((execute || (state->can_restart_memory_fault && !has_arm_mem_hook())) ? 4u : 0u);
            WorkerDeferFault(state, access, address);
            return state->status;
        }
        return state->status = EmuStatus::Fault;
    }
#endif
    if (WorkerDeferActive(state)) {
        const bool write = has_property(permission, Property::Write);
        const bool execute = has_property(permission, Property::Exec);
        const uint32_t access = (write ? 1u : 0u) | (execute ? 2u : 0u) |
                                ((execute || (state->can_restart_memory_fault && !has_arm_mem_hook())) ? 4u : 0u);
        state->arm_fault_address = address;
        state->fault_vector = 14;
        WorkerDeferFault(state, access, address);
        return state->status;
    }
    if (runtime.fault_handler) {
        const auto previous_vector = state->fault_vector;
        const auto previous_fault = state->arm_fault_address;
        state->fault_vector = 14;
        state->arm_fault_address = address;
        const bool write = has_property(permission, Property::Write);
        const bool execute = has_property(permission, Property::Exec);
        const int flags = (write ? 1 : 0) | (execute ? 2 : 0) |
                          (execute || (state->can_restart_memory_fault && !has_arm_mem_hook()) ? 4 : 0);
#if FIBERCPU_AARCH64_SMP
        const auto previous_permission = std::exchange(runtime.callback_fault_permission, permission);
#endif
        const auto handled = runtime.fault_handler(state, address, flags, runtime.fault_userdata);
#if FIBERCPU_AARCH64_SMP
        runtime.callback_fault_permission = previous_permission;
#endif
        if (handled) {
            if (state->status != EmuStatus::Fault) {
                state->fault_vector = previous_vector;
                state->arm_fault_address = previous_fault;
            }
            return state->status;
        }
    } else if (address <= UINT32_MAX && fault_handler) {
        const auto previous_fault = state->arm_fault_address;
        state->arm_fault_address = address;
        const auto status = signal_fault(static_cast<uint32_t>(address), permission);
        if (status != EmuStatus::Fault) state->arm_fault_address = previous_fault;
        return status;
    }
    state->arm_fault_address = address;
    state->fault_vector = 14;
    return state->status = EmuStatus::Fault;
}

void Mmu::call_arm_mem_hook(uint64_t address, const void* value, size_t size, bool write) {
    const auto& runtime = arm_runtime();
    const auto* bytes = static_cast<const std::byte*>(value);
    auto* state = get_state();
    for (size_t offset = 0; offset < size; offset += sizeof(uint64_t)) {
        uint64_t bits = 0;
        const auto count = std::min(sizeof bits, size - offset);
        std::memcpy(&bits, bytes + offset, count);
        if (WorkerDeferActive(state)) {
            WorkerDeferMemHook(state);
        } else if (runtime.mem_hook) {
            runtime.mem_hook(state, address + offset, static_cast<uint32_t>(count), write, bits, runtime.mem_userdata);
        } else if (mem_hook && address + offset <= UINT32_MAX) {
            mem_hook(mem_hook_opaque, static_cast<uint32_t>(address + offset), static_cast<uint32_t>(count), write,
                     bits);
        }
    }
}

Property Mmu::get_arm_property(uint64_t address) const {
    const auto* entry = has_arm_address_space() ? find_arm_page(address) : nullptr;
    return entry ? entry->GetPermissions() : Property::None;
}

HostAddr Mmu::resolve_arm_safe_for_read(uint64_t address, Property permission) {
    const auto* entry = has_arm_address_space() ? find_arm_page(address) : nullptr;
    if (!entry || !entry->page || !has_property(entry->GetPermissions(), permission)) return nullptr;
    return entry->page + (address & PAGE_MASK);
}

HostAddr Mmu::resolve_arm_safe_for_write(uint64_t address) {
    auto* entry = has_arm_address_space() ? find_arm_page(address) : nullptr;
    if (!entry || !entry->page) return nullptr;
    const auto permissions = entry->GetPermissions();
    if (!has_property(permissions, Property::Write)) return nullptr;
    if (has_property(entry->MarkDirty(permissions), Property::ForceWriteSlow)) invalidate_arm_code_cache_page(address);
    return entry->page + (address & PAGE_MASK);
}

MemResult<HostAddr> Mmu::resolve_arm_slow(uint64_t address, Property permission) {
    auto find = [&] { return has_arm_address_space() ? find_arm_page(address) : nullptr; };
    auto* entry = find();
    auto permissions = entry ? entry->GetPermissions() : Property::None;
    if (!entry || !entry->page || !has_property(permissions, permission)) {
        if (signal_arm_fault(address, permission) != EmuStatus::Running) return std::unexpected(FaultCode::PageFault);

        // Fault resolution can load file pages, remap COW, or swap the core.
        entry = find();
        permissions = entry ? entry->GetPermissions() : Property::None;
        if (!entry || !entry->page || !has_property(permissions, permission))
            return std::unexpected(FaultCode::PageFault);
    }

    if (has_property(permission, Property::Write)) {
        permissions = entry->MarkDirty(permissions);
        if (has_property(permissions, Property::ForceWriteSlow)) invalidate_arm_code_cache_page(address);
    }
    if (!has_arm_mem_hook()) {
        auto& runtime = arm_runtime();
        sync_arm_tlb_shootdowns(runtime);
        runtime.tlb.fill_arm(address, entry->page, entry->GetTlbPermissions(permissions), runtime.shared_memory);
    }
    return entry->page + (address & PAGE_MASK);
}

MemResult<HostAddr> Mmu::resolve_arm_ptr(uint64_t address, Property permission) {
    if (!ArmAddressRangeValid(address, 1)) return std::unexpected(FaultCode::PageFault);
    auto& runtime = arm_runtime();
    sync_arm_tlb_shootdowns(runtime);
    const auto tag = ArmPageTag(address);
    if (permission == Property::Read || has_property(permission, Property::Write)) {
        const auto index = tag & TLB_INDEX_MASK;
        const auto& entry = permission == Property::Read ? runtime.tlb.read_tlb[index] : runtime.tlb.write_tlb[index];
        const bool read = !has_property(permission, Property::Read) || ArmTlbPageTag(entry.ReadTag()) == tag;
        const bool write = !has_property(permission, Property::Write) || ArmTlbPageTag(entry.WriteTag()) == tag;
        if (read && write) return reinterpret_cast<HostAddr>(entry.addend + static_cast<uintptr_t>(address));
    } else if (permission == Property::Exec) {
        const auto& entry = runtime.tlb.exec_tlb[tag & (EXEC_TLB_ENTRIES - 1)];
        if (entry.tag == tag) return reinterpret_cast<HostAddr>(entry.addend + static_cast<uintptr_t>(address));
    }
    return resolve_arm_slow(address, permission);
}

const std::byte* Mmu::translate_arm_exec(EmuState*, uint64_t address) {
    return resolve_arm_ptr(address, Property::Exec).value_or(nullptr);
}

const std::byte* Mmu::try_arm_executable_page(uint64_t address) {
    if (!ArmAddressRangeValid(address, PAGE_SIZE) || (address & PAGE_MASK) || has_arm_mem_hook()) return nullptr;
    auto& runtime = arm_runtime();
    sync_arm_tlb_shootdowns(runtime);
    const auto tag = ArmPageTag(address);
    auto& entry = runtime.tlb.exec_tlb[tag & (EXEC_TLB_ENTRIES - 1)];
#if FIBERCPU_AARCH64_SMP
    if (entry.tag != tag) {
        const auto* mapping = core_->arm_pages->Find(address);
        if (!mapping || !mapping->page) return nullptr;
        const auto permissions = mapping->GetPermissions();
        if (!has_property(permissions, Property::Exec)) return nullptr;
        entry = {tag, permissions, reinterpret_cast<uintptr_t>(mapping->page) - static_cast<uintptr_t>(address)};
    }
    if (has_property(entry.perm, Property::ArmCodeMutable)) return nullptr;
    if (has_property(entry.perm, Property::ArmCodeStaged) && (arm_cache_lane_ < 0 || active_arm_core_ != core_))
        return nullptr;
    return reinterpret_cast<const std::byte*>(entry.addend + static_cast<uintptr_t>(address));
#else
    if (entry.tag == tag) return reinterpret_cast<const std::byte*>(entry.addend + static_cast<uintptr_t>(address));
    auto* page = resolve_arm_safe_for_read(address, Property::Exec);
    if (page) entry = {tag, Property::Exec, reinterpret_cast<uintptr_t>(page) - static_cast<uintptr_t>(address)};
    return page;
#endif
}

void Mmu::refresh_arm_smc_armed_for_host_page(HostAddr page) {
    const auto it = core_->host_page_aliases.find(reinterpret_cast<uintptr_t>(page));
    if (it == core_->host_page_aliases.end()) return;

#if FIBERCPU_AARCH64_SMP
    const bool writable = it->second.write_count != 0;
    bool discard_blocks = false;
#else
    const bool write_slow = it->second.exec_count && host_page_has_live_blocks(page);
#endif
    for (uint32_t tag : it->second.guest_pages) {
        const uint64_t address = static_cast<uint64_t>(tag) << PAGE_SHIFT;
        auto* entry = core_->arm_pages->Find(address);
        if (!entry || entry->page != page) continue;
        const auto permissions = entry->permissions;
        auto updated = permissions & ~Property::ForceWriteSlow;
#if FIBERCPU_AARCH64_SMP
        // Concurrent writes to this backing stay visible to instruction
        // fetches. The interpreter fetches these instructions individually.
        updated = updated & ~Property::ArmCodeMutable;
        if (writable && has_property(updated, Property::Exec)) {
            updated = updated | Property::ArmCodeMutable;
            discard_blocks |= !has_property(permissions, Property::ArmCodeMutable);
        }
#else
        if (write_slow && has_property(updated, Property::Write)) updated = updated | Property::ForceWriteSlow;
#endif
        if (updated == permissions) continue;
        entry->permissions = updated;
        invalidate_arm_tlb_page(address);
    }
#if FIBERCPU_AARCH64_SMP
    if (discard_blocks) {
        const auto backing = reinterpret_cast<uintptr_t>(page);
        invalidate_code_cache_host_pages(&backing, 1);
    }
#endif
}

bool Mmu::map_arm_host_page(uint64_t address, HostAddr page, uint8_t requested) {
    if (!ArmAddressRangeValid(address, PAGE_SIZE) || (address & PAGE_MASK) || !page) return false;
    enable_arm_address_space();
    if (!has_arm_address_space()) return false;

    auto& entry = core_->arm_pages->Ensure(address);
    auto permissions = static_cast<Property>(requested) & (Property::RWX | Property::StableBacking);
    auto* before = entry.page;
    const auto previous_permissions = entry.permissions;
    if (before == page) {
        permissions = permissions | (previous_permissions & Property::Dirty);
        invalidate_code_before_permission_change(before, previous_permissions, permissions);
    } else if (before && has_property(previous_permissions, Property::Exec)) {
        invalidate_arm_code_cache_page(address);
    }
    entry = {page, permissions};
    update_host_page_alias(ArmPageTag(address), before, previous_permissions, page, permissions);
    invalidate_arm_tlb_page(address);
    return true;
}

#if FIBERCPU_AARCH64_SMP
void Mmu::prepare_staged_arm_fault_pages() noexcept {
    assert(!core_->arm_executors.load(std::memory_order_relaxed));
    auto& staged = core_->arm_fault_pages;
    assert(!staged.pending.load(std::memory_order_relaxed));
    staged.prepared_paths.reset();

    auto& aliases = core_->host_page_aliases;
    constexpr size_t minimum_headroom = 256;
    const auto required = aliases.size() + minimum_headroom;
    if (required > staged.reserved_alias_capacity) {
        // As with ordinary native mapping growth, failure to allocate the
        // alias index is a host OOM. Guest page quota is enforced separately.
        const auto capacity = std::bit_ceil(required);
        aliases.reserve(capacity);
        staged.reserved_alias_capacity = capacity;
    }
}

ArmPageTable::Entry* Mmu::find_staged_arm_fault_page(uint64_t address) const {
    auto& staged = core_->arm_fault_pages;
    const std::lock_guard guard(staged.lock);
    const auto it = staged.entries.find(address & ~uint64_t{PAGE_MASK});
    return it == staged.entries.end() ? nullptr : &it->second;
}

bool Mmu::can_publish_arm_fault_mapping(uint64_t address, bool shared) {
    // The scheduler has checked the identity of every scheduled lane, even
    // workers that have not entered native execution yet.
    if (!active_arm_core_ || active_arm_core_ != core_ ||
        (!shared && core_->arm_executors.load(std::memory_order_relaxed) != 1) || !has_arm_address_space() ||
        has_arm_mem_hook() || !ArmAddressRangeValid(address, PAGE_SIZE) || (address & PAGE_MASK))
        return false;
    const auto* state = get_state();
    if (state->status != EmuStatus::Running || state->fault_vector != 14 ||
        (state->arm_fault_address & ~uint64_t{PAGE_MASK}) != address)
        return false;
    const auto* entry = core_->arm_pages->Find(address);
    return !entry || !entry->page;
}

bool Mmu::can_install_arm_fault_page(uint64_t address, bool shared) {
    if (!can_publish_arm_fault_mapping(address, shared) || !get_state()->can_restart_memory_fault) return false;
    if (!shared) return true;

    auto& staged = core_->arm_fault_pages;
    const std::lock_guard guard(staged.lock);
    return staged.entries.size() < MmuCore::ArmFaultPages::kCapacity &&
           core_->host_page_aliases.size() + staged.entries.size() < staged.reserved_alias_capacity &&
           !staged.entries.contains(address);
}

bool Mmu::reuse_arm_fault_page(uint64_t address, bool write) const {
    if (!active_arm_core_ || active_arm_core_ != core_ || !has_arm_address_space() || has_arm_mem_hook() ||
        !core_->arm_fault_pages.pending.load(std::memory_order_acquire))
        return false;
    const auto* entry = find_staged_arm_fault_page(address);
    return entry && has_property(entry->GetPermissions(), write ? Property::Write : Property::Read);
}

bool Mmu::reuse_arm_fault_page_for_callback(uint64_t address) {
    address &= ~uint64_t{PAGE_MASK};
    if (!can_publish_arm_fault_mapping(address, true) ||
        !core_->arm_fault_pages.pending.load(std::memory_order_acquire))
        return false;
    const auto* entry = find_staged_arm_fault_page(address);
    const auto access = arm_runtime().callback_fault_permission;
    return entry && access != Property::None && has_property(entry->GetPermissions(), access) &&
           (access == Property::Exec || get_state()->can_restart_memory_fault);
}

bool Mmu::stage_arm_fault_page(uint64_t address, HostAddr page, Property perms, bool resident_file) noexcept {
    auto& staged = core_->arm_fault_pages;
    const std::lock_guard guard(staged.lock);
    if (staged.entries.size() == MmuCore::ArmFaultPages::kCapacity ||
        core_->host_page_aliases.size() + staged.entries.size() >= staged.reserved_alias_capacity ||
        staged.entries.contains(address) || (resident_file && staged.resident_file_backings.contains(page)))
        return false;
    if (!core_->arm_pages->Find(address)) {
        if (!staged.prepared_paths) staged.prepared_paths.reset(new (std::nothrow) ArmPageTable());
        if (!staged.prepared_paths || !core_->arm_pages->PrepareMissingPath(*staged.prepared_paths, address))
            return false;
    }

    bool recorded_file_backing = false;
#if defined(__cpp_exceptions)
    try {
#endif
        if (resident_file) recorded_file_backing = staged.resident_file_backings.insert(page).second;
        if (staged.entries.try_emplace(address, ArmPageTable::Entry{page, perms, true}).second) {
            staged.pending.store(true, std::memory_order_release);
            return true;
        }
#if defined(__cpp_exceptions)
    } catch (const std::bad_alloc&) {
        // Discard the reserved backing identity if entry allocation failed.
    }
#endif
    if (recorded_file_backing) staged.resident_file_backings.erase(page);
    return false;
}

bool Mmu::install_arm_fault_page(uint64_t address, HostAddr page, uint8_t requested, bool shared) noexcept {
    const auto perms = static_cast<Property>(requested);
    if (!page || (reinterpret_cast<uintptr_t>(page) & PAGE_MASK) || perms != (Property::Read | Property::Write) ||
        !can_install_arm_fault_page(address, shared) ||
        core_->host_page_aliases.contains(reinterpret_cast<uintptr_t>(page)))
        return false;

    const auto permissions = perms | Property::StableBacking;
    if (shared) return stage_arm_fault_page(address, page, permissions, false);

    auto* entry = core_->arm_pages->TryEnsure(address);
    if (!entry) return false;
    // Like ordinary native MMU mutation, unrecoverable allocation in the
    // alias index must not unwind through the managed callback.
    add_host_page_alias(ArmPageTag(address), page, permissions);
    *entry = {page, permissions};
    // Inactive engines sharing the core consume this publication at their
    // next slice. There are no executable aliases or previous cached hits.
    invalidate_arm_tlb_page(address);
    return true;
}

bool Mmu::install_resident_arm_file_fault_page(uint64_t address, HostAddr page, uint8_t requested,
                                               bool shared) noexcept {
    const auto perms = static_cast<Property>(requested);
    if (!page || (reinterpret_cast<uintptr_t>(page) & PAGE_MASK) ||
        (perms != Property::Read && perms != Property::RX) || !can_publish_arm_fault_mapping(address, shared))
        return false;

    const auto access = arm_runtime().callback_fault_permission;
    const bool read_fault = access == Property::Read && get_state()->can_restart_memory_fault;
    const bool fetch_fault = access == Property::Exec && has_property(perms, Property::Exec);
    if (!read_fault && !fetch_fault) return false;

    const auto alias = core_->host_page_aliases.find(reinterpret_cast<uintptr_t>(page));
    if (alias != core_->host_page_aliases.end() && (shared || alias->second.write_count != 0)) return false;

    const auto permissions = perms | Property::StableBacking;
    if (shared) return stage_arm_fault_page(address, page, permissions, true);
    if (core_->arm_fault_pages.pending.load(std::memory_order_acquire)) return false;
    auto* entry = core_->arm_pages->TryEnsure(address);
    if (!entry) return false;
    // The scheduler guarantees exclusive use of this MMU. The caller has
    // retained the immutable backing and ruled out cross-MM writer aliases.
    // Native alias-index allocation retains the ordinary host OOM policy.
    add_host_page_alias(ArmPageTag(address), page, permissions);
    *entry = {page, permissions};
    invalidate_arm_tlb_page(address);
    return true;
}

void Mmu::commit_staged_arm_fault_pages() noexcept {
    auto& staged = core_->arm_fault_pages;
    if (!staged.pending.load(std::memory_order_acquire)) return;
    assert(!core_->arm_executors.load(std::memory_order_relaxed));

    const std::lock_guard guard(staged.lock);
    for (const auto& [address, entry] : staged.entries) {
        auto* target = core_->arm_pages->Find(address);
        if (!target) target = &core_->arm_pages->AttachPreparedPath(*staged.prepared_paths, address);
        assert(!target->page);
        const auto perms = entry.GetPermissions();
        // Both the hash buckets and the value array were reserved before
        // dispatch. The alias has a single inline guest-page entry.
        add_host_page_alias(ArmPageTag(address), entry.page, perms);
        *target = {entry.page, perms};
        if (has_property(perms, Property::Exec)) {
            // Only these lane caches can contain temporary decoded blocks.
            // Invalidate their targets before any owner service can run.
            for (auto& lane : core_->arm_lane_code_caches)
                if (lane.state) lane.state->InvalidateHostPage(reinterpret_cast<uintptr_t>(entry.page));
        }
        invalidate_arm_tlb_page(address);
    }
    staged.entries.clear();
    staged.resident_file_backings.clear();
    staged.prepared_paths.reset();
    staged.pending.store(false, std::memory_order_release);
}
#endif

void Mmu::protect_arm_mapped_range(uint64_t address, uint64_t size, uint8_t requested) {
    if (!has_arm_address_space() || !size || address >= ArmTaskSize) return;
    auto runtime_tlb_batch = scoped_runtime_tlb_publish_batch();
    bool changed = false;
    const auto permission = static_cast<Property>(requested) & Property::RWX;
    core_->arm_pages->VisitMapped(address, size, [&](uint64_t page, ArmPageTable::Entry& entry) {
        const auto previous = entry.permissions;
        const auto next = permission | (previous & (Property::Dirty | Property::StableBacking));
#if FIBERCPU_AARCH64_SMP
        if ((previous & ~(Property::ForceWriteSlow | Property::ArmCodeMutable)) == next) return true;
#else
        if ((previous & ~Property::ForceWriteSlow) == next) return true;
#endif
        invalidate_code_before_permission_change(entry.page, previous, next);
        entry.permissions = next;
        update_host_page_alias(ArmPageTag(page), entry.page, previous, entry.page, next);
        changed = true;
        return true;
    });
    if (changed) invalidate_arm_tlb_range(address, size);
}

void Mmu::unmap_arm_range(uint64_t address, uint64_t size) {
    if (!has_arm_address_space() || !size || address >= ArmTaskSize) return;
    auto runtime_tlb_batch = scoped_runtime_tlb_publish_batch();
    bool changed = false;
    core_->arm_pages->VisitMapped(
        address, size,
        [&](uint64_t page, ArmPageTable::Entry& entry) {
            const auto previous = entry.permissions;
            auto* backing = entry.page;
            if (has_property(previous, Property::Exec)) invalidate_arm_code_cache_page(page);
            entry = {};
            remove_host_page_alias(ArmPageTag(page), backing, previous);
            refresh_smc_armed_for_host_page(backing);
            changed = true;
            return true;
        },
        true);
    if (changed) invalidate_arm_tlb_range(address, size);
}

void Mmu::invalidate_arm_code_cache_range(uint64_t address, uint64_t size) {
    HostPageSet backings;
    visit_arm_mappings(address, size, [&](uint64_t, HostAddr page, Property) {
        backings.push_unique(reinterpret_cast<uintptr_t>(page));
        return true;
    });
    if (!backings.empty()) invalidate_code_cache_host_pages(backings);
}

void Mmu::invalidate_arm_code_cache_page(uint64_t address) {
    const auto* entry = has_arm_address_space() ? core_->arm_pages->Find(address) : nullptr;
    if (entry && entry->page) {
        const auto backing = reinterpret_cast<uintptr_t>(entry->page);
        invalidate_code_cache_host_pages(&backing, 1);
    }
}

void* Mmu::try_allocate_arm_block_bytes(size_t size, uint64_t pc) {
#if defined(__wasm32__)
    // Each next block requires a 16-byte-aligned header. Charge the tail
    // padding too, so compact slots do not hide bytes from either budget.
    constexpr size_t mask = alignof(aarch64::detail::BasicBlock) - 1;
    size = (size + mask) & ~mask;
#endif
    sync_code_cache_generation();
    auto& cache = code_cache();
    if (code_cache_flush_pending()) return nullptr;
    if (cache.ShouldFlushForAllocation(size)) {
        if (cache.requested_block_bytes) {
            cache.pending_flush = true;
            cache.pending_budget_flush = true;
            LogMsgState(get_state(), LogWarning,
                        "[CodeCacheBudgetFlush] mmu=0x%zx budget=%zu bytes_before=%zu alloc=%zu valid_blocks=%zu "
                        "all_blocks=%zu flush_count=%llu guest_pc=0x%llx pending=1",
                        static_cast<size_t>(core_->identity), cache.block_budget_bytes, cache.requested_block_bytes,
                        size, cache.CountValidBlocks(), cache.AllocatedBlockCount(),
                        static_cast<unsigned long long>(cache.flush_count + 1), static_cast<unsigned long long>(pc));
        }
        return nullptr;
    }

#if FIBERCPU_BROWSER_BOOT_PROFILE
    cache.last_block_size = size;
#endif
    void* block = cache.AllocateBlockStorage(size, alignof(aarch64::detail::BasicBlock));
    if (!block) return nullptr;
#ifdef ENABLE_TLB_STATS
    ++dispatch_stats.block_allocations;
    dispatch_stats.block_allocated_bytes += size;
#endif
    return block;
}

}  // namespace fiberish::mem
#endif
