#undef NDEBUG
#include "bindings.h"
#include "tlb_bootstrap.h"

#include <array>
#include <cassert>
#include <cstdio>
#include <string>
#include <string_view>

namespace {
using namespace std::string_view_literals;

constexpr auto Exact = "JitMode=exact\0JitHotThreshold=65535\0"sv;
constexpr auto Off = "JitMode=off\0"sv;
constexpr uint64_t Code = 0x12'0040'0000;
constexpr uint64_t Relocated = 0x35'0080'0000;
constexpr uint64_t Literal = 0x123456789abcdef0;

struct alignas(4096) Page {
    std::array<uint32_t, 1024> words{
        0x100001a0, // ADR X0, +52
        0xd0000001, // ADRP X1, +8192
        0x9400000e, // BL to word 16
        0x35000042, // CBNZ W2, +8
        0x91000484, // ADD X4, X4, #1
        0x71000442, // SUBS W2, W2, #1
        0x54ffffa1, // B.NE to word 3
        0xd4200000, // BRK
    };

    Page() {
        words[16] = 0x58000083; // LDR X3, literal at word 20
        words[17] = 0xd65f03c0; // RET
        words[20] = uint32_t(Literal);
        words[21] = uint32_t(Literal >> 32);
    }
};

struct State {
    X86_RunContext* run;
    EmuState* cpu;

    explicit State(std::string_view options) {
        char error[256]{};
        run = X86_CreateRun(options.data(), options.size(), error, sizeof(error));
        if (!run)
            std::fprintf(stderr, "%s\n", error);
        assert(run);
        cpu = X86_CreateForRun(run);
        assert(cpu);
        AArch64_Reset(cpu);
    }
    ~State() {
        X86_Destroy(cpu);
        X86_DestroyRun(run);
    }

    void Map(uint64_t address, Page& page) {
        assert(AArch64_MemMapHostPage(cpu, address, reinterpret_cast<uint8_t*>(page.words.data()), 5));
    }

    void Run(uint64_t address, unsigned budget, unsigned offset = 0) {
        for (const unsigned r : {0u, 1u, 3u, 4u})
            AArch64_RegWrite(cpu, r, 0);
        AArch64_RegWrite(cpu, 2, 4);
        AArch64_RegWrite(cpu, 30, address + 12);
        AArch64_RegWrite(cpu, 32, address + offset);
        AArch64_Run(cpu, 0, budget, 0);
    }
};

void Compare(const State& a, const State& b) {
    for (unsigned r = 0; r <= 32; ++r)
        assert(AArch64_RegRead(a.cpu, r) == AArch64_RegRead(b.cpu, r));
    assert(X86_GetFaultVector(a.cpu) == X86_GetFaultVector(b.cpu));
    assert(AArch64_GetFaultAddress(a.cpu) == AArch64_GetFaultAddress(b.cpu));
}

void VerifyLinkedBlockCache() {
    Page page;
    const auto block_hits = X86_GetLinkedBlockHitCount();
    const auto page_hits = X86_GetLinkedPageRegionHitCount();
    for (const auto address : {Code, Relocated}) {
        State state{Exact}, reference{Off};
        state.Map(address, page);
        reference.Map(address, page);
        // Warm the fixed links, then vary the execution budget around the loop.
        for (const unsigned budget : {64u, 1u, 3u, 6u, 10u, 13u, 64u}) {
            state.Run(address, budget);
            reference.Run(address, budget);
            Compare(state, reference);
        }
        assert(AArch64_RegRead(state.cpu, 0) == address + 52);
        assert(AArch64_RegRead(state.cpu, 1) == address + 8192);
        assert(AArch64_RegRead(state.cpu, 3) == Literal);
        assert(AArch64_RegRead(state.cpu, 30) == address + 12);

        Page replacement;
        replacement.words[0] = 0x10000200; // ADR X0, +64
        AArch64_MemUnmap(state.cpu, address, 4096);
        AArch64_MemUnmap(reference.cpu, address, 4096);
        state.Map(address, replacement);
        reference.Map(address, replacement);
        state.Run(address, 64);
        reference.Run(address, 64);
        Compare(state, reference);
        assert(AArch64_RegRead(state.cpu, 0) == address + 64);
    }
    assert(X86_GetLinkedBlockHitCount() > block_hits);
#if FIBERCPU_AARCH64_HOT_PROFILE
    assert(X86_GetLinkedPageRegionHitCount() > page_hits);
#else
    (void)page_hits;
#endif
}

void WriteBlockCacheProfile(const char* path) {
    std::string options{"JitHotThreshold=1\0WeightedProfileSamePage=on\0WeightedProfilePath="sv};
    options.append(path);
    options.push_back('\0');
    Page page;
    State state{options};
    state.Map(Code, page);
    for (unsigned pass = 0; pass < 8; ++pass)
        for (const unsigned offset : {0u, 12u, 64u})
            state.Run(Code, 64, offset);
    char error[256]{};
    if (!X86_FinishRun(state.run, error, sizeof(error))) {
        std::fprintf(stderr, "%s\n", error);
        assert(false);
    }
}
} // namespace

int main(int argc, char** argv) {
    FkTlbBootstrap();
    if (argc == 3 && argv[1] == "profile"sv)
        WriteBlockCacheProfile(argv[2]);
    else
        VerifyLinkedBlockCache();
}
