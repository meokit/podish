#undef NDEBUG
#include <cassert>
#include <cstdio>
#include <cstring>
#include <memory>
#include <string_view>

#include "jit/wasm_block_jit.h"
#include "state.h"
#include "test_page_backing.h"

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
    assert(block && block->is_valid() && block->entry == block->FirstOp()->handler);
    assert(block->chain.llvm_hot_count == 1);

    block->chain.llvm_hot_count = 0;
    auto& cache = exact->mmu.code_cache();
    cache.pending_flush = true;
    CompileHotWasmBlock(exact.get(), block);
    assert(block->chain.llvm_hot_count == 1 && block->entry == block->FirstOp()->handler);
    cache.pending_flush = false;
    run();
    assert(block->entry != block->FirstOp()->handler);
    run();
}
} // namespace

int main() {
    CheckOptionsAndPendingFlush();
}
