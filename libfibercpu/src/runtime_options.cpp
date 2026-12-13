#include "runtime_options.h"
#include "bindings.h"
#if FIBERCPU_BROWSER_BOOT_PROFILE
#include <emscripten/emscripten.h>
#include "browser_smp.h"
#endif
#if FIBERCPU_BLOCK_CACHE_PROFILE || FIBERCPU_AARCH64_BLOCK_CACHE_PROFILE
#include "jit/block_cache_profile.h"
#endif

#include <algorithm>
#include <charconv>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <iterator>
#include <limits>
#include <utility>

#if FIBERCPU_I386_NATIVE_JIT || (FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT)
#include "jit/executable_arena.h"
#include "jit/native_jit_pool.h"
#endif

using namespace fiberish;

namespace {

std::string_view Trim(std::string_view text) {
    constexpr std::string_view whitespace = " \t\r\n\v\f";
    const auto first = text.find_first_not_of(whitespace);
    if (first == text.npos) return {};
    return text.substr(first, text.find_last_not_of(whitespace) - first + 1);
}

bool ReadSize(std::string_view text, size_t& bytes) {
    text = Trim(text);
    if (text.empty()) return false;
    auto [end, ec] = std::from_chars(text.data(), text.data() + text.size(), bytes);
    if (ec != std::errc{} || !bytes) return false;

    std::string suffix(Trim(text.substr(end - text.data())));
    for (auto& c : suffix)
        if (c >= 'A' && c <= 'Z') c += 'a' - 'A';
    size_t scale;
    if (suffix.empty() || suffix == "b")
        scale = 1;
    else if (suffix == "k" || suffix == "kb" || suffix == "ki" || suffix == "kib")
        scale = size_t{1} << 10;
    else if (suffix == "m" || suffix == "mb" || suffix == "mi" || suffix == "mib")
        scale = size_t{1} << 20;
    else if (suffix == "g" || suffix == "gb" || suffix == "gi" || suffix == "gib")
        scale = size_t{1} << 30;
    else
        return false;
    if (bytes > std::numeric_limits<size_t>::max() / scale) return false;
    bytes *= scale;
    return true;
}

template <typename T>
bool ReadNumber(std::string_view text, T& result) {
    if (text.empty()) return false;
    const auto* end = text.data() + text.size();
    auto parsed = std::from_chars(text.data(), end, result);
    return parsed.ec == std::errc{} && parsed.ptr == end;
}

void WriteError(char* buffer, size_t size, std::string_view message) {
    if (!buffer || !size) return;
    const size_t n = std::min(size - 1, message.size());
    if (n) std::memcpy(buffer, message.data(), n);
    buffer[n] = '\0';
}

}  // namespace

X86_RunContext* X86_CreateRun(const char* args, size_t size, char* error, size_t error_size) {
    WriteError(error, error_size, {});
    const auto fail = [&](std::string_view message) -> X86_RunContext* {
        WriteError(error, error_size, message);
        return nullptr;
    };
    if (size && !args) return fail("Missing CPU options buffer");

    // Keep only the final value of each key before validating values. This is
    // also how a start-time value overrides an option saved by run.
    enum Key {
        BlockSize,
        GlobalBlockSize,
        ArenaSize,
        Mode,
        Threshold,
        WasmBatch,
        WasmBatchSlots,
        Workers,
        ProfilePath,
        ProfileSamePage,
        ArmProfilePath,
        Count
    };
    constexpr std::string_view names[] = {
        "BlockCacheSize",      "GlobalBlockCacheSize",
        "JitArenaSize",        "JitMode",
        "JitHotThreshold",     "WasmJitBatch",
        "WasmJitBatchSlots",   "JitWorkers",
        "WeightedProfilePath", "WeightedProfileSamePage",
        "AArch64ProfilePath",
    };
    static_assert(std::size(names) == Count);
    std::optional<std::string_view> values[Count];
    for (std::string_view remaining(args ? args : "", size); !remaining.empty();) {
        const size_t end = remaining.find('\0');
        if (end == remaining.npos) return fail("Unterminated CPU option");
        const auto arg = remaining.substr(0, end);
        remaining.remove_prefix(end + 1);
        const size_t equals = arg.find('=');
        if (equals == arg.npos || equals == 0) return fail("CPU options must use Name=Value");
        const auto name = arg.substr(0, equals);
        const auto* key = std::find(std::begin(names), std::end(names), name);
        if (key == std::end(names)) return fail("Unknown CPU option '" + std::string(name) + "'");
        values[key - names] = arg.substr(equals + 1);
    }

    auto options = std::make_shared<CpuRunOptions>();
    auto run = std::make_unique<X86_RunContext>();
    if (values[ArmProfilePath]) {
#if FIBERCPU_GUEST_AARCH64
        if (values[ArmProfilePath]->empty()) return fail("AArch64ProfilePath requires a filename");
        std::error_code ec;
        auto path = std::filesystem::absolute(*values[ArmProfilePath], ec);
        if (ec) return fail(ec.message());
        options->arm_profile = std::make_shared<ArmInstructionProfile>();
        options->arm_profile->path = path.string();
#else
        return fail("AArch64ProfilePath requires an AArch64 guest build");
#endif
    }
    size_t arena_bytes = 0;
    if (values[BlockSize] && !ReadSize(*values[BlockSize], options->block_cache_bytes))
        return fail("BlockCacheSize requires a positive size in bytes, optionally suffixed with k, m or g");
    size_t global_block_bytes = 0;
    if (values[GlobalBlockSize]) {
        if (!ReadSize(*values[GlobalBlockSize], global_block_bytes))
            return fail("GlobalBlockCacheSize requires a positive size in bytes, optionally suffixed with k, m or g");
        options->global_block_cache = std::make_shared<GlobalBlockCacheBudget>(global_block_bytes);
    }
    if (values[ArenaSize] && !ReadSize(*values[ArenaSize], arena_bytes))
        return fail("JitArenaSize requires a positive size in bytes, optionally suffixed with k, m or g");
    if (values[Mode]) {
        const auto mode = *values[Mode];
        if (mode == "off")
            options->jit_mode = JitMode::Off;
        else if (mode == "exact")
            options->jit_mode = JitMode::Exact;
        else if (mode == "region")
            options->jit_mode = JitMode::Region;
        else if (mode == "profile")
            options->jit_mode = JitMode::Profile;
        else
            return fail("JitMode requires off, exact, region or profile");
    }
    if (values[Threshold]) {
        uint16_t threshold = 0;
        if (!ReadNumber(*values[Threshold], threshold) || !threshold)
            return fail("JitHotThreshold requires an integer in 1..65535");
        options->hot_threshold = threshold;
    }
    if (values[WasmBatch]) {
        const auto value = *values[WasmBatch];
        if (value != "0" && value != "1") return fail("WasmJitBatch requires 0 or 1");
#if FIBERCPU_AARCH64_WASM_JIT
        options->wasm_jit_batch = value == "1";
#else
        if (value == "1") return fail("WasmJitBatch requires the AArch64 Wasm JIT");
#endif
    }
    if (values[WasmBatchSlots]) {
        uint32_t slots = 0;
        if (!ReadNumber(*values[WasmBatchSlots], slots) || slots < 256 || slots > 32768)
            return fail("WasmJitBatchSlots requires an integer in 256..32768");
        if (!options->wasm_jit_batch) return fail("WasmJitBatchSlots requires WasmJitBatch=1");
        options->wasm_jit_batch_slots = slots;
    }
    if (values[ProfilePath] && values[ProfilePath]->empty()) values[ProfilePath].reset();
    if (values[ProfilePath]) {
        if (options->jit_mode && options->jit_mode != JitMode::Profile)
            return fail("WeightedProfilePath requires JitMode=profile");
        options->jit_mode = JitMode::Profile;
    }
    if (options->jit_mode == JitMode::Profile && !values[ProfilePath])
        return fail("JitMode=profile requires WeightedProfilePath");
    bool profile_same_page = false;
    if (values[ProfileSamePage]) {
        const auto value = *values[ProfileSamePage];
        if (value == "on" || value == "1")
            profile_same_page = true;
        else if (value != "off" && value != "0")
            return fail("WeightedProfileSamePage requires on or off");
        if (profile_same_page && !values[ProfilePath])
            return fail("WeightedProfileSamePage requires WeightedProfilePath");
    }

    if (values[ProfilePath]) {
#if FIBERCPU_BLOCK_CACHE_PROFILE || FIBERCPU_AARCH64_BLOCK_CACHE_PROFILE
        std::error_code ec;
        run->profile_path = std::filesystem::absolute(std::filesystem::path(*values[ProfilePath]), ec).string();
        if (ec) return fail(ec.message());
        options->profile = std::make_shared<BlockCacheProfile>(profile_same_page);
#else
        return fail("WeightedProfilePath requires a build with block cache profiling");
#endif
    }
#if !FIBERCPU_AARCH64_JIT && !FIBERCPU_I386_NATIVE_JIT && !FIBERCPU_WASM_JIT
    if (!options->profile &&
        (options->hot_threshold || options->jit_mode == JitMode::Exact || options->jit_mode == JitMode::Region))
        return fail("Requested JIT options require a JIT-enabled build");
#endif
#if FIBERCPU_I386_NATIVE_JIT || (FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT)
    if (arena_bytes && !ExecutableArena::Shared(arena_bytes))
        return fail("JitArenaSize conflicts with the existing arena or could not be allocated");
    unsigned workers = 2;
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_JIT_X64 && !FIBERCPU_AARCH64_WASM_JIT
    if (options->jit_mode == JitMode::Exact) workers = 1;
#endif
    if (values[Workers] && (!ReadNumber(*values[Workers], workers) || workers > 16))
        return fail("JitWorkers requires an integer in 0..16");
    if (workers && (options->jit_mode == JitMode::Exact || options->jit_mode == JitMode::Region)) {
        constexpr size_t default_budget = 64 * 1024 * 1024;
        options->native_jit = NativeJitPool::Create(workers, arena_bytes ? arena_bytes : default_budget);
        if (!options->native_jit) return fail("Could not create native JIT workers");
    }
#else
    if (arena_bytes) return fail("JitArenaSize requires an executable arena in this build");
    if (values[Workers]) return fail("JitWorkers requires a native JIT build");
#endif
    run->options = std::move(options);
#if FIBERCPU_BROWSER_BOOT_PROFILE
    // clang-format off
    browser_cache_trace =
        EM_ASM_INT({ return new URLSearchParams(globalThis.location.search).get('cacheTrace') === '1'; });
    // clang-format on
#endif
    return run.release();
}

void X86_DestroyRun(X86_RunContext* run) {
#if FIBERCPU_I386_NATIVE_JIT || (FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT)
    if (run && run->options->native_jit) run->options->native_jit->Stop();
#endif
#if FIBERCPU_BROWSER_BOOT_PROFILE
    FlushCacheTrace();
#endif
    delete run;
}

int X86_GetRunBlockCacheBudget(const X86_RunContext* run, uint64_t* used, uint64_t* limit, uint64_t* pressure,
                               int take_pressure) {
    if (!used || !limit || !pressure) return 0;
    *used = *limit = *pressure = 0;
    if (!run || !run->options || !run->options->global_block_cache) return 0;
    const auto& budget = *run->options->global_block_cache;
    *limit = budget.limit;
    *used = budget.used.load(std::memory_order_relaxed);
    *pressure = take_pressure ? run->options->global_block_cache->pressure_bytes.exchange(0, std::memory_order_relaxed)
                              : budget.pressure_bytes.load(std::memory_order_relaxed);
    return 1;
}
