#undef NDEBUG
#include <cassert>
#include <cstdio>
#include <cstring>
#include <memory>
#include <string_view>

#include "jit/wasm_block_jit.h"
#include "state.h"
#include "test_page_backing.h"
#include "tlb_bootstrap.h"

using namespace fiberish;
using namespace std::string_view_literals;

namespace {
constexpr uint32_t Code = 0x10000;
using Cpu = std::unique_ptr<EmuState, decltype(&X86_Destroy)>;
using Run = std::unique_ptr<X86_RunContext, decltype(&X86_DestroyRun)>;

Cpu CreateCpu(std::string_view options) {
    char error[256]{};
    Run run{X86_CreateRun(options.data(), options.size(), error, sizeof(error)), X86_DestroyRun};
    if (!run)
        std::fprintf(stderr, "%s\n", error);
    assert(run);
    Cpu cpu{X86_CreateForRun(run.get()), X86_Destroy};
    assert(cpu);
    return cpu;
}

void CheckOptionsAndPendingFlush() {
    TestPageBacking backing;
    auto exact = CreateCpu("JitMode=exact\0JitHotThreshold=2\0"sv);
    auto off = CreateCpu("JitMode=off\0JitHotThreshold=2\0"sv);
    auto fallback = CreateCpu(""sv);

    X86_SetWasmJitHotThreshold(17);
    X86_SetWasmJitEnabled(1);
    assert(WasmJitHotThreshold(*fallback) == 17);
    assert(WasmJitHotThreshold(*off) == 0);
    X86_SetWasmJitEnabled(0);
    assert(WasmJitHotThreshold(*fallback) == 0);
    assert(WasmJitHotThreshold(*exact) == 2);

    auto* page = backing.MapPage(exact.get(), Code, 5);
    assert(page);
    constexpr uint8_t instructions[] = {0xb8, 1, 0, 0, 0, 0x83, 0xc0, 1}; // mov eax,1; add eax,1
    std::memcpy(page, instructions, sizeof(instructions));
    const auto run = [&] {
        X86_SetEIP(exact.get(), Code);
        assert(X86_Run(exact.get(), Code + sizeof(instructions), 16));
        assert(X86_RegRead(exact.get(), 0) == 2);
    };
    run();
    auto* block = exact->mmu.lookup_cached_block(Code);
    assert(block && block->IsValid() && block->entry == block->FirstOp()->handler);
    assert(block->chain.jit_hot_count == 1);

    block->chain.jit_hot_count = 0;
    auto& cache = exact->mmu.code_cache();
    cache.pending_flush = true;
    CompileHotWasmBlock(exact.get(), block);
    assert(block->chain.jit_hot_count == 1 && block->entry == block->FirstOp()->handler);
    cache.pending_flush = false;
    run();
    assert(block->entry != block->FirstOp()->handler);
    run();
}

void CheckConditionalBranchParity() {
    TestPageBacking backing;
    auto interpreter = CreateCpu("JitMode=off\0"sv);
    auto jit = CreateCpu("JitMode=exact\0JitHotThreshold=2\0"sv);

    // The taken target is outside the decoded block, so the budget is
    // checked before entering it. The fallthrough suffix starts at LAHF.
    constexpr uint8_t instructions[] = {
        0x83, 0xf8, 1,                // cmp eax, 1
        0x74, 9,                      // jz target
        0x9f,                         // lahf (interpreter suffix)
        0xba, 0xdf, 0x9b, 0x57, 0x13, // mov edx, 0x13579bdf
        0xeb, 6,                      // jmp end
        0x90,                         // unreachable padding
        0xbb, 0x44, 0x33, 0x22, 0x11, // target: mov ebx, 0x11223344
    };
    constexpr uint32_t target = Code + 14;
    constexpr uint32_t end = Code + sizeof(instructions);
    for (auto* cpu : {interpreter.get(), jit.get()}) {
        auto* page = backing.MapPage(cpu, Code, 5);
        assert(page);
        std::memcpy(page, instructions, sizeof(instructions));
    }

    const auto run = [&](EmuState* cpu, uint32_t input, unsigned budget) {
        X86_SetEIP(cpu, Code);
        X86_SetEFLAGS(cpu, 0x603);
        X86_RegWrite(cpu, EAX, input);
        X86_RegWrite(cpu, EDX, 0);
        X86_RegWrite(cpu, EBX, 0);
        assert(X86_Run(cpu, end, budget));
        assert(X86_GetStatus(cpu) == static_cast<int>(EmuStatus::Stopped));
    };
    const auto check_stat = [](const char* field, unsigned expected) {
        char stats[1024];
        const auto size = X86_DumpWasmJitStats(stats, sizeof(stats));
        assert(size > 0 && static_cast<size_t>(size) < sizeof(stats));
        char entry[64];
        std::snprintf(entry, sizeof(entry), "\"%s\":%u,", field, expected);
        if (std::string_view(stats, size).find(entry) == std::string_view::npos) {
            std::fprintf(stderr, "Expected %s in Wasm JIT stats: %s\n", entry, stats);
            assert(false);
        }
    };

    X86_SetWasmJitStatsEnabled(1);
    X86_ResetWasmJitStats();
    run(jit.get(), 2, 16);
    run(jit.get(), 2, 16);
    const auto* block = jit->mmu.lookup_cached_block(Code);
    assert(block && block->inst_count() == 5 && block->entry != block->FirstOp()->handler);
    check_stat("total_compiled_insts", 2); // CMP and Jcc, ending before LAHF.

    constexpr struct {
        uint32_t input;
        unsigned budget;
        uint32_t eip, flags, eax, edx, ebx;
        unsigned fallback_exits;
    } cases[] = {
        {1, 2, target, 0x646, 1, 0, 0, 0},           // Stop at the taken target.
        {1, 3, end, 0x646, 1, 0, 0x11223344, 0},     // Execute the taken target.
        {2, 5, end, 0x602, 0x202, 0x13579bdf, 0, 1}, // Re-enter the interpreter at LAHF.
    };
    for (const auto& test : cases) {
        for (auto* cpu : {interpreter.get(), jit.get()}) {
            X86_ResetWasmJitStats();
            run(cpu, test.input, test.budget);
            assert(X86_GetEIP(cpu) == test.eip);
            assert(X86_GetEFLAGS(cpu) == test.flags);
            assert(X86_RegRead(cpu, EAX) == test.eax);
            assert(X86_RegRead(cpu, EDX) == test.edx);
            assert(X86_RegRead(cpu, EBX) == test.ebx);
            const bool compiled = cpu == jit.get();
            check_stat("dyn_jit_insts", compiled ? 2 : 0);
            check_stat("dyn_total_insts", test.budget);
            check_stat("dyn_fallback_exits", compiled ? test.fallback_exits : 0);
        }
    }
    X86_SetWasmJitStatsEnabled(0);
}
} // namespace

int main() {
    FkTlbBootstrap();
    CheckOptionsAndPendingFlush();
    CheckConditionalBranchParity();
}
