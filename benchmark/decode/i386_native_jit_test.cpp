#include "decoder.h"
#include "jit/i386_native_jit.h"
#include "state.h"
#include "test_page_backing.h"

#include <array>
#include <cstdio>
#include <memory>
#include <string_view>

namespace {
constexpr uint32_t Code = 0x10000;
using Cpu = std::unique_ptr<EmuState, decltype(&X86_Destroy)>;
using Run = std::unique_ptr<X86_RunContext, decltype(&X86_DestroyRun)>;

struct Machine {
    TestPageBacking memory;
    Run run{nullptr, X86_DestroyRun};
    Cpu cpu{nullptr, X86_Destroy};

    explicit Machine(std::string_view options) {
        char error[256]{};
        run.reset(X86_CreateRun(options.data(), options.size(), error, sizeof(error)));
        if (!run) {
            std::fprintf(stderr, "%s\n", error);
            return;
        }
        cpu.reset(X86_CreateForRun(run.get()));
        if (!cpu || !memory.MapPage(cpu.get(), Code, 7))
            cpu.reset();
    }

    bool Start(std::span<const uint8_t> code, uint32_t accumulator, uint32_t edx, uint32_t eflags) {
        X86_MemProtect(cpu.get(), Code, 4096, 7);
        X86_MemWrite(cpu.get(), Code, code.data(), code.size());
        X86_MemProtect(cpu.get(), Code, 4096, 5);
        X86_SetEIP(cpu.get(), Code);
        X86_RegWrite(cpu.get(), 0, accumulator);
        X86_RegWrite(cpu.get(), 2, edx);
        X86_SetEFLAGS(cpu.get(), eflags);
        return X86_Run(cpu.get(), Code + code.size(), 32);
    }

    bool HasNativeEntry() const {
        std::array<BasicBlock*, 32> blocks{};
        const auto count = X86_GetBlockList(cpu.get(), blocks.data(), blocks.size());
        for (size_t i = 0; i < count; ++i) {
            const auto* block = blocks[i];
            if (block->start_eip() == Code && block->is_valid() && block->NativeJitContext() &&
                block->entry != block->FirstOp()->handler)
                return true;
        }
        return false;
    }
};

bool Check(Machine& interpreter, Machine& jit, std::span<const uint8_t> code, uint32_t eax, uint32_t edx, bool native) {
    constexpr uint32_t flags = 0x202 | 0x8d5;
    if (!interpreter.Start(code, eax, edx, flags) || !jit.Start(code, eax, edx, flags) ||
        jit.HasNativeEntry() != native || X86_GetEIP(jit.cpu.get()) != X86_GetEIP(interpreter.cpu.get()) ||
        X86_GetEFLAGS(jit.cpu.get()) != X86_GetEFLAGS(interpreter.cpu.get()))
        return false;
    for (int i = 0; i < 8; ++i)
        if (X86_RegRead(jit.cpu.get(), i) != X86_RegRead(interpreter.cpu.get(), i))
            return false;
    return true;
}

bool CheckPendingFlush(std::span<const uint8_t> code) {
    using namespace std::literals;
    Machine jit{"JitMode=exact\0JitHotThreshold=2\0"sv};
    if (!jit.cpu || !jit.Start(code, 7, 10, 0x202) || jit.HasNativeEntry())
        return false;
    auto& state = *jit.cpu;
    auto* block = state.mmu.lookup_cached_block(Code);
    if (!block || !block->is_valid() || !block->chain.has_native_jit_context)
        return false;

    block->chain.llvm_hot_count = 0; // The block already reached its threshold.
    auto& cache = state.mmu.code_cache();
    cache.pending_flush = true;
    fiberish::CompileHotI386NativeBlock(state, *block);
    const bool rearmed = block->chain.llvm_hot_count == 1 && !jit.HasNativeEntry();
    cache.pending_flush = false;

    X86_SetEIP(&state, Code);
    return rearmed && X86_Run(&state, Code + code.size(), 32) && jit.HasNativeEntry();
}

} // namespace

int main() {
    using namespace std::literals;
    Machine interpreter{"JitMode=off\0"sv};
    Machine jit{"JitMode=exact\0JitHotThreshold=1\0JitArenaSize=4m\0"sv};
    if (!interpreter.cpu || !jit.cpu)
        return 1;

    // Every iteration overwrites the same guest address. The old entry must
    // be invalidated before the next form is published.
    constexpr std::array<uint8_t, 6> forms{0x01, 0x09, 0x21, 0x29, 0x31, 0x39};
    constexpr std::array<uint32_t, 6> values{0, 1, 0xf, 0x7fffffff, 0x80000000, 0xffffffff};
    for (const auto op : forms) {
        const uint8_t code[] = {0x89, 0xc3, op, 0xd0}; // mov ebx,eax; alu eax,edx
        for (auto eax : values) {
            for (auto edx : values) {
                if (!Check(interpreter, jit, code, eax, edx, true)) {
                    std::fprintf(stderr, "native ALU mismatch: %02x %08x %08x\n", op, eax, edx);
                    return 1;
                }
            }
        }
    }

    // Native prefix followed by an interpreted carry-consuming ADC.
    constexpr uint8_t mixed[] = {0xbb, 0x78, 0x56, 0x34, 0x12, 0x83, 0xc0, 0xff, 0x83, 0xd2, 1};
    if (!CheckPendingFlush(mixed)) {
        std::fputs("pending cache flush lost native JIT eligibility\n", stderr);
        return 1;
    }
    if (!Check(interpreter, jit, mixed, 7, 10, true)) {
        std::fputs("native prefix or scalar continuation mismatch\n", stderr);
        return 1;
    }

    // A 16-bit instruction leaves the block in the interpreter.
    constexpr uint8_t word[] = {0x66, 0xb8, 1, 0, 0x83, 0xc0, 0xff};
    if (!Check(interpreter, jit, word, 0x12345678, 9, false)) {
        std::fputs("stale native entry after incompatible instruction replacement\n", stderr);
        return 1;
    }
    X86_ResetAllCodeCache(jit.cpu.get());
    return Check(interpreter, jit, mixed, 11, 9, true) ? 0 : 1;
}
