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

#include "aarch64/decoder.h"
#include "aarch64/dispatch.h"
#include "aarch64/operation_binding.h"
#if FIBERCPU_AARCH64_WASM_JIT
#include "jit/arm_wasm_builder.h"
#include "jit/wasm_runtime.h"
#else
#include "jit/arm_fast_prefix.h"
#if FIBERCPU_AARCH64_JIT_X64
#include "jit/arm_x64_builder.h"
#endif
#include "jit/page_region_selection.h"
#endif
#include "runtime_options.h"
#include "state.h"

namespace fiberish::aarch64::detail {

extern "C" FIBERCPU_AARCH64_HANDLER_ABI int64_t FiberArmJitLeave(A64_HANDLER_PARAMS) {
    (void)current;
    CommitDispatchState(state, state.pc, flags_cache A64_HANDLER_PIN_ARGS);
    auto& frame = *state.active_run;
    frame.exit = {Stop::Branch, Access::Execute, 0, state.pc};
    frame.SetExitLink(nullptr);
    return instr_limit;
}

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

struct ArmWasmTable {
    std::array<int, 1024> free_slots;
    size_t free_count = 0;
    bool initialized = false;

    int Acquire() {
        if (!initialized) {
            initialized = true;
            const auto count = int(free_slots.size());
            const int base = fiber_wasm_table_pool_grow(count);
            if (base >= 0) {
                for (int i = 0; i < count; ++i) free_slots[i] = base + count - i - 1;
                free_count = free_slots.size();
            }
        }
        return free_count ? free_slots[--free_count] : -1;
    }

    void Release(int slot) {
        fiber_wasm_table_clear_slot(slot);
        free_slots[free_count++] = slot;
    }
};

ArmWasmTable& ArmTable() {
    static ArmWasmTable table{};
    return table;
}

class ArmWasmArena {
    struct Entry {
        BasicBlock* block;
        int slot;
    };
    std::vector<Entry> entries_;
    size_t next_victim_ = 0;

public:
    ~ArmWasmArena() {
        for (const auto& entry : entries_) ArmTable().Release(entry.slot);
    }

    HandlerFunc Compile(BasicBlock& block, bool region, uint16_t rearm_threshold) {
        const auto bytes = CompileArmWasmBlock(block, &aarch64::detail::FiberArmJitLeave, {}, region);
        if (bytes.empty()) return nullptr;
        int slot = ArmTable().Acquire();
        auto victim = entries_.end();
        if (slot < 0) {
            if (entries_.empty()) return nullptr;
            victim = std::ranges::find_if(entries_, [](const Entry& entry) { return !entry.block->IsValid(); });
            if (victim == entries_.end()) victim = entries_.begin() + (next_victim_++ % entries_.size());
            slot = victim->slot;
        }
        if (!fiber_wasm_compile_and_install(slot, bytes.data(), int(bytes.size()))) {
            if (victim == entries_.end()) ArmTable().Release(slot);
            return nullptr;
        }
        // Publication takes place after the threaded invocation returns.
        if (victim != entries_.end()) {
            auto& old = *victim->block;
            old.header.entry = old.FirstOp()->handler;
            old.flags &= ~BasicBlock::FastJitFlag;
            old.header.chain.jit_hot_count = rearm_threshold;
            *victim = {&block, slot};
        } else {
            entries_.push_back({&block, slot});
        }
        TraceFastCode(block.start_pc(), uintptr_t(slot), bytes.size(), 1);
        return reinterpret_cast<HandlerFunc>(uintptr_t(slot));
    }
};

}  // namespace
#endif
}  // namespace arm_jit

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
#endif
};

namespace {
using ArmBlock = aarch64::detail::BasicBlock;
#if !FIBERCPU_AARCH64_WASM_JIT
using ArmRegionStamp = mem::Mmu::ArmPageRegionStamp;
using ArmRegionEntry = mem::CodeCacheState::ArmBlocks::RegionEntry;
#endif
using namespace aarch64;
using namespace aarch64::detail;

constexpr uint16_t kDefaultHotThreshold = 8;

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
    if (entry == available.end()) return std::nullopt;

    // Keep loops rooted at the hot entry together before adding their one-way
    // predecessors or exits. Selection stays connected and emission is in PC order.
    const auto reachable = [&](bool reverse) {
        const auto start = size_t(entry - available.begin());
        std::bitset<PageBytes / 4> visited;
        visited.set(start);
        std::vector<size_t> work{start};
        for (size_t next = 0; next < work.size(); ++next) {
            const auto& source = available[work[next]];
            for (size_t i = 0; i < available.size(); ++i) {
                if (visited.test(i)) continue;
                const auto& target = available[i];
                if (!(reverse ? has_edge(target, source) : has_edge(source, target))) continue;
                visited.set(i);
                work.push_back(i);
            }
        }
        return visited;
    };
    const auto cycle = reachable(false) & reachable(true);
    if (cyclic_only && cycle.count() < 2) return std::nullopt;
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
    if (selected.empty()) return std::nullopt;

    CapturedRegion region{*stamp, {}};
    region.entries.reserve(selected.size());
    for (const auto* candidate : selected) {
        auto* block = candidate->block;
        region.entries.push_back({block->start_pc(), block, block->invalidation_revision, nullptr});
    }
    return region;
}

bool TryFastRegion(ArmDirectJit& jit, EmuState& engine, ArmBlock& block) {
    static const bool cyclic_only = std::getenv("FIBERCPU_ARM_FAST_CYCLIC_ONLY") != nullptr;
    static const size_t max_members = [] {
        const auto* text = std::getenv("FIBERCPU_ARM_FAST_REGION_LIMIT");
        return text ? size_t(std::strtoul(text, nullptr, 10)) : ArmBlock::MaxRegionMembers;
    }();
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
    if (!region || region->entries.size() > max_members) return false;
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
#if FIBERCPU_AARCH64_JIT_X64 || FIBERCPU_AARCH64_WASM_JIT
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

    auto& jit = engine.mmu.code_cache().arm_direct_jit;
    if (!jit) jit = std::make_shared<ArmDirectJit>();
    const bool region = ArmDirectRegionEnabled(engine);
#if !FIBERCPU_AARCH64_WASM_JIT
    if (region && arm_jit::FastArmRegionEnabled() && TryFastRegion(*jit, engine, block)) {
        TraceInstall(engine);
        return;
    }
#endif
    if (block.flags & ArmBlock::FastJitFlag) return;
#if FIBERCPU_AARCH64_WASM_JIT
    const auto rearm_threshold = std::max<uint16_t>(HotThreshold(engine), 64);
    const auto entry = jit->arena.Compile(block, region, rearm_threshold);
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

void InitializeArmDirectBlock(EmuState& engine, ArmBlock& block) {
    if (!ArmDirectJitEnabled(engine) || !CanCompileMemory(engine)) return;
#if FIBERCPU_AARCH64_SMP
    // Staged executable entries have no base radix mapping until publication.
    if (!engine.mmu.arm_block_can_compile(block.start_pc() & ~PageMask, block.executable_page)) return;
#endif
    if (CanCompile(block.Word(0))) block.header.chain.jit_hot_count = HotThreshold(engine);
#if !FIBERCPU_AARCH64_JIT_X64 && !FIBERCPU_AARCH64_WASM_JIT
    if (arm_jit::FastArmSharedCodeEnabled()) {
        if (auto entry = arm_jit::SharedPrefixes().Find(block, ArmDirectRegionEnabled(engine), false)) {
            block.header.entry = entry;
            block.flags |= ArmBlock::FastJitFlag;
        }
    }
#endif
}

}  // namespace fiberish
