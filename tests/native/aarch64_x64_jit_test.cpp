#undef NDEBUG
#include <array>
#include <cassert>
#include <cstdio>
#include <string_view>

#include "aarch64/block.h"
#include "aarch64/integer.h"
#include "bindings.h"
#include "state.h"
#include "tlb_bootstrap.h"

namespace {
using namespace fiberish::aarch64;
using namespace fiberish::aarch64::detail;
using Block = fiberish::aarch64::detail::BasicBlock;

constexpr uint64_t Pc = 0x35'0040'0000;
constexpr uint64_t Data = 0x20000;

struct Machine {
    X86_RunContext* run;
    EmuState* cpu;

    explicit Machine(std::string_view options) {
        char error[256]{};
        run = X86_CreateRun(options.data(), options.size(), error, sizeof(error));
        assert(run);
        cpu = X86_CreateForRun(run);
        assert(cpu);
        AArch64_Reset(cpu);
    }
    ~Machine() {
        X86_Destroy(cpu);
        X86_DestroyRun(run);
    }
    void Run(uint64_t pc, uint64_t budget) {
        AArch64_RegWrite(cpu, 32, pc);
#if FIBERCPU_AARCH64_SMP
        assert(AArch64_RunSliceWithMemoryMode(cpu, budget, 1, 0) >= 0);
#else
        assert(AArch64_Run(cpu, 0, budget, 0));
#endif
    }
};

const Block& Compiled(const Machine& m, uint64_t pc, const void* backing) {
    const auto* block = m.cpu->mmu.lookup_arm_block(pc, static_cast<const uint8_t*>(backing));
    if (!block || block->header.entry == block->FirstOp()->handler)
        std::fprintf(stderr, "No x64 code installed at guest PC %#llx, block present %d\n",
                     static_cast<unsigned long long>(pc), block != nullptr);
    assert(block && block->header.entry != block->FirstOp()->handler);
    return *block;
}

void CheckConditions() {
    using namespace std::string_view_literals;
    Machine ref{"JitMode=off\0"sv};
    Machine jit{"JitMode=exact\0JitHotThreshold=1\0JitWorkers=0\0JitArenaSize=2m\0"sv};

    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{};
    for (unsigned i = 0; i < 64; ++i) {
        auto* words = code.data() + i * 8;
        const bool subtract = i & 16;
        const bool word = i & 32;
        words[0] = (word ? 0x31000400 : 0xb1000400) | (subtract ? 1u << 30 : 0); // ADDS/SUBS X0/W0, #1
        words[1] = 0x54000060 | (i & 15);                                        // B.cond +12
        words[2] = 0x91000421;                                                   // ADD X1, X1, #1
        words[3] = 0xd4200000;                                                   // BRK
        words[4] = 0x91000821;                                                   // ADD X1, X1, #2
        words[5] = 0xd4200000;                                                   // BRK
    }
    for (auto* m : {&ref, &jit})
        assert(AArch64_MemMapHostPage(m->cpu, Pc, reinterpret_cast<uint8_t*>(code.data()), 5));

    for (unsigned i = 0; i < 64; ++i) {
        const auto address = Pc + i * 32;
        for (auto input : {0ull, 1ull, 0x7fffffffULL, 0x80000000ULL, 0xffffffffULL, 0x8000000000000000ULL,
                           0x7fffffffffffffffULL, UINT64_MAX + 0ull}) {
            for (auto* m : {&ref, &jit}) {
                AArch64_RegWrite(m->cpu, 0, input);
                AArch64_RegWrite(m->cpu, 1, 0);
                m->Run(address, 24);
                assert(X86_GetFaultVector(m->cpu) == 3);
            }
            Compiled(jit, address, code.data());
            assert(ref.cpu->arm->x == jit.cpu->arm->x && ref.cpu->arm->nzcv == jit.cpu->arm->nzcv &&
                   ref.cpu->arm->pc == jit.cpu->arm->pc);
        }
    }
}

void CheckShiftedArithmetic() {
    using namespace std::string_view_literals;
    Machine ref{"JitMode=off\0"sv};
    Machine jit{"JitMode=exact\0JitHotThreshold=1\0JitWorkers=0\0"sv};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0x6b830420, // SUBS W0, W1, W3, ASR #1
        0x8b440425, // ADD X5, X1, X4, LSR #1 (preserves NZCV)
        0x54000040, // B.EQ +8
        0x910004c6, // ADD X6, X6, #1
        0xd4200000, // BRK
    };
    for (auto* m : {&ref, &jit})
        assert(AArch64_MemMapHostPage(m->cpu, Pc, reinterpret_cast<uint8_t*>(code.data()), 5));
    for (const auto input : {0ull, 1ull, 0xc0000000ull, 0xffffffffffffffffull}) {
        for (auto* m : {&ref, &jit}) {
            AArch64_RegWrite(m->cpu, 1, input);
            AArch64_RegWrite(m->cpu, 3, 0x80000000);
            AArch64_RegWrite(m->cpu, 4, 0x8000000000000000ull);
            m->Run(Pc, 16);
            assert(X86_GetFaultVector(m->cpu) == 3);
        }
        Compiled(jit, Pc, code.data());
        assert(ref.cpu->arm->x == jit.cpu->arm->x && ref.cpu->arm->nzcv == jit.cpu->arm->nzcv &&
               ref.cpu->arm->pc == jit.cpu->arm->pc);
    }
}

void CheckAddressAndLink() {
    using namespace std::string_view_literals;
    Machine jit{"JitMode=exact\0JitHotThreshold=1\0JitWorkers=0\0"sv};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0x10000045, // ADR X5, +8
        0xb0000006, // ADRP X6, next page
        0x94000002, // BL +8
        0xd4200000, // BRK
        0xd4200000, // BRK
    };
    assert(AArch64_MemMapHostPage(jit.cpu, Pc, reinterpret_cast<uint8_t*>(code.data()), 5));
    for (unsigned i = 0; i < 3; ++i) {
        AArch64_RegWrite(jit.cpu, 5, 0);
        AArch64_RegWrite(jit.cpu, 6, 0);
        AArch64_RegWrite(jit.cpu, 30, 0);
        jit.Run(Pc, 16);
        Compiled(jit, Pc, code.data());
        assert(X86_GetFaultVector(jit.cpu) == 3 && AArch64_RegRead(jit.cpu, 32) == Pc + 16);
        assert(AArch64_RegRead(jit.cpu, 5) == Pc + 8 && AArch64_RegRead(jit.cpu, 6) == Pc + PageBytes &&
               AArch64_RegRead(jit.cpu, 30) == Pc + 12);
    }
}

void CheckRegion() {
    using namespace std::string_view_literals;
    Machine jit{"JitMode=region\0JitHotThreshold=2\0JitWorkers=0\0"sv};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0x91000421, // ADD X1, X1, #1
        0x14000001, // B +4
        0xf1000400, // SUBS X0, X0, #1
        0x54ffffa1, // B.NE -12
        0x14000001, // B +4
        0xd4200000, // BRK
    };
    assert(AArch64_MemMapHostPage(jit.cpu, Pc, reinterpret_cast<uint8_t*>(code.data()), 5));

    for (unsigned run = 0; run < 12; ++run) {
        AArch64_RegWrite(jit.cpu, 0, 96);
        jit.Run(Pc, 96);
    }
    const auto& first = Compiled(jit, Pc, code.data());
    const auto& second = Compiled(jit, Pc + 8, code.data());
    assert(first.RegionContext() && first.RegionContext() == second.RegionContext());

    AArch64_RegWrite(jit.cpu, 0, 3);
    AArch64_RegWrite(jit.cpu, 1, 0);
    jit.Run(Pc, 5);
    assert(AArch64_RegRead(jit.cpu, 0) == 2 && AArch64_RegRead(jit.cpu, 1) == 2 &&
           AArch64_RegRead(jit.cpu, 32) == Pc + 4);
    jit.Run(Pc + 4, 12);
    assert(AArch64_RegRead(jit.cpu, 0) == 0 && AArch64_RegRead(jit.cpu, 1) == 3);
    assert(X86_GetFaultVector(jit.cpu) == 3);

    AArch64_ResetCodeCacheByRange(jit.cpu, Pc, PageBytes);
    assert(!first.IsValid() && !second.IsValid() && !first.RegionContext() && !second.RegionContext());
}

void CheckMemory() {
    using namespace std::string_view_literals;
    Machine jit{"JitMode=exact\0JitHotThreshold=1\0JitWorkers=0\0"sv};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0xf9400044, // LDR X4, [X2]
        0x91000484, // ADD X4, X4, #1
        0xf9000044, // STR X4, [X2]
        0xd4200000, // BRK
    };
    alignas(PageBytes) std::array<uint64_t, PageBytes / 8> data{10}, next{};
    assert(AArch64_MemMapHostPage(jit.cpu, Pc, reinterpret_cast<uint8_t*>(code.data()), 5));
    assert(AArch64_MemMapHostPage(jit.cpu, Data, reinterpret_cast<uint8_t*>(data.data()), 3));
    assert(AArch64_MemMapHostPage(jit.cpu, Data + PageBytes, reinterpret_cast<uint8_t*>(next.data()), 3));

    AArch64_RegWrite(jit.cpu, 2, Data);
    for (unsigned i = 0; i < 3; ++i)
        jit.Run(Pc, 16);
    Compiled(jit, Pc, code.data());
    assert(data[0] == 13 && AArch64_RegRead(jit.cpu, 4) == 13);

    // Misaligned transfers across a page boundary replay through the original instruction.
    AArch64_RegWrite(jit.cpu, 2, Data + PageBytes - 4);
    jit.Run(Pc, 16);
    assert(AArch64_RegRead(jit.cpu, 4) == 1 && X86_GetFaultVector(jit.cpu) == 3);

    AArch64_MemProtect(jit.cpu, Data, PageBytes, 1);
    AArch64_RegWrite(jit.cpu, 2, Data);
    jit.cpu->arm->nzcv = Negative | Overflow;
    jit.Run(Pc, 16);
    assert(data[0] == 13 && AArch64_RegRead(jit.cpu, 4) == 14);
    assert(X86_GetFaultVector(jit.cpu) == 14 && AArch64_GetFaultAddress(jit.cpu) == Data);
    assert(AArch64_RegRead(jit.cpu, 32) == Pc + 8 && jit.cpu->arm->nzcv == (Negative | Overflow));
}
} // namespace

int main() {
    FkTlbBootstrap();
    CheckConditions();
    CheckShiftedArithmetic();
    CheckAddressAndLink();
    CheckRegion();
    CheckMemory();
}
