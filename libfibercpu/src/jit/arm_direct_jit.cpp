#include "jit/arm_direct_jit.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <bitset>
#include <cstdio>
#include <cstdlib>
#include <memory>
#include <optional>
#include <tuple>
#include <unordered_map>
#include <utility>

#include "aarch64/decoder.h"
#include "aarch64/dispatch.h"
#include "aarch64/operation_binding.h"
#if FIBERCPU_AARCH64_HOT_PROFILE
#include "aarch64/hot_profile.h"
#endif
#if FIBERCPU_AARCH64_WASM_JIT
#include "browser_host_control.h"
#if FIBERCPU_BROWSER_SMP
#include <emscripten/em_js.h>
#include "bindings.h"
#include "browser_smp.h"
#if FIBERCPU_BROWSER_BOOT_PROFILE
#include <emscripten/emscripten.h>
#endif
#endif
#include "jit/arm_wasm_builder.h"
#include "jit/wasm_runtime.h"
#else
#include "jit/arm_fast_prefix.h"
#include "jit/native_jit_pool.h"
#if FIBERCPU_AARCH64_JIT_X64
#include "jit/arm_x64_builder.h"
#endif
#include "jit/page_region_selection.h"
#endif
#include "runtime_options.h"
#include "state.h"
#if FIBERCPU_AARCH64_BLOCK_CACHE_PROFILE
#include "jit/block_cache_profile.h"
#endif
#if FIBERCPU_AARCH64_LINKED_BLOCK_CACHE
#include "jit/arm_linked_block_cache.h"
#endif

namespace fiberish::aarch64::detail {

extern "C" FIBERCPU_AARCH64_HANDLER_ABI int64_t FiberArmJitLeave(A64_HANDLER_PARAMS) {
    (void)current;
    CommitDispatchState(state, state.pc, flags_cache A64_HANDLER_PIN_ARGS);
    auto& frame = *state.active_run;
    frame.exit = {Stop::Branch, Access::Execute, 0, state.pc};
    frame.SetExitLink(nullptr);
    return instr_limit;
}

#if FIBERCPU_AARCH64_WASM_JIT
FIBERCPU_AARCH64_HANDLER_ABI int64_t ArmWasmJitBranchDirect(A64_HANDLER_PARAMS) {
    const auto& branch = GetExtraOperands(*current);
    A64_RESOLVE_BRANCH_TARGET_INLINE(branch.secondary, branch.primary, false, true);
}

FIBERCPU_AARCH64_HANDLER_ABI int64_t ArmWasmJitBranchIndirect(A64_HANDLER_PARAMS) {
    const auto target = state.pc;
    const auto& extra = GetExtraOperands(*current);
    A64_RESOLVE_BRANCH_TARGET_INLINE(
        target == extra.primary + 4 ? current->NextOp<true>()->FallthroughLink() : extra.secondary, target, true, true);
}
#endif

}  // namespace fiberish::aarch64::detail

namespace fiberish {

#if !FIBERCPU_AARCH64_JIT_X64 && !FIBERCPU_AARCH64_WASM_JIT
static_assert(arm_jit::kFastArmPrefixSupported, "AArch64 JIT requires the native arm64 handler ABI");
#endif

namespace arm_jit {
namespace {
FILE* DirectJitTrace() {
    static auto* trace = []() -> FILE* {
        const auto* path = std::getenv("FIBERCPU_ARM_JIT_TRACE");
        return path && *path ? std::fopen(path, "w") : nullptr;
    }();
    return trace;
}
}  // namespace

void TraceFastCode(uint64_t pc, uintptr_t address, size_t bytes, size_t members) {
    if (auto* trace = DirectJitTrace())
        std::fprintf(trace, "arm_fast_code,%llu,%llu,%zu,%zu\n", static_cast<unsigned long long>(pc),
                     static_cast<unsigned long long>(address), bytes, members);
}

#if FIBERCPU_AARCH64_WASM_JIT
namespace {

using aarch64::detail::BasicBlock;
using aarch64::detail::HandlerFunc;

constexpr uint32_t kArmWasmTableCapacity = 1024;

WasmTablePool& ArmTable() {
    // Match the lifetime of the Wasm table, including code cache destruction.
    static auto* const table = new WasmTablePool;
    return *table;
}

bool SecondChance(BasicBlock& block) {
    if (!(block.flags & BasicBlock::WasmReferencedFlag)) return false;
    block.flags &= ~BasicBlock::WasmReferencedFlag;
    return true;
}

void DetachWasmBlock(BasicBlock& block, uint16_t rearm_threshold) {
    block.header.entry = block.FirstOp()->handler;
    block.flags &= ~(BasicBlock::FastJitFlag | BasicBlock::WasmReferencedFlag);
    block.header.chain.jit_hot_count = rearm_threshold;
}

#if FIBERCPU_BROWSER_SMP
// Emscripten reuses the worker instance across pthread lifetimes. Reserve
// a separate range from owner-only async batch slots. A later pool may
// request more slots, and other table allocations may follow our old range.
// clang-format off
EM_JS(int, BrowserTableBase, (int count), {
    var table = typeof wasmTable !== 'undefined' ? wasmTable : __indirect_function_table;
    if (!globalThis.__fiberLaneTables) globalThis.__fiberLaneTables = new WeakMap();
    var tables = globalThis.__fiberLaneTables;
    var range = tables.get(table);
    if (!range || range.count < count) {
        try {
            range = {base: table.grow(count), count: count};
            tables.set(table, range);
        } catch (_) {
            return -1;
        }
    }
    return range.base;
});

// Compare the complete emitted program, including helper indices and all
// immediates. A remap at the same guest PC cannot alias a different program.
EM_JS(int, InstallBrowserModule, (unsigned* pending, int slot, const uint8_t* ptr, int len), {
    var table = typeof wasmTable !== 'undefined' ? wasmTable : __indirect_function_table;
    try {
        // Wasm i32 pointers above 2 GiB would index backwards from the heap end.
        ptr >>>= 0;
        var bytes = HEAPU8.slice(ptr, ptr + len);
        var buses = globalThis.__fiberJitBuses;
        var bus = len <= 16384 && buses && buses.get(pending);
        var key = bus && String.fromCharCode.apply(null, bytes);
        var cached = bus && bus.get(key);
        var mod = cached ? cached.mod : new WebAssembly.Module(bytes);
        var inst = new WebAssembly.Instance(mod, {env: {memory: wasmMemory, __indirect_function_table: table}});
        table.set(slot, inst.exports.f);
        if (bus && !cached) {
            if (bus.localEnabled) bus.remember(key, mod, 3);
            bus.publish(key, mod);
        }
        var result = cached ? cached.origin : 1;
        if (cached && bus.localEnabled) cached.origin = 3;
        return result;
    } catch (e) {
        console.error('[WasmJIT] SMP install failed', e);
        return 0;
    }
});
// clang-format on

void CompileBrowserLane(BrowserLane& lane, BasicBlock& block, bool region, uint16_t rearm, unsigned capacity) {
    if (lane.table_base < 0) {
        lane.table_base = BrowserTableBase(capacity);
        if (lane.table_base < 0) return;
        lane.slots.resize(capacity);
    }
#if FIBERCPU_BROWSER_BOOT_PROFILE
    const auto emit_start = emscripten_get_now();
#endif
    auto bytes = CompileArmWasmBlock(block, &aarch64::detail::FiberArmJitLeave, {}, region, nullptr, true);
#if FIBERCPU_BROWSER_BOOT_PROFILE
    lane.emit_ms += emscripten_get_now() - emit_start;
#endif
    if (bytes.empty()) return;
    // Invalidated blocks leave holes. Never detach a live block if a
    // slot is already free, even if the hole precedes the clock hand.
    auto index = lane.cursor;
    const auto next = [&](unsigned i) { return i + 1 == lane.slots.size() ? 0u : i + 1; };
    while (lane.slots[index]) {
        index = next(index);
        if (index == lane.cursor) break;
    }
    while (lane.slots[index] && SecondChance(*lane.slots[index])) index = next(index);
    const int slot = lane.table_base + index;
#if FIBERCPU_BROWSER_BOOT_PROFILE
    const auto install_start = emscripten_get_now();
#endif
    const int installed = InstallBrowserModule(lane.pending, slot, bytes.data(), int(bytes.size()));
#if FIBERCPU_BROWSER_BOOT_PROFILE
    lane.install_ms += emscripten_get_now() - install_start;
#endif
    if (!installed) return;
#if FIBERCPU_BROWSER_BOOT_PROFILE
    if (browser_cache_trace) {
        auto& mmu = lane.slice->state->mmu;
        uint64_t digest = 14695981039346656037ull;
        for (auto byte : bytes) digest = (digest ^ byte) * 1099511628211ull;
        TraceCache(installed == 2   ? CacheEvent::Peer
                   : installed == 3 ? CacheEvent::LocalReuse
                                    : CacheEvent::Compile,
                   mmu.page_directory_identity(), mmu.code_cache().generation, block.start_pc(), digest,
                   reinterpret_cast<uintptr_t>(&block));
    }
#endif
    if (installed == 2) ++lane.slice->jit_peer_reuses;
    if (installed == 3) ++lane.slice->jit_local_reuses;
    lane.cursor = next(index);
    auto& owner = lane.slots[index];
    if (owner) {
        ++lane.slice->jit_evictions;
        owner->browser_slot = nullptr;
        DetachWasmBlock(*owner, rearm);
    }
    owner = &block;
    block.browser_slot = &owner;
    block.header.entry = reinterpret_cast<HandlerFunc>(uintptr_t(slot));
    block.flags |= BasicBlock::FastJitFlag;
    ++lane.slice->jit_installs;
}
#endif

// Each page-local module owns one contiguous range of handler slots.
// Reservation, publication and invalidation happen on the same worker.
// JS promises only hold a result; they never mutate guest state.
constexpr uint32_t kArmWasmBatchMembers = 32;
constexpr uint32_t kArmWasmBatchPending = 4;

class ArmWasmBatchCache {
    struct Module {
        std::vector<BasicBlock*> members;
        const void* arena;
        uint16_t rearm;
        uint32_t ticket;
        bool pending = true;
    };

public:
    void Submit(const void* arena, EmuState& engine, BasicBlock& root, bool region, uint16_t rearm_threshold) {
        if (root.flags & BasicBlock::WasmBatchMemberFlag) return;
        if (pending_.size() >= kArmWasmBatchPending || !fiber_wasm_async_has_capacity(kArmWasmBatchPending)) {
            root.header.chain.jit_hot_count = rearm_threshold;
            ++deferred_;
            return;
        }

        // Use only live decoded blocks from the same virtual/host page. Root
        // is always first; prefer the most frequently entered neighboring
        // blocks, then use spare room for other decoded eligible entries.
        std::vector<BasicBlock*> candidates{&root};
        const auto& cache = engine.mmu.code_cache();
        const auto capacity = cache.run_options->wasm_jit_batch_slots;
        const auto hot_threshold = cache.run_options->hot_threshold.value_or(uint16_t{8});
        if (cache.arm_blocks) {
            const auto page = cache.arm_blocks->pages.find(reinterpret_cast<uintptr_t>(root.executable_page));
            if (page != cache.arm_blocks->pages.end()) {
                for (auto* block : page->second) {
                    if (block == &root || !block->IsValid() ||
                        (block->start_pc() & ~aarch64::detail::PageMask) !=
                            (root.start_pc() & ~aarch64::detail::PageMask) ||
                        !(block->flags & BasicBlock::NativeJitEligibleFlag) ||
                        block->header.chain.jit_hot_count == hot_threshold ||
                        (block->flags & (BasicBlock::FastJitFlag | BasicBlock::WasmBatchMemberFlag)) ||
                        block->header.entry != block->FirstOp()->handler ||
                        engine.mmu.lookup_arm_block(block->start_pc(), block->executable_page) != block)
                        continue;
                    candidates.push_back(block);
                }
                const auto order = [](const BasicBlock* a, const BasicBlock* b) {
                    return std::tie(a->header.chain.jit_hot_count, a->header.chain.pc_low) <
                           std::tie(b->header.chain.jit_hot_count, b->header.chain.pc_low);
                };
                const auto end = candidates.begin() + std::min<size_t>(kArmWasmBatchMembers, candidates.size());
                std::partial_sort(candidates.begin() + 1, end, candidates.end(), order);
                candidates.resize(static_cast<size_t>(end - candidates.begin()));
            }
        }
        auto batch = CompileArmWasmBatch(candidates, &aarch64::detail::FiberArmJitLeave, region);
        for (auto* block : candidates) {
            if (std::find(batch.members.begin(), batch.members.end(), block) != batch.members.end()) continue;
            block->flags &= ~BasicBlock::NativeJitEligibleFlag;
            block->header.chain.jit_hot_count = 0;
        }
        if (batch.bytes.empty()) {
            // Unsupported root: don't repeatedly submit an empty module.
            root.header.chain.jit_hot_count = 0;
            ++empty_;
            return;
        }

        // A pending compilation cannot be evicted. A hit on any member
        // protects the whole module for one sweep of the clock.
        if (table_.Size() && table_.LiveSlots() == table_.Size()) {
            const int victim = table_.ClockVictim(nullptr, [](void* raw) {
                auto& module = *static_cast<Module*>(raw);
                if (module.pending) return true;
                bool referenced = false;
                for (auto* member : module.members) referenced |= SecondChance(*member);
                return referenced;
            });
            if (victim < 0) {
                root.header.chain.jit_hot_count = rearm_threshold;
                ++deferred_;
                return;
            }
            ++evictions_;
            Retire(victim);
        }

        if (next_ticket_ == 0) ++next_ticket_;
        auto module =
            std::make_unique<Module>(Module{std::move(batch.members), arena, rearm_threshold, next_ticket_++});
        auto* owner = module.get();
        // Capacity is per browser Worker, fixed when its first module pool
        // is initialized. Each Android device has its own owner Worker.
        const int slot = table_.Acquire(capacity, owner, arena);
        if (slot < 0) {
            root.header.chain.jit_hot_count = rearm_threshold;
            ++failures_;
            return;
        }
        const auto byte_count = batch.bytes.size();
        if (!SubmitWasmAsync(owner->ticket, std::move(batch.bytes), kArmWasmBatchPending)) {
            table_.Release(slot, owner, false);  // Never installed.
            root.header.chain.jit_hot_count = rearm_threshold;
            ++failures_;
            return;
        }
#if FIBERCPU_BROWSER_BOOT_PROFILE
        if (browser_cache_trace) {
            const auto mmu = engine.mmu.page_directory_identity();
            TraceCache(CacheEvent::Batch, mmu, cache.generation, root.start_pc(), owner->members.size(), byte_count);
            for (const auto* block : owner->members)
                TraceCache(CacheEvent::BatchMember, mmu, cache.generation, block->start_pc(), TraceBlockDigest(*block),
                           reinterpret_cast<uintptr_t>(block));
        }
#endif
        ++submitted_;
        submitted_blocks_ += owner->members.size();
        submitted_bytes_ += byte_count;
        for (auto* block : owner->members) {
            block->flags |= BasicBlock::WasmBatchMemberFlag;
            block->header.chain.jit_hot_count = 0;
            membership_.emplace(block, slot);
        }
        if (!(root.flags & BasicBlock::WasmBatchMemberFlag)) root.header.chain.jit_hot_count = 0;
        modules_.emplace(slot, std::move(module));
        pending_.push_back(slot);
        TraceFastCode(root.start_pc(), uintptr_t(slot), byte_count, owner->members.size());
    }

    // Called only at the outer engine boundary, never during execution of a
    // generated handler. Every pending member is detached by invalidation
    // before its decoded storage can be destroyed.
    void Poll() {
        for (size_t i = 0; i < pending_.size();) {
            const int slot = pending_[i];
            auto& module = *modules_.at(slot);
            const int result = fiber_wasm_poll_async(module.ticket, slot);
            if (!result) {
                ++i;
                continue;
            }
            pending_[i] = pending_.back();
            pending_.pop_back();
            module.pending = false;
            if (result < 0) {
                ++failures_;
                Retire(slot);
                continue;
            }
            for (uint32_t entry = 0; entry < module.members.size(); ++entry) {
                auto& block = *module.members[entry];
                assert(block.IsValid() && (block.flags & BasicBlock::WasmBatchMemberFlag));
                block.header.wasm_entry_index = entry;
                block.header.chain.jit_hot_count = 0;
                block.header.entry = reinterpret_cast<HandlerFunc>(uintptr_t(slot) + entry);
                block.flags |= BasicBlock::FastJitFlag;
            }
            ++published_;
            published_blocks_ += module.members.size();
        }
    }

    void Invalidate(BasicBlock& block) {
        auto it = membership_.find(&block);
        if (it != membership_.end()) Retire(it->second);
    }

    void ReleaseArena(const void* arena) {
        for (auto it = modules_.begin(); it != modules_.end();) {
            const auto slot = it->first;
            const bool owned = it->second->arena == arena;
            ++it;
            if (owned) Retire(slot);
        }
    }

#if FIBERCPU_AARCH64_HOT_PROFILE
    bool Used() const { return submitted_ != 0; }
    void ProfileEntry(uintptr_t slot) { table_.ProfileEntry(slot); }
    std::string ProfileSnapshot() const {
        const auto branch_fields = [](std::string prefix, const aarch64::WasmBranchProfile& p) {
            return prefix + "attempts=" + std::to_string(p.attempts) + " " + prefix +
                   "budget_exits=" + std::to_string(p.budget_exits) + " " + prefix +
                   "linked=" + std::to_string(p.linked) + " " + prefix + "jit_linked=" + std::to_string(p.jit_linked) +
                   " " + prefix + "same_module=" + std::to_string(p.same_module) + " " + prefix +
                   "other_module_same_page=" + std::to_string(p.other_module_same_page) + " ";
        };
        return table_.ProfileSnapshot() + "batch_submitted=" + std::to_string(submitted_) +
               " batch_submitted_blocks=" + std::to_string(submitted_blocks_) +
               " batch_submitted_bytes=" + std::to_string(submitted_bytes_) +
               " batch_published=" + std::to_string(published_) +
               " batch_published_blocks=" + std::to_string(published_blocks_) +
               " batch_live_blocks=" + std::to_string(membership_.size()) +
               " batch_pending=" + std::to_string(pending_.size()) + " batch_deferred=" + std::to_string(deferred_) +
               " batch_empty=" + std::to_string(empty_) + " batch_failures=" + std::to_string(failures_) +
               " batch_evictions=" + std::to_string(evictions_) + " batch_cancelled=" + std::to_string(cancelled_) +
               " " + branch_fields("wasm_direct_", aarch64::wasm_direct_branches) +
               branch_fields("wasm_indirect_", aarch64::wasm_indirect_branches);
    }
#endif

private:
    void Retire(int slot) {
        auto it = modules_.find(slot);
        assert(it != modules_.end());
        auto& module = *it->second;
        if (module.pending) {
            fiber_wasm_cancel_async(module.ticket);
            std::erase(pending_, slot);
            ++cancelled_;
        }
        for (auto* block : module.members) {
            membership_.erase(block);
            block->flags &= ~BasicBlock::WasmBatchMemberFlag;
            block->header.wasm_entry_index = 0;
            DetachWasmBlock(*block, block->IsValid() ? module.rearm : 0);
        }
        // Detach every member before clearing the installed range.
        table_.Release(slot, &module, !module.pending);
        modules_.erase(it);
    }

    WasmTablePool table_{kArmWasmBatchMembers};
    std::unordered_map<int, std::unique_ptr<Module>> modules_;
    std::unordered_map<BasicBlock*, int> membership_;
    std::vector<int> pending_;
    uint32_t next_ticket_ = 1;
    uint64_t submitted_ = 0, submitted_blocks_ = 0, submitted_bytes_ = 0;
    uint64_t published_ = 0, published_blocks_ = 0, deferred_ = 0, empty_ = 0;
    uint64_t failures_ = 0, evictions_ = 0, cancelled_ = 0;
};

ArmWasmBatchCache& ArmBatchCache() {
    static auto* const cache = new ArmWasmBatchCache;
    return *cache;
}

class ArmWasmArena {
public:
    ~ArmWasmArena() {
        ArmBatchCache().ReleaseArena(this);
        ArmTable().ReleaseArena(this);
    }

    void SubmitBatch(EmuState& engine, BasicBlock& block, bool region, uint16_t rearm_threshold) {
        ArmBatchCache().Submit(this, engine, block, region, rearm_threshold);
    }

    HandlerFunc Compile(BasicBlock& block, bool region, uint16_t rearm_threshold
#if FIBERCPU_AARCH64_HOT_PROFILE
                        ,
                        aarch64::HotProfile* profile
#endif
    ) {
        auto& table = ArmTable();
#if FIBERCPU_AARCH64_HOT_PROFILE
        if (profile) ++profile->attempts;
#endif
        // The single owner cannot change table occupancy while building
        // bytes. Retain the old local-victim policy without doing wasted
        // builder work for an arena that has no installable slot.
        const bool full = table.Size() && table.LiveSlots() == table.Size();
        const int victim =
            full ? table.ClockVictim(this, [](void* raw) { return SecondChance(*static_cast<BasicBlock*>(raw)); }) : -1;
        if (full && victim < 0) {
#if FIBERCPU_AARCH64_HOT_PROFILE
            if (profile) ++profile->denied;
#endif
            return nullptr;
        }
#if FIBERCPU_AARCH64_HOT_PROFILE
        arm_jit::ArmWasmCompileStats stats;
        const auto build_start = profile ? aarch64::ProfileClock::now() : aarch64::ProfileClock::time_point{};
        const auto bytes =
            CompileArmWasmBlock(block, &aarch64::detail::FiberArmJitLeave, {}, region, profile ? &stats : nullptr);
        const auto build_ns = profile ? aarch64::ProfileNs(build_start) : 0;
        if (profile) {
            profile->build_ns += build_ns;
            ++profile->stops[stats.stop];
            if (stats.stop == 2)
                ++profile->unsupported_prefix[unsigned(aarch64::detail::DecodeFields(stats.stop_word).kind)];
            if (bytes.empty()) {
                ++profile->empty;
                ++profile->empty_stops[stats.stop];
            }
            profile->bytes += bytes.size();
        }
#else
        const auto bytes = CompileArmWasmBlock(block, &aarch64::detail::FiberArmJitLeave, {}, region);
#endif
        if (bytes.empty()) return nullptr;

        int slot = full ? victim : table.Acquire(kArmWasmTableCapacity, &block, this);
        const bool evicting = full;
        if (slot < 0) {
#if FIBERCPU_AARCH64_HOT_PROFILE
            if (profile) {
                ++profile->denied;
                profile->denied_build_ns += build_ns;
            }
#endif
            return nullptr;
        }
#if FIBERCPU_AARCH64_HOT_PROFILE
        const auto install_start = profile ? aarch64::ProfileClock::now() : aarch64::ProfileClock::time_point{};
#endif
        const bool installed = fiber_wasm_compile_and_install(slot, bytes.data(), int(bytes.size()));
#if FIBERCPU_AARCH64_HOT_PROFILE
        if (profile) {
            profile->install_ns += aarch64::ProfileNs(install_start);
            if (installed)
                ++profile->installs;
            else
                ++profile->install_failure;
        }
#endif
        if (!installed) {
            if (!evicting) table.Release(slot, &block);
            return nullptr;
        }
        // Publication takes place after the threaded invocation returns.
        if (evicting) {
            auto* old = static_cast<BasicBlock*>(table.ReplaceOwner(slot, &block));
            DetachWasmBlock(*old, rearm_threshold);
        }
        TraceFastCode(block.start_pc(), uintptr_t(slot), bytes.size(), 1);
        return reinterpret_cast<HandlerFunc>(uintptr_t(slot));
    }
};
}  // namespace
#endif
}  // namespace arm_jit

#if FIBERCPU_AARCH64_WASM_JIT
#if FIBERCPU_AARCH64_HOT_PROFILE
void aarch64::ProfileGlobalWasmEntry(uintptr_t slot) {
    arm_jit::ArmTable().ProfileEntry(slot);
    arm_jit::ArmBatchCache().ProfileEntry(slot);
}
std::string ArmWasmGlobalProfile() {
    // Batch fields are only present on the new path; retain old diagnostics
    // for qualification fixtures using the synchronous single-block path.
    if (arm_jit::ArmBatchCache().Used()) return arm_jit::ArmBatchCache().ProfileSnapshot();
    return arm_jit::ArmTable().ProfileSnapshot();
}
#endif
void ArmWasmJitPoll() {
    // In Browser the driver writes the received sequence directly into
    // native memory. Avoid JS poll calls in every guest slice while the
    // compiler works. The standalone test path still polls its local Promise.
    static uint32_t last_received = 0;
    if (BrowserJitDriverReady()) {
        const auto received = BrowserJitReceived();
        if (received == last_received) return;
        last_received = received;
    }
    ReapWasmAsync();
    arm_jit::ArmBatchCache().Poll();
}
bool ArmWasmJitNeedsEventLoop() {
    if (BrowserJitDriverReady()) return BrowserJitNeedsReceipt();
    // Node qualification uses a same-worker Promise rather than the driver.
    return !fiber_wasm_async_has_capacity(1);
}
void ArmWasmJitOnBlockInvalidate(aarch64::detail::BasicBlock& block) {
#if FIBERCPU_BROWSER_SMP
    if (block.browser_slot) {
        // Invalidation can run on the scheduler owner after the join. The
        // worker's table entry is unreachable until that worker replaces it.
        *block.browser_slot = nullptr;
        block.browser_slot = nullptr;
        arm_jit::DetachWasmBlock(block, block.IsValid() ? 64 : 0);
        return;
    }
#endif
    if (block.flags & aarch64::detail::BasicBlock::WasmBatchMemberFlag) {
        arm_jit::ArmBatchCache().Invalidate(block);
        return;
    }
    const int slot = static_cast<int>(reinterpret_cast<uintptr_t>(block.header.entry));
    if (arm_jit::ArmTable().Release(slot, &block)) arm_jit::DetachWasmBlock(block, 0);
}
#endif

struct ArmDirectJit {
#if FIBERCPU_AARCH64_WASM_JIT
    arm_jit::ArmWasmArena arena;
#elif FIBERCPU_AARCH64_JIT_X64
    arm_jit::X64ArmArena arena;
#else
    arm_jit::FastArmArena arena;
#endif
#if !FIBERCPU_AARCH64_WASM_JIT
    std::unordered_map<uint64_t, unsigned> region_attempts;
    struct Pending {
        aarch64::detail::BasicBlock* root;
        uint16_t revision;
        bool region;
        std::optional<mem::Mmu::ArmPageRegionStamp> stamp;
        std::vector<mem::CodeCacheState::ArmBlocks::RegionEntry> sites;
        std::shared_ptr<const NativeJitTicket> ticket;
    };
    std::shared_ptr<NativeJitMailbox> mailbox;
    std::vector<Pending> pending;
#endif
};

namespace {
using ArmBlock = aarch64::detail::BasicBlock;
using ArmSlot = aarch64::detail::DecodedOp;
using ArmHandler = aarch64::detail::HandlerFunc;
#if !FIBERCPU_AARCH64_WASM_JIT
using ArmRegionStamp = mem::Mmu::ArmPageRegionStamp;
using ArmRegionEntry = mem::CodeCacheState::ArmBlocks::RegionEntry;
#endif
using namespace aarch64;
using namespace aarch64::detail;

#if FIBERCPU_AARCH64_WASM_JIT
constexpr uint16_t kDefaultHotThreshold = 8;
#else
constexpr uint16_t kDefaultHotThreshold = arm_jit::kFastArmPrefixSupported ? 192 : 8;
#endif

uint16_t HotThreshold(const EmuState& engine) {
    const auto& options = engine.mmu.code_cache().run_options;
    return options->hot_threshold.value_or(kDefaultHotThreshold);
}

bool CanCompile(uint32_t word) { return BindOperation(DecodeFields(word)).id != OperationId::Unsupported; }

void TraceInstall([[maybe_unused]] const EmuState& engine) {
#if FIBERCPU_AARCH64_SMP
    if (auto* trace = arm_jit::DirectJitTrace(); trace && engine.arm_mmu->shared_memory) {
        static std::atomic_flag reported;
        if (!reported.test_and_set(std::memory_order_relaxed)) std::fputs("arm_parallel_install\n", trace);
    }
#endif
}

bool CanCompileMemory([[maybe_unused]] const EmuState& engine) {
#if FIBERCPU_AARCH64_SMP
    return !engine.arm_mmu->shared_memory || ArmDirectSharedEnabled();
#else
    return true;
#endif
}

#if !FIBERCPU_AARCH64_WASM_JIT
struct CapturedRegion {
    ArmRegionStamp stamp;
    std::vector<ArmRegionEntry> entries;

    bool Contains(uint64_t pc) const {
        return std::ranges::find(entries, pc, &ArmRegionEntry::address) != entries.end();
    }
};

struct RegionCandidate {
    ArmBlock* block;
    std::vector<uint16_t> targets;
};

RegionCandidate RegionEdges(ArmBlock& block) {
    RegionCandidate candidate{&block, {}};
    const auto page = block.start_pc() & ~PageMask;
    const auto add_local = [&](uint64_t pc) {
        if (pc - page <= PageMask) candidate.targets.push_back(uint16_t(pc - page));
    };
    for (const auto* slot = block.FirstOp(); slot != block.Sentinel(); slot = slot->NextOp()) {
        if (!slot->Has(HasBranchLink)) continue;
        const auto branch = DecodeFields(block.Word(slot->GuestIndex()));
        if (branch.kind == Kind::BranchRegister) return candidate;
        add_local(GetExtraOperands(*slot).primary);
        if (branch.kind == Kind::BranchImmediate) return candidate;
    }
    const auto last = DecodeFields(block.Word(block.inst_count() - 1));
    if (!BindOperation(last).refetch) add_local(block.end_pc());
    return candidate;
}

std::vector<ArmBlock*> SelectRegion(std::vector<RegionCandidate>& available, ArmBlock& root, bool cyclic_only) {
    if (available.size() < 2) return {};
    const auto address = [](const RegionCandidate& item) { return item.block->start_pc(); };
    const auto has_edge = [](const RegionCandidate& source, const RegionCandidate& target) {
        const auto pc = target.block->start_pc();
        return (pc > source.block->start_pc() && pc < source.block->end_pc()) ||
               std::ranges::find(source.targets, pc & PageMask) != source.targets.end();
    };
    // Sequential execution can enter a member partway through another member.
    // Charge each guest instruction once, even when several member ranges overlap.
    const auto add_instructions = [](const RegionCandidate& candidate, std::bitset<PageBytes / 4> words) {
        const auto& block = *candidate.block;
        const auto start = (block.start_pc() & PageMask) / 4;
        for (unsigned i = 0; i < block.inst_count(); ++i) words.set(start + i);
        return words;
    };
    std::ranges::sort(available, {}, address);
    const auto entry = std::ranges::find(available, &root, &RegionCandidate::block);
    if (entry == available.end()) return {};

    // Index the page's edges once. The two reachability walks then visit
    // only branch targets and entries overlapped by the source block.
    constexpr size_t no_edge = SIZE_MAX;
    struct Edge {
        uint16_t from;
        uint16_t to;
        size_t previous_incoming;
    };
    std::array<int16_t, PageBytes / 4> by_offset;
    by_offset.fill(-1);
    for (size_t i = 0; i < available.size(); ++i)
        by_offset[(address(available[i]) & PageMask) / 4] = static_cast<int16_t>(i);
    std::vector<Edge> edges;
    edges.reserve(available.size());
    std::vector<size_t> outgoing(available.size() + 1);
    std::vector<size_t> incoming(available.size(), no_edge);
    for (size_t i = 0; i < available.size(); ++i) {
        outgoing[i] = edges.size();
        const auto add_edge = [&](size_t target) {
            const auto previous = std::exchange(incoming[target], edges.size());
            edges.push_back({static_cast<uint16_t>(i), static_cast<uint16_t>(target), previous});
        };
        for (auto offset : available[i].targets) {
            if (const auto target = by_offset[offset / 4]; target >= 0) add_edge(target);
        }
        const auto end = available[i].block->end_pc();
        for (size_t j = i + 1; j < available.size() && address(available[j]) < end; ++j) add_edge(j);
    }
    outgoing.back() = edges.size();

    // Keep loops rooted at the hot entry together before adding their one-way
    // predecessors or exits. Selection stays connected and emission is in PC order.
    const auto reachable = [&](bool reverse) {
        const auto start = size_t(entry - available.begin());
        std::bitset<PageBytes / 4> visited;
        visited.set(start);
        std::array<uint16_t, PageBytes / 4> work;
        size_t count = 0;
        work[count++] = static_cast<uint16_t>(start);
        const auto visit = [&](size_t block) {
            if (visited.test(block)) return;
            visited.set(block);
            work[count++] = static_cast<uint16_t>(block);
        };
        for (size_t next = 0; next < count; ++next) {
            const auto block = work[next];
            if (reverse) {
                for (auto edge = incoming[block]; edge != no_edge; edge = edges[edge].previous_incoming)
                    visit(edges[edge].from);
            } else {
                for (auto edge = outgoing[block]; edge < outgoing[block + 1]; ++edge) visit(edges[edge].to);
            }
        }
        return visited;
    };
    const auto cycle = reachable(false) & reachable(true);
    if (cyclic_only && cycle.count() < 2) return {};
    const auto rank = [&](const RegionCandidate* candidate) {
        const auto pc = address(*candidate);
        const auto start = root.start_pc();
        return std::tuple{!cycle.test(candidate - available.data()), candidate->block->header.chain.jit_hot_count,
                          pc < start ? start - pc : pc - start, pc};
    };
    const auto eligible_edge = [&](const RegionCandidate& source, const RegionCandidate& target) {
        return (!cyclic_only || (cycle.test(&source - available.data()) && cycle.test(&target - available.data()))) &&
               has_edge(source, target);
    };
    const auto selected = SelectPageRegion(std::span<const RegionCandidate>(available), root, eligible_edge,
                                           add_instructions, [&](auto* a, auto* b) { return rank(a) < rank(b); });
    if (selected.empty()) return {};

    std::vector<ArmBlock*> result;
    result.reserve(selected.size());
    for (const auto* item : selected) result.push_back(item->block);
    return result;
}

std::optional<CapturedRegion> CapturePage(const EmuState& engine, ArmBlock& root, bool cyclic_only) {
    if (!root.HasRegionContext() || root.RegionContext()) return std::nullopt;
    const auto page = root.start_pc() & ~PageMask;
    const auto stamp = engine.mmu.arm_page_region_stamp(page);
    if (!stamp || stamp->backing != reinterpret_cast<uintptr_t>(root.executable_page)) return std::nullopt;
    const auto& cache = *engine.mmu.code_cache().arm_blocks;
    if (cache.regions.Overlaps(page, root)) return std::nullopt;
    const auto host = cache.pages.find(stamp->backing);
    if (host == cache.pages.end()) return std::nullopt;

    std::vector<RegionCandidate> available;
    for (auto* block : host->second)
        if (block->IsValid() && block->inst_count() && block->HasRegionContext() && !block->RegionContext() &&
            (block->start_pc() & ~PageMask) == page && block->end_pc() <= page + PageBytes &&
            !cache.regions.Overlaps(page, *block))
            available.push_back(RegionEdges(*block));

    const auto selected = SelectRegion(available, root, cyclic_only);
    if (selected.empty()) return std::nullopt;
    CapturedRegion region{*stamp, {}};
    region.entries.reserve(selected.size());
    for (auto* block : selected)
        region.entries.push_back({block->start_pc(), block, block->invalidation_revision, nullptr});
    return region;
}

bool CyclicRegionsOnly() {
    static const bool cyclic_only = std::getenv("FIBERCPU_ARM_FAST_CYCLIC_ONLY") != nullptr;
    return cyclic_only;
}

size_t RegionMemberLimit() {
    static const size_t max_members = [] {
        const auto* text = std::getenv("FIBERCPU_ARM_FAST_REGION_LIMIT");
        return text ? size_t(std::strtoul(text, nullptr, 10)) : ArmBlock::MaxRegionMembers;
    }();
    return max_members;
}

bool TryFastRegion(ArmDirectJit& jit, EmuState& engine, ArmBlock& block) {
    const bool cyclic_only = CyclicRegionsOnly();
    const auto page = block.start_pc() & ~PageMask;
    if (cyclic_only) {
        bool backward = false;
        for (const auto* op = block.FirstOp(); op != block.Sentinel(); op = op->NextOp()) {
            if (!op->Has(HasBranchLink)) continue;
            const auto target = GetExtraOperands(*op).primary;
            if (target >= page && target < block.start_pc()) {
                backward = true;
                break;
            }
        }
        if (!backward) return false;
        auto& attempts = jit.region_attempts[page];
        if (attempts >= 4) return false;
        ++attempts;
    }
    auto region = CapturePage(engine, block, cyclic_only);
    if (!region || region->entries.size() > RegionMemberLimit()) return false;
    std::vector<const ArmBlock*> blocks;
    auto& entries = region->entries;
    std::erase_if(entries, [](const auto& entry) {
        for (unsigned ordinal = 0; ordinal < entry.block->inst_count(); ++ordinal) {
            if (!CanCompile(entry.block->Word(ordinal))) return true;
        }
        return false;
    });
    if (entries.size() < 2 || !region->Contains(block.start_pc())) return false;
    blocks.reserve(entries.size());
    for (const auto& entry : entries) blocks.push_back(entry.block);
    const auto code = jit.arena.CompileRegion(blocks);
    if (code.size() != blocks.size()) return false;
    for (size_t i = 0; i < code.size(); ++i) region->entries[i].handler = code[i];
    if (!engine.mmu.publish_arm_page_region(region->stamp, region->entries)) return false;
    if (auto* trace = arm_jit::DirectJitTrace())
        std::fprintf(trace, "arm_region_install,%llu,%zu\n", static_cast<unsigned long long>(page), code.size());
    return true;
}

// Rebuild the emitter's decoded layout from scalar values. Secondary link
// slots and entry addresses belong to the live cache and are never captured.
struct ArmSnapshot {
    ArmBlock block{};
    alignas(ArmSlot)
        std::array<std::byte, ArmBlock::CalculateSize(2 * BlockMax, true, true, BlockMax) - sizeof(ArmBlock)> storage;

    explicit ArmSnapshot(const ArmBlock& source) {
        block.header.chain = source.header.chain;
        block.sentinel_slot_index = source.sentinel_slot_index;
        block.flags = (source.flags & ArmBlock::HasSentinelFlag) | ArmBlock::HasInlineWordsFlag;
        size_t offset = 0;
        for (const auto* op = source.FirstOp(); op != source.Sentinel(); op = op->NextOp()) {
            if (op->Has(HasDataSlot)) {
                const DecodedOpWithDataSlot slot{{.payload = op->payload}, GetExtraOperands(*op).primary, 0};
                std::memcpy(storage.data() + offset, &slot, sizeof slot);
                offset += sizeof slot;
            } else {
                const ArmSlot slot{.payload = op->payload};
                std::memcpy(storage.data() + offset, &slot, sizeof slot);
                offset += sizeof slot;
            }
        }
        auto* footer = storage.data() + block.RegionContextOffset() + (block.HasRegionContext() ? sizeof(void*) : 0);
        std::fill(storage.data() + offset, footer, std::byte{});
        for (unsigned i = 0; i < source.inst_count(); ++i) {
            auto word = source.Word(i);
            if constexpr (std::endian::native == std::endian::big) word = std::byteswap(word);
            std::memcpy(footer + i * sizeof word, &word, sizeof word);
        }
    }

    template <class Visit>
    static bool VisitKey(const ArmBlock& block, bool page_relative, const Visit& visit) {
        const auto pc = page_relative ? block.start_pc() & PageMask : block.start_pc();
        const char shape[]{char((block.flags & ArmBlock::HasSentinelFlag) | ArmBlock::HasInlineWordsFlag),
                           char(block.inst_count()), char(block.HasRegionContext()), char(block.sentinel_slot_index)};
        if (!visit(&pc, sizeof pc) || !visit(shape, sizeof shape)) return false;
        for (const auto* op = block.FirstOp(); op != block.Sentinel(); op = op->NextOp()) {
            // Operand values come from the words or the live decoded slots.
            const auto layout = uint32_t(op->payload >> ArmSlot::BranchSuffixShift);
            if (!visit(&layout, sizeof layout)) return false;
        }
        const auto* words = block.HasInlineWords()
                                ? reinterpret_cast<const char*>(block.Words())
                                : reinterpret_cast<const char*>(block.executable_page) + (pc & PageMask);
        return visit(words, block.inst_count() * sizeof(uint32_t));
    }

    static void AppendKey(const ArmBlock& block, std::string& key, bool page_relative) {
        VisitKey(block, page_relative, [&](const void* data, size_t size) {
            key.append(static_cast<const char*>(data), size);
            return true;
        });
    }

    static bool MatchesExactKey(const ArmBlock& block, std::string_view key) {
        if (key.empty() || key.front() != 'A') return false;
        key.remove_prefix(1);
        return VisitKey(block, !arm_jit::FastArmKnownAddressesEnabled(),
                        [&](const void* data, size_t size) {
                            if (key.size() < size || std::memcmp(key.data(), data, size)) return false;
                            key.remove_prefix(size);
                            return true;
                        }) &&
               key.empty();
    }
};

static_assert(offsetof(ArmSnapshot, storage) == sizeof(ArmBlock));

bool ReadyArmPrefixesEnabled() {
#if FIBERCPU_AARCH64_JIT_X64
    return false;
#else
    static const bool enabled = arm_jit::FastArmEnabledByDefault("FIBERCPU_ARM_FAST_READY_PREFIX");
    return enabled;
#endif
}

uint64_t ArmPrefixReuseHint(const ArmBlock& block) {
    const auto page_pc = block.start_pc() & PageMask;
    const auto count = block.inst_count();
    const auto words = (uint64_t(block.Word(0)) << 32) | block.Word(count - 1);
    const auto middle = uint64_t(block.Word(count / 2));
    const auto hash = (words ^ (middle << 16) ^ (page_pc << 32) ^ count) * 0xd6e8feb86659fd93ULL;
    return (hash ^ (hash >> 32)) | (uint64_t{1} << 63);
}

struct ArmInput {
    ArmSnapshot root;
    std::vector<ArmSnapshot> neighbours;
    bool region;

    ArmInput(const ArmBlock& block, bool region) : root(block), region(region) {}
};

NativeJitCode EmitArmSnapshot(std::span<const ArmBlock* const> blocks, bool region, NativeJitCodeWriter& writer) {
#if FIBERCPU_AARCH64_JIT_X64
    return arm_jit::CompileX64ArmSnapshot(blocks, region, writer);
#else
    const auto emit = [&](bool as_region, uint32_t local_targets = 0) -> NativeJitCode {
        arm_jit::FastArmPrefix compiler(false);
        std::vector<size_t> offsets;
        const auto bytes = as_region ? compiler.CompileRegion(blocks, offsets, local_targets)
                                     : compiler.Compile(*blocks.front(), !region);
        if (bytes.empty()) return {};
        auto* code = writer.Install(bytes);
        if (!code) return {};
        if (!as_region) offsets.push_back(0);
        arm_jit::TraceFastCode(blocks.front()->start_pc(), reinterpret_cast<uintptr_t>(code), bytes.size(),
                               blocks.size());
        NativeJitCode result;
        for (const auto offset : offsets) result.entries.push_back(reinterpret_cast<uintptr_t>(code + offset));
        for (const auto* member : blocks) result.arm_page_offsets.push_back(uint16_t(member->start_pc() & PageMask));
        return result;
    };
    if (blocks.size() > 1) return emit(true);
    const auto& block = *blocks.front();
    const auto local_targets =
        arm_jit::FastArmForwardBranchesEnabled() ? arm_jit::FastArmForwardBranchTargets(block) : 0;
    if (local_targets || (arm_jit::FastArmSelfLoopsEnabled() && arm_jit::HasFastArmSelfLoop(block))) {
        auto singleton = emit(true, local_targets);
        if (!singleton.entries.empty()) return singleton;
    }
    return emit(false);
#endif
}

NativeJitPlan PlanArmSnapshot(std::shared_ptr<ArmInput> input) {
    std::vector<const ArmBlock*> members;
    if (!input->neighbours.empty()) {
        std::vector<RegionCandidate> candidates;
        candidates.reserve(input->neighbours.size() + 1);
        candidates.push_back(RegionEdges(input->root.block));
        for (auto& block : input->neighbours) candidates.push_back(RegionEdges(block.block));
        auto selected = SelectRegion(candidates, input->root.block, CyclicRegionsOnly());
        if (selected.size() <= RegionMemberLimit()) {
            std::erase_if(selected, [](const auto* block) {
                for (unsigned i = 0; i < block->inst_count(); ++i)
                    if (!CanCompile(block->Word(i))) return true;
                return false;
            });
            if (selected.size() >= 2 && std::ranges::find(selected, &input->root.block) != selected.end())
                members.assign(selected.begin(), selected.end());
        }
    }

    // Root identity is part of the key because a failed region can fall back
    // to emitting its root prefix.
    std::string key(1, input->region ? 'R' : 'A');
#if FIBERCPU_AARCH64_JIT_X64
    // The x64 emitter still embeds guest destinations in its external exits.
    constexpr bool page_relative = false;
#else
    // Native links read branch targets from the live decoded blocks.
    const bool page_relative = !arm_jit::FastArmKnownAddressesEnabled();
#endif
    ArmSnapshot::AppendKey(input->root.block, key, page_relative);
    for (const auto* member : members) {
        if (member == &input->root.block) continue;
        ArmSnapshot::AppendKey(*member, key, page_relative);
    }
    const bool reuse = !input->region && ReadyArmPrefixesEnabled();
    const auto reuse_hint = reuse ? ArmPrefixReuseHint(input->root.block) : 0;
    return {std::move(key),
            [input = std::move(input), members = std::move(members)](NativeJitCodeWriter& writer) {
                if (!members.empty()) {
                    auto code = EmitArmSnapshot(members, true, writer);
                    if (!code.entries.empty()) return code;
                }
                const std::array prefix{static_cast<const ArmBlock*>(&input->root.block)};
                return EmitArmSnapshot(prefix, input->region, writer);
            },
            reuse_hint};
}

void SubmitArmSnapshot(NativeJitPool& pool, ArmDirectJit& jit, EmuState& engine, ArmBlock& block, bool region) {
    constexpr uint16_t retry_hot_count = 64;
    const auto guest_page = block.start_pc() & ~PageMask;
    if (!pool.CanSubmit() || jit.pending.size() >= 128 ||
        (region && std::ranges::any_of(jit.pending, [guest_page](const auto& pending) {
             return pending.stamp && pending.stamp->guest_page == guest_page;
         }))) {
        block.header.chain.jit_hot_count = retry_hot_count;
        return;
    }
    auto input = std::make_shared<ArmInput>(block, region);
    ArmDirectJit::Pending pending{&block, block.invalidation_revision, region, {}, {}, {}};
    if (region && arm_jit::FastArmRegionEnabled() && block.HasRegionContext() && !block.RegionContext()) {
        const auto stamp = engine.mmu.arm_page_region_stamp(guest_page);
        const auto& cache = *engine.mmu.code_cache().arm_blocks;
        const auto backing = reinterpret_cast<uintptr_t>(block.executable_page);
        if (stamp && stamp->backing == backing && !cache.regions.Overlaps(guest_page, block)) {
            if (const auto found = cache.pages.find(backing); found != cache.pages.end()) {
                pending.stamp = stamp;
                pending.sites.push_back({block.start_pc(), &block, block.invalidation_revision, nullptr});
                for (auto* candidate : found->second) {
                    if (candidate == &block || !candidate->IsValid() || !candidate->inst_count() ||
                        !candidate->HasRegionContext() || candidate->RegionContext() ||
                        (candidate->start_pc() & ~PageMask) != guest_page ||
                        candidate->end_pc() > guest_page + PageBytes || cache.regions.Overlaps(guest_page, *candidate))
                        continue;
                    pending.sites.push_back(
                        {candidate->start_pc(), candidate, candidate->invalidation_revision, nullptr});
                }
                input->neighbours.reserve(pending.sites.size() - 1);
                for (const auto& site : std::span(pending.sites).subspan(1))
                    input->neighbours.emplace_back(*site.block);
            }
        }
    }
    if (!jit.mailbox) jit.mailbox = std::make_shared<NativeJitMailbox>();
    pending.ticket = pool.Submit([input = std::move(input)] { return PlanArmSnapshot(input); }, jit.mailbox);
    if (pending.ticket)
        jit.pending.push_back(std::move(pending));
    else
        block.header.chain.jit_hot_count = retry_hot_count;
}
#endif

}  // namespace

bool ArmDirectJitEnabled(const EmuState& engine) {
    const auto& options = engine.mmu.code_cache().run_options;
    return options && (options->jit_mode == JitMode::Exact || options->jit_mode == JitMode::Region);
}

bool ArmDirectRegionEnabled(const EmuState& engine) {
    const auto& options = engine.mmu.code_cache().run_options;
    return options && options->jit_mode == JitMode::Region;
}

bool ArmDirectSharedEnabled() {
#if FIBERCPU_BROWSER_SMP
    return browser_lane != nullptr;
#elif FIBERCPU_AARCH64_JIT_X64 || FIBERCPU_AARCH64_WASM_JIT
    return false;
#else
    return arm_jit::FastArmSharedEnabled();
#endif
}

void ObserveArmDirectHotBlock(EmuState& engine, ArmBlock& block) {
    if (!block.IsValid() || engine.mmu.lookup_arm_block(block.start_pc(), block.executable_page) != &block ||
        (block.header.entry != block.FirstOp()->handler && !(block.flags & ArmBlock::FastJitFlag)))
        return;
    if (engine.mmu.code_cache_flush_pending()) {
        block.header.chain.jit_hot_count = 1;
        return;
    }
#if FIBERCPU_AARCH64_BLOCK_CACHE_PROFILE
    if (const auto& options = engine.mmu.code_cache().run_options; options && options->profile) {
        const auto weight = options->hot_threshold.value_or(uint16_t{64});
        CollectHotBlockRecipe(engine, block, weight);
        block.header.chain.jit_hot_count = weight;
        return;
    }
#endif

#if FIBERCPU_BROWSER_SMP
    if (browser_lane) {
        if (!(block.flags & ArmBlock::FastJitFlag))
            arm_jit::CompileBrowserLane(*browser_lane, block, ArmDirectRegionEnabled(engine),
                                        std::max<uint16_t>(HotThreshold(engine), 64),
                                        engine.mmu.code_cache().run_options->wasm_jit_batch_slots);
        return;
    }
#endif
    auto& jit = engine.mmu.code_cache().arm_direct_jit;
    if (!jit) jit = std::make_shared<ArmDirectJit>();
    const bool region = ArmDirectRegionEnabled(engine);
#if !FIBERCPU_AARCH64_WASM_JIT
    if (const auto& pool = engine.mmu.code_cache().run_options->native_jit) {
        SubmitArmSnapshot(*pool, *jit, engine, block, region);
        return;
    }
    if (region && arm_jit::FastArmRegionEnabled() && TryFastRegion(*jit, engine, block)) {
        TraceInstall(engine);
        return;
    }
#endif
    if (block.flags & ArmBlock::FastJitFlag) return;
#if FIBERCPU_AARCH64_WASM_JIT
    const auto rearm_threshold = std::max<uint16_t>(HotThreshold(engine), 64);
    if (engine.mmu.code_cache().run_options->wasm_jit_batch) {
        jit->arena.SubmitBatch(engine, block, region, rearm_threshold);
        return;
    }
    const auto entry = jit->arena.Compile(block, region, rearm_threshold
#if FIBERCPU_AARCH64_HOT_PROFILE
                                          ,
                                          engine.arm_hot_profile.get()
#endif
    );
#elif FIBERCPU_AARCH64_JIT_X64
    const auto entry = jit->arena.Compile(block, region);
#else
    const auto entry = arm_jit::FastArmSharedCodeEnabled() ? arm_jit::SharedPrefixes().Find(block, region, true)
                                                           : jit->arena.Compile(block, region);
#endif
    if (entry) {
        block.header.entry = entry;
        block.flags |= ArmBlock::FastJitFlag;
        TraceInstall(engine);
    }
}

#if !FIBERCPU_AARCH64_WASM_JIT
void RetireArmNativeJit(mem::CodeCacheState& cache) {
    // A process can install a published prefix without submitting a task or
    // creating an ArmDirectJit mailbox of its own.
    if (auto& blocks = cache.arm_blocks) {
        const auto& pool = cache.run_options->native_jit;
        const auto retired = [&](const ArmBlock& block) {
            return !pool || !pool->SlabSurvived(block.native_slab, cache.native_jit_generation);
        };
        blocks->regions.InvalidateRetired(retired);
        const auto threshold = cache.run_options->hot_threshold.value_or(kDefaultHotThreshold);
        for (auto* block : blocks->entries) {
            if (!retired(*block)) continue;
            block->native_slab = 0;
            if (block->flags & ArmBlock::FastJitFlag) {
                block->header.entry = block->FirstOp()->handler;
                block->flags &= ~ArmBlock::FastJitFlag;
            }
            if (block->IsValid() && (block->flags & ArmBlock::NativeJitEligibleFlag))
                block->header.chain.jit_hot_count = threshold;
        }
    }
    cache.arm_direct_jit.reset();
}

void PublishArmDirectBlocks(EmuState& engine) {
    if (engine.mmu.code_cache_flush_pending()) return;
    const auto& jit = engine.mmu.code_cache().arm_direct_jit;
    if (!jit || !jit->mailbox || !jit->mailbox->ready.exchange(false, std::memory_order_acq_rel)) return;
    std::erase_if(jit->pending, [&](const ArmDirectJit::Pending& pending) {
        const auto status = pending.ticket->GetStatus();
        if (status == NativeJitTicket::Status::Pending) return false;
        auto& root = *pending.root;
        if (status != NativeJitTicket::Status::Ready || !root.IsValid() ||
            root.invalidation_revision != pending.revision ||
            engine.mmu.lookup_arm_block(root.start_pc(), root.executable_page) != &root)
            return true;
        const auto& code = pending.ticket->Code();
        if (code.entries.size() == 1) {
            if (root.header.entry == root.FirstOp()->handler) {
                root.native_slab = code.slab;
                root.header.entry = reinterpret_cast<ArmHandler>(code.entries[0]);
                root.flags |= ArmBlock::FastJitFlag;
                // The interpreter can discover more members while the first
                // prefix compiles. Give a hot prefix one chance to promote.
                if (pending.region && root.HasRegionContext() && !root.RegionContext())
                    root.header.chain.jit_hot_count = 64;
                TraceInstall(engine);
            }
            return true;
        }
        std::array<ArmRegionEntry, ArmBlock::MaxRegionMembers> live;
        if (!pending.stamp) return true;
        for (size_t i = 0; i < code.entries.size(); ++i) {
            const auto guest_pc = pending.stamp->guest_page + code.arm_page_offsets[i];
            const auto site = std::ranges::find(pending.sites, guest_pc, &ArmRegionEntry::address);
            if (site == pending.sites.end()) return true;
            live[i] = *site;
            live[i].handler = reinterpret_cast<ArmHandler>(code.entries[i]);
        }
        if (engine.mmu.publish_arm_page_region(*pending.stamp, std::span(live).first(code.entries.size()))) {
            for (size_t i = 0; i < code.entries.size(); ++i) live[i].block->native_slab = code.slab;
            if (auto* trace = arm_jit::DirectJitTrace())
                std::fprintf(trace, "arm_region_install,%llu,%zu\n",
                             static_cast<unsigned long long>(pending.stamp->guest_page), code.entries.size());
            TraceInstall(engine);
        } else if (!root.RegionContext()) {
            root.header.chain.jit_hot_count = 8;
        }
        return true;
    });
}
#endif

void InitializeArmDirectBlock(EmuState& engine, ArmBlock& block) {
    if (!CanCompileMemory(engine)) return;
#if FIBERCPU_AARCH64_SMP
    // Staged executable entries have no base radix mapping until publication.
    if (!engine.mmu.arm_block_can_compile(block.start_pc() & ~PageMask, block.executable_page)) return;
#endif
#if FIBERCPU_AARCH64_BLOCK_CACHE_PROFILE
    if (const auto& options = engine.mmu.code_cache().run_options; options && options->profile) {
        if (CanCompile(block.Word(0))) block.header.chain.jit_hot_count = options->hot_threshold.value_or(uint16_t{64});
        return;
    }
#endif
    if (!ArmDirectJitEnabled(engine)) return;
#if FIBERCPU_AARCH64_LINKED_BLOCK_CACHE
    if (aarch64::detail::TryLinkedBlockCache(engine, block)) return;
#endif
#if !FIBERCPU_AARCH64_WASM_JIT
    const auto& pool = engine.mmu.code_cache().run_options->native_jit;
    if (pool && ReadyArmPrefixesEnabled() && !ArmDirectRegionEnabled(engine)) {
        if (const auto* entry = pool->FindReadyCode(ArmPrefixReuseHint(block));
            entry && ArmSnapshot::MatchesExactKey(block, entry->key)) {
            assert(entry->code && entry->code->entries.size() == 1);
            block.native_slab = entry->code->slab;
            block.header.entry = reinterpret_cast<ArmHandler>(entry->code->entries.front());
            block.flags |= ArmBlock::FastJitFlag | ArmBlock::NativeJitEligibleFlag;
            TraceInstall(engine);
            if (auto* trace = arm_jit::DirectJitTrace())
                std::fprintf(trace, "arm_prefix_reuse,%llu\n", static_cast<unsigned long long>(block.start_pc()));
            return;
        }
    }
#endif
    const bool eligible = CanCompile(block.Word(0));
#if FIBERCPU_AARCH64_HOT_PROFILE
    if (auto* p = engine.arm_hot_profile.get()) {
        if (eligible)
            ++p->eligible_blocks;
        else {
            ++p->ineligible_blocks;
            ++p->ineligible[unsigned(DecodeFields(block.Word(0)).kind)];
        }
    }
#endif
    if (eligible) {
        block.header.chain.jit_hot_count = HotThreshold(engine);
#if FIBERCPU_AARCH64_WASM_JIT
        if (engine.mmu.code_cache().run_options->wasm_jit_batch) block.flags |= ArmBlock::NativeJitEligibleFlag;
#else
        if (engine.mmu.code_cache().run_options->native_jit) block.flags |= ArmBlock::NativeJitEligibleFlag;
#endif
    }
#if !FIBERCPU_AARCH64_JIT_X64 && !FIBERCPU_AARCH64_WASM_JIT
    if (!engine.mmu.code_cache().run_options->native_jit && arm_jit::FastArmSharedCodeEnabled()) {
        if (auto entry = arm_jit::SharedPrefixes().Find(block, ArmDirectRegionEnabled(engine), false)) {
            block.header.entry = entry;
            block.flags |= ArmBlock::FastJitFlag;
        }
    }
#endif
}

}  // namespace fiberish
