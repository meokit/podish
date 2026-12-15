#include "i386/decoder.h"
#include "jit/i386_native_jit.h"
#include "state.h"
#include "test_page_backing.h"
#include "tlb_bootstrap.h"

#include <array>
#include <cstdio>
#include <initializer_list>
#include <memory>
#include <span>
#include <string_view>
#include <vector>

namespace {
using namespace std::literals;
constexpr uint32_t Code = 0x10000;
constexpr uint32_t InitialFlags = 0xed6; // Includes DF and every arithmetic flag except CF.
using Registers = std::array<uint32_t, 8>;
constexpr Registers InitialRegs{0x12348081, 0x45678083, 0x789a8085, 0xabcd8087,
                                0x9876ff00, 0x6543fff0, 0x00fedcba, 0xcafef00d};
using Cpu = std::unique_ptr<EmuState, decltype(&X86_Destroy)>;
using Run = std::unique_ptr<X86_RunContext, decltype(&X86_DestroyRun)>;

struct Machine {
    TestPageBacking memory;
    Run run{nullptr, X86_DestroyRun};
    Cpu cpu{nullptr, X86_Destroy};
    uint32_t end = Code;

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

    void Patch(uint32_t offset, std::span<const uint8_t> bytes) {
        X86_MemProtect(cpu.get(), Code, 4096, 7);
        X86_MemWrite(cpu.get(), Code + offset, bytes.data(), bytes.size());
        X86_MemProtect(cpu.get(), Code, 4096, 5);
    }

    void Load(std::span<const uint8_t> code) {
        Patch(0, code);
        end = Code + code.size();
    }

    bool Execute(const Registers& regs, uint32_t eflags) {
        X86_SetEIP(cpu.get(), Code);
        for (int i = 0; i < static_cast<int>(regs.size()); ++i)
            X86_RegWrite(cpu.get(), i, regs[i]);
        X86_SetEFLAGS(cpu.get(), eflags);
        return X86_Run(cpu.get(), end, 32) && X86_GetEIP(cpu.get()) == end;
    }

    BasicBlock* Block() const {
        return cpu->mmu.lookup_cached_block(Code);
    }

    bool HasNativeEntry() const {
        const auto* block = Block();
        return block && block->IsValid() && block->NativeJitContext() && block->entry != block->FirstOp()->handler;
    }
};

struct Differential {
    Machine interpreter{"JitMode=off\0"sv};
    Machine jit{"JitMode=exact\0JitHotThreshold=1\0JitWorkers=0\0JitArenaSize=4m\0"sv};

    bool Load(std::span<const uint8_t> code, bool native = true) {
        interpreter.Load(code);
        jit.Load(code);
        // Promotion follows the hot interpreter execution. Compare subsequent
        // executions without touching the guest code page.
        if (jit.Execute(InitialRegs, InitialFlags) && jit.HasNativeEntry() == native)
            return true;
        std::fprintf(stderr, "Unexpected entry after warming");
        for (const auto byte : code)
            std::fprintf(stderr, " %02x", byte);
        std::fputc('\n', stderr);
        return false;
    }

    bool Check(std::string_view name, const Registers& regs = InitialRegs, uint32_t flags = InitialFlags) {
        if (!interpreter.Execute(regs, flags) || !jit.Execute(regs, flags)) {
            std::fprintf(stderr, "%.*s: execution did not reach the end of the block\n", int(name.size()), name.data());
            return false;
        }
        for (int i = 0; i < static_cast<int>(regs.size()); ++i) {
            const auto expected = X86_RegRead(interpreter.cpu.get(), i);
            const auto actual = X86_RegRead(jit.cpu.get(), i);
            if (expected != actual) {
                std::fprintf(stderr, "%.*s: GPR %d expected %08x, got %08x\n", int(name.size()), name.data(), i,
                             expected, actual);
                return false;
            }
        }
        const auto expected = interpreter.cpu->ctx.flags_state;
        const auto actual = jit.cpu->ctx.flags_state;
        if (expected == actual && X86_GetEFLAGS(interpreter.cpu.get()) == X86_GetEFLAGS(jit.cpu.get()))
            return true;
        std::fprintf(stderr, "%.*s: flags cache expected %016llx, got %016llx (input %08x)\n", int(name.size()),
                     name.data(), static_cast<unsigned long long>(expected), static_cast<unsigned long long>(actual),
                     flags);
        return false;
    }

    bool LoadInstruction(unsigned width, std::initializer_list<uint8_t> instruction) {
        // With a two-instruction block, a native entry proves the tested
        // instruction was compiled. The first instruction leaves inputs intact.
        std::vector<uint8_t> code{0x89, 0xf6}; // mov esi,esi
        if (width == 16)
            code.push_back(0x66);
        code.insert(code.end(), instruction);
        return Load(code);
    }
};

uint32_t Mask(unsigned width) {
    return UINT32_MAX >> (32 - width);
}

void SetOperand(Registers& regs, unsigned width, unsigned reg, uint32_t value) {
    const bool high = width == 8 && reg >= 4;
    auto& full = regs[high ? reg - 4 : reg];
    const auto shift = high ? 8 : 0;
    full = (full & ~(Mask(width) << shift)) | ((value & Mask(width)) << shift);
}

bool CheckAlu(Differential& diff) {
    for (const unsigned width : {8u, 16u, 32u}) {
        const auto sign = uint32_t{1} << (width - 1);
        const std::array values{0u, 1u, 0xfu, 0x10u, sign - 1, sign, Mask(width)};
        const uint8_t wide = width != 8;
        const uint8_t dst = wide ? 0 : 4; // EAX/AX/AH.
        const uint8_t src = wide ? 2 : 6; // EDX/DX/DH.

        for (uint8_t operation = 0; operation < 8; ++operation) {
            const auto base = uint8_t(operation << 3);
            if (!diff.LoadInstruction(width, {uint8_t(base + wide), uint8_t(0xc0 | (src << 3) | dst)}))
                return false;
            for (const auto lhs : values) {
                for (const auto rhs : values) {
                    auto regs = InitialRegs;
                    SetOperand(regs, width, dst, lhs);
                    SetOperand(regs, width, src, rhs);
                    for (const auto flags : {InitialFlags, InitialFlags | 1}) {
                        if (!diff.Check("r/m ALU", regs, flags)) {
                            std::fprintf(stderr, "width %u operation %u inputs %08x %08x\n", width, operation, lhs,
                                         rhs);
                            return false;
                        }
                    }
                }
            }
            if (!diff.LoadInstruction(width, {uint8_t(base + 2 + wide), uint8_t(0xc0 | (dst << 3) | src)}) ||
                !diff.Check("register-destination ALU", InitialRegs, InitialFlags | 1))
                return false;

            std::vector<uint8_t> accumulator{0x89, 0xf6};
            if (width == 16)
                accumulator.push_back(0x66);
            accumulator.push_back(base + 4 + wide);
            accumulator.insert(accumulator.end(), width / 8, 0xff);
            if (!diff.Load(accumulator) || !diff.Check("accumulator-immediate ALU", InitialRegs, InitialFlags | 1))
                return false;

            const uint8_t group = wide ? 0x83 : 0x80;
            if (!diff.LoadInstruction(width, {group, uint8_t(0xc0 | (operation << 3) | dst), 0xff}) ||
                !diff.Check("group immediate ALU", InitialRegs, InitialFlags | 1))
                return false;
        }

        if (!diff.LoadInstruction(width, {uint8_t(0x84 + wide), uint8_t(0xc0 | (src << 3) | dst)}) ||
            !diff.Check("TEST r/m,reg"))
            return false;

        for (const auto extension : {2u, 3u}) {
            if (!diff.LoadInstruction(width, {uint8_t(0xf6 + wide), uint8_t(0xc0 | (extension << 3) | dst)}))
                return false;
            for (const auto input : values) {
                auto regs = InitialRegs;
                SetOperand(regs, width, dst, input);
                if (!diff.Check(extension == 2 ? "NOT" : "NEG", regs))
                    return false;
            }
        }

        for (const auto extension : {0u, 1u}) {
            if (!diff.LoadInstruction(width, {uint8_t(0xfe + wide), uint8_t(0xc0 | (extension << 3) | dst)}))
                return false;
            for (const auto input : values) {
                auto regs = InitialRegs;
                SetOperand(regs, width, dst, input);
                for (const auto flags : {InitialFlags, InitialFlags | 1})
                    if (!diff.Check(extension == 0 ? "INC" : "DEC", regs, flags))
                        return false;
            }
            if (wide && (!diff.LoadInstruction(width, {uint8_t(0x40 + extension * 8 + 4)}) ||
                         !diff.Check("opcode-register INC/DEC", InitialRegs, InitialFlags | 1)))
                return false;
        }
    }

    for (uint8_t reg = 0; reg < 8; ++reg) {
        const uint8_t source = reg ^ 4;
        if (!diff.LoadInstruction(8, {0x10, uint8_t(0xc0 | (source << 3) | reg)}) ||
            !diff.Check("ADC between high and low bytes", InitialRegs, InitialFlags | 1))
            return false;
    }
    const uint8_t test_imm[] = {0x89, 0xf6, 0xf6, 0xc4, 0x81};
    const uint8_t test_acc[] = {0x89, 0xf6, 0xa8, 0x7f};
    const uint8_t group_full[] = {0x89, 0xf6, 0x81, 0xd8, 0x00, 0x80, 0x9a, 0x78};
    return diff.Load(test_imm) && diff.Check("TEST r/m,imm") && diff.Load(test_acc) && diff.Check("TEST AL,imm") &&
           diff.Load(group_full) && diff.Check("SBB r/m,imm32", InitialRegs, InitialFlags | 1);
}

bool CheckData(Differential& diff) {
    for (uint8_t reg = 0; reg < 8; ++reg) {
        const auto other_byte = uint8_t(reg ^ 4);
        if (!diff.LoadInstruction(8, {uint8_t(0xb0 + reg), 0x94}) || !diff.Check("MOV byte immediate") ||
            !diff.LoadInstruction(8, {0x88, uint8_t(0xc0 | (other_byte << 3) | reg)}) ||
            !diff.Check("MOV aliased bytes") ||
            !diff.LoadInstruction(8, {0x86, uint8_t(0xc0 | (other_byte << 3) | reg)}) ||
            !diff.Check("XCHG aliased bytes"))
            return false;
    }

    for (const auto width : {16u, 32u}) {
        if (!diff.LoadInstruction(width, {0x8b, 0xce}) || !diff.Check("MOV reg,r/m") ||
            !diff.LoadInstruction(width, {0x87, 0xe0}) || !diff.Check("XCHG SP and accumulator") ||
            !diff.LoadInstruction(width, {0x93}) || !diff.Check("opcode-register XCHG") ||
            !diff.LoadInstruction(width, {0x0f, 0xb6, 0xc4}) || !diff.Check("MOVZX from AH to accumulator") ||
            !diff.LoadInstruction(width, {0x0f, 0xbe, 0xcc}) || !diff.Check("MOVSX from AH") ||
            !diff.LoadInstruction(width, {0x0f, 0xb7, 0xda}) || !diff.Check("MOVZX from DX") ||
            !diff.LoadInstruction(width, {0x0f, 0xbf, 0xda}) || !diff.Check("MOVSX from DX") ||
            !diff.LoadInstruction(width, {0x8d, 0x54, 0x88, 0xf0}) || !diff.Check("LEA base plus scaled index"))
            return false;
    }
    return diff.LoadInstruction(8, {0xc6, 0xc7, 0x92}) && diff.Check("MOV BH,imm8") &&
           diff.LoadInstruction(16, {0xc7, 0xc4, 0x32, 0x54}) && diff.Check("MOV SP,imm16") &&
           diff.LoadInstruction(32, {0xbc, 0x32, 0x54, 0x76, 0x98}) && diff.Check("MOV ESP,imm32") &&
           diff.LoadInstruction(32, {0x67, 0x8d, 0x4a, 0xf0}) && diff.Check("LEA 16-bit address wrap") &&
           diff.LoadInstruction(32, {0x64, 0x8d, 0x04, 0x95, 0xff, 0xff, 0xff, 0xff}) &&
           diff.Check("LEA scaled index and displacement, with segment override") &&
           diff.LoadInstruction(32, {0x8d, 0x05, 0x78, 0x56, 0x34, 0x12}) && diff.Check("LEA displacement only");
}

bool CheckShifts(Differential& diff) {
    for (const auto width : {8u, 16u, 32u}) {
        const uint8_t wide = width != 8;
        const uint8_t dst = wide ? 1 : 5; // ECX/CX/CH, sharing the GPR with CL.
        const std::array<uint8_t, 9> counts{0,  1,  2, uint8_t(width - 1), uint8_t(width), uint8_t(width + 1),
                                            31, 32, 33};
        for (const auto extension : {0u, 1u, 4u, 5u, 6u, 7u}) {
            const auto modrm = uint8_t(0xc0 | (extension << 3) | dst);
            if (!diff.LoadInstruction(width, {uint8_t(0xd0 + wide), modrm}) || !diff.Check("implicit-one shift"))
                return false;
            if (!diff.LoadInstruction(width, {uint8_t(0xd2 + wide), modrm}))
                return false;
            auto signed_regs = InitialRegs;
            SetOperand(signed_regs, width, dst, (uint32_t{1} << (width - 1)) | 3);
            for (const auto count : counts) {
                for (auto regs : {InitialRegs, signed_regs}) {
                    SetOperand(regs, 8, 1, count);
                    if (!diff.Check("shift with CL", regs, InitialFlags | 1)) {
                        std::fprintf(stderr, "width %u extension %u count %u\n", width, extension, count);
                        return false;
                    }
                }
            }
            for (const auto count : counts) {
                if (!diff.LoadInstruction(width, {uint8_t(0xc0 + wide), modrm, count}) ||
                    !diff.Check("shift with immediate", signed_regs, InitialFlags | 1) ||
                    !diff.Check("shift with immediate and clear OF", InitialRegs, InitialFlags & ~0x800))
                    return false;
            }
        }
    }
    return true;
}

bool CheckMultiply(Differential& diff) {
    for (const auto width : {16u, 32u}) {
        const auto sign = uint32_t{1} << (width - 1);
        const std::array values{0u, 1u, 2u, sign - 1, sign, Mask(width)};
        if (!diff.LoadInstruction(width, {0x0f, 0xaf, 0xc2}))
            return false;
        for (const auto lhs : values) {
            for (const auto rhs : values) {
                auto regs = InitialRegs;
                SetOperand(regs, width, 0, lhs);
                SetOperand(regs, width, 2, rhs);
                if (!diff.Check("IMUL reg,reg", regs))
                    return false;
            }
        }
        if (!diff.LoadInstruction(width, {0x6b, 0xc2, 0xfe}) || !diff.Check("IMUL reg,reg,imm8"))
            return false;
        std::vector<uint8_t> code{0x89, 0xf6};
        if (width == 16)
            code.push_back(0x66);
        code.insert(code.end(), {0x69, 0xc2});
        code.insert(code.end(), width / 8, 0xff);
        auto regs = InitialRegs;
        SetOperand(regs, width, 2, sign);
        if (!diff.Load(code) || !diff.Check("IMUL reg,reg,imm16/32", regs))
            return false;
    }
    return true;
}

bool CheckPendingFlush() {
    Machine jit{"JitMode=exact\0JitHotThreshold=2\0JitWorkers=0\0"sv};
    constexpr uint8_t code[] = {0x01, 0xd0, 0x11, 0xd0}; // add eax,edx; adc eax,edx
    if (!jit.cpu)
        return false;
    jit.Load(code);
    if (!jit.Execute(InitialRegs, InitialFlags) || jit.HasNativeEntry())
        return false;
    auto* block = jit.Block();
    if (!block || !block->IsValid() || !block->chain.has_native_jit_context)
        return false;

    const auto first_handler = block->FirstOp()->handler;
    const auto second_handler = block->LogicalOp(1)->handler;
    const auto first_meta = block->ReadOp(0).meta.all;

    block->chain.jit_hot_count = 0; // The block already reached its threshold.
    auto& cache = jit.cpu->mmu.code_cache();
    cache.pending_flush = true;
    fiberish::CompileHotI386NativeBlock(*jit.cpu, *block);
    const bool rearmed = block->chain.jit_hot_count == 1 && !jit.HasNativeEntry();
    cache.pending_flush = false;

    return rearmed && jit.Execute(InitialRegs, InitialFlags) && jit.HasNativeEntry() &&
           block->FirstOp()->handler == first_handler && block->ReadOp(0).meta.all == first_meta &&
           block->LogicalOp(1)->handler == second_handler;
}

bool CheckDeadFlagsAndMaskedZero(Differential& diff) {
    // ADD supplies carry to the dead-flag ADC. IMUL and SHL also have dead
    // flags because XOR supplies the flags observed by LAHF.
    constexpr uint8_t dead_flags[] = {0x01, 0xc3, 0x11, 0xd2, 0x0f, 0xaf, 0xca, 0xd1, 0xe1, 0x31, 0xf6, 0x9f};
    auto regs = InitialRegs;
    regs[3] = 0xffffffff;
    if (!diff.Load(dead_flags) || !diff.Check("dead flags with a live carry input", regs))
        return false;
    const auto* block = diff.jit.Block();
    for (size_t i = 1; i <= 3; ++i)
        if (!block->ReadOp(i).meta.flags.no_flags)
            return false;

    // A masked zero shift preserves the parity byte produced inside the
    // native prefix. The interpreter consumes it before returning to X86_Run.
    constexpr uint8_t masked_zero[] = {0x83, 0xc0, 0x03, 0xd3, 0xe0, 0x9f};
    regs[1] = 32;
    return diff.Load(masked_zero) && diff.Check("masked zero preserves lazy flags", regs);
}

bool CheckContinuationAndCoherence(Differential& diff) {
    // NEG's flags are dead because ADD overwrites them. LAHF is an
    // interpreted tail that reads ADD's lazy parity before block exit.
    constexpr uint8_t mixed[] = {0xf7, 0xd8, 0x83, 0xc0, 0x03, 0x9f, 0x11, 0xd1};
    if (!diff.Load(mixed))
        return false;
    auto* block = diff.jit.Block();
    if (!block->ReadOp(0).meta.flags.no_flags)
        return false;
    for (const auto eax : {0u, 1u, 0x80000000u, 0xffffffffu}) {
        auto regs = InitialRegs;
        regs[0] = eax;
        if (!diff.Check("dead flags, lazy parity and interpreted tail", regs))
            return false;
    }

    const auto* context = block->NativeJitContext();
    const auto first_handler = block->FirstOp()->handler;
    constexpr uint8_t unrelated[] = {0xcc};
    diff.jit.Patch(0x100, unrelated);
    if (block->IsValid() || !diff.Check("revalidation after same-page write") || diff.jit.Block() != block ||
        block->NativeJitContext() != context || block->FirstOp()->handler != first_handler)
        return false;

    // The revalidated block must be invalidated and replaced by the next
    // write to its page. A single supported instruction cannot promote.
    constexpr uint8_t replacement[] = {0x66, 0xb8, 1, 0, 0x9f};
    if (!diff.Load(replacement, false) || !diff.Check("replacement after revalidation"))
        return false;
    X86_ResetAllCodeCache(diff.jit.cpu.get());
    return diff.Load(mixed) && diff.Check("promotion after cache reset");
}

} // namespace

int main() {
    FkTlbBootstrap();
    Differential diff;
    if (!diff.interpreter.cpu || !diff.jit.cpu)
        return 1;
    if (!CheckAlu(diff) || !CheckData(diff) || !CheckShifts(diff) || !CheckMultiply(diff))
        return 1;
    if (!CheckPendingFlush()) {
        std::fputs("Pending cache flush lost native JIT eligibility\n", stderr);
        return 1;
    }
    if (!CheckDeadFlagsAndMaskedZero(diff)) {
        std::fputs("Dead or masked-zero flags mismatch\n", stderr);
        return 1;
    }
    if (!CheckContinuationAndCoherence(diff)) {
        std::fputs("Native continuation or cache coherence mismatch\n", stderr);
        return 1;
    }
    return 0;
}
