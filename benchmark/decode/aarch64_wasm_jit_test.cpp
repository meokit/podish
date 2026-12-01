#undef NDEBUG
#include <array>
#include <cassert>
#include <cstdio>
#include <string_view>

#include "aarch64/block.h"
#include "aarch64/integer.h"
#include "bindings.h"
#include "jit/arm_direct_jit.h"
#include "state.h"

namespace {
using namespace fiberish::aarch64;
using namespace fiberish::aarch64::detail;
using namespace std::string_view_literals;
using ArmBlock = fiberish::aarch64::detail::BasicBlock;

constexpr uint64_t Pc = 0x35'0040'0000;
constexpr uint64_t Data = 0x20000;
constexpr uint64_t HighData = 0x12'0002'0000;
constexpr auto Exact = "JitMode=exact\0JitHotThreshold=1\0"sv;

struct Machine {
    X86_RunContext* run;
    EmuState* cpu;

    explicit Machine(std::string_view options) {
        char error[256]{};
        run = X86_CreateRun(options.data(), options.size(), error, sizeof(error));
        if (!run)
            std::fprintf(stderr, "AArch64 run options: %s\n", error);
        assert(run);
        cpu = X86_CreateForRun(run);
        assert(cpu);
        AArch64_Reset(cpu);
    }
    ~Machine() {
        X86_Destroy(cpu);
        X86_DestroyRun(run);
    }

    void Run(uint64_t pc, uint64_t budget) const {
        AArch64_RegWrite(cpu, 32, pc);
        assert(AArch64_Run(cpu, 0, budget, 0));
    }

    void Map(uint64_t address, void* backing, uint8_t permissions) const {
        assert(AArch64_MemMapHostPage(cpu, address, static_cast<uint8_t*>(backing), permissions));
    }

    const ArmBlock& Compiled(uint64_t pc, const void* backing) const {
        const auto* block = cpu->mmu.lookup_arm_block(pc, static_cast<const uint8_t*>(backing));
        if (!block || block->header.entry == block->FirstOp()->handler)
            std::fprintf(stderr, "No Wasm JIT code installed at guest PC %#llx\n", static_cast<unsigned long long>(pc));
        assert(block && (block->flags & ArmBlock::FastJitFlag));
        assert(block->header.entry != block->FirstOp()->handler);
        return *block;
    }
};

void Compare(const Machine& jit, const Machine& ref) {
    assert(jit.cpu->arm->x == ref.cpu->arm->x);
    assert(jit.cpu->arm->pc == ref.cpu->arm->pc && jit.cpu->arm->nzcv == ref.cpu->arm->nzcv);
    assert(X86_GetFaultVector(jit.cpu) == X86_GetFaultVector(ref.cpu));
    assert(AArch64_GetFaultAddress(jit.cpu) == AArch64_GetFaultAddress(ref.cpu));
}

void CheckConditions() {
    Machine jit{Exact};
    Machine ref{"JitMode=off\0"sv};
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
        m->Map(Pc, code.data(), 5);
    for (unsigned i = 0; i < 64; ++i) {
        const auto address = Pc + i * 32;
        for (const uint64_t input : std::array<uint64_t, 8>{0, 1, INT32_MAX, 0x80000000, UINT32_MAX, INT64_MAX,
                                                            UINT64_C(1) << 63, UINT64_MAX}) {
            for (auto* m : {&ref, &jit}) {
                AArch64_RegWrite(m->cpu, 0, input);
                AArch64_RegWrite(m->cpu, 1, 0);
                m->Run(address, 24);
                assert(X86_GetFaultVector(m->cpu) == 3);
            }
            jit.Compiled(address, code.data());
            Compare(jit, ref);
        }
    }
}

void CheckBudgetAndInvalidation() {
    Machine jit{"JitMode=region\0JitHotThreshold=1\0"sv};
    Machine ref{"JitMode=off\0"sv};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0x91000421, // ADD X1, X1, #1
        0xf1000400, // SUBS X0, X0, #1
        0x54ffffc1, // B.NE -8
        0xd4200000, // BRK
    };
    for (auto* m : {&ref, &jit})
        m->Map(Pc, code.data(), 5);
    for (const auto budget : {96, 39, 5, 2, 1}) {
        for (auto* m : {&ref, &jit}) {
            AArch64_RegWrite(m->cpu, 0, 100);
            AArch64_RegWrite(m->cpu, 1, 0);
            m->Run(Pc, budget);
        }
        jit.Compiled(Pc, code.data());
        Compare(jit, ref);
    }
    const auto& old = jit.Compiled(Pc, code.data());
    const auto slot = old.header.entry;
    AArch64_ResetCodeCacheByRange(jit.cpu, Pc, PageBytes);
    assert(!old.IsValid());
    assert(!(old.flags & ArmBlock::FastJitFlag) && old.header.entry == old.FirstOp()->handler);
    code[0] = 0x91000821; // ADD X1, X1, #2
    AArch64_RegWrite(jit.cpu, 0, 3);
    AArch64_RegWrite(jit.cpu, 1, 0);
    jit.Run(Pc, 24);
    assert(jit.Compiled(Pc, code.data()).header.entry == slot);
    assert(AArch64_RegRead(jit.cpu, 1) == 6 && X86_GetFaultVector(jit.cpu) == 3);
}

void CheckMemory() {
    Machine jit{Exact};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0xf9400044, // LDR X4, [X2]
        0x91000484, // ADD X4, X4, #1
        0xf9000044, // STR X4, [X2]
        0xd4200000, // BRK
    };
    alignas(PageBytes) std::array<uint64_t, PageBytes / 8> low{10}, high{17};
    jit.Map(Pc, code.data(), 5);
    jit.Map(Data, low.data(), 3);
    jit.Map(HighData, high.data(), 3);

    AArch64_RegWrite(jit.cpu, 2, Data);
    for (unsigned i = 0; i < 3; ++i)
        jit.Run(Pc, 16);
    jit.Compiled(Pc, code.data());
    assert(low[0] == 13 && AArch64_RegRead(jit.cpu, 4) == 13);

    AArch64_RegWrite(jit.cpu, 2, HighData);
    jit.Run(Pc, 16);
    assert(high[0] == 18 && AArch64_RegRead(jit.cpu, 4) == 18 && X86_GetFaultVector(jit.cpu) == 3);

    AArch64_MemProtect(jit.cpu, Data, PageBytes, 1);
    AArch64_RegWrite(jit.cpu, 2, Data);
    jit.cpu->arm->nzcv = Negative | Overflow;
    jit.Run(Pc, 16);
    assert(low[0] == 13 && AArch64_RegRead(jit.cpu, 4) == 14);
    assert(X86_GetFaultVector(jit.cpu) == 14 && AArch64_GetFaultAddress(jit.cpu) == Data);
    assert(AArch64_RegRead(jit.cpu, 32) == Pc + 8 && jit.cpu->arm->nzcv == (Negative | Overflow));
}

void CheckSignedLoads() {
    Machine jit{Exact};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0x39c00044, // LDRSB W4, [X2]
        0x39800045, // LDRSB X5, [X2]
        0x79c00046, // LDRSH W6, [X2]
        0x79800047, // LDRSH X7, [X2]
        0xb9800048, // LDRSW X8, [X2]
        0xd4200000, // BRK
    };
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> data{0x80008080};
    jit.Map(Pc, code.data(), 5);
    jit.Map(Data, data.data(), 1);
    AArch64_RegWrite(jit.cpu, 2, Data);
    for (unsigned i = 0; i < 3; ++i)
        jit.Run(Pc, 16);
    jit.Compiled(Pc, code.data());
    assert(AArch64_RegRead(jit.cpu, 4) == 0xffffff80);
    assert(AArch64_RegRead(jit.cpu, 5) == 0xffffffffffffff80);
    assert(AArch64_RegRead(jit.cpu, 6) == 0xffff8080);
    assert(AArch64_RegRead(jit.cpu, 7) == 0xffffffffffff8080);
    assert(AArch64_RegRead(jit.cpu, 8) == 0xffffffff80008080);
}

void CheckEvictionThreshold() {
    constexpr unsigned slots = 1024;
    constexpr unsigned words_per_block = 2;
    constexpr unsigned words_per_page = PageBytes / sizeof(uint32_t);
    constexpr unsigned pages = slots * words_per_block / words_per_page + 1;
    alignas(PageBytes) std::array<std::array<uint32_t, words_per_page>, pages> code{};
    Machine jit{"JitMode=exact\0JitHotThreshold=96\0"sv};
    for (unsigned page = 0; page < pages; ++page) {
        for (unsigned word = 0; word < words_per_page; word += words_per_block) {
            code[page][word] = 0x91000400;     // ADD X0, X0, #1
            code[page][word + 1] = 0xd4200000; // BRK
        }
        jit.Map(Pc + page * PageBytes, code[page].data(), 5);
    }
    for (unsigned i = 0; i <= slots; ++i) {
        const auto offset = i * words_per_block * sizeof(uint32_t);
        const auto pc = Pc + offset;
        const auto* backing = code[offset / PageBytes].data();
        jit.Run(pc, 16);
        auto* block = jit.cpu->mmu.lookup_arm_block(pc, reinterpret_cast<const uint8_t*>(backing));
        assert(block && block->header.chain.jit_hot_count == 95);
        fiberish::ObserveArmDirectHotBlock(*jit.cpu, *block);
        jit.Compiled(pc, backing);
    }
    const auto* evicted = jit.cpu->mmu.lookup_arm_block(Pc, reinterpret_cast<const uint8_t*>(code[0].data()));
    assert(evicted && !(evicted->flags & ArmBlock::FastJitFlag));
    assert(evicted->header.entry == evicted->FirstOp()->handler);
    assert(evicted->header.chain.jit_hot_count == 96);
}
} // namespace

int main() {
    CheckConditions();
    CheckBudgetAndInvalidation();
    CheckMemory();
    CheckSignedLoads();
    CheckEvictionThreshold();
}
