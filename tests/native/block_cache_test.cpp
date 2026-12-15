#include "i386/decoder.h"
#include "test_page_backing.h"
#include "tlb_bootstrap.h"
#include <algorithm>
#include <array>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <limits>
#include <memory>
#include <string>
#include <string_view>
#include <vector>

namespace {

constexpr uint32_t code_address = 0x10000;
constexpr uint32_t data_address = 0x20000;
constexpr int ss_segment = 2;
const X86_RunContext* profile_run = nullptr;
class State {
public:
    explicit State(EmuState* cpu)
        : State(cpu, std::make_shared<TestPageBacking>()) {}

    EmuState* get() const {
        return cpu_.get();
    }
    void reset() {
        cpu_.reset();
    }

    State Clone(bool share_mmu) const {
        return State(X86_Clone(get(), share_mmu), pages_);
    }

    std::byte* MapPage(uint32_t address, uint8_t permissions) {
        return pages_->MapPage(get(), address, permissions);
    }

private:
    State(EmuState* cpu, std::shared_ptr<TestPageBacking> pages)
        : pages_(std::move(pages))
        , cpu_(cpu, X86_Destroy) {}

    std::shared_ptr<TestPageBacking> pages_;
    std::unique_ptr<EmuState, decltype(&X86_Destroy)> cpu_;
};

State LoadCode(const uint8_t* code, unsigned size, const X86_RunContext* run = profile_run) {
    State state{run ? X86_CreateForRun(run) : X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS)};
    state.MapPage(code_address, 7);
    X86_MemWrite(state.get(), code_address, code, size);
    X86_SetEIP(state.get(), code_address);
    return state;
}

BasicBlock* FindCompiledBlock(EmuState* state, uint32_t address = code_address) {
    std::vector<BasicBlock*> blocks(X86_GetBlockCount(state));
    X86_GetBlockList(state, blocks.data(), blocks.size());
    for (auto* block : blocks) {
        if (block->IsValid() && block->start_eip() == address && block->entry != block->FirstOp()->handler)
            return block;
    }
    return nullptr;
}

bool HasCompiledEntry(EmuState* state) {
    return FindCompiledBlock(state) != nullptr;
}

bool VerifyLongBlock(bool enabled) {
    // MOV EAX, 2; then twelve ADD EAX, 1 operations.
    std::array<uint8_t, 65> code{};
    code[0] = 0xb8;
    code[1] = 2;
    for (unsigned offset = 5; offset < code.size(); offset += 5) {
        code[offset] = 0x05;
        code[offset + 1] = 1;
    }
    auto state = LoadCode(code.data(), code.size());
    const auto end = code_address + code.size();
    if (!X86_Run(state.get(), end, 64) || X86_RegRead(state.get(), 0) != 14 || HasCompiledEntry(state.get()) != enabled)
        return false;

    if (auto* block = FindCompiledBlock(state.get())) {
        // A complete block must reach the inlined OpExitBlock even without a
        // callable sentinel handler in the decoded stream.
        const auto handler = block->Sentinel()->handler;
        block->Sentinel()->handler = nullptr;
        X86_SetEIP(state.get(), code_address);
        const bool ok = X86_Run(state.get(), end, 64) && X86_GetEIP(state.get()) == end;
        block->Sentinel()->handler = handler;
        if (!ok)
            return false;
    }

    // A different state can still chain into the shared MMU's code cache.
    auto peer = state.Clone(true);
    state.reset();

    X86_ResetAllCodeCache(peer.get());
    const auto hits = X86_GetLinkedBlockHitCount();
    X86_SetEIP(peer.get(), code_address);
    return X86_Run(peer.get(), end, 64) && X86_RegRead(peer.get(), 0) == 14 &&
           X86_GetLinkedBlockHitCount() == hits + unsigned(enabled);
}

struct FaultData {
    bool write;
    unsigned count = 0;
    std::array<std::byte, 4096> page{};
};

int MapOnFault(EmuState* state, uint32_t address, int is_write, void* userdata) {
    auto& fault = *static_cast<FaultData*>(userdata);
    if (address != data_address || bool(is_write) != fault.write || fault.count++ != 0)
        return 0;
    if (!X86_MemMapHostPage(state, address, fault.page.data(), 3))
        return 0;
    if (!is_write) {
        constexpr uint8_t value[] = {7, 0, 0, 0};
        X86_MemWrite(state, address, value, sizeof(value));
    }
    return 1;
}

bool VerifyMemoryExit(bool enabled, bool write) {
    // With the data page initially absent, the first MOV must take the slow
    // path. A load restarts that slot. A store resumes at the following ADD.
    const uint8_t code[] = {uint8_t(write ? 0x89 : 0x8b), 0x01, 0x05, 3, 0, 0, 0};
    FaultData fault{write};
    auto state = LoadCode(code, sizeof(code));
    X86_RegWrite(state.get(), 0, 7);
    X86_RegWrite(state.get(), 1, data_address);
    X86_SetFaultCallback(state.get(), MapOnFault, &fault);
    const bool ran = X86_Run(state.get(), code_address + sizeof(code), 16);
    uint32_t stored = 0;
    X86_MemRead(state.get(), data_address, reinterpret_cast<uint8_t*>(&stored), sizeof(stored));
    const auto* compiled = FindCompiledBlock(state.get());
    if (compiled && X86_GetOpIdForHandler(reinterpret_cast<void*>(compiled->FirstOp()->handler)) != code[0])
        return false;
    return ran && fault.count == 1 && stored == 7 && X86_RegRead(state.get(), 0) == 10 &&
           X86_GetEIP(state.get()) == code_address + sizeof(code) && (compiled != nullptr) == enabled;
}

bool VerifyMovAddressOperands(bool enabled) {
    constexpr uint8_t code[] = {
        0x64, 0x67, 0x66, 0x8b, 0x40, 0x14, // MOV AX, FS:[BX+SI+0x14]
        0x64, 0x67, 0x66, 0x89, 0x40, 0x1c, // MOV FS:[BX+SI+0x1c], AX
        0x8b, 0x54, 0x8d, 0x20,             // MOV EDX, [EBP+ECX*4+0x20]
    };
    constexpr uint32_t ss_base = data_address + 4096;
    constexpr int fs_segment = 4;
    auto state = LoadCode(code, sizeof(code));
    state.MapPage(data_address, 3);
    state.MapPage(ss_base, 3);
    X86_SegBaseWrite(state.get(), fs_segment, data_address);
    X86_SegBaseWrite(state.get(), ss_segment, ss_base);
    X86_RegWrite(state.get(), 1, 3);
    X86_RegWrite(state.get(), 3, 0x7600fffd);
    X86_RegWrite(state.get(), 5, 0x40);
    X86_RegWrite(state.get(), 6, 0xe0000006);

    const uint8_t dword[] = {0x78, 0x56, 0x34, 0x12};
    X86_MemWrite(state.get(), ss_base + 0x6c, dword, sizeof(dword));
    const auto end = code_address + sizeof(code);
    for (const uint16_t word : {uint16_t{0xcdef}, uint16_t{0xabcd}}) {
        const uint8_t input[] = {uint8_t(word), uint8_t(word >> 8)};
        const uint8_t dest[] = {0x44, 0x33, 0x22, 0x11};
        X86_MemWrite(state.get(), data_address + 0x17, input, sizeof(input));
        X86_MemWrite(state.get(), data_address + 0x1f, dest, sizeof(dest));
        X86_SetEIP(state.get(), code_address);
        X86_RegWrite(state.get(), 0, 0x12340000);
        X86_RegWrite(state.get(), 2, 0);

        if (!X86_Run(state.get(), end, 16) || X86_GetEIP(state.get()) != end)
            return false;
        uint32_t stored = 0;
        X86_MemRead(state.get(), data_address + 0x1f, reinterpret_cast<uint8_t*>(&stored), sizeof(stored));
        if (X86_RegRead(state.get(), 0) != (0x12340000 | word) || X86_RegRead(state.get(), 2) != 0x12345678 ||
            stored != (0x11220000 | word) || HasCompiledEntry(state.get()) != enabled)
            return false;
    }
    return true;
}

bool VerifyStringAndLoopPrefixes(bool enabled) {
    constexpr uint8_t code[] = {
        0xf3, 0x66, 0x67, 0xab, // REP STOSW using CX and DI
        0x67, 0xe3, 2,          // JCXZ skips UD2
        0x0f, 0x0b,
    };
    auto state = LoadCode(code, sizeof(code));
    state.MapPage(data_address, 3);
    X86_SegBaseWrite(state.get(), 0, data_address);
    X86_RegWrite(state.get(), 0, 0xabcd1234);
    X86_RegWrite(state.get(), 1, 0xcafe0003);
    X86_RegWrite(state.get(), 7, 0xccdd0104);
    X86_SetEFLAGS(state.get(), X86_GetEFLAGS(state.get()) | 0x400);

    const auto end = code_address + sizeof(code);
    std::array<uint16_t, 3> words{};
    if (!X86_Run(state.get(), end, 16) || X86_GetEIP(state.get()) != end)
        return false;
    X86_MemRead(state.get(), data_address + 0x100, reinterpret_cast<uint8_t*>(words.data()), sizeof(words));
    return words == std::array<uint16_t, 3>{0x1234, 0x1234, 0x1234} && X86_RegRead(state.get(), 1) == 0xcafe0000 &&
           X86_RegRead(state.get(), 7) == 0xccdd00fe && HasCompiledEntry(state.get()) == enabled;
}

bool VerifyDirectBranch(bool enabled) {
    // MOV EAX, 2; CMP EAX, 2; JE over UD2.
    constexpr uint8_t code[] = {0xb8, 2, 0, 0, 0, 0x3d, 2, 0, 0, 0, 0x74, 2, 0x0f, 0x0b};
    auto state = LoadCode(code, sizeof(code));
    const auto end = code_address + sizeof(code);
    if (!X86_Run(state.get(), end, 16) || X86_GetEIP(state.get()) != end)
        return false;
    auto* block = FindCompiledBlock(state.get());
    return enabled ? block && block->inst_count() == 4 : block == nullptr;
}

bool VerifyRelocatedWordBranch(bool enabled) {
    // JMP rel16 with a negative displacement. The target wraps to 16 bits
    // even when the same machine code is used at a different guest address.
    constexpr uint8_t code[] = {0x66, 0xe9, 0xfb, 0xff};
    auto state = LoadCode(code, sizeof(code));
    constexpr uint32_t relocated = 0x13200;
    state.MapPage(relocated & ~0xfffu, 7);
    X86_MemWrite(state.get(), relocated, code, sizeof(code));
    fiberish::HandlerFunc entry = nullptr;
    for (auto start : {code_address, relocated}) {
        const auto target = (start - 1) & 0xffffu;
        X86_SetEIP(state.get(), start);
        if (!X86_Run(state.get(), start + sizeof(code), 1) || X86_GetEIP(state.get()) != target) {
            std::fprintf(stderr, "rel16 from %#x expected %#x got %#x fault %u\n", start, target,
                         X86_GetEIP(state.get()), X86_GetFaultVector(state.get()));
            return false;
        }
        const auto* block = FindCompiledBlock(state.get(), start);
        if (bool(block) != enabled || (block && entry && entry != block->entry))
            return false;
        if (block)
            entry = block->entry;
    }
    return true;
}

bool VerifyFlagConsumers(bool enabled) {
    constexpr uint8_t je[] = {0x85, 0xc0, 0x74, 5, 0xba, 5, 0, 0, 0}; // TEST EAX,EAX; JE end; MOV EDX,5
    constexpr uint8_t cmov[] = {0x85, 0xc0, 0x0f, 0x44, 0xd3};        // TEST EAX,EAX; CMOVZ EDX,EBX
    constexpr uint8_t stc[] = {0x85, 0xc0, 0xf9, 0x0f, 0x44, 0xd3};   // TEST EAX,EAX; STC; CMOVZ EDX,EBX
    constexpr uint8_t inc[] = {0x85, 0xc0, 0x41, 0x0f, 0x44, 0xd3};   // TEST EAX,EAX; INC ECX; CMOVZ EDX,EBX
    constexpr uint8_t cmp[] = {0x83, 0xf8, 0, 0x0f, 0x44, 0xd3};      // CMP EAX,0; CMOVZ EDX,EBX
    constexpr uint32_t status_flags = 0x8d5;
    constexpr uint32_t direction_flag = 0x400;
    constexpr uint32_t initial_flags = status_flags | direction_flag | 2;
    struct FlagCase {
        const char* name;
        std::span<const uint8_t> code;
        std::array<uint32_t, 2> edx;
        std::array<uint32_t, 2> flags;
    };
    const FlagCase cases[] = {
        {"TEST; JE", je, {5, 7}, {0x84, 0x44}},          {"TEST; CMOVZ", cmov, {7, 5}, {0x84, 0x44}},
        {"TEST; STC; CMOVZ", stc, {7, 5}, {0x85, 0x45}}, {"TEST; INC; CMOVZ", inc, {5, 7}, {0x54, 0}},
        {"CMP; CMOVZ", cmp, {7, 5}, {0x84, 0x44}},
    };
    for (const auto& [name, code, edx, flags] : cases) {
        for (const bool zero : {false, true}) {
            auto state = LoadCode(code.data(), code.size());
            const auto end = code_address + code.size();
            X86_RegWrite(state.get(), 0, zero ? 0 : 0x80000003);
            X86_RegWrite(state.get(), 1, zero ? 0 : UINT32_MAX);
            X86_RegWrite(state.get(), 2, 7);
            X86_RegWrite(state.get(), 3, 5);
            X86_SetEFLAGS(state.get(), initial_flags);
            // INC overwrites ZF while STC preserves it. Both results still
            // have to publish the full status flags for the next block.
            if (!X86_Run(state.get(), end, 16) || X86_GetEIP(state.get()) != end ||
                X86_RegRead(state.get(), 2) != edx[zero] ||
                (X86_GetEFLAGS(state.get()) & (status_flags | direction_flag)) != (flags[zero] | direction_flag) ||
                HasCompiledEntry(state.get()) != enabled) {
                std::fprintf(stderr, "%s (zero=%d): eip=%x edx=%x flags=%x compiled=%d\n", name, zero,
                             X86_GetEIP(state.get()), X86_RegRead(state.get(), 2), X86_GetEFLAGS(state.get()),
                             HasCompiledEntry(state.get()));
                return false;
            }
        }
    }

    // A faulting TEST leaves the input flags intact. A memory-source CMOV
    // must still fault on the source read when its condition is false.
    constexpr uint8_t faulting[][5] = {{0x85, 0x01, 0x0f, 0x44, 0xd3}, {0x85, 0xc0, 0x0f, 0x44, 0x11}};
    for (unsigned i = 0; i < std::size(faulting); ++i) {
        auto state = LoadCode(faulting[i], sizeof(faulting[i]));
        X86_RegWrite(state.get(), 0, 0x80000003);
        X86_RegWrite(state.get(), 1, data_address);
        X86_RegWrite(state.get(), 2, 7);
        X86_SetEFLAGS(state.get(), initial_flags);
        if (!X86_Run(state.get(), code_address + sizeof(faulting[i]), 16) || X86_GetFaultVector(state.get()) != 14 ||
            X86_GetFaultAddress(state.get()) != data_address || X86_GetEIP(state.get()) != code_address + i * 2 ||
            X86_RegRead(state.get(), 2) != 7 ||
            (X86_GetEFLAGS(state.get()) & (status_flags | direction_flag)) !=
                ((i ? 0x84 : status_flags) | direction_flag) ||
            HasCompiledEntry(state.get()) != enabled)
            return false;
    }
    return true;
}

bool VerifyRedecodeAcrossJump(bool enabled) {
    // MOVSX EDX, CX; NOP; JMP past UD2; ADD EDX, -1; LEA EAX, [EDX+8]; MOVZX ESI, AL.
    constexpr uint8_t code[] = {0x0f, 0xbf, 0xd1, 0x90, 0xeb, 2,    0x0f, 0x0b, 0x83,
                                0xc2, 0xff, 0x8d, 0x42, 8,    0x0f, 0xb6, 0xf0};
    auto state = LoadCode(code, sizeof(code));
    X86_MemProtect(state.get(), code_address, 4096, 4);
    X86_RegWrite(state.get(), 1, 0x80ff);
    const auto end = code_address + sizeof(code);
    if (!X86_Run(state.get(), end, 16) || X86_GetEIP(state.get()) != end ||
        X86_RegRead(state.get(), 0) != 0xffff8106u || X86_RegRead(state.get(), 2) != 0xffff80feu ||
        X86_RegRead(state.get(), 6) != 6)
        return false;
    auto* block = FindCompiledBlock(state.get());
    const auto* target = FindCompiledBlock(state.get(), code_address + 8);
    if (!enabled)
        return !block && !target;
    if (!block || block->inst_count() != 2 || block->GetOpLength(0) != 4 ||
        X86_GetOpIdForHandler(reinterpret_cast<void*>(block->FirstOp()->handler)) != 0x1bf || !target ||
        target->inst_count() != 3)
        return false;
    const int32_t opcodes[] = {0x83, 0x8d, 0x1b6};
    for (unsigned i = 0; i < std::size(opcodes); ++i) {
        if (X86_GetOpIdForHandler(reinterpret_cast<void*>(target->LogicalOp(i)->handler)) != opcodes[i])
            return false;
    }
    return true;
}

bool VerifyGroup1Registers(bool enabled) {
    constexpr uint8_t code[] = {
        0x80, 0xc4, 1,                      // ADD AH, 1
        0x82, 0xf4, 0x7f,                   // XOR AH, 0x7f (0x82 alias)
        0x81, 0xf8, 0xff, 0x80, 0x34, 0x12, // CMP EAX, 0x123480ff (CF = 0)
        0x83, 0xd0, 0xff,                   // ADC EAX, -1 (CF = 1)
        0x83, 0xd8, 0xff,                   // SBB EAX, -1 (input CF is live, output flags are dead)
        0x89, 0xc2,                         // MOV EDX, EAX
        0x66, 0x83, 0xe8, 0xff,             // SUB AX, -1
        0x81, 0xf8, 0xff, 0x80, 0x34, 0x12, // CMP EAX, 0x123480ff
    };
    auto state = LoadCode(code, sizeof(code));
    X86_RegWrite(state.get(), 0, 0x1234feff);
    const auto end = code_address + sizeof(code);
    if (!X86_Run(state.get(), end, 32) || X86_GetEIP(state.get()) != end || X86_RegRead(state.get(), 0) != 0x123480ff ||
        X86_RegRead(state.get(), 2) != 0x123480fe)
        return false;
    const auto* block = FindCompiledBlock(state.get());
    return enabled ? block && block->inst_count() == 8 : block == nullptr;
}

bool VerifyGroup1Memory(bool enabled) {
    // Restart the ADD on an unmapped read, then execute the following register
    // ADD. Exercise both the compact imm8 and the adjacent-slot fallback.
    constexpr uint32_t displacement = 0x1240;
    for (const auto imm : {uint8_t{0xff}, uint8_t{0xab}}) {
        const uint8_t code[] = {0x83, 0x81, 0x40, 0x12, 0, 0, imm, 0x83, 0xc0, 3};
        FaultData fault{false};
        auto state = LoadCode(code, sizeof(code));
        X86_RegWrite(state.get(), 1, data_address - displacement);
        X86_SetFaultCallback(state.get(), MapOnFault, &fault);
        const auto end = code_address + sizeof(code);
        if (!X86_Run(state.get(), end, 16) || X86_GetEIP(state.get()) != end || fault.count != 1 ||
            X86_RegRead(state.get(), 0) != 3)
            return false;
        uint32_t stored = 0;
        X86_MemRead(state.get(), data_address, reinterpret_cast<uint8_t*>(&stored), sizeof(stored));
        const auto* compiled = FindCompiledBlock(state.get());
        const unsigned slots = imm == 0xff ? 3 : 4;
        if (stored != uint32_t(7 + int8_t(imm)) ||
            (enabled ? !compiled || compiled->inst_count() != 2 || compiled->slot_count != slots : compiled != nullptr))
            return false;
    }
    return true;
}

bool VerifyGroup5ArithmeticAndPush(bool enabled) {
    constexpr uint8_t code[] = {
        0xff, 0xc0,             // INC EAX
        0xff, 0xc8,             // DEC EAX
        0xff, 0x01,             // INC dword [ECX]
        0x66, 0xff, 0x49, 4,    // DEC word [ECX+4]
        0x66, 0xff, 0x34, 0x24, // PUSH word [ESP]
        0xff, 0xf4,             // PUSH ESP
    };
    constexpr uint32_t ss_base = data_address + 4096;
    constexpr uint32_t initial_esp = 32;
    constexpr uint32_t stack_top = ss_base + initial_esp;
    constexpr uint32_t input[] = {0x7fffffff, 0x12340000};
    constexpr uint32_t stack_operand = 0x1234cdef;
    auto state = LoadCode(code, sizeof(code));
    state.MapPage(data_address, 3);
    state.MapPage(ss_base, 3);
    X86_SegBaseWrite(state.get(), ss_segment, ss_base);
    X86_MemWrite(state.get(), data_address, reinterpret_cast<const uint8_t*>(input), sizeof(input));
    X86_MemWrite(state.get(), stack_top, reinterpret_cast<const uint8_t*>(&stack_operand), sizeof(stack_operand));
    X86_RegWrite(state.get(), 0, 0x7fffffff);
    X86_RegWrite(state.get(), 1, data_address);
    X86_RegWrite(state.get(), 4, initial_esp);
    X86_SetEFLAGS(state.get(), X86_GetEFLAGS(state.get()) | 1);
    const auto end = code_address + sizeof(code);
    if (!X86_Run(state.get(), end, 16) || X86_GetEIP(state.get()) != end) {
        std::fprintf(stderr, "FF arithmetic/push: eip=%x esp=%x ss=%x fault=%d@%x\n", X86_GetEIP(state.get()),
                     X86_RegRead(state.get(), 4), X86_SegBaseRead(state.get(), ss_segment),
                     X86_GetFaultVector(state.get()), X86_GetFaultAddress(state.get()));
        return false;
    }
    uint32_t output[2]{};
    uint32_t pushed_esp = 0;
    uint16_t pushed_word = 0;
    X86_MemRead(state.get(), data_address, reinterpret_cast<uint8_t*>(output), sizeof(output));
    X86_MemRead(state.get(), stack_top - 6, reinterpret_cast<uint8_t*>(&pushed_esp), sizeof(pushed_esp));
    X86_MemRead(state.get(), stack_top - 2, reinterpret_cast<uint8_t*>(&pushed_word), sizeof(pushed_word));
    const bool ok = X86_RegRead(state.get(), 0) == 0x7fffffff && X86_RegRead(state.get(), 4) == initial_esp - 6 &&
                    output[0] == 0x80000000 && output[1] == 0x1234ffff && pushed_esp == initial_esp - 2 &&
                    pushed_word == 0xcdef && (X86_GetEFLAGS(state.get()) & 0x8d5) == 0x95 &&
                    HasCompiledEntry(state.get()) == enabled;
    if (!ok)
        std::fprintf(stderr,
                     "FF arithmetic/push: eax=%x esp=%x mem=%x,%x stack=%x,%x flags=%x compiled=%d expected=%d\n",
                     X86_RegRead(state.get(), 0), X86_RegRead(state.get(), 4), output[0], output[1], pushed_esp,
                     pushed_word, X86_GetEFLAGS(state.get()), HasCompiledEntry(state.get()), enabled);
    return ok;
}

bool VerifyGroup5IndirectBranches(bool enabled) {
    for (bool call : {false, true}) {
        for (bool memory : {false, true}) {
            for (bool word : {false, true}) {
                // FF /2 CALL or FF /4 JMP to EAX or [ECX]. A word target
                // and return address must each be truncated to 16 bits.
                const std::array<uint8_t, 3> code{0x66, 0xff, uint8_t((call ? 0x10 : 0x20) | (memory ? 0x01 : 0xc0))};
                const unsigned length = word ? 3 : 2;
                auto state = LoadCode(code.data() + (word ? 0 : 1), length);
                constexpr uint32_t ss_base = data_address + 4096;
                constexpr uint32_t initial_esp = 32;
                constexpr uint32_t stack_top = ss_base + initial_esp;
                state.MapPage(data_address, 3);
                state.MapPage(ss_base, 3);
                X86_SegBaseWrite(state.get(), ss_segment, ss_base);
                constexpr uint32_t untouched = 0x89abcdef;
                const unsigned stack_size = word ? 2 : 4;
                BasicBlock* entry = nullptr;
                for (uint32_t target : {0xabcd2345u, 0xbcde3456u, UINT32_MAX}) {
                    X86_SetEIP(state.get(), code_address);
                    X86_RegWrite(state.get(), 0, target);
                    X86_RegWrite(state.get(), 1, data_address);
                    X86_RegWrite(state.get(), 4, initial_esp);
                    X86_MemWrite(state.get(), data_address, reinterpret_cast<const uint8_t*>(&target), sizeof(target));
                    X86_MemWrite(state.get(), stack_top - 4, reinterpret_cast<const uint8_t*>(&untouched),
                                 sizeof(untouched));
                    const auto end = word ? uint16_t(target) : target;
                    if (!X86_Run(state.get(), 0, 1) || X86_GetEIP(state.get()) != end ||
                        X86_RegRead(state.get(), 4) != initial_esp - (call ? stack_size : 0)) {
                        std::fprintf(stderr, "FF indirect (call=%d memory=%d word=%d target=%x): eip=%x esp=%x\n", call,
                                     memory, word, target, X86_GetEIP(state.get()), X86_RegRead(state.get(), 4));
                        return false;
                    }
                    uint32_t stack_word = 0;
                    X86_MemRead(state.get(), stack_top - 4, reinterpret_cast<uint8_t*>(&stack_word),
                                sizeof(stack_word));
                    const uint32_t expected = !call  ? untouched
                                              : word ? (length << 16) | (untouched & 0xffff)
                                                     : code_address + length;
                    auto* block = FindCompiledBlock(state.get());
                    if (stack_word != expected || (block != nullptr) != enabled || (entry && block != entry)) {
                        std::fprintf(stderr,
                                     "FF indirect (call=%d memory=%d word=%d target=%x): stack=%x expected=%x "
                                     "compiled=%d expected=%d\n",
                                     call, memory, word, target, stack_word, expected, block != nullptr, enabled);
                        return false;
                    }
                    entry = block;
                }
            }
        }
    }
    return true;
}

bool VerifyGroup5Faults(bool enabled) {
    // A faulting Group 5 instruction preserves the previous INC's flags and
    // stops before the following flag producer, even for a register PUSH.
    constexpr uint8_t code[][4] = {
        {0x40, 0xff, 0x01, 0x42}, // INC dword [ECX] faults on its write
        {0x40, 0xff, 0x11, 0x42}, // CALL dword [ECX] faults on the stack write
        {0x40, 0xff, 0xf2, 0x42}, // PUSH EDX faults on the stack write
        {0x40, 0xff, 0x31, 0x42}, // PUSH dword [ECX] faults on the source read
    };
    constexpr uint32_t input = 0x7fffffff;
    constexpr uint32_t status_flags = 0x8d5;
    constexpr uint32_t flags_after_first_inc = 0x55;
    for (size_t i = 0; i < std::size(code); ++i) {
        const bool faults_on_stack_write = i == 1 || i == 2;
        const bool source_unmapped = i == 3;
        // End the actual indirect CALL block at the CALL.
        const unsigned size = i == 1 ? 3 : sizeof(code[i]);
        const uint32_t stack_page = data_address + (source_unmapped ? 4096 : 0);
        const uint32_t untouched = source_unmapped ? stack_page + 12 : data_address;
        auto state = LoadCode(code[i], size);
        state.MapPage(stack_page, 3);
        X86_MemWrite(state.get(), untouched, reinterpret_cast<const uint8_t*>(&input), sizeof(input));
        if (!source_unmapped)
            X86_MemProtect(state.get(), stack_page, 4096, 1);
        X86_RegWrite(state.get(), 0, 0xffffffff);
        X86_RegWrite(state.get(), 1, data_address);
        X86_RegWrite(state.get(), 4, stack_page + 16);
        X86_SetEFLAGS(state.get(), 0x883);
        if (!X86_Run(state.get(), code_address + size, 4) || X86_GetFaultVector(state.get()) != 14 ||
            X86_GetFaultAddress(state.get()) != data_address + (faults_on_stack_write ? 12 : 0) ||
            X86_GetEIP(state.get()) != code_address + 1 || X86_RegRead(state.get(), 0) != 0 ||
            X86_RegRead(state.get(), 2) != 0 || X86_RegRead(state.get(), 4) != stack_page + 16 ||
            (X86_GetEFLAGS(state.get()) & status_flags) != flags_after_first_inc ||
            HasCompiledEntry(state.get()) != enabled) {
            std::fprintf(stderr,
                         "FF fault (case=%zu): eip=%x eax=%x esp=%x flags=%x fault=%d@%x compiled=%d expected=%d\n", i,
                         X86_GetEIP(state.get()), X86_RegRead(state.get(), 0), X86_RegRead(state.get(), 4),
                         X86_GetEFLAGS(state.get()), X86_GetFaultVector(state.get()), X86_GetFaultAddress(state.get()),
                         HasCompiledEntry(state.get()), enabled);
            return false;
        }
        uint32_t value = 0;
        X86_MemRead(state.get(), untouched, reinterpret_cast<uint8_t*>(&value), sizeof(value));
        if (value != input) {
            std::fprintf(stderr, "FF fault (case=%zu): memory changed to %x\n", i, value);
            return false;
        }
    }
    return true;
}

bool VerifyShiftBitRegisters(bool enabled) {
    constexpr uint8_t code[] = {
        0xc0, 0xc0, 8,        // ROL AL, 8 (sets CF from the low bit)
        0xd0, 0xd4,           // RCL AH, 1 (sets CF)
        0xd2, 0xd8,           // RCR AL, CL (consumes CF)
        0x66, 0xd1, 0xf0,     // SAL AX, 1 (/6)
        0xc1, 0xe8, 1,        // SHR EAX, 1
        0x0f, 0xba, 0xe8, 31, // BTS EAX, 31
        0x0f, 0xa3, 0xc8,     // BT EAX, ECX
        0x0f, 0xbb, 0xc8,     // BTC EAX, ECX
        0x0f, 0xbd, 0xd0,     // BSR EDX, EAX
        0x0f, 0xbc, 0xd8,     // BSF EBX, EAX
        0x0f, 0xc8,           // BSWAP EAX
    };
    auto state = LoadCode(code, sizeof(code));
    X86_RegWrite(state.get(), 0, 0x12348002);
    X86_RegWrite(state.get(), 1, 1);
    X86_RegWrite(state.get(), 3, 0xff);
    X86_SetEFLAGS(state.get(), X86_GetEFLAGS(state.get()) | 1); // ROL AL, 8 must clear the incoming CF.
    const auto end = code_address + sizeof(code);
    if (!X86_Run(state.get(), end, 32) || X86_GetEIP(state.get()) != end || X86_RegRead(state.get(), 0) != 0x83001a89 ||
        X86_RegRead(state.get(), 2) != 31 || X86_RegRead(state.get(), 3) != 0 ||
        (X86_GetEFLAGS(state.get()) & 0x41) != 0)
        return false;
    const auto* block = FindCompiledBlock(state.get());
    return enabled ? block && block->inst_count() == 11 : block == nullptr;
}

bool VerifyTzcntPrefix(bool enabled) {
    // MOV EAX, 0; 16-bit TZCNT DX, AX. The F3 and 66 selectors compose.
    constexpr uint8_t code[] = {0xb8, 0, 0, 0, 0, 0x66, 0xf3, 0x0f, 0xbc, 0xd0};
    auto state = LoadCode(code, sizeof(code));
    const auto end = code_address + sizeof(code);
    return X86_Run(state.get(), end, 16) && X86_GetEIP(state.get()) == end && X86_RegRead(state.get(), 2) == 16 &&
           (X86_GetEFLAGS(state.get()) & 0x41) == 1 && HasCompiledEntry(state.get()) == enabled;
}

bool VerifyShiftBitMemory(bool enabled) {
    constexpr uint8_t code[] = {
        0xc1, 0x21, 32,         // SHL dword [ECX], 32 reads before checking the count.
        0x0f, 0xab, 0x11,       // BTS [ECX], EDX (index -1 addresses the previous byte).
        0x0f, 0xba, 0x29, 0xff, // BTS dword [ECX], 255 (wraps to bit 31).
    };
    FaultData fault{false};
    auto state = LoadCode(code, sizeof(code));
    state.MapPage(data_address - 4096, 3);
    X86_RegWrite(state.get(), 1, data_address);
    X86_RegWrite(state.get(), 2, 0xffffffff);
    X86_SetFaultCallback(state.get(), MapOnFault, &fault);
    const auto end = code_address + sizeof(code);
    if (!X86_Run(state.get(), end, 32) || X86_GetEIP(state.get()) != end || fault.count != 1)
        return false;
    uint32_t word = 0;
    uint8_t previous = 0;
    X86_MemRead(state.get(), data_address, reinterpret_cast<uint8_t*>(&word), sizeof(word));
    X86_MemRead(state.get(), data_address - 1, &previous, sizeof(previous));
    return word == 0x80000007 && previous == 0x80 && HasCompiledEntry(state.get()) == enabled;
}

bool VerifyExtendedInteger(bool enabled) {
    constexpr uint8_t code[] = {
        0x66, 0x99,                         // CWD clears DX and preserves the upper half of EDX
        0x69, 0xc0, 0xfe, 0xff, 0xff, 0xff, // IMUL EAX, EAX, -2
        0x0f, 0xa4, 0xc8, 4,                // SHLD EAX, ECX, 4
        0x0f, 0x9c, 0xc2,                   // SETL DL
    };
    auto state = LoadCode(code, sizeof(code));
    X86_RegWrite(state.get(), 0, 3);
    X86_RegWrite(state.get(), 1, 0xf0000000);
    X86_RegWrite(state.get(), 2, 0x1234ffff);
    const auto end = code_address + sizeof(code);
    return X86_Run(state.get(), end, 16) && X86_GetEIP(state.get()) == end &&
           X86_RegRead(state.get(), 0) == 0xffffffaf && X86_RegRead(state.get(), 2) == 0x12340001 &&
           HasCompiledEntry(state.get()) == enabled;
}

bool VerifyVectorPrefixRouting(bool enabled) {
    constexpr uint8_t code[] = {
        0x66, 0x0f, 0xef, 0xc0, // PXOR XMM0, XMM0
        0x66, 0x0f, 0x6e, 0xc8, // MOVD XMM1, EAX
        0x66, 0x0f, 0xfe, 0xc1, // PADDD XMM0, XMM1
        0x0f, 0xef, 0xc0,       // PXOR MM0, MM0 (must leave XMM0 alone)
        0x66, 0x0f, 0x7e, 0xc2, // MOVD EDX, XMM0
    };
    auto state = LoadCode(code, sizeof(code));
    X86_RegWrite(state.get(), 0, 0x12345678);
    const auto end = code_address + sizeof(code);
    return X86_Run(state.get(), end, 16) && X86_GetEIP(state.get()) == end &&
           X86_RegRead(state.get(), 2) == 0x12345678 && HasCompiledEntry(state.get()) == enabled;
}

bool VerifySseArithmeticPrefixes(bool enabled) {
    const auto run = [enabled]<class T, size_t N>(uint8_t prefix, const std::array<T, N>& lhs,
                                                  const std::array<T, N>& rhs, bool scalar) {
        const uint8_t code[] = {prefix, 0x0f, 0x58, 0xc1}; // ADDPS, ADDPD, ADDSS or ADDSD
        const unsigned offset = prefix == 0;
        auto state = LoadCode(code + offset, sizeof(code) - offset);
        X86_WriteXMM(state.get(), 0, reinterpret_cast<const uint8_t*>(lhs.data()));
        X86_WriteXMM(state.get(), 1, reinterpret_cast<const uint8_t*>(rhs.data()));
        auto expected = lhs;
        for (unsigned i = 0; i < (scalar ? 1 : N); ++i)
            expected[i] += rhs[i];

        const auto end = code_address + sizeof(code) - offset;
        std::array<T, N> result{};
        if (!X86_Run(state.get(), end, 16) || X86_GetEIP(state.get()) != end)
            return false;
        X86_ReadXMM(state.get(), 0, reinterpret_cast<uint8_t*>(result.data()));
        return result == expected && HasCompiledEntry(state.get()) == enabled;
    };
    constexpr std::array<float, 4> f1{1, 2, 3, 4}, f2{10, 20, 30, 40};
    constexpr std::array<double, 2> d1{1, 2}, d2{10, 20};
    return run(0, f1, f2, false) && run(0x66, d1, d2, false) && run(0xf3, f1, f2, true) && run(0xf2, d1, d2, true);
}

bool VerifyX87Helpers(bool enabled) {
    constexpr uint8_t code[] = {
        0xd9, 0xe8, // FLD1
        0xd9, 0xe8, // FLD1
        0xde, 0xc1, // FADDP ST(1), ST(0)
        0xd9, 0x19, // FSTP dword [ECX]
    };
    FaultData fault{true};
    auto state = LoadCode(code, sizeof(code));
    X86_SetFaultCallback(state.get(), MapOnFault, &fault);
    X86_RegWrite(state.get(), 1, data_address);
    const auto end = code_address + sizeof(code);
    if (!X86_Run(state.get(), end, 16) || X86_GetEIP(state.get()) != end || fault.count != 1)
        return false;
    uint32_t value = 0;
    X86_MemRead(state.get(), data_address, reinterpret_cast<uint8_t*>(&value), sizeof(value));
    return value == 0x40000000 && HasCompiledEntry(state.get()) == enabled;
}

bool VerifyTwoSlotX87Prefixes(bool enabled) {
    constexpr uint8_t code[] = {
        0x81, 0x42, 0x34, 0x78, 0x56, 0x34, 0x12, // ADD dword [EDX+0x34], 0x12345678 uses two slots
        0x66, 0xd9, 0x72, 0x50,                   // FNSTENV m14byte [EDX+0x50]
    };
    auto state = LoadCode(code, sizeof(code));
    state.MapPage(data_address, 3);
    X86_RegWrite(state.get(), 2, data_address);
    std::array<uint8_t, 28> environment;
    environment.fill(0xa5);
    X86_MemWrite(state.get(), data_address + 0x50, environment.data(), environment.size());

    const auto end = code_address + sizeof(code);
    if (!X86_Run(state.get(), end, 16) || X86_GetEIP(state.get()) != end || HasCompiledEntry(state.get()) != enabled)
        return false;
    uint32_t value = 0;
    X86_MemRead(state.get(), data_address + 0x34, reinterpret_cast<uint8_t*>(&value), sizeof(value));
    X86_MemRead(state.get(), data_address + 0x50, environment.data(), environment.size());
    return value == 0x12345678 && environment[0] == 0x7f && environment[1] == 0x03 &&
           std::ranges::all_of(std::span(environment).subspan(14), [](auto byte) { return byte == 0xa5; });
}

bool VerifyStackWidths(bool enabled) {
    constexpr uint8_t code[] = {0x66, 0x50, 0x66, 0x5a}; // PUSH AX; POP DX
    auto state = LoadCode(code, sizeof(code));
    state.MapPage(data_address, 3);
    X86_RegWrite(state.get(), 0, 0x89abcdef);
    X86_RegWrite(state.get(), 2, 0x12340000);
    X86_RegWrite(state.get(), 4, data_address + 32);
    const auto end = code_address + sizeof(code);
    return X86_Run(state.get(), end, 16) && X86_GetEIP(state.get()) == end &&
           X86_RegRead(state.get(), 2) == 0x1234cdef && X86_RegRead(state.get(), 4) == data_address + 32 &&
           HasCompiledEntry(state.get()) == enabled;
}

bool VerifyStackReplay(bool enabled) {
    constexpr uint8_t code[] = {0x66, 0x9c, 0x66, 0x58}; // PUSHF word; POP AX
    FaultData fault{true};
    auto state = LoadCode(code, sizeof(code));
    X86_RegWrite(state.get(), 0, 0x12340000);
    X86_RegWrite(state.get(), 4, data_address + 2);
    X86_SetEFLAGS(state.get(), 0x203);
    X86_SetFaultCallback(state.get(), MapOnFault, &fault);
    const auto end = code_address + sizeof(code);
    return X86_Run(state.get(), end, 16) && X86_GetEIP(state.get()) == end && fault.count == 1 &&
           X86_RegRead(state.get(), 0) == 0x12340203 && X86_RegRead(state.get(), 4) == data_address + 2 &&
           HasCompiledEntry(state.get()) == enabled;
}

bool VerifyCallReturn(bool enabled) {
    constexpr uint8_t code[] = {
        0xe8, 2,  0, 0, 0, // CALL callee
        0xeb, 6,           // JMP end
        0xb8, 42, 0, 0, 0, // MOV EAX, 42
        0xc3,              // RET
    };
    auto state = LoadCode(code, sizeof(code));
    state.MapPage(data_address, 3);
    X86_RegWrite(state.get(), 4, data_address + 32);
    const auto end = code_address + sizeof(code);
    return X86_Run(state.get(), end, 16) && X86_GetEIP(state.get()) == end && X86_RegRead(state.get(), 0) == 42 &&
           X86_RegRead(state.get(), 4) == data_address + 32 && HasCompiledEntry(state.get()) == enabled;
}

bool VerifyPolymorphicIndirectLinks() {
    // Group 5 uses the sentinel link, RET uses its own slot, and RET imm16
    // keeps the immediate in the first slot and the link in the second.
    constexpr std::array<std::array<uint8_t, 3>, 3> sources{{{0xff, 0xe0}, {0xc3}, {0xc2, 4, 0}}};
    constexpr std::array lengths{2u, 1u, 3u};
    constexpr uint32_t first = code_address + 0x3000;
    constexpr uint32_t second = code_address + 0x8000;
    constexpr uint32_t collision = first + 0x100000;
    constexpr uint32_t stack = data_address + 32;

    for (size_t form = 0; form < sources.size(); ++form) {
        auto state = LoadCode(sources[form].data(), lengths[form]);
        state.MapPage(data_address, 3);
        const auto add_target = [&](uint32_t target, uint8_t output) {
            state.MapPage(target, 7);
            const uint8_t code[]{0xb9, output, 0, 0, 0}; // MOV ECX, output
            X86_MemWrite(state.get(), target, code, sizeof(code));
            X86_SetEIP(state.get(), target);
            return X86_Run(state.get(), target + sizeof(code), 1) && X86_RegRead(state.get(), 1) == output;
        };
        const auto run_source = [&](uint32_t target, uint32_t output) {
            X86_SetEIP(state.get(), code_address);
            X86_RegWrite(state.get(), 0, target);
            X86_RegWrite(state.get(), 1, 0);
            X86_RegWrite(state.get(), 4, stack);
            X86_MemWrite(state.get(), stack, reinterpret_cast<const uint8_t*>(&target), sizeof(target));
            const uint32_t expected_esp = stack + (form == 0 ? 0 : form == 1 ? 4 : 8);
            return X86_Run(state.get(), target + 5, 2) && X86_GetEIP(state.get()) == target + 5 &&
                   X86_RegRead(state.get(), 1) == output && X86_RegRead(state.get(), 4) == expected_esp;
        };
        const auto linked_target = [&] {
            std::vector<BasicBlock*> blocks(X86_GetBlockCount(state.get()));
            X86_GetBlockList(state.get(), blocks.data(), blocks.size());
            for (auto* block : blocks) {
                if (!block->MatchesChainTarget(code_address))
                    continue;
                auto* link = form == 0 ? block->Sentinel() : block->FirstOp() + (form == 2);
                return link->LoadBlockLink()->start_eip();
            }
            return uint32_t{0};
        };

        if (!add_target(first, 11) || !add_target(second, 22) || !add_target(collision, 33) || !run_source(first, 11) ||
            !run_source(second, 22) || linked_target() != second || !run_source(first, 11) ||
            linked_target() != second || !run_source(collision, 33) || !run_source(first, 11) ||
            linked_target() != first)
            return false;

        // Remapping a cached target must invalidate the IBTC hit while the
        // old decoded block is still allocated.
        if (!run_source(second, 22) || linked_target() != first)
            return false;
        X86_MemUnmap(state.get(), second, 4096);
        if (!add_target(second, 44) || !run_source(second, 44) || linked_target() != second)
            return false;

        X86_ResetAllCodeCache(state.get());
        if (!run_source(first, 11) || !run_source(second, 44))
            return false;
    }
    return true;
}

bool VerifyTsc(bool enabled) {
    constexpr uint8_t code[] = {0x0f, 0x31, 0x89, 0xc3, 0x0f, 0x31}; // RDTSC; MOV EBX, EAX; RDTSC
    for (int mode = 0; mode < 2; ++mode) {
        auto state = LoadCode(code, sizeof(code));
        X86_SetTscMode(state.get(), mode);
        X86_SetTscOffset(state.get(), 0x200000010ull);
        X86_SetTscFrequency(state.get(), 0); // Real-time mode yields the offset regardless of elapsed time.
        const auto end = code_address + sizeof(code);
        if (!X86_Run(state.get(), end, 16) || X86_RegRead(state.get(), 3) != 16 ||
            X86_RegRead(state.get(), 0) != uint32_t(mode ? 16 : 1016) || X86_RegRead(state.get(), 2) != 2 ||
            HasCompiledEntry(state.get()) != enabled)
            return false;
    }
    return true;
}

bool VerifyBranchBeforeUncompiledSuffix(bool enabled) {
    constexpr uint32_t target = code_address + 0x40;
    constexpr uint32_t end = code_address + 0x80;
    constexpr uint8_t prefix[] = {0x83, 0xfa, 1, 0x74, 59}; // CMP EDX,1; JE target
    constexpr uint8_t locked[] = {0xf0, 0x83, 0x0e, 0};     // LOCK OR dword [ESI],0
    constexpr uint8_t target_code[] = {0x43, 0xeb, 61};     // INC EBX; JMP end
    std::array states{State{nullptr}, State{nullptr}};
    for (size_t i = 0; i < states.size(); ++i) {
        std::array<uint8_t, 4096> bytes{};
        auto after_lock = std::ranges::copy(locked, std::ranges::copy(prefix, bytes.begin()).out).out;
        if (i)
            *after_lock++ = 0x45; // INC EBP gives the same cached prefix a different decoded block budget.
        *after_lock++ = 0xeb;
        *after_lock = static_cast<uint8_t>(-(after_lock - bytes.begin() + 1));
        std::ranges::copy(target_code, bytes.begin() + (target - code_address));
        auto& state = states[i];
        state = LoadCode(bytes.data(), bytes.size());
        auto* cpu = state.get();
        X86_RegWrite(cpu, 2, 1);
        for (int warm = 0; warm < 5; ++warm) {
            X86_SetEIP(cpu, code_address);
            if (!X86_Run(cpu, 0, 2) || X86_GetEIP(cpu) != target) {
                std::fprintf(stderr, "Branch before native suffix %zu, warm %d: EIP=%x\n", i, warm, X86_GetEIP(cpu));
                return false;
            }
        }
        const auto* block = FindCompiledBlock(cpu);
        if (enabled != bool(block) || (block && block->inst_count() != 4 + i)) {
            std::fprintf(stderr, "Branch before native suffix %zu: compiled=%d, count=%u\n", i, block != nullptr,
                         block ? block->inst_count() : 0);
            return false;
        }
        X86_SetEIP(cpu, code_address);
        if (!X86_Run(cpu, 0, 3) || X86_GetEIP(cpu) != end || X86_RegRead(cpu, 3) != 1) {
            std::fprintf(stderr, "Branch before native suffix %zu: EIP=%x, EBX=%u\n", i, X86_GetEIP(cpu),
                         X86_RegRead(cpu, 3));
            return false;
        }
    }
    return true;
}

bool VerifySamePage(bool enabled) {
    constexpr uint8_t code[] = {0xb8, 7, 0, 0, 0, 0x05, 3, 0, 0, 0}; // MOV EAX,7; ADD EAX,3
    constexpr uint32_t neighbor = code_address + 32;
    auto state = LoadCode(code, sizeof(code));
    auto* cpu = state.get();
    X86_MemWrite(cpu, neighbor, code, sizeof(code));
    X86_MemProtect(cpu, code_address, 4096, 5);
    const auto run = [&](uint32_t start, uint32_t value) {
        X86_SetEIP(cpu, start);
        return X86_Run(cpu, start + sizeof(code), 16) && X86_RegRead(cpu, 0) == value;
    };
    const auto page_hits = X86_GetLinkedPageRegionHitCount();
    if (!run(code_address, 10) || !run(neighbor, 10) ||
        X86_GetLinkedPageRegionHitCount() != page_hits + unsigned(enabled))
        return false;
    if (!enabled)
        return true;

    // A changed instruction must go through scalar dispatch until its recipe
    // matches again, even when the shared page contained installed entries.
    X86_MemProtect(cpu, code_address, 4096, 7);
    constexpr uint8_t changed = 16;
    X86_MemWrite(cpu, code_address + 1, &changed, 1);
    X86_MemProtect(cpu, code_address, 4096, 5);
    const auto hits = X86_GetLinkedBlockHitCount();
    return run(code_address, 19) && X86_GetLinkedBlockHitCount() == hits && !HasCompiledEntry(cpu);
}

} // namespace

int main(int argc, char** argv) {
    FkTlbBootstrap();
    const bool enabled = argc == 2 && std::string_view(argv[1]) == "linked";
    const bool recording = argc == 3 && std::string_view(argv[1]) == "profile";
    if (argc != 1 && !enabled && !recording)
        return 2;
    std::unique_ptr<X86_RunContext, decltype(&X86_DestroyRun)> run(nullptr, X86_DestroyRun);
    char error[512]{};
    if (recording) {
        auto options = std::string("WeightedProfilePath=") + argv[2];
        constexpr char extra[] = "\0WeightedProfileSamePage=on\0JitHotThreshold=1";
        options.append(extra, sizeof(extra));
        run.reset(X86_CreateRun(options.data(), options.size(), error, sizeof(error)));
        if (!run) {
            std::fprintf(stderr, "%s\n", error);
            return 1;
        }
        profile_run = run.get();
    }

    const auto check = [](const char* test, bool passed) {
        if (!passed)
            std::fprintf(stderr, "%s failed\n", test);
        return passed;
    };
    bool ok = true;
    ok &= check("LongBlock", VerifyLongBlock(enabled));
    ok &= check("MemoryExit", VerifyMemoryExit(enabled, false));
    ok &= check("MemoryExit", VerifyMemoryExit(enabled, true));
    ok &= check("MovAddressOperands", VerifyMovAddressOperands(enabled));
    ok &= check("DirectBranch", VerifyDirectBranch(enabled));
    ok &= check("RelocatedWordBranch", VerifyRelocatedWordBranch(enabled));
    ok &= check("StringAndLoopPrefixes", VerifyStringAndLoopPrefixes(enabled));
    ok &= check("FlagConsumers", VerifyFlagConsumers(enabled));
    ok &= check("RedecodeAcrossJump", VerifyRedecodeAcrossJump(enabled));
    ok &= check("Group1Registers", VerifyGroup1Registers(enabled));
    ok &= check("Group1Memory", VerifyGroup1Memory(enabled));
    ok &= check("Group5ArithmeticAndPush", VerifyGroup5ArithmeticAndPush(enabled));
    ok &= check("Group5IndirectBranches", VerifyGroup5IndirectBranches(enabled));
    ok &= check("Group5Faults", VerifyGroup5Faults(enabled));
    ok &= check("ShiftBitRegisters", VerifyShiftBitRegisters(enabled));
    ok &= check("TzcntPrefix", VerifyTzcntPrefix(enabled));
    ok &= check("ShiftBitMemory", VerifyShiftBitMemory(enabled));
    ok &= check("ExtendedInteger", VerifyExtendedInteger(enabled));
    ok &= check("VectorPrefixRouting", VerifyVectorPrefixRouting(enabled));
    ok &= check("SseArithmeticPrefixes", VerifySseArithmeticPrefixes(enabled));
    ok &= check("X87Helpers", VerifyX87Helpers(enabled));
    ok &= check("TwoSlotX87Prefixes", VerifyTwoSlotX87Prefixes(enabled));
    ok &= check("StackWidths", VerifyStackWidths(enabled));
    ok &= check("StackReplay", VerifyStackReplay(enabled));
    ok &= check("CallReturn", VerifyCallReturn(enabled));
    ok &= check("PolymorphicIndirectLinks", VerifyPolymorphicIndirectLinks());
    ok &= check("Tsc", VerifyTsc(enabled));
    ok &= check("BranchBeforeUncompiledSuffix", VerifyBranchBeforeUncompiledSuffix(enabled));
    ok &= check("SamePage", VerifySamePage(enabled));
    if (recording && !X86_FinishRun(run.get(), error, sizeof(error))) {
        std::fprintf(stderr, "%s\n", error);
        ok = false;
    }
    return ok ? 0 : 1;
}
