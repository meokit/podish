#include "jit/arm_linked_block_cache.h"

#include "browser_smp.h"
#include "jit/arm_block_cache_format.h"
#include "jit/arm_linked_block_key.h"
#include "state.h"

#include <atomic>
#include <cstdio>
#include <cstdlib>
#if FIBERCPU_AARCH64_HOT_PROFILE
#include <emscripten/emscripten.h>
#include <bitset>
#endif

namespace fiberish::aarch64::detail {
namespace {

std::atomic<uint64_t> linked_hits{0};
#if FIBERCPU_AARCH64_HOT_PROFILE
std::atomic<uint64_t> linked_page_hits{0};
#endif

void CountLinkedPageHit() {
#if FIBERCPU_AARCH64_HOT_PROFILE
    linked_page_hits.fetch_add(1, std::memory_order_relaxed);
#endif
}

bool LinkedPageRegionsEnabled() {
    static const bool enabled = [] {
        const auto* value = std::getenv("FIBERCPU_LINKED_PAGE_REGIONS");
        return !value || std::string_view(value) != "0";
    }();
    return enabled;
}

enum LookupStage { Word, Page, Encode, Search, StageCount };

#if FIBERCPU_AARCH64_HOT_PROFILE
struct LookupResult {
    uint64_t count = 0;
    uint64_t samples = 0;
    double ms = 0;
};

struct LookupProfile {
    uint32_t lookups = 0;
    uint64_t clock_samples = 0;
    double clock_ms = 0;
    std::array<std::array<LookupResult, 2>, StageCount> stages{};
};

thread_local LookupProfile lookup_profile;
#endif

struct LookupProbe {
#if FIBERCPU_AARCH64_HOT_PROFILE
    // Sample about one lookup in 128. Use the high bits to spread samples
    // across recurring sequences of decoded blocks.
    bool sampled = (++lookup_profile.lookups * 0x9e3779b9u >> 25) == 0;

    LookupProbe() {
        if (sampled) {
            const double start = emscripten_get_now();
            lookup_profile.clock_ms += emscripten_get_now() - start;
            ++lookup_profile.clock_samples;
        }
    }
#endif

    template <LookupStage stage, typename Check>
    A64_FORCE_INLINE bool Test(Check check) const {
#if FIBERCPU_AARCH64_HOT_PROFILE
        if (sampled) {
            const double start = emscripten_get_now();
            const bool match = check();
            const double elapsed = emscripten_get_now() - start;
            auto& result = lookup_profile.stages[stage][match];
            result.ms += elapsed;
            ++result.samples;
            ++result.count;
            return match;
        }
        const bool match = check();
        ++lookup_profile.stages[stage][match].count;
        return match;
#else
        return check();
#endif
    }
};

// Linked handlers are common to solo runs and all workers. Select the
// transfer mode from the current run, including after a direct page link.
template <uint32_t word>
A64_FORCE_INLINE StepResult ExecuteLinkedStep(State& state, const DecodedOp*& current A64_UTLB_REF_PARAMS,
                                              uint32_t& flags_cache A64_HOT_PIN_REF) {
#if FIBERCPU_AARCH64_SMP
    if constexpr (IsBakedTransfer(DecodeFields(word).kind)) {
        if (state.active_run->memory.shared_memory)
            return ExecuteBakedOps<true, 0, 0, word>(state, current A64_UTLB_ARGS, flags_cache A64_HANDLER_PIN_ARGS);
    }
#endif
    return ExecuteBakedOps<false, 0, 0, word>(state, current A64_UTLB_ARGS, flags_cache A64_HANDLER_PIN_ARGS);
}

#define FIBERCPU_CACHED_STEP(word)                                                               \
    [[maybe_unused]] const auto step =                                                           \
        ExecuteLinkedStep<word>(state, current A64_UTLB_ARGS, flags_cache A64_HANDLER_PIN_ARGS); \
    if constexpr (IsBakedTransfer(DecodeFields(word).kind)) {                                    \
        if (step.reason == Stop::Replay) [[unlikely]]                                            \
            A64_MEMORY_OP_GENERIC(current);                                                      \
    }

// A page recipe supplies an expected handler. The existing live-link check
// validates the target and precharges its instruction budget in one pass.
#define FIBERCPU_CACHED_LINK(expected, link, target_pc)                                                           \
    do {                                                                                                          \
        auto& cached_link = (link);                                                                               \
        const auto cached_target_pc = [&] { return (target_pc); };                                                \
        const BasicBlock* target;                                                                                 \
        if (const auto entry = TryChainBlock<ChainProbe::FixedLink>(state, target, cached_link, cached_target_pc, \
                                                                    instr_limit)) [[likely]] {                    \
            if (entry == &expected && LinkedPageRegionsEnabled()) {                                               \
                CountLinkedPageHit();                                                                             \
                ATTR_MUSTTAIL return expected(state, target->FirstOp(), instr_limit A64_UTLB_ARGS,                \
                                              flags_cache A64_HANDLER_PIN_ARGS);                                  \
            }                                                                                                     \
            ATTR_MUSTTAIL return entry(state, target->FirstOp(), instr_limit A64_UTLB_ARGS,                       \
                                       flags_cache A64_HANDLER_PIN_ARGS);                                         \
        }                                                                                                         \
        auto& frame = *state.active_run;                                                                          \
        frame.exit_target = cached_target_pc();                                                                   \
        frame.SetExitLink(&cached_link, false);                                                                   \
        ATTR_MUSTTAIL return ResolveBranchTargetSlow(A64_HANDLER_ARGS);                                           \
    } while (false)

#include "linked_block_cache.inc"

#undef FIBERCPU_CACHED_LINK
#undef FIBERCPU_CACHED_STEP

#if FIBERCPU_AARCH64_HOT_PROFILE
thread_local std::bitset<linked_cache_entries.size()> linked_recipes_seen;
#endif

}  // namespace

bool LinkedBlockCacheEnabled() {
    static const bool enabled = [] {
        const auto* value = std::getenv("FIBERCPU_LINKED_BLOCK_CACHE");
        return !value || std::string_view(value) != "0";
    }();
    return enabled && !linked_cache_entries.empty();
}

bool TryLinkedBlockCache(EmuState& state, BasicBlock& block) {
#if FIBERCPU_BROWSER_SMP
    auto* lane = browser_lane;
    if (lane && !lane->linked_cache) return false;
#endif
    if (!LinkedBlockCacheEnabled()) return false;
#if FIBERCPU_BROWSER_SMP
    if (lane) ++lane->linked_lookups;
#endif
    const LookupProbe probe;
    const auto tag = block_recipe::LinkedBlockTag(block.Word(0), block.inst_count());
    if (!probe.Test<Word>([&] { return std::ranges::binary_search(linked_cache_tags, tag); })) return false;
    if (!probe.Test<Page>([&] {
            const auto page = block.start_pc() & ~uint64_t{mem::PAGE_MASK};
            return state.mmu.try_arm_region_page(page) == reinterpret_cast<const std::byte*>(block.executable_page);
        }))
        return false;
    std::array<char, 2 + block_recipe::kStepBytes * BlockMax> storage;
    if (!probe.Test<Encode>([&] { return block_recipe::EncodeKey(block, storage); })) return false;
    size_t index;
    if (!probe.Test<Search>([&] {
            const auto key = block_recipe::MakeLinkedBlockKey(
                tag, {storage.data(), 2 + block_recipe::kStepBytes * block.inst_count()});
            const auto found = std::ranges::lower_bound(linked_cache_keys, key);
            if (found == linked_cache_keys.end() || *found != key) return false;
            index = found - linked_cache_keys.begin();
            return true;
        }))
        return false;
    block.EntryHandler() = linked_cache_entries[index];
#if FIBERCPU_BROWSER_SMP
    if (lane) ++lane->linked_installs;
#endif
#if FIBERCPU_AARCH64_HOT_PROFILE
    linked_recipes_seen.set(index);
#endif
    linked_hits.fetch_add(1, std::memory_order_relaxed);
    return true;
}

uint64_t LinkedBlockHitCount() { return linked_hits.load(std::memory_order_relaxed); }
uint64_t LinkedPageRegionHitCount() {
#if FIBERCPU_AARCH64_HOT_PROFILE
    return linked_page_hits.load(std::memory_order_relaxed);
#else
    return 0;
#endif
}

void LogLinkedBlockCacheProfile() {
#if FIBERCPU_AARCH64_HOT_PROFILE
    const auto& profile = lookup_profile;
    std::fprintf(stderr,
                 "[linked block cache] enabled=%d recipes=%zu recipes_seen=%zu lookups=%u direct_edges=%llu "
                 "clock_samples=%llu clock_ms=%.6f\n",
                 LinkedBlockCacheEnabled(), linked_cache_entries.size(), linked_recipes_seen.count(), profile.lookups,
                 static_cast<unsigned long long>(LinkedPageRegionHitCount()),
                 static_cast<unsigned long long>(profile.clock_samples), profile.clock_ms);
    constexpr const char* names[] = {"word", "page", "encode", "search"};
    for (size_t stage = 0; stage < std::size(names); ++stage) {
        for (const bool matched : {false, true}) {
            const auto& result = profile.stages[stage][matched];
            std::fprintf(stderr, "[linked block cache] stage=%s match=%d count=%llu samples=%llu ms=%.6f\n",
                         names[stage], matched, static_cast<unsigned long long>(result.count),
                         static_cast<unsigned long long>(result.samples), result.ms);
        }
    }
    lookup_profile = {};
    linked_recipes_seen.reset();
#else
    const auto* report = std::getenv("FIBERCPU_LINKED_BLOCK_CACHE_REPORT");
    if (report && std::string_view(report) == "1")
        std::fprintf(stderr, "[linked block cache] enabled=%d recipes=%zu installs=%llu\n", LinkedBlockCacheEnabled(),
                     linked_cache_entries.size(), static_cast<unsigned long long>(LinkedBlockHitCount()));
#endif
}

}  // namespace fiberish::aarch64::detail
