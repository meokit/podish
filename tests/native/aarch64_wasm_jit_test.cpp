#undef NDEBUG
#include <algorithm>
#include <array>
#include <bit>
#include <cassert>
#include <cstdio>
#include <emscripten.h>
#include <emscripten/em_js.h>
#include <initializer_list>
#include <memory>
#include <span>
#include <string_view>
#include <vector>

#include "aarch64/block.h"
#include "aarch64/integer.h"
#include "aarch64_engine.h"
#include "bindings.h"
#include "jit/arm_direct_jit.h"
#include "jit/arm_wasm_builder.h"
#include "state.h"
#include "tlb_bootstrap.h"

namespace {
using namespace fiberish::aarch64;
using namespace fiberish::aarch64::detail;
using namespace std::string_view_literals;
using ArmBlock = fiberish::aarch64::detail::BasicBlock;

constexpr uint64_t Pc = 0x35'0040'0000;
constexpr uint64_t Data = 0x20000;
constexpr uint64_t HighData = 0x12'0002'0000;
constexpr auto Exact = "JitMode=exact\0JitHotThreshold=1\0"sv;
constexpr auto Off = "JitMode=off\0"sv;
constexpr uint32_t Brk = 0xd4200000;

EM_JS(int, TestTableEntryIsNull, (uint32_t slot), { return Object.is(wasmTable.get(slot), null); });
EM_JS(int, TestTableLength, (), { return wasmTable.length; });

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
#if FIBERCPU_BROWSER_SMP
        // This suite checks exact budgets and the owner-only batch table.
        // AArch64_Run defaults to shared mode, reserved for the pool JIT.
        cpu->mmu.select_arm_code_cache(false);
        cpu->mmu.flush_pending_code_cache_before_run();
        assert(fiberish::RunArmEngine(*cpu, 0, budget, false, false, false));
#else
        assert(AArch64_Run(cpu, 0, budget, 0));
#endif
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
    assert(jit.cpu->arm->sp == ref.cpu->arm->sp);
    assert(jit.cpu->arm->pc == ref.cpu->arm->pc && jit.cpu->arm->nzcv == ref.cpu->arm->nzcv);
    for (unsigned r = 0; r < jit.cpu->arm->v.size(); ++r) {
        assert(jit.cpu->arm->v[r].lo == ref.cpu->arm->v[r].lo);
        assert(jit.cpu->arm->v[r].hi == ref.cpu->arm->v[r].hi);
    }
    assert(jit.cpu->arm->fpsr == ref.cpu->arm->fpsr);
    assert(jit.cpu->arm->exclusive_size == ref.cpu->arm->exclusive_size);
    assert(X86_GetFaultVector(jit.cpu) == X86_GetFaultVector(ref.cpu));
    assert(AArch64_GetFaultAddress(jit.cpu) == AArch64_GetFaultAddress(ref.cpu));
}

void CheckEmitted(const ArmBlock& block, unsigned instructions, uint32_t dead = 0, bool loop = false) {
    fiberish::arm_jit::ArmWasmCompileStats stats;
    const auto bytes = fiberish::arm_jit::CompileArmWasmBlock(block, nullptr, {}, loop, &stats);
    assert(!bytes.empty());
    assert(stats.emitted_mask == (uint64_t{1} << instructions) - 1);
#if !defined(FIBERCPU_AARCH64_DFE) || FIBERCPU_AARCH64_DFE
    assert(stats.dead_nzcv_mask == dead);
#else
    assert(stats.dead_nzcv_mask == 0);
#endif
}

void CheckBarrierCodegen() {
    Machine jit{Exact};
    // LDR X0,[X1]; STR X0,[X1]; DMB ISH; DSB SY; ADD X0,X0,#1; BRK
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{0xf9400020, 0xf9000020, 0xd5033bbf,
                                                                0xd5033f9f, 0x91000400, Brk};
    alignas(PageBytes) std::array<uint64_t, PageBytes / 8> data{41};
    jit.Map(Pc, code.data(), 5);
    jit.Map(Data, data.data(), 3);
    AArch64_RegWrite(jit.cpu, 1, Data);
    for (int pass = 0; pass < 3; ++pass) {
        jit.Run(Pc, 48);
        assert(jit.cpu->arm->x[0] == 42 && X86_GetFaultVector(jit.cpu) == 3);
    }
    const auto& block = jit.Compiled(Pc, code.data());
    CheckEmitted(block, 5);
    // Shared code must replay the first barrier through the interpreter.
    fiberish::arm_jit::ArmWasmCompileStats stats;
    const auto bytes = fiberish::arm_jit::CompileArmWasmBlock(block, nullptr, {}, false, &stats, true);
    assert(!bytes.empty() && stats.emitted_mask == 3);
}

void CheckIntegerSequence(std::span<const uint32_t> words, uint32_t dead) {
    Machine jit{Exact};
    Machine ref{Off};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{};
    std::copy(words.begin(), words.end(), code.begin());
    code[words.size()] = Brk;
    for (auto* m : {&ref, &jit})
        m->Map(Pc, code.data(), 5);

    constexpr uint64_t min64 = uint64_t{1} << 63;
    constexpr std::array<uint64_t, 4> inputs[] = {
        {min64, UINT64_MAX, 0x1234567887654321, 0x75974},
        {min64, 0, 64, 0xa5a5a5a5},
        {0x80000000, UINT32_MAX, 329, 0x9654f3a5},
        {UINT64_MAX, 13, 31, 0xbef},
        {0x7fffffffffffffff, 0x80000001, 63, UINT64_MAX},
        {0xfedcba9876543210, 0xfedcba9876543211, UINT32_MAX, 0xdeadcafe},
        {0x141, 0x80, 0xff, 0xcafef00d},
    };
    // The first run installs the handler. Repeat all inputs through the JIT.
    for (unsigned pass = 0; pass < 2; ++pass) {
        for (const auto& input : inputs) {
            for (auto* m : {&ref, &jit}) {
                for (unsigned r = 0; r < 31; ++r)
                    AArch64_RegWrite(m->cpu, r, r < input.size() ? input[r] : (UINT64_MAX - r * 257));
                AArch64_RegWrite(m->cpu, 31, Data);
                m->cpu->arm->nzcv = Negative | (pass == 0 ? Carry : 0);
                m->Run(Pc, 48);
                assert(X86_GetFaultVector(m->cpu) == 3);
            }
            Compare(jit, ref);
        }
    }
    CheckEmitted(jit.Compiled(Pc, code.data()), words.size(), dead);
}

void CheckIntegerSequence(std::initializer_list<uint32_t> words, uint32_t dead = 0) {
    CheckIntegerSequence(std::span{words.begin(), words.size()}, dead);
}

void CheckIntegerInstructions() {
    CheckIntegerSequence({
        0x3a010000, // ADCS W0, W0, W1
        0x9a020022, // ADC X2, X1, X2
        0xfa010063, // SBCS X3, X3, X1
        0x5a0003e4, // SBC W4, WZR, W0
        0xda070007, // SBC X7, X0, X7
        0xba080028, // ADCS X8, X1, X8
        0x3a1f007f, // ADCS WZR, W3, WZR
        0xfa0303ff, // SBCS XZR, XZR, X3
    });
    CheckIntegerSequence({
        0x9100801f, // ADD SP, X0, #32
        0x927c1c3f, // AND SP, X1, #0xff0
        0x92401c04, // AND X4, X0, #0xff
        0xaa020c85, // ORR X5, X4, X2, LSL #3
        0x4ac314a6, // EOR W6, W5, W3, ROR #5
        0x8aa208a7, // BIC X7, X5, X2, ASR #2
        0xf27900e8, // ANDS X8, X7, #0x80
        0x9a871109, // CSEL X9, X8, X7, NE
        0x6a631cca, // BICS W10, W6, W3, LSR #7
        0xb2781feb, // ORR X11, XZR, #0xff00
    });
    CheckIntegerSequence({
        0xd37c3c04, // UBFM X4, X0, #60, #15
        0x13073c25, // SBFM W5, W1, #7, #15
        0xb3796486, // BFM X6, X4, #57, #25
        0x93c15c07, // EXTR X7, X0, X1, #23
        0x13810008, // EXTR W8, W0, W1, #0
        0xdac000e9, // RBIT X9, X7
        0x5ac004aa, // REV16 W10, W5
        0xdac008eb, // REV32 X11, X7
        0xdac00cec, // REV X12, X7
        0x5ac0102d, // CLZ W13, W1
        0xdac0142e, // CLS X14, X1
        0x1ac220af, // LSLV W15, W5, W2
        0x9ac224f0, // LSRV X16, X7, X2
        0x9ac22831, // ASRV X17, X1, X2
        0x1ac22cd2, // RORV W18, W6, W2
    });
    CheckIntegerSequence({
        0x9ac10804, // UDIV X4, X0, X1
        0x9ac10c05, // SDIV X5, X0, X1
        0x1ac10806, // UDIV W6, W0, W1
        0x1ac10c07, // SDIV W7, W0, W1
        0x91001408, // ADD X8, X0, #5
        0x9b027ca9, // MUL X9, X5, X2
        0x1b020c0a, // MADD W10, W0, W2, W3
        0x9b028c0b, // MSUB X11, X0, X2, X3
        0x9b220c0c, // SMADDL X12, W0, W2, X3
        0x9ba20c0d, // UMADDL X13, W0, W2, X3
        0x9b427c0e, // SMULH X14, X0, X2
        0x9bc27c0f, // UMULH X15, X0, X2
    });
}

void CheckVectorSequence(std::initializer_list<uint32_t> words, unsigned emitted) {
    Machine jit{Exact};
    Machine ref{Off};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{};
    std::copy(words.begin(), words.end(), code.begin());
    code[words.size()] = Brk;
    for (auto* m : {&ref, &jit})
        m->Map(Pc, code.data(), 5);
    for (const uint64_t seed : {0, 1, 2, 31, 89, 123}) {
        for (auto* m : {&ref, &jit}) {
            m->cpu->arm->fpsr = 1u << 27;
            for (unsigned r = 0; r < 32; ++r) {
                const auto p = UINT64_C(0xa7826bd1f1209713) * (r + seed + 1);
                m->cpu->arm->v[r] = {p, std::rotl(~p, int(r + seed) % 64)};
                if (r < 31)
                    m->cpu->arm->x[r] = ~p;
            }
            // Hit the boundaries of each 16-byte table and the TBX fallback.
            m->cpu->arm->v[12] = {0x2f201f100f080100, 0x807f403f3e301100};
            m->Run(Pc, 48);
            assert(X86_GetFaultVector(m->cpu) == 3);
        }
        Compare(jit, ref);
    }
    CheckEmitted(jit.Compiled(Pc, code.data()), emitted);
}

void CheckVectorInstructions() {
    CheckVectorSequence(
        {
            0x4e218400, // ADD V0.16B, V0.16B, V1.16B
            0x2e618401, // SUB V1.4H, V0.4H, V1.4H
            0x4ea38442, // ADD V2.4S, V2.4S, V3.4S
            0x4ee08463, // ADD V3.2D, V3.2D, V0.2D
            0x0e229c84, // MUL V4.8B, V4.8B, V2.8B
            0x4e229c85, // MUL V5.16B, V4.16B, V2.16B
            0x4e659cc6, // MUL V6.8H, V6.8H, V5.8H
            0x4ea194e7, // MLA V7.4S, V7.4S, V1.4S
            0x6e289408, // MLS V8.16B, V0.16B, V8.16B
            0x4e6864e9, // SMAX V9.8H, V7.8H, V8.8H
            0x2eaa6d2a, // UMIN V10.2S, V9.2S, V10.2S
            0x6eab8d4b, // CMEQ V11.4S, V10.4S, V11.4S
            0x4eea8d6c, // CMTST V12.2D, V11.2D, V10.2D
            0x4eea358d, // CMGT V13.2D, V12.2D, V10.2D
            0x6e2a356e, // CMHI V14.16B, V11.16B, V10.16B
            0x6e6b3d8f, // CMHS V15.8H, V12.8H, V11.8H
            0x0eaa3d70, // CMGE V16.2S, V11.2S, V10.2S
            0x0e2a1e11, // AND V17.8B, V16.8B, V10.8B
            0x4e6c1e32, // BIC V18.16B, V17.16B, V12.16B
            0x4eb21e53, // ORR V19.16B, V18.16B, V18.16B
            0x0eec1e54, // ORN V20.8B, V18.8B, V12.8B
            0x6e301e95, // EOR V21.16B, V20.16B, V16.16B
            0x6e601c36, // BSL V22.16B, V1.16B, V0.16B
            0x6eb61ef7, // BIT V23.16B, V23.16B, V22.16B
            0x2ef61eb8, // BIF V24.8B, V21.8B, V22.8B
        },
        25);
    CheckVectorSequence(
        {
            0x2e013800, // EXT V0.8B, V0.8B, V1.8B, #7
            0x6e026823, // EXT V3.16B, V1.16B, V2.16B, #13
            0x4e433884, // ZIP1 V4.8H, V4.8H, V3.8H
            0x4ec478a5, // ZIP2 V5.2D, V5.2D, V4.2D
            0x0e4318a6, // UZP1 V6.4H, V5.4H, V3.4H
            0x4e8358a7, // UZP2 V7.4S, V5.4S, V3.4S
            0x0e8628e8, // TRN1 V8.2S, V7.2S, V6.2S
            0x4e076909, // TRN2 V9.16B, V8.16B, V7.16B
            0x0e0c016a, // TBL V10.8B, {V11.16B}, V12.8B
            0x4e0a43ea, // TBL V10.16B, {V31.16B, V0.16B, V1.16B}, V10.16B
            0x4e0c73ff, // TBX V31.16B, {V31.16B, V0.16B, V1.16B, V2.16B}, V12.16B
            0x0e0d314d, // TBX V13.8B, {V10.16B, V11.16B}, V13.8B
        },
        12);
    CheckVectorSequence(
        {
            0x4ea28484, // ADD V4.4S, V4.4S, V2.4S
            0x4e23cc44, // FMLA V4.4S, V2.4S, V3.4S (interpreter observes the cached destination)
        },
        1);
}

void CheckScalarFloatBits() {
    CheckVectorSequence(
        {
            0x1e260141, // FMOV W1, S10
            0x9e660163, // FMOV X3, D11
            0x1e270020, // FMOV S0, W1
            0x9e670062, // FMOV D2, X3
            0x1e204000, // FMOV S0, S0
            0x1e604042, // FMOV D2, D2
            0x1e20c046, // FABS S6, S2
            0x1e614047, // FNEG D7, D2
            0x1e3d1008, // FMOV S8, #-0.75
            0x1e6e1009, // FMOV D9, #1.0
            0x9e66013f, // FMOV XZR, D9
        },
        11);
}

void CheckVectorMoves() {
    CheckVectorSequence(
        {
            0x4f07e7f5, // MOVI V21.16B, #255
            0x0f04a416, // MOVI V22.4H, #128, LSL #8
            0x4f016697, // MOVI V23.4S, #52, LSL #24
            0x4f00d658, // MOVI V24.4S, #18, MSL #16
            0x6f05e559, // MOVI V25.2D, #0xff00ff00ff00ff00
            0x2f05e4da, // MOVI D26, #0xff00ff0000ffff00
            0x2f03453b, // MVNI V27.2S, #105, LSL #16
            0x0f02b41c, // ORR V28.4H, #64, LSL #8
            0x6f04341d, // BIC V29.4S, #128, LSL #8
            0x4f07f61e, // FMOV V30.4S, #-1.0
            0x6f03f41f, // FMOV V31.2D, #0.5
        },
        11);
    CheckVectorSequence(
        {
            0x0e1f0420, // DUP V0.8B, V1.B[15]
            0x4e1e0441, // DUP V1.8H, V2.H[7]
            0x0e0c0462, // DUP V2.2S, V3.S[1]
            0x4e180483, // DUP V3.2D, V4.D[1]
            0x5e1c04a4, // DUP S4, V5.S[3]
            0x4e010cc5, // DUP V5.16B, W6
            0x4e020ce6, // DUP V6.8H, W7
            0x0e040d07, // DUP V7.2S, W8
            0x4e080d28, // DUP V8.2D, X9
            0x4e1f1d49, // INS V9.B[15], W10
            0x6e1e054a, // INS V10.H[7], V10.H[0]
            0x6e0c458b, // INS V11.S[1], V12.S[2]
            0x4e181d6c, // INS V12.D[1], X11
            0x0e1f3d2d, // UMOV W13, V9.B[15]
            0x4e183d6e, // UMOV X14, V11.D[1]
            0x0e1e2d4f, // SMOV W15, V10.H[7]
            0x4e142d70, // SMOV X16, V11.S[2]
            0x4e1f2d31, // SMOV X17, V9.B[15]
            0x0e1f3d3f, // UMOV WZR, V9.B[15]
            0x4e080fed, // DUP V13.2D, XZR
        },
        20);
}

void CheckVectorSelfLoop() {
    Machine jit{"JitMode=region\0JitHotThreshold=1\0"sv};
    Machine ref{Off};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0x4ea28484, // ADD V4.4S, V4.4S, V2.4S
        0xf1000400, // SUBS X0, X0, #1
        0x54ffffc1, // B.NE -8
        Brk,
    };
    for (auto* m : {&ref, &jit})
        m->Map(Pc, code.data(), 5);
    for (const unsigned budget : {96, 39, 5, 2, 1}) {
        for (auto* m : {&ref, &jit}) {
            AArch64_RegWrite(m->cpu, 0, 100);
            m->cpu->arm->v[4] = {UINT32_MAX, UINT64_MAX};
            m->cpu->arm->v[2] = {0x100000011, 0x300000005};
            m->Run(Pc, budget);
        }
        Compare(jit, ref);
    }
    CheckEmitted(jit.Compiled(Pc, code.data()), 3, 0, true);
}

void CheckFlagLiveness() {
    CheckIntegerSequence(
        {
            0xb1000404, // ADDS X4, X0, #1 (flags overwritten)
            0x6a020025, // ANDS W5, W1, W2 (read by CCMP)
            0xfa410006, // CCMP X0, X1, #6, EQ
            0x9a852086, // CSEL X6, X4, X5, CS
            0x3a41b848, // CCMN W2, #1, #8, LT
            0x1a8344c7, // CSINC W7, W6, W3, MI
            0x9a8760c8, // CSEL X8, X6, X7, VS
            0x6a631cca, // BICS W10, W6, W3, LSR #7 (flags overwritten)
            0xfa41e006, // CCMP X0, X1, #6, AL (flags overwritten)
            0xb1000400, // ADDS X0, X0, #1 (live on exit)
        },
        (1u << 0) | (1u << 7) | (1u << 8));

    // The last flag write survives a full decoded block and its sentinel.
    std::array<uint32_t, fiberish::BlockMax> full_block;
    full_block.fill(0x91000484);     // ADD X4, X4, #1
    full_block.front() = 0xb1000404; // ADDS X4, X0, #1
    full_block.back() = 0xb1000400;  // ADDS X0, X0, #1
    CheckIntegerSequence(full_block, 1);
}

void CheckCompactSlots() {
    // The first wide slot puts its 64-bit target at byte 12. Updating
    // either 32-bit link must not overwrite the target or next handler.
    alignas(16) std::byte storage[4 * sizeof(DecodedOp)];
    const auto payload = DecodedOp::Pack(0x1'12345678, 31, HasDataSlot | HasBranchLink, 32, 17);
    const auto* op = new (storage) DecodedOpWithDataSlot{{.payload = payload}, Pc, BlockLink(&ArmBlock::Invalid)};
    auto* exit = new (storage + 2 * sizeof(DecodedOp)) DecodedOp{};
    auto* guard = new (storage + 3 * sizeof(DecodedOp)) DecodedOp{.payload = ~uint64_t{0}};
    ArmBlock target{};
    op->secondary = BlockLink(&target);
    exit->FallthroughLink() = BlockLink(&ArmBlock::Invalid);
    assert(op->head.NextOp() == exit && exit->NextOp<false>() == guard);
    assert(op->head.GuestIndex() == 31 && op->head.Span() == 32 && op->head.BranchSuffix() == 17);
    assert(op->head.payload == payload && op->primary == Pc);
    assert(LoadBlockLink(op->secondary) == &target && LoadBlockLink(exit->FallthroughLink()) == &ArmBlock::Invalid);
    assert(guard->payload == ~uint64_t{0});
}

void CheckIndirectBranches() {
    Machine jit{Exact};
    Machine ref{Off};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{};
    code[0] = 0xb1000421; // ADDS X1, X1, #1
    code[1] = 0x6e221c20; // EOR V0.16B, V1.16B, V2.16B
    code[2] = 0xd63f03c0; // BLR X30
    code[3] = 0x91000884; // ADD X4, X4, #2
    code[4] = Brk;
    code[16] = 0x91000484; // ADD X4, X4, #1
    code[17] = 0xd65f03c0; // RET
    code[32] = 0x91001084; // ADD X4, X4, #4
    code[33] = 0xd61f02e0; // BR X23
    for (auto* m : {&ref, &jit})
        m->Map(Pc, code.data(), 5);

    for (const auto word : {16u, 32u, 16u, 32u}) {
        for (auto* m : {&ref, &jit}) {
            AArch64_RegWrite(m->cpu, 1, UINT64_MAX);
            AArch64_RegWrite(m->cpu, 4, 0);
            AArch64_RegWrite(m->cpu, 23, Pc + 12);
            AArch64_RegWrite(m->cpu, 30, Pc + 4 * word);
            m->cpu->arm->v[0] = {};
            m->cpu->arm->v[1] = {15, 10};
            m->cpu->arm->v[2] = {3, 4};
            m->Run(Pc, 32);
            assert(X86_GetFaultVector(m->cpu) == 3);
        }
        Compare(jit, ref);
        assert(AArch64_RegRead(jit.cpu, 4) == (word == 16 ? 3 : 6));
        assert(AArch64_RegRead(jit.cpu, 30) == Pc + 12);
        assert(jit.cpu->arm->v[0].lo == 12 && jit.cpu->arm->v[0].hi == 14);
        CheckEmitted(jit.Compiled(Pc + 4 * word, code.data()), 2);
    }
    CheckEmitted(jit.Compiled(Pc, code.data()), 3);

    for (const auto invalid : {Pc + PageBytes, Pc + 65}) {
        for (auto* m : {&ref, &jit}) {
            AArch64_RegWrite(m->cpu, 1, 0);
            AArch64_RegWrite(m->cpu, 30, invalid);
            m->Run(Pc, 32);
            assert(X86_GetFaultVector(m->cpu) != 3);
            assert(AArch64_RegRead(m->cpu, 30) == Pc + 12);
        }
        Compare(jit, ref);
    }

    for (const auto budget : {1, 2, 3, 4, 5}) {
        for (auto* m : {&ref, &jit}) {
            AArch64_RegWrite(m->cpu, 1, UINT64_MAX);
            AArch64_RegWrite(m->cpu, 4, 0);
            AArch64_RegWrite(m->cpu, 30, Pc + 64);
            m->Run(Pc, budget);
        }
        Compare(jit, ref);
    }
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

void CheckLoopFallthroughAndReplay() {
    Machine jit{"JitMode=region\0JitHotThreshold=1\0"sv};
    Machine ref{Off};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0xf9400064, // LDR X4, [X3]
        0x8b040021, // ADD X1, X1, X4
        0x91002063, // ADD X3, X3, #8
        0xf1000400, // SUBS X0, X0, #1
        0x54ffff81, // B.NE -16
        0x91002c25, // ADD X5, X1, #11
        Brk,
    };
    alignas(PageBytes) std::array<uint64_t, PageBytes / 8> data{};
    data[0] = data[data.size() - 2] = 13;
    data[1] = data.back() = 17;
    for (auto* m : {&ref, &jit}) {
        m->Map(Pc, code.data(), 5);
        m->Map(HighData, data.data(), 1);
    }
    auto run = [&](unsigned count, uint64_t start, unsigned budget) {
        for (auto* m : {&ref, &jit}) {
            AArch64_RegWrite(m->cpu, 0, count);
            AArch64_RegWrite(m->cpu, 1, 1);
            AArch64_RegWrite(m->cpu, 3, start);
            AArch64_RegWrite(m->cpu, 5, 0);
            m->Run(Pc, budget);
        }
        Compare(jit, ref);
    };
    run(8, HighData, 64);
    jit.Compiled(Pc, code.data());
    for (unsigned i = 1; i <= 30; ++i)
        run(4, HighData, i);
    run(1, HighData, 64);
    assert(AArch64_RegRead(jit.cpu, 5) == 25);
    run(2, HighData, 64);
    assert(AArch64_RegRead(jit.cpu, 5) == 42);
    // Fault at the first instruction after two backedges. The previous
    // iteration's live NZCV, data and address must reach the interpreter.
    run(3, HighData + PageBytes - 16, 64);
    assert(X86_GetFaultVector(jit.cpu) == 14 && AArch64_GetFaultAddress(jit.cpu) == HighData + PageBytes);
    assert(AArch64_RegRead(jit.cpu, 1) == 31 && AArch64_RegRead(jit.cpu, 32) == Pc);
}

void CheckCachedSelfLoop() {
    Machine jit{"JitMode=region\0JitHotThreshold=1\0"sv};
    Machine ref{Off};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0xb40000a0, // CBZ X0, +20
        0x8b060021, // ADD X1, X1, X6
        0x910043ff, // ADD SP, SP, #16
        0xf1000400, // SUBS X0, X0, #1
        0x17fffffc, // B -16
        0x910003e7, // MOV X7, SP
        Brk,
    };
    for (auto* m : {&ref, &jit})
        m->Map(Pc, code.data(), 5);
    for (const auto count : {3, 0, 1, 9}) {
        for (auto* m : {&ref, &jit}) {
            AArch64_RegWrite(m->cpu, 0, count);
            AArch64_RegWrite(m->cpu, 1, 200);
            AArch64_RegWrite(m->cpu, 6, 9);
            AArch64_RegWrite(m->cpu, 31, Data);
            m->cpu->arm->nzcv = Negative;
            m->Run(Pc, 64);
        }
        Compare(jit, ref);
        assert(AArch64_RegRead(jit.cpu, 1) == unsigned(200 + count * 9));
        assert(AArch64_RegRead(jit.cpu, 7) == Data + count * 16);
    }
    CheckEmitted(jit.Compiled(Pc, code.data()), 5, 0, true);
}

void CheckBtiPrefix() {
    for (const auto bti : {0xd503241fu, 0xd503245fu, 0xd503249fu, 0xd50324dfu}) {
        Machine jit{Exact};
        Machine ref{Off};
        alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
            bti,        // BTI, BTI c, BTI j or BTI jc
            0xb0000010, // ADRP X16, next page
            0x39400210, // LDRB W16, [X16]
            0x34000070, // CBZ W16, +12
            0xd53b4205, // MRS X5, NZCV (interpreter)
            0x910004c6, // ADD X6, X6, #1
            Brk,
        };
        alignas(PageBytes) std::array<uint8_t, PageBytes> data{};
        for (auto* m : {&ref, &jit}) {
            m->Map(Pc, code.data(), 5);
            m->Map(Pc + PageBytes, data.data(), 1);
        }
        for (const uint8_t value : {1, 0, 1}) {
            data[0] = value;
            for (auto* m : {&ref, &jit}) {
                m->cpu->arm->nzcv = Negative;
                AArch64_RegWrite(m->cpu, 6, 0);
                m->Run(Pc, 16);
                assert(AArch64_RegRead(m->cpu, 6) == value);
            }
            Compare(jit, ref);
        }
        CheckEmitted(jit.Compiled(Pc, code.data()), 4);
    }
}

void CheckThreadPointer() {
    Machine jit{Exact};
    Machine ref{Off};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0xd53bd045, // MRS X5, TPIDR_EL0
        0xd53bd05f, // MRS XZR, TPIDR_EL0
        0x910004a6, // ADD X6, X5, #1
        Brk,
    };
    for (auto* m : {&ref, &jit})
        m->Map(Pc, code.data(), 5);
    for (const uint64_t tls : {0ULL, 0xabcdef0012345678ULL, 0xffffffffffffffffULL}) {
        for (auto* m : {&ref, &jit}) {
            m->cpu->arm->tpidr_el0 = tls;
            m->cpu->arm->sp = Data;
            m->Run(Pc, 16);
            assert(AArch64_RegRead(m->cpu, 6) == tls + 1 && m->cpu->arm->sp == Data);
        }
        Compare(jit, ref);
    }
    CheckEmitted(jit.Compiled(Pc, code.data()), 3);
}

void CheckUnsupportedReplay() {
    Machine jit{Exact};
    Machine ref{Off};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0xb1000421, // ADDS X1, X1, #1
        0xd53b4205, // MRS X5, NZCV (interpreter)
        0xf1000400, // SUBS X0, X0, #1
        0x910004c6, // ADD X6, X6, #1
        Brk,
    };
    for (auto* m : {&ref, &jit})
        m->Map(Pc, code.data(), 5);
    for (const auto input : {UINT64_MAX, uint64_t{5}, UINT64_MAX}) {
        for (auto* m : {&ref, &jit}) {
            AArch64_RegWrite(m->cpu, 1, input);
            m->cpu->arm->nzcv = Negative;
            m->Run(Pc, 16);
            assert(AArch64_RegRead(m->cpu, 5) == (input == UINT64_MAX ? Carry | Zero : 0));
        }
        Compare(jit, ref);
    }
    CheckEmitted(jit.Compiled(Pc, code.data()), 1);
}

void CheckMemoryReplay() {
    Machine jit{Exact};
    Machine ref{Off};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0xb1000421, // ADDS X1, X1, #1
        0x9100005f, // MOV SP, X2
        0x91000484, // ADD X4, X4, #1
        0xf863d844, // LDR X4, [X2, W3, SXTW #3]
        0x9a844025, // CSEL X5, X1, X4, MI
        0xf1000400, // SUBS X0, X0, #1
        Brk,
    };
    alignas(PageBytes) std::array<uint64_t, PageBytes / 8> jit_data{73}, ref_data = jit_data;
    const auto run = [](const Machine& m) {
        AArch64_RegWrite(m.cpu, 0, 5);
        AArch64_RegWrite(m.cpu, 1, UINT64_MAX);
        AArch64_RegWrite(m.cpu, 2, Data + 8);
        AArch64_RegWrite(m.cpu, 3, UINT32_MAX);
        AArch64_RegWrite(m.cpu, 4, 99);
        AArch64_RegWrite(m.cpu, 5, 99);
        m.cpu->arm->nzcv = Negative;
        m.Run(Pc, 16);
    };
    jit.Map(Data, jit_data.data(), 3);
    ref.Map(Data, ref_data.data(), 3);
    for (auto* m : {&ref, &jit})
        m->Map(Pc, code.data(), 5);
    for (unsigned warm = 0; warm < 2; ++warm) {
        run(ref);
        run(jit);
        Compare(jit, ref);
        assert(jit.cpu->arm->x[4] == 73 && jit.cpu->arm->x[5] == 73);
    }
    CheckEmitted(jit.Compiled(Pc, code.data()), 6);

    for (const auto* m : {&ref, &jit}) {
        AArch64_MemUnmap(m->cpu, Data, PageBytes);
        run(*m);
        assert(X86_GetFaultVector(m->cpu) == 14 && AArch64_GetFaultAddress(m->cpu) == Data);
        assert(m->cpu->arm->pc == Pc + 12 && m->cpu->arm->nzcv == (Carry | Zero));
        assert(m->cpu->arm->x[1] == 0 && m->cpu->arm->x[4] == 100 && m->cpu->arm->x[5] == 99);
        assert(m->cpu->arm->sp == Data + 8);
    }
    Compare(jit, ref);

    struct FaultPage {
        void* backing;
        unsigned calls = 0;
    } jit_page{jit_data.data()}, ref_page{ref_data.data()};
    const auto resolve = +[](EmuState* cpu, uint64_t address, int, void* opaque) -> int {
        auto& page = *static_cast<FaultPage*>(opaque);
        ++page.calls;
        assert(address == Data && cpu->arm->pc == Pc + 12);
        assert(cpu->arm->x[1] == 0 && cpu->arm->x[4] == 100 && cpu->arm->sp == Data + 8);
        assert(cpu->arm->nzcv == (Carry | Zero));
        cpu->arm->x[1] = 41;
        cpu->arm->nzcv = Carry | Negative;
        return AArch64_MemMapHostPage(cpu, Data, page.backing, 3);
    };
    AArch64_SetExtendedFaultCallback(jit.cpu, resolve, &jit_page);
    AArch64_SetExtendedFaultCallback(ref.cpu, resolve, &ref_page);
    run(ref);
    run(jit);
    Compare(jit, ref);
    assert(jit_page.calls == 1 && ref_page.calls == 1);
    assert(jit.cpu->arm->x[4] == 73 && jit.cpu->arm->x[5] == 41);
    assert(X86_GetFaultVector(jit.cpu) == 3);
}

void CheckIndexedAndPairMemory() {
    Machine jit{Exact};
    Machine ref{Off};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0xb1000421, // ADDS X1, X1, #1
        0xf8237841, // STR X1, [X2, X3, LSL #3]
        0xf8635846, // LDR X6, [X2, W3, UXTW #3]
        0xb8a3f847, // LDRSW X7, [X2, X3, SXTX #2]
        0x387f6848, // LDRB W8, [X2, XZR]
        0xa9011844, // STP X4, X6, [X2, #16]
        0xa9412849, // LDP X9, X10, [X2, #16]
        0x697f304b, // LDPSW X11, X12, [X2, #-8]
        Brk,
    };
    alignas(PageBytes) std::array<uint64_t, PageBytes / 8> jit_data{}, ref_data{};
    jit.Map(Data, jit_data.data(), 3);
    ref.Map(Data, ref_data.data(), 3);
    for (auto* m : {&ref, &jit})
        m->Map(Pc, code.data(), 5);
    for (const auto exclusive : {false, false, true}) {
        jit_data[0] = ref_data[0] = 0x80000000ffff8000;
        jit_data[1] = ref_data[1] = 0x81000000000000a5;
        for (auto* m : {&ref, &jit}) {
            AArch64_RegWrite(m->cpu, 1, 49);
            AArch64_RegWrite(m->cpu, 2, Data + 8);
            AArch64_RegWrite(m->cpu, 3, 1);
            AArch64_RegWrite(m->cpu, 4, UINT64_MAX);
            m->cpu->arm->exclusive_address = Data + 16;
            m->cpu->arm->exclusive_size = exclusive ? 8 : 0;
            m->Run(Pc, 24);
        }
        Compare(jit, ref);
        assert(jit_data == ref_data && jit_data[2] == 50 && jit_data[3] == UINT64_MAX && jit_data[4] == 50);
        assert(jit.cpu->arm->x[8] == 0xa5 && jit.cpu->arm->x[12] == 0xffffffff80000000);
        assert(jit.cpu->arm->exclusive_size == 0 && X86_GetFaultVector(jit.cpu) == 3);
    }
    CheckEmitted(jit.Compiled(Pc, code.data()), 8);
}

void CheckVectorMemory() {
    Machine jit{Exact};
    Machine ref{Off};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0x3d400440, // LDR B0, [X2, #1]
        0x7d400441, // LDR H1, [X2, #2]
        0xbd400442, // LDR S2, [X2, #4]
        0xfd400443, // LDR D3, [X2, #8]
        0x3dc00444, // LDR Q4, [X2, #16]
        0x3d010040, // STR B0, [X2, #64]
        0x7d008441, // STR H1, [X2, #66]
        0xbd004442, // STR S2, [X2, #68]
        0xfd002443, // STR D3, [X2, #72]
        0x3d801444, // STR Q4, [X2, #80]
        0x3cdf8046, // LDUR Q6, [X2, #-8]
        0x3c810c46, // STR Q6, [X2, #16]!
        0x3cdf0445, // LDR Q5, [X2], #-16
        0x3ce35851, // LDR Q17, [X2, W3, UXTW #4]
        0xad839444, // STP Q4, Q5, [X2, #112]!
        0xacfca047, // LDP Q7, Q8, [X2], #-112
        0x6c0a0443, // STNP D3, D1, [X2, #160]
        0x6c4a2849, // LDNP D9, D10, [X2, #160]
        0xb80b0c50, // STR W16, [X2, #176]!
        0xb8550452, // LDR W18, [X2], #-176
        0xa98c4850, // STP X16, X18, [X2, #192]!
        0xa8f45053, // LDP X19, X20, [X2], #-192
        Brk,
    };
    alignas(PageBytes) std::array<uint8_t, PageBytes> jit_data{}, ref_data{};
    for (auto* m : {&ref, &jit})
        m->Map(Pc, code.data(), 5);
    jit.Map(Data, jit_data.data(), 3);
    ref.Map(Data, ref_data.data(), 3);
    // Use both an aligned and an unaligned base while keeping all accesses on one page.
    for (const unsigned offset : {16, 16, 19}) {
        for (unsigned i = 0; i < jit_data.size(); ++i)
            jit_data[i] = ref_data[i] = uint8_t(i * 13 + 7);
        for (const auto* m : {&ref, &jit}) {
            AArch64_RegWrite(m->cpu, 2, Data + offset);
            AArch64_RegWrite(m->cpu, 3, 2);
            AArch64_RegWrite(m->cpu, 16, 0xabcdef0197654321);
            m->Run(Pc, 48);
            assert(X86_GetFaultVector(m->cpu) == 3);
        }
        Compare(jit, ref);
        assert(jit_data == ref_data && AArch64_RegRead(jit.cpu, 2) == Data + offset);
        assert(jit.cpu->arm->x[18] == 0x97654321 && jit.cpu->arm->x[19] == 0xabcdef0197654321);
        assert(jit.cpu->arm->v[0].hi == 0 && jit.cpu->arm->v[3].hi == 0 && jit.cpu->arm->v[10].hi == 0);
    }
    CheckEmitted(jit.Compiled(Pc, code.data()), 22);
}

void CheckVectorMemoryReplay() {
    Machine jit{Exact};
    Machine ref{Off};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0x4ee185ef, // ADD V15.2D, V15.2D, V1.2D
        0xacc1404f, // LDP Q15, Q16, [X2], #32
        Brk,
        0x4ee185ef, // ADD V15.2D, V15.2D, V1.2D
        0xad81404f, // STP Q15, Q16, [X2, #32]!
        Brk,
        0x3cc107f3, // LDR Q19, [SP], #16
        Brk,
    };
    alignas(PageBytes) std::array<uint8_t, PageBytes * 2> jit_data{}, ref_data{};
    for (auto* m : {&ref, &jit}) {
        m->Map(Pc, code.data(), 5);
        auto& data = m == &jit ? jit_data : ref_data;
        m->Map(Data, data.data(), 3);
        m->Map(Data + PageBytes, data.data() + PageBytes, 3);
    }
    const auto run = [&](const Machine& m, unsigned instruction, uint64_t base) {
        AArch64_RegWrite(m.cpu, 2, base);
        AArch64_RegWrite(m.cpu, 31, base);
        m.cpu->arm->v[1] = {3, 10};
        m.cpu->arm->v[15] = {1, 2};
        m.cpu->arm->v[16] = {17, 19};
        m.cpu->arm->v[19] = {37, 38};
        m.Run(Pc + 4 * instruction, 24);
    };
    for (const unsigned start : {0, 3, 6}) {
        for (const unsigned offset : {0u, 16u, PageBytes - (start == 3 ? 40u : 8u)}) {
            run(ref, start, Data + offset);
            run(jit, start, Data + offset);
            Compare(jit, ref);
            assert(jit_data == ref_data);
        }
        const auto& block = jit.Compiled(Pc + start * 4, code.data());
        CheckEmitted(block, start == 6 ? 1 : 2);
    }
    for (auto* m : {&ref, &jit})
        AArch64_MemUnmap(m->cpu, Data + PageBytes, PageBytes);

    for (const unsigned start : {0, 3, 6}) {
        // The pair crosses into the unmapped page, or SP is misaligned.
        const auto base = Data + PageBytes - (start == 3 ? 40 : 8);
        run(ref, start, base);
        run(jit, start, base);
        Compare(jit, ref);
        assert(jit_data == ref_data);
        assert(AArch64_RegRead(jit.cpu, 2) == base && AArch64_RegRead(jit.cpu, 31) == base);
        assert(AArch64_RegRead(jit.cpu, 32) == Pc + (start + (start == 6 ? 0 : 1)) * 4);
        assert(jit.cpu->arm->v[16].lo == 17 && jit.cpu->arm->v[16].hi == 19);
        assert(jit.cpu->arm->v[19].lo == 37 && jit.cpu->arm->v[19].hi == 38);
        if (start != 6) {
            assert(jit.cpu->arm->v[15].lo == 4 && jit.cpu->arm->v[15].hi == 12);
            assert(X86_GetFaultVector(jit.cpu) == 14);
        } else {
            assert(X86_GetFaultVector(jit.cpu) != 3);
        }
    }
}

void CheckLiteralLoads() {
    Machine jit{Exact};
    Machine ref{Off};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0x1800018e, // LDR W14, .+48
        0x5800018f, // LDR X15, .+48
        0x98000190, // LDRSW X16, .+48
        0x1c000191, // LDR S17, .+48
        0x5c000192, // LDR D18, .+48
        0x9c000193, // LDR Q19, .+48
        Brk,        0,          0,          0,          0,          0,          0x80000012, 0x80000013,
        0x80000014, 0x80000015, 0x80000016, 0x80000017, 0x80000018, 0x80000019, 0x80000020,
    };
    for (auto* m : {&ref, &jit}) {
        m->Map(Data, code.data(), 5);
        m->Map(Pc, code.data(), 5);
    }
    for (const auto pc : {Data, Pc}) {
        for (unsigned pass = 0; pass < 3; ++pass) {
            for (auto* m : {&ref, &jit}) {
                for (unsigned r = 17; r < 20; ++r)
                    m->cpu->arm->v[r] = {UINT64_MAX, UINT64_MAX};
                m->Run(pc, 32);
                assert(X86_GetFaultVector(m->cpu) == 3);
            }
            Compare(jit, ref);
            assert(jit.cpu->arm->x[14] == 0x80000012 && jit.cpu->arm->x[16] == 0xffffffff80000014);
            assert(jit.cpu->arm->v[17].lo == 0x80000015 && jit.cpu->arm->v[17].hi == 0);
            assert(jit.cpu->arm->v[19].hi == 0x8000002080000019);
        }
        CheckEmitted(jit.Compiled(pc, code.data()), 6);
    }
}

void CheckStructureMemory() {
    Machine jit{Exact};
    Machine ref{Off};
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0x4c9f205e, // ST1 {V30.16B, V31.16B, V0.16B, V1.16B}, [X2], #64
        0x4cc4207b, // LD1 {V27.16B, V28.16B, V29.16B, V30.16B}, [X3], X4
        0x0c9fa05d, // ST1 {V29.8B, V30.8B}, [X2], #16
        0x0c406c62, // LD1 {V2.1D, V3.1D, V4.1D}, [X3]
        0x4cdf7445, // LD1 {V5.8H}, [X2], #16
        0x0c847465, // ST1 {V5.4H}, [X3], X4
        0x4c408466, // LD2 {V6.8H, V7.8H}, [X3] (interpreter)
        Brk,
        0x4ee185ef, // ADD V15.2D, V15.2D, V1.2D
        0x4cc4204f, // LD1 {V15.16B, V16.16B, V17.16B, V18.16B}, [X2], X4
        Brk,
    };
    alignas(PageBytes) std::array<uint8_t, PageBytes * 2> jit_data{}, ref_data{};
    for (auto* m : {&ref, &jit}) {
        m->Map(Pc, code.data(), 5);
        auto& data = m == &jit ? jit_data : ref_data;
        m->Map(Data, data.data(), 3);
        m->Map(Data + PageBytes, data.data() + PageBytes, 3);
    }
    for (unsigned pass = 0; pass < 3; ++pass) {
        for (auto* m : {&ref, &jit}) {
            for (unsigned r = 0; r < 32; ++r)
                m->cpu->arm->v[r] = {100 + r, UINT64_MAX - r};
            m->cpu->arm->x[2] = Data;
            m->cpu->arm->x[3] = Data;
            m->cpu->arm->x[4] = 64;
            m->Run(Pc, 32);
            assert(X86_GetFaultVector(m->cpu) == 3);
        }
        Compare(jit, ref);
        assert(jit_data == ref_data);
        assert(jit.cpu->arm->x[2] == Data + 96 && jit.cpu->arm->x[3] == Data + 128);
        assert(jit.cpu->arm->v[27].lo == 130 && jit.cpu->arm->v[28].lo == 131);
        assert(jit.cpu->arm->v[29].lo == 100 && jit.cpu->arm->v[30].lo == 101);
        assert(jit.cpu->arm->v[2].lo == 100 && jit.cpu->arm->v[2].hi == 0);
    }
    CheckEmitted(jit.Compiled(Pc, code.data()), 6);

    constexpr auto fault_pc = Pc + 8 * sizeof(uint32_t);
    const auto run = [&](const Machine& m, uint64_t address) {
        m.cpu->arm->x[2] = address;
        m.cpu->arm->x[4] = 17;
        m.cpu->arm->v[1] = {3, 10};
        m.cpu->arm->v[15] = {1, 2};
        m.cpu->arm->v[16] = {17, 19};
        m.Run(fault_pc, 24);
    };
    constexpr auto cross_page = Data + PageBytes - 16;
    for (const auto address : {Data + 16, Data + 16, cross_page}) {
        run(ref, address);
        run(jit, address);
        Compare(jit, ref);
        assert(jit.cpu->arm->x[2] == address + 17 && X86_GetFaultVector(jit.cpu) == 3);
    }
    CheckEmitted(jit.Compiled(fault_pc, code.data()), 2);
    for (auto* m : {&ref, &jit})
        AArch64_MemUnmap(m->cpu, Data + PageBytes, PageBytes);
    run(ref, cross_page);
    run(jit, cross_page);
    Compare(jit, ref);
    assert(X86_GetFaultVector(jit.cpu) == 14 && jit.cpu->arm->pc == fault_pc + 4);
    assert(jit.cpu->arm->x[2] == cross_page);
    assert(jit.cpu->arm->v[15].lo == 4 && jit.cpu->arm->v[15].hi == 12);
    assert(jit.cpu->arm->v[16].lo == 17 && jit.cpu->arm->v[16].hi == 19);
}

void CheckMemoryGuards() {
    alignas(PageBytes) std::array<uint32_t, PageBytes / 4> code{
        0xb1000421, // ADDS X1, X1, #1
        0xa9001441, // STP X1, X5, [X2]
        Brk,
        0xb1000421, // ADDS X1, X1, #1
        0xa9401444, // LDP X4, X5, [X2]
        Brk,
        0xb1000421, // ADDS X1, X1, #1
        0x9100005f, // MOV SP, X2
        0xf87f6be4, // LDR X4, [SP, XZR]
        Brk,
    };
    alignas(PageBytes) std::array<uint64_t, PageBytes / 8> jit_data{}, ref_data{};
    Machine jit{Exact};
    Machine ref{Off};
    jit.Map(Data, jit_data.data(), 3);
    ref.Map(Data, ref_data.data(), 3);
    for (auto* m : {&ref, &jit})
        m->Map(Pc, code.data(), 5);
    for (const auto start : {0, 3, 6}) {
        const auto pc = Pc + 4 * start;
        for (const auto address : {Data, Data, Data + PageBytes - 8}) {
            jit_data.back() = ref_data.back() = 101;
            for (auto* m : {&ref, &jit}) {
                AArch64_RegWrite(m->cpu, 1, UINT64_MAX);
                AArch64_RegWrite(m->cpu, 2, address);
                AArch64_RegWrite(m->cpu, 4, 21);
                AArch64_RegWrite(m->cpu, 5, 31);
                m->Run(pc, 16);
            }
            Compare(jit, ref);
            assert(jit_data == ref_data);
            assert(jit.cpu->arm->x[1] == 0 && jit.cpu->arm->nzcv == (Carry | Zero));
            if (address != Data) {
                assert(jit.cpu->arm->pc == pc + (start == 6 ? 8 : 4));
                if (start == 6) {
                    assert(jit.cpu->arm->sp == address && X86_GetFaultVector(jit.cpu) != 3);
                } else {
                    assert(X86_GetFaultVector(jit.cpu) == 14);
                }
                assert(jit.cpu->arm->x[4] == 21 && jit.cpu->arm->x[5] == 31);
            }
        }
        CheckEmitted(jit.Compiled(pc, code.data()), start == 6 ? 3 : 2);
    }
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
        if (i == slots)
            jit.Run(Pc, 16); // Protect the first slot, force eviction of the second.
        const auto offset = i * words_per_block * sizeof(uint32_t);
        const auto pc = Pc + offset;
        const auto* backing = code[offset / PageBytes].data();
        jit.Run(pc, 16);
        auto* block = jit.cpu->mmu.lookup_arm_block(pc, reinterpret_cast<const uint8_t*>(backing));
        assert(block && block->header.chain.jit_hot_count == 95);
        fiberish::ObserveArmDirectHotBlock(*jit.cpu, *block);
        jit.Compiled(pc, backing);
    }
    jit.Compiled(Pc, code[0].data());
    const auto* evicted = jit.cpu->mmu.lookup_arm_block(Pc + 8, reinterpret_cast<const uint8_t*>(code[0].data()));
    assert(evicted && !(evicted->flags & ArmBlock::FastJitFlag));
    assert(evicted->header.entry == evicted->FirstOp()->handler);
    assert(evicted->header.chain.jit_hot_count == 96);
}

void CheckFullTableNoOwner() {
    constexpr unsigned slots = 1024;
    constexpr unsigned words_per_block = 2;
    constexpr unsigned words_per_page = PageBytes / sizeof(uint32_t);
    constexpr unsigned pages = slots * words_per_block / words_per_page;
    alignas(PageBytes) std::array<std::array<uint32_t, words_per_page>, pages> donor_code{};
    alignas(PageBytes) std::array<uint32_t, words_per_page> newcomer_code{};
    Machine newcomer{Exact};
    newcomer_code[0] = 0x91000800; // ADD X0, X0, #2
    newcomer_code[1] = Brk;
    newcomer_code[2] = 0x91000c00; // ADD X0, X0, #3
    newcomer_code[3] = Brk;
    newcomer.Map(Pc, newcomer_code.data(), 5);
    {
        Machine donor{"JitMode=exact\0JitHotThreshold=96\0"sv};
        for (unsigned page = 0; page < pages; ++page) {
            for (unsigned word = 0; word < words_per_page; word += words_per_block) {
                donor_code[page][word] = 0x91000400;
                donor_code[page][word + 1] = Brk;
            }
            donor.Map(Pc + page * PageBytes, donor_code[page].data(), 5);
        }
        for (unsigned i = 0; i < slots; ++i) {
            const auto offset = i * words_per_block * sizeof(uint32_t);
            const auto pc = Pc + offset;
            const auto* backing = donor_code[offset / PageBytes].data();
            donor.Run(pc, 16);
            auto* block = donor.cpu->mmu.lookup_arm_block(pc, reinterpret_cast<const uint8_t*>(backing));
            assert(block);
            fiberish::ObserveArmDirectHotBlock(*donor.cpu, *block);
            donor.Compiled(pc, backing);
        }
        newcomer.Run(Pc, 16);
        const auto* denied =
            newcomer.cpu->mmu.lookup_arm_block(Pc, reinterpret_cast<const uint8_t*>(newcomer_code.data()));
        assert(denied && !(denied->flags & ArmBlock::FastJitFlag));
        assert(AArch64_RegRead(newcomer.cpu, 0) == 2);
        donor.Compiled(Pc, donor_code[0].data());
    }
    // ReleaseArena removes the final arena count and frees slots.
    AArch64_RegWrite(newcomer.cpu, 0, 0);
    newcomer.Run(Pc + 8, 16);
    newcomer.Compiled(Pc + 8, newcomer_code.data());
    assert(AArch64_RegRead(newcomer.cpu, 0) == 3);
}
// Run a second CTest in a fresh JS instance. The legacy synchronous tests
// above exercise the same emitter; this state machine yields to the real
// WebAssembly.instantiate promise between native owner checkpoints.
struct AsyncBatchTest {
    static constexpr auto Options = "JitMode=exact\0JitHotThreshold=4096\0WasmJitBatch=1\0"sv;
    static constexpr auto options = Options;
    static constexpr unsigned capacity = 1024;
    static constexpr unsigned members = 32;
    static constexpr unsigned table_entries = capacity * members;
    const int initial_table_length = TestTableLength();
    struct alignas(PageBytes) Page {
        std::array<uint32_t, PageBytes / sizeof(uint32_t)> words{};
        void Set(unsigned index, unsigned add) {
            words[index] = 0x91000000 | (add << 10); // ADD X0,X0,#add
            words[index + 1] = Brk;
        }
    };
    Page group{}, cancelled{}, replacement{}, legacy_code{};
    std::unique_ptr<Machine> machine, legacy, donor, other, newcomer;
    std::vector<Page> full;
    ArmBlock *a = nullptr, *b = nullptr, *branch = nullptr, *destination = nullptr, *conditional = nullptr,
             *latest = nullptr;
    unsigned stage = 0, submitted = 0, published = 0;
    const double start = emscripten_get_now();
    AsyncBatchTest()
        : machine(std::make_unique<Machine>(options)) {}

    static ArmBlock& Decode(Machine& m, uint64_t pc, Page& page) {
        m.Run(pc, 16);
        auto* block = m.cpu->mmu.lookup_arm_block(pc, reinterpret_cast<const uint8_t*>(page.words.data()));
        assert(block && block->IsValid());
        return *block;
    }
    static void Submit(Machine& m, ArmBlock& block) {
        fiberish::ObserveArmDirectHotBlock(*m.cpu, block);
    }
    static bool PendingOrLive(const ArmBlock& b) {
        return b.flags & ArmBlock::WasmBatchMemberFlag;
    }
    static bool Live(const ArmBlock& b) {
        return b.flags & ArmBlock::FastJitFlag;
    }
    static uint32_t Entry(const ArmBlock& b) {
        return reinterpret_cast<uintptr_t>(b.header.entry);
    }
    static void CheckRun(Machine& m, uint64_t pc, unsigned expected) {
        AArch64_RegWrite(m.cpu, 0, 0);
        m.Run(pc, 16);
        assert(AArch64_RegRead(m.cpu, 0) == expected);
    }
    void Schedule() {
        emscripten_async_call([](void* self) { static_cast<AsyncBatchTest*>(self)->Tick(); }, this, 1);
    }
    void Tick() {
        assert(emscripten_get_now() - start < 60000);
        AArch64_PollWasmJit();
        switch (stage) {
        case 0: {
            group.Set(0, 1);
            group.Set(2, 5);
            // B +8 to a separately decoded ADD/BRK block.
            group.words[4] = 0x14000002;
            group.Set(6, 7);
            group.words[8] = 0xb4ffffc1; // CBZ X1, #-8
            group.Set(9, 13);
            machine->Map(Pc, group.words.data(), 5);
            a = &Decode(*machine, Pc, group);
            b = &Decode(*machine, Pc + 8, group);
            branch = &Decode(*machine, Pc + 16, group);
            destination = &Decode(*machine, Pc + 24, group);
            conditional = &Decode(*machine, Pc + 32, group);
            Submit(*machine, *a);
            assert(PendingOrLive(*a) && PendingOrLive(*b) && !Live(*a) && !Live(*b));
            assert(PendingOrLive(*branch) && PendingOrLive(*destination) && PendingOrLive(*conditional));
            assert(AArch64_PollWasmJit() != 0);
            // Execution during background compilation must stay interpreted.
            CheckRun(*machine, Pc, 1);
            CheckRun(*machine, Pc + 8, 5);
            stage = 1;
            break;
        }
        case 1: {
            if (!Live(*a))
                break;
            assert(AArch64_PollWasmJit() == 0);
            assert(TestTableLength() == initial_table_length + int(table_entries));
            assert(Live(*b) && Live(*branch) && Live(*destination) && Live(*conditional));
            std::array<uint32_t, 5> old_entries{};
            const auto base = Entry(*a);
            unsigned i = 0;
            for (const auto* member : {a, b, branch, destination, conditional}) {
                assert(member->header.wasm_entry_index < old_entries.size());
                assert(Entry(*member) == base + member->header.wasm_entry_index);
                for (unsigned j = 0; j < i; ++j)
                    assert(old_entries[j] != Entry(*member));
                assert(!TestTableEntryIsNull(Entry(*member)));
                old_entries[i++] = Entry(*member);
            }
            CheckRun(*machine, Pc, 1);
            CheckRun(*machine, Pc + 8, 5);
            auto& link = GetExtraOperands(*branch->FirstOp()).secondary;
            link = BlockLink(&ArmBlock::Invalid);
            AArch64_RegWrite(machine->cpu, 0, 0);
            machine->Run(Pc + 16, 2 * BlockMax);
            assert(AArch64_RegRead(machine->cpu, 0) == 7);
            // Leave room for the exact run's reserved budget so the JIT edge can take its fast path.
            assert(LoadBlockLink(link) == &ArmBlock::Invalid);
            Machine reference{Off};
            reference.Map(Pc, group.words.data(), 5);
            for (const auto budget : {1, 2, 3, 16, 64}) {
                for (auto* m : {machine.get(), &reference}) {
                    AArch64_RegWrite(m->cpu, 0, 0);
                    m->Run(Pc + 16, budget);
                }
                Compare(*machine, reference);
                for (unsigned x1 : {0, 1}) {
                    for (auto* m : {machine.get(), &reference}) {
                        AArch64_RegWrite(m->cpu, 0, 0);
                        AArch64_RegWrite(m->cpu, 1, x1);
                        m->Run(Pc + 32, budget);
                    }
                    Compare(*machine, reference);
                }
            }
            // The legacy single-block pool may coexist in the same
            // Worker. Group invalidation/reset must not touch its slots.
            legacy = std::make_unique<Machine>(Exact);
            legacy_code.Set(0, 23);
            legacy->Map(Pc, legacy_code.words.data(), 5);
            CheckRun(*legacy, Pc, 23);
            const auto legacy_entry = Entry(legacy->Compiled(Pc, legacy_code.words.data()));
            assert(legacy_entry < base || legacy_entry >= initial_table_length + table_entries);
            // Invalidating just one member invalidates the whole module,
            // including live siblings, without invalidating their decode.
            destination->Invalidate();
            assert(b->IsValid() && !Live(*b) && !PendingOrLive(*b));
            assert(b->header.entry == b->FirstOp()->handler);
            assert(!Live(*branch) && !Live(*destination) && !Live(*conditional));
            for (auto old : old_entries)
                assert(TestTableEntryIsNull(old));
            assert(!TestTableEntryIsNull(legacy_entry));
            group.Set(6, 9);
            CheckRun(*machine, Pc + 8, 5);
            CheckRun(*machine, Pc + 16, 9);

            const auto addr = Pc + PageBytes;
            cancelled.Set(0, 7);
            cancelled.Set(2, 8);
            machine->Map(addr, cancelled.words.data(), 5);
            auto& old = Decode(*machine, addr, cancelled);
            auto& old_sibling = Decode(*machine, addr + 8, cancelled);
            Submit(*machine, old);
            assert(PendingOrLive(old) && !Live(old));
            assert(PendingOrLive(old_sibling) && !Live(old_sibling));
            AArch64_MemUnmap(machine->cpu, addr, PageBytes);
            replacement.Set(0, 11);
            machine->Map(addr, replacement.words.data(), 5);
            latest = &Decode(*machine, addr, replacement);
            Submit(*machine, *latest);
            assert(PendingOrLive(*latest) && !Live(*latest));
            stage = 2;
            break;
        }
        case 2: {
            if (!Live(*latest))
                break;
            // An old promise may finish after the slot has been reused.
            // It must never install into the replacement slot.
            CheckRun(*machine, Pc + PageBytes, 11);
            machine.reset();
            donor = std::make_unique<Machine>(options);
            other = std::make_unique<Machine>(options);
            newcomer = std::make_unique<Machine>(options);
            full.resize(capacity + 1);
            stage = 3;
            break;
        }
        case 3: {
            while (published < submitted) {
                auto& m = published < capacity / 2 ? *donor : *other;
                const auto pc = Pc + uint64_t(published) * PageBytes;
                const auto* block =
                    m.cpu->mmu.lookup_arm_block(pc, reinterpret_cast<const uint8_t*>(full[published].words.data()));
                if (!block || !Live(*block))
                    break;
                ++published;
            }
            while (submitted < capacity - 2 && submitted - published < 4) {
                auto& page = full[submitted];
                auto& m = submitted < capacity / 2 ? *donor : *other;
                const auto pc = Pc + uint64_t(submitted) * PageBytes;
                page.Set(0, 1 + submitted % 13);
                if (submitted == 0)
                    for (unsigned i = 1; i < members; ++i)
                        page.Set(2 * i, 1 + i);
                m.Map(pc, page.words.data(), 5);
                auto& block = Decode(m, pc, page);
                if (submitted == 0)
                    for (unsigned i = 1; i < members; ++i)
                        Decode(m, pc + 8 * i, page);
                Submit(m, block);
                if (!PendingOrLive(block))
                    break;
                ++submitted;
            }
            if (published != capacity - 2)
                break;

            // Fill the last two slots with pending (not published)
            // promises. Capacity pressure must not cancel them.
            std::array<ArmBlock*, 2> pending{};
            for (unsigned i = capacity - 2; i < capacity; ++i) {
                auto& page = full[i];
                const auto pc = Pc + uint64_t(i) * PageBytes;
                page.Set(0, 17);
                other->Map(pc, page.words.data(), 5);
                pending[i - (capacity - 2)] = &Decode(*other, pc, page);
                Submit(*other, *pending[i - (capacity - 2)]);
                assert(PendingOrLive(*pending[i - (capacity - 2)]) && !Live(*pending[i - (capacity - 2)]));
            }

            a = &Decode(*donor, Pc, full[0]);
            b = &Decode(*other, Pc + uint64_t(capacity / 2) * PageBytes, full[capacity / 2]);
            assert(Live(*a) && Live(*b));
            auto& sibling = Decode(*donor, Pc + 8, full[0]);
            assert(Live(sibling));
            const auto a_entry = Entry(*a), b_entry = Entry(*b), sibling_entry = Entry(sibling);
            // Exercise both ends of a full range with the adjacent module live.
            for (unsigned i = 0; i < members; ++i) {
                assert(!TestTableEntryIsNull(a_entry + i));
                CheckRun(*donor, Pc + 8 * i, 1 + i);
            }
            auto& page = full.back();
            page.Set(0, 19);
            const auto pc = Pc + uint64_t(capacity) * PageBytes;
            newcomer->Map(pc, page.words.data(), 5);
            latest = &Decode(*newcomer, pc, page);
            Submit(*newcomer, *latest);
            // Capacity pressure keeps hot modules and in-flight tickets.
            assert(Live(*a) && Live(*b) && Live(sibling));
            for (auto entry : {a_entry, b_entry, sibling_entry})
                assert(!TestTableEntryIsNull(entry));
            for (auto* block : pending)
                assert(PendingOrLive(*block) && !Live(*block));
            unsigned cold = 0;
            for (unsigned i = 0; i < capacity - 2; ++i) {
                auto& m = i < capacity / 2 ? *donor : *other;
                const auto* block = m.cpu->mmu.lookup_arm_block(Pc + uint64_t(i) * PageBytes,
                                                                reinterpret_cast<const uint8_t*>(full[i].words.data()));
                assert(block);
                if (!Live(*block)) {
                    assert(!PendingOrLive(*block) && block->header.chain.jit_hot_count == 4096);
                    ++cold;
                }
            }
            assert(cold == 1);
            assert(PendingOrLive(*latest) && !Live(*latest));
            donor.reset();
            for (unsigned i = 0; i < members; ++i)
                assert(TestTableEntryIsNull(a_entry + i));
            assert(!TestTableEntryIsNull(b_entry));
            other.reset();
            stage = 4;
            break;
        }
        case 4:
            if (!Live(*latest))
                break;
            CheckRun(*newcomer, Pc + uint64_t(capacity) * PageBytes, 19);
            CheckRun(*legacy, Pc, 23);
            legacy->Compiled(Pc, legacy_code.words.data());
            newcomer.reset();
            legacy.reset();
            std::puts("Async batch: direct entries, cancellation, invalidation and CLOCK eviction passed");
            delete this;
            emscripten_force_exit(0);
            return;
        }
        Schedule();
    }
};

} // namespace

int main(int argc, char** argv) {
    FkTlbBootstrap();
    if (argc == 2 && std::string_view(argv[1]) == "batch") {
        auto* test = new AsyncBatchTest;
        test->Schedule();
        emscripten_exit_with_live_runtime();
    }
    // Start with a fresh table so the initial clock order is deterministic.
    CheckCompactSlots();
    CheckEvictionThreshold();
    CheckConditions();
    CheckIndirectBranches();
    CheckIntegerInstructions();
    CheckBarrierCodegen();
    CheckFlagLiveness();
    CheckVectorInstructions();
    CheckScalarFloatBits();
    CheckVectorMoves();
    CheckVectorSelfLoop();
    CheckBudgetAndInvalidation();
    CheckCachedSelfLoop();
    CheckLoopFallthroughAndReplay();
    CheckBtiPrefix();
    CheckThreadPointer();
    CheckUnsupportedReplay();
    CheckMemoryReplay();
    CheckIndexedAndPairMemory();
    CheckVectorMemory();
    CheckVectorMemoryReplay();
    CheckLiteralLoads();
    CheckStructureMemory();
    CheckMemoryGuards();
    CheckMemory();
    CheckSignedLoads();
    CheckFullTableNoOwner();
}
