#undef NDEBUG
#include <algorithm>
#include <array>
#include <bit>
#include <cassert>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string_view>
#include <thread>

#include "aarch64/dispatch.h"
#include "aarch64/integer.h"
#include "bindings.h"
#include "state.h"

namespace {
using namespace fiberish::aarch64;
using namespace fiberish::aarch64::detail;
using ArmBlock = fiberish::aarch64::detail::BasicBlock;

constexpr uint64_t Pc = 0x35'0040'0000;
constexpr uint64_t Alias = 0x72'0040'0000;
constexpr uint64_t Data = (1ull << 39) - PageBytes;

template <size_t N>
void Put(uint8_t* here, const std::array<uint32_t, N>& words) {
    std::memcpy(here, words.data(), sizeof(words));
}

void Run(EmuState* state, uint64_t pc, uint64_t budget) {
    AArch64_RegWrite(state, 32, pc);
    assert(AArch64_Run(state, 0, budget, 0));
}

void RunSolo(EmuState* state, uint64_t pc, uint64_t budget) {
    AArch64_RegWrite(state, 32, pc);
    assert(AArch64_RunSliceWithMemoryMode(state, budget, 0, 0));
}

ArmBlock* Lookup(EmuState* state, uint64_t pc, const uint8_t* code) {
    return state->mmu.lookup_arm_block(pc, code);
}

uint64_t& BranchLink(const ArmBlock& block) {
    for (const auto* op = block.FirstOp(); op != block.Sentinel(); op = op->NextOp())
        if (op->Has(HasBranchLink))
            return GetExtraOperands(*op).secondary;
    std::abort();
}

void WaitForJit(EmuState* state, uint64_t pc, unsigned budget, const uint8_t* code, unsigned minimum_size,
                bool solo = false) {
    const auto timeout = std::chrono::steady_clock::now() + std::chrono::seconds(10);
    do {
        AArch64_RegWrite(state, 0, 64);
        if (solo)
            RunSolo(state, pc, budget);
        else
            Run(state, pc, budget);
        const auto* block = Lookup(state, pc, code);
        if (block && block->header.entry != block->FirstOp()->handler) {
            if (minimum_size == 1)
                return;
            const auto* installed = static_cast<const fiberish::mem::PageRegion<ArmBlock>*>(block->RegionContext());
            if (installed && installed->count >= minimum_size && installed->guest_page == (pc & ~PageMask))
                return;
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(2));
    } while (std::chrono::steady_clock::now() < timeout);
    const auto* block = Lookup(state, pc, code);
    std::fprintf(stderr, "JIT pc=0x%llx, compiled=%d, expected at least %u members\n",
                 static_cast<unsigned long long>(pc), block && block->header.entry != block->FirstOp()->handler,
                 minimum_size);
    assert(false && "LLVM did not install the expected A64 entry");
}

void CheckLoop(EmuState* state, bool region) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    const std::array loop{0x91000421u,  // add x1, x1, #1
                          0xb0000005u,  // adrp x5, next page
                          0xd503201fu,  // nop, folded in the decoder
                          0x14000001u,  // b .+4
                          0xf1000400u,  // subs x0, x0, #1
                          0x54ffff61u,  // b.ne .-20
                          0x14000000u}; // b .
    Put(code.data(), loop);
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, Alias, code.data(), 5));
    WaitForJit(state, Pc, 32, code.data(), region ? 2 : 1);
    const auto* first = Lookup(state, Pc, code.data());
    const auto* second = Lookup(state, Pc + 16, code.data());
    assert(first && second && !first->HasSentinel() && !second->HasSentinel());
    if (region) {
        assert(first->header.entry != second->header.entry);
        assert(first->RegionContext() == second->RegionContext());
        for (const auto* member : {first, second})
            BranchLink(*member) = BlockLink(&ArmBlock::Invalid);
    }
    AArch64_RegWrite(state, 0, 3);
    AArch64_RegWrite(state, 1, 0);
    Run(state, Pc, 18);
    assert(AArch64_RegRead(state, 0) == 0 && AArch64_RegRead(state, 1) == 3);
    assert(AArch64_RegRead(state, 32) == Pc + 24);
    assert(AArch64_RegRead(state, 5) == Pc + PageBytes);
    assert(state->arm->nzcv == 0x60000000);
    if (region) {
        // The loop stays in JIT code, leaving the interpreter links empty.
        for (auto* member : {first, second})
            assert(!LoadBlockLink(BranchLink(*member))->IsValid());
    }

    AArch64_RegWrite(state, 0, 2);
    Run(state, Pc, 5);
    assert(AArch64_RegRead(state, 0) == 1 && AArch64_RegRead(state, 32) == Pc + 20);
    assert(state->arm->nzcv == 0x20000000);

    WaitForJit(state, Alias, 32, code.data(), region ? 2 : 1);
    const auto* alias = Lookup(state, Alias, code.data());
    assert(alias->header.entry == first->header.entry);
    if (region)
        assert(alias->RegionContext() && alias->RegionContext() != first->RegionContext());
    assert(AArch64_RegRead(state, 5) == Alias + PageBytes);
    // The host changed an instruction through an alias and then flushed it,
    // as the managed MMU does for out-of-band writes.
    const auto* context = static_cast<const fiberish::mem::PageRegion<ArmBlock>*>(first->RegionContext());
    const auto revision = first->invalidation_revision;
    const auto stamp = state->mmu.arm_page_region_stamp(Pc);
    using RegionEntry = fiberish::mem::CodeCacheState::ArmBlocks::RegionEntry;
    std::array<RegionEntry, 2> old_entries{};
    if (region) {
        old_entries[0] = {Pc, context->members[0], revision, first->header.entry};
        old_entries[1] = {Pc + 16, context->members[1], second->invalidation_revision, second->header.entry};
    }
    Put(code.data(), std::array{0x91000821u}); // add x1, x1, #2
    AArch64_ResetCodeCacheByRange(state, Alias, 4);
    assert(!first->IsValid() && first->invalidation_revision != revision);
    if (region) {
        for (const auto* member : {first, second, alias})
            assert(member->header.entry == member->FirstOp()->handler);
    }
    assert(!first->RegionContext() && !second->RegionContext() && !alias->RegionContext());
    if (region)
        assert(stamp && !state->mmu.publish_arm_page_region(*stamp, old_entries));
    AArch64_RegWrite(state, 0, 3);
    AArch64_RegWrite(state, 1, 0);
    Run(state, Pc, 18);
    assert(AArch64_RegRead(state, 1) == 6);
    AArch64_MemUnmap(state, Alias, PageBytes);
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckMultiplePageRegions() {
    using namespace std::string_view_literals;
    constexpr auto options = "JitMode=region\0JitHotThreshold=8\0"sv;
    char error[256]{};
    auto* run = X86_CreateRun(options.data(), options.size(), error, sizeof(error));
    assert(run);
    auto* state = X86_CreateForRun(run);
    assert(state);
    AArch64_Reset(state);
    using Region = fiberish::mem::PageRegion<ArmBlock>;
    constexpr unsigned blocks = Region::MaxMembers + 2;
    constexpr unsigned stride = 8;
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    for (unsigned i = 0; i < blocks; ++i) {
        const auto imm = (i + 1 == blocks ? 1 - 2 * blocks : 1) & 0x03ffffffu;
        Put(code.data() + stride * i, std::array{0x91000421u, 0x14000000u | imm}); // add x1, x1, #1; b
    }
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, Alias, code.data(), 5));

    const auto install = [&](uint64_t page) {
        for (unsigned i = 0; i < blocks; ++i)
            Run(state, page + stride * i, 2);
        WaitForJit(state, page, 2, code.data(), Region::MaxMembers);
        const auto* first = Lookup(state, page, code.data());
        const auto* first_region = static_cast<const Region*>(first->RegionContext());
        const auto first_entry = first->header.entry;
        assert(first_region->count == Region::MaxMembers);
        auto second_pc = page;
        while (Lookup(state, second_pc, code.data())->RegionContext() == first_region)
            second_pc += stride;
        WaitForJit(state, second_pc, 2, code.data(), 2);
        const auto* second_region = static_cast<const Region*>(Lookup(state, second_pc, code.data())->RegionContext());
        assert(first->RegionContext() == first_region && first->header.entry == first_entry);
        assert(second_region != first_region && second_region->count == blocks - Region::MaxMembers);
        std::array<ArmBlock*, blocks> members{};
        for (unsigned i = 0; i < blocks; ++i) {
            members[i] = Lookup(state, page + stride * i, code.data());
            assert(members[i]->RegionContext() == first_region || members[i]->RegionContext() == second_region);
        }
        return members;
    };
    const auto members = install(Pc);
    // Decoding the branch in isolation creates an unowned block within an installed member's range.
    const auto stamp = state->mmu.arm_page_region_stamp(Pc);
    using Entry = fiberish::mem::CodeCacheState::ArmBlocks::RegionEntry;
    const auto entry = [](ArmBlock* block) {
        return Entry{block->start_pc(), block, block->invalidation_revision, block->header.entry};
    };
    const std::array installed{entry(members[0]), entry(members[1])};
    assert(stamp && !state->mmu.publish_arm_page_region(*stamp, installed));
    std::array<Entry, 2> overlapping{};
    for (unsigned i = 0; i < overlapping.size(); ++i) {
        const auto pc = Pc + stride * i + 4;
        Run(state, pc, 1);
        auto* block = Lookup(state, pc, code.data());
        assert(block && block->HasRegionContext() && !block->RegionContext());
        overlapping[i] = entry(block);
    }
    assert(!state->mmu.publish_arm_page_region(*stamp, overlapping));
    const auto aliases = install(Alias);
    AArch64_RegWrite(state, 1, 0);
    Run(state, Pc, 2 * blocks);
    assert(AArch64_RegRead(state, 1) == blocks && AArch64_RegRead(state, 32) == Pc);

    AArch64_MemProtect(state, Alias, PageBytes, 7);
    for (const auto& page : {members, aliases}) {
        for (const auto* member : page)
            assert(!member->IsValid() && !member->RegionContext() &&
                   member->header.entry == member->FirstOp()->handler);
    }
    X86_Destroy(state);
    X86_DestroyRun(run);
}

void CheckRegionInstructionLimit() {
    using namespace std::string_view_literals;
    constexpr auto options = "JitMode=region\0JitHotThreshold=8\0"sv;
    char error[256]{};
    auto* run = X86_CreateRun(options.data(), options.size(), error, sizeof(error));
    assert(run);
    auto* state = X86_CreateForRun(run);
    assert(state);
    AArch64_Reset(state);

    constexpr unsigned instructions = 32;
    constexpr unsigned block_bytes = instructions * sizeof(uint32_t);
    constexpr unsigned blocks = 4;
    constexpr unsigned start_offset = PageBytes - blocks * block_bytes;
    constexpr uint64_t start = Pc + start_offset;
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    alignas(PageBytes) std::array<uint8_t, PageBytes> continuation{};

    std::array<uint32_t, instructions> member;
    member.fill(0x91000421u);       // add x1, x1, #1
    member.back() = 0x14000001u;   // b .+4
    for (unsigned i = 0; i < blocks; ++i)
        Put(code.data() + start_offset + i * block_bytes, member);
    constexpr uint32_t displacement = uint32_t(0) - (blocks * instructions + 1);
    Put(continuation.data(), std::array{0x91000421u, 0x14000000u | (displacement & 0x03ffffffu)});

    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, Pc + PageBytes, continuation.data(), 5));
    for (unsigned i = 0; i < blocks; ++i)
        Run(state, start + i * block_bytes, instructions);
    WaitForJit(state, start, instructions, code.data(), 3);
    const auto* first = Lookup(state, start, code.data());
    const auto* region = static_cast<const fiberish::mem::PageRegion<ArmBlock>*>(first->RegionContext());
    assert(region->count == 3);
    for (unsigned i = 0; i < region->count; ++i)
        assert(region->members[i] == Lookup(state, start + i * block_bytes, code.data()));
    assert(!Lookup(state, start + 3 * block_bytes, code.data())->RegionContext());

    AArch64_RegWrite(state, 1, 0);
    Run(state, start, 2 * (blocks * instructions + 2));
    assert(AArch64_RegRead(state, 1) == 2 * (blocks * (instructions - 1) + 1));
    assert(AArch64_RegRead(state, 32) == start);
    X86_Destroy(state);
    X86_DestroyRun(run);
}

void CheckRegionRejectedRoot() {
    using namespace std::string_view_literals;
    constexpr auto options = "JitMode=region\0JitHotThreshold=8\0"sv;
    char error[256]{};
    auto* run = X86_CreateRun(options.data(), options.size(), error, sizeof(error));
    assert(run);
    auto* state = X86_CreateForRun(run);
    assert(state);
    AArch64_Reset(state);
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    Put(code.data(), std::array{0x91000421u, 0xd4200000u});      // add x1, x1, #1; brk #0
    Put(code.data() + 16, std::array{0x91000442u, 0x14000001u}); // add x2, x2, #1; b .+4
    Put(code.data() + 24, std::array{0x91000463u, 0x17fffff9u}); // add x3, x3, #1; b root
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    Run(state, Pc + 16, 2);
    Run(state, Pc + 24, 2);
    WaitForJit(state, Pc, 2, code.data(), 1);
    const auto* root = Lookup(state, Pc, code.data());
    const auto* first = Lookup(state, Pc + 16, code.data());
    const auto* second = Lookup(state, Pc + 24, code.data());
    assert(!root->RegionContext() && first->RegionContext() && first->RegionContext() == second->RegionContext());
    AArch64_RegWrite(state, 1, 0);
    Run(state, Pc, 2);
    assert(AArch64_RegRead(state, 1) == 1 && X86_GetFaultVector(state) == 3);
    X86_Destroy(state);
    X86_DestroyRun(run);
}

void CheckRegionReplay(EmuState* state) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{}, data{};
    Put(code.data(), std::array{0xb1000421u,   // adds x1, x1, #1
                                0x14000001u,   // b .+4
                                0x10000005u,   // adr x5, . (wide slot)
                                0xd503201fu,   // nop (no slot)
                                0xf9400043u,   // ldr x3, [x2]
                                0x17fffffbu}); // b .-20
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, Data, data.data(), 3));
    AArch64_RegWrite(state, 2, Data);
    WaitForJit(state, Pc, 32, code.data(), 2);

    AArch64_MemUnmap(state, Data, PageBytes);
    AArch64_RegWrite(state, 1, UINT64_MAX);
    Run(state, Pc, 6);
    assert(AArch64_RegRead(state, 1) == 0 && AArch64_RegRead(state, 32) == Pc + 16);
    assert(AArch64_RegRead(state, 5) == Pc + 8);
    assert(X86_GetFaultVector(state) == 14 && AArch64_GetFaultAddress(state) == Data);
    assert(state->arm->nzcv == 0x60000000);

    struct Observer {
        uint8_t* code;
        uint8_t* data;
        bool called = false;
    } observer{code.data(), data.data()};
    AArch64_SetExtendedFaultCallback(
        state,
        +[](EmuState* cpu, uint64_t address, int access, void* opaque) -> int {
            auto& observer = *static_cast<Observer*>(opaque);
            assert(address == Data && !(access & 3) && !observer.called);
            assert(AArch64_RegRead(cpu, 32) == Pc + 16 && cpu->arm->nzcv == 0x60000000);
            observer.called = true;
            Put(observer.code + 20, std::array{0x910004e7u, 0x14000000u}); // add x7, x7, #1; b .
            AArch64_ResetCodeCacheByRange(cpu, Pc, PageBytes);
            return AArch64_MemMapHostPage(cpu, Data, observer.data, 3);
        },
        &observer);
    AArch64_RegWrite(state, 1, UINT64_MAX);
    AArch64_RegWrite(state, 7, 0);
    Run(state, Pc, 6);
    assert(observer.called && AArch64_RegRead(state, 7) == 1 && AArch64_RegRead(state, 32) == Pc + 24);
    AArch64_SetExtendedFaultCallback(state, nullptr, nullptr);
    AArch64_MemUnmap(state, Data, PageBytes);
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckRegionLoadTemporaries(EmuState* state) {
    constexpr uint64_t first = Data - 4 * PageBytes;
    constexpr uint64_t second = Data - 2 * PageBytes;
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{}, a{}, b{};
    Put(code.data(), std::array{0xb8404451u,   // ldr w17, [x2], #4
                                0xb8404472u,   // ldr w18, [x3], #4
                                0x0b120226u,   // add w6, w17, w18
                                0xf1000400u,   // subs x0, x0, #1
                                0x54000041u,   // b.ne .+8
                                0x14000000u,   // b .
                                0x17fffffau}); // b .-24
    Put(a.data(), std::array{13u, 19u});
    Put(a.data() + PageBytes - 4, std::array{17u});
    Put(b.data(), std::array{29u});
    Put(b.data() + PageBytes - 4, std::array{31u});
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, first, a.data(), 3));
    assert(AArch64_MemMapHostPage(state, second, b.data(), 3));
    AArch64_RegWrite(state, 2, first);
    AArch64_RegWrite(state, 3, second);
    WaitForJit(state, Pc, 32, code.data(), 2);

    const auto check = [&](uint64_t a_address, uint64_t b_address, uint64_t fault_pc, uint64_t fault_address,
                           uint64_t expected_x17, uint64_t expected_x18) {
        AArch64_RegWrite(state, 0, 3);
        AArch64_RegWrite(state, 2, a_address);
        AArch64_RegWrite(state, 3, b_address);
        AArch64_RegWrite(state, 17, 0);
        AArch64_RegWrite(state, 18, 0);
        Run(state, Pc, 12);
        assert(X86_GetFaultVector(state) == 14 && AArch64_GetFaultAddress(state) == fault_address);
        assert(AArch64_RegRead(state, 32) == fault_pc);
        assert(AArch64_RegRead(state, 0) == 2);
        assert(AArch64_RegRead(state, 17) == expected_x17 && AArch64_RegRead(state, 18) == expected_x18);
    };
    // The first replay needs both previous-iteration results. The second
    // replay needs the new x17 and the previous x18.
    check(first + PageBytes - 4, second, Pc, first + PageBytes, 17, 29);
    check(first, second + PageBytes - 4, Pc + 4, second + PageBytes, 19, 31);
    AArch64_MemUnmap(state, second, PageBytes);
    AArch64_MemUnmap(state, first, PageBytes);
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckBudgetModes(EmuState* state, bool region) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    Put(code.data(), std::array{0x91000421u,   // add x1, x1, #1
                                0x14000001u,   // b .+4
                                0x91000821u,   // add x1, x1, #2
                                0x91001021u,   // add x1, x1, #4
                                0x17fffffcu}); // b .-16
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    const auto check = [&] {
        AArch64_RegWrite(state, 1, 0);
        Run(state, Pc, 3);
        assert(AArch64_RegRead(state, 1) == 3 && AArch64_RegRead(state, 32) == Pc + 12);

        AArch64_RegWrite(state, 1, 0);
        AArch64_RegWrite(state, 32, Pc);
        assert(AArch64_RunSlice(state, 3));
        assert(AArch64_RegRead(state, 1) == 7 && AArch64_RegRead(state, 32) == Pc);

        assert(AArch64_RunSlice(state, 1));
        assert(AArch64_RegRead(state, 1) == 8 && AArch64_RegRead(state, 32) == Pc + 4);

        AArch64_RegWrite(state, 32, Pc + 8);
        assert(AArch64_RunSlice(state, 2));
        assert(AArch64_RegRead(state, 1) == 14 && AArch64_RegRead(state, 32) == Pc);
    };
    check();
    WaitForJit(state, Pc, 20, code.data(), region ? 2 : 1);
    check();
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckConditionalFallthrough(EmuState* state, bool region) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    Put(code.data(), std::array{0xf100045fu,                       // cmp x2, #1
                                0xb40001e0u,                       // cbz x0, Pc+0x40
                                0x370003c1u,                       // tbnz x1, #0, Pc+0x80
                                0xf100005fu,                       // cmp x2, #0
                                0x17fffffcu});                     // b Pc
    Put(code.data() + 0x40, std::array{0x910004e7u, 0x17ffffefu}); // add x7, x7, #1; b Pc
    Put(code.data() + 0x80, std::array{0x910008e7u, 0x17ffffdfu}); // add x7, x7, #2; b Pc
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    Run(state, Pc + 0x40, 2);
    Run(state, Pc + 0x80, 2);
    const auto check = [&](unsigned x0, unsigned x1, unsigned budget, unsigned x7, uint64_t next, uint32_t flags) {
        AArch64_RegWrite(state, 0, x0);
        AArch64_RegWrite(state, 1, x1);
        AArch64_RegWrite(state, 2, 0);
        AArch64_RegWrite(state, 7, 0);
        Run(state, Pc, budget);
        assert(AArch64_RegRead(state, 7) == x7 && AArch64_RegRead(state, 32) == next && state->arm->nzcv == flags);
    };
    const auto verify_paths = [&] {
        check(0, 0, 5, 1, Pc + 4, Negative);
        check(1, 1, 5, 2, Pc, Negative);
        check(1, 0, 5, 0, Pc, Zero | Carry);
        check(0, 0, 2, 0, Pc + 0x40, Negative);
        check(1, 1, 3, 0, Pc + 0x80, Negative);
    };
    verify_paths();
    assert(Lookup(state, Pc, code.data())->inst_count() == 5);
    WaitForJit(state, Pc, 20, code.data(), region ? 2 : 1);
    verify_paths();
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckLocalConditionLayout(EmuState* state) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    Put(code.data(), std::array{0x54000040u,   // b.eq Pc + 8
                                0x91000442u,   // add x2, x2, #1
                                0xf1000400u,   // subs x0, x0, #1
                                0x54ffffa1u,   // b.ne Pc
                                0x14000000u}); // b .
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    state->arm->nzcv = 0;
    WaitForJit(state, Pc, 64, code.data(), 1);
    const auto* block = Lookup(state, Pc, code.data());
    const auto* forward = block->FirstOp();
    const auto* backward = forward->LastOp(4);
    assert(forward->Has(HasDataSlot) && forward->Has(HasBranchLink) && GetExtraOperands(*forward).primary == Pc + 8);
    assert(backward->Has(HasDataSlot) && backward->Has(HasBranchLink) && GetExtraOperands(*backward).primary == Pc);
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckRegionOverlappingFallthrough(EmuState* state) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    Put(code.data(), std::array{0xb4000200u,   // cbz x0, Pc+0x40
                                0xb1000421u,   // adds x1, x1, #1
                                0xd503201fu,   // nop, folded in the first member
                                0xf100045fu,   // cmp x2, #1
                                0x140003fcu}); // b to the next page
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    AArch64_RegWrite(state, 0, 1);
    AArch64_RegWrite(state, 2, 0);
    Run(state, Pc, 2);
    Run(state, Pc + 8, 1);
    assert(Lookup(state, Pc, code.data())->inst_count() == 5);
    assert(Lookup(state, Pc + 8, code.data())->inst_count() == 3);
    WaitForJit(state, Pc, 5, code.data(), 2);

    AArch64_RegWrite(state, 1, UINT64_MAX);
    AArch64_RegWrite(state, 32, Pc);
    assert(AArch64_RunSlice(state, 2));
    assert(AArch64_RegRead(state, 32) == Pc + 8);
    assert(AArch64_RegRead(state, 1) == 0 && state->arm->nzcv == (Zero | Carry));
    assert(AArch64_RunSlice(state, 2));
    assert(AArch64_RegRead(state, 32) == Pc + PageBytes && state->arm->nzcv == Negative);

    AArch64_RegWrite(state, 1, UINT64_MAX);
    Run(state, Pc, 5);
    assert(AArch64_RegRead(state, 32) == Pc + PageBytes);
    assert(AArch64_RegRead(state, 1) == 0 && state->arm->nzcv == Negative);
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckRegionExternalLink(EmuState* state, bool indirect) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{}, next{};
    constexpr auto external = Pc + PageBytes;
    constexpr auto start = external - 32;
    constexpr auto second_pc = start + 12;
    Put(code.data() + PageBytes - 32, std::array{
                                          0x10000005u,                          // adr x5, .
                                          0xd503201fu,                          // nop (no slot)
                                          0x94000001u,                          // bl .+4
                                          0x91000421u,                          // add x1, x1, #1
                                          0x10000006u,                          // adr x6, .
                                          0xd503201fu,                          // nop (no slot)
                                          0xf1000400u,                          // subs x0, x0, #1
                                          indirect ? 0xd61f00e0u : 0x54ffff21u, // br x7 / b.ne start
                                      });
    Put(next.data(), std::array{0x91002021u,   // add x1, x1, #8
                                0x14000000u}); // b .
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, external, next.data(), 5));
    AArch64_RegWrite(state, 7, start);
    WaitForJit(state, start, 16, code.data(), 2);
    Run(state, external, 2);

    auto* first = Lookup(state, start, code.data());
    auto* second = Lookup(state, second_pc, code.data());
    auto* target = Lookup(state, external, next.data());
    assert(first && second && target && first->header.entry != second->header.entry);
    assert(first->RegionContext() && first->RegionContext() == second->RegionContext());
    assert(!first->HasSentinel() && second->HasSentinel());
    auto& first_exit = BranchLink(*first);
    auto& second_exit = second->Sentinel()->payload;
    first_exit = second_exit = BlockLink(&ArmBlock::Invalid);
    AArch64_RegWrite(state, 7, external);
    for (unsigned run = 0; run < 2; ++run) {
        AArch64_RegWrite(state, 0, 1);
        AArch64_RegWrite(state, 1, 0);
        Run(state, start, 10);
        assert(AArch64_RegRead(state, 1) == 9 && AArch64_RegRead(state, 32) == external + 4);
        assert(AArch64_RegRead(state, 30) == second_pc);
        assert(LoadBlockLink(first_exit) == &ArmBlock::Invalid && LoadBlockLink(second_exit) == target);
    }

    AArch64_MemUnmap(state, Pc, 2 * PageBytes);
}

void CheckIndirectTargets(EmuState* state, bool jit, bool region) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> source{}, targets{}, replacement{};
    constexpr uint64_t dest = Pc + PageBytes;
    constexpr unsigned stride = 16;
    constexpr unsigned collision = 1 + (256 * 4) / stride;
    constexpr unsigned budget = BlockMax + 8;
    constexpr uint32_t add_x1 = 0x91000021u;
    constexpr uint32_t loop = 0x14000000u;
    constexpr uint64_t blr = Pc + 4;
    constexpr uint64_t ret = Pc + stride + 4;
    constexpr uint64_t svc = Pc + 2 * stride;
    Put(source.data(), std::array{0x14000001u, 0xd63f00e0u});          // b .+4; blr x7
    Put(source.data() + stride, std::array{0x14000001u, 0xd65f03c0u}); // b .+4; ret
    Put(source.data() + 2 * stride, std::array{0xd4000001u});          // svc #0
    for (unsigned i = 1; i <= 4; ++i)
        Put(targets.data() + stride * i, std::array{add_x1 | (i << 10), loop});
    Put(targets.data() + stride * collision, std::array{add_x1 | (7u << 10), loop});
    assert(AArch64_MemMapHostPage(state, Pc, source.data(), 5));
    assert(AArch64_MemMapHostPage(state, dest, targets.data(), 5));
#if FIBERCPU_AARCH64_SMP
    assert(AArch64_MemMapHostPage(state, Alias, targets.data(), 1));
#else
    assert(AArch64_MemMapHostPage(state, Alias, targets.data(), 3));
#endif

    const auto branch = [&](uint64_t site, unsigned i, unsigned value, bool fault = false) {
        const auto pc = dest + stride * i;
        AArch64_RegWrite(state, 1, 0);
        AArch64_RegWrite(state, site == blr ? 7 : 30, pc);
        Run(state, site - 4, budget);
        assert(AArch64_RegRead(state, 1) == value);
        if (fault) {
            assert(X86_GetFaultVector(state) == 14 && AArch64_GetFaultAddress(state) == pc);
        } else {
            assert(X86_GetFaultVector(state) == -1 && AArch64_RegRead(state, 32) == pc + 4);
        }
        assert(AArch64_RegRead(state, 30) == (site == blr ? site + 4 : pc));
    };
    for (unsigned i = 1; i <= 4; ++i)
        Run(state, dest + stride * i, 2);
    Run(state, dest + stride * collision, 2);
    const auto warm_source = [&](uint64_t site) {
        AArch64_RegWrite(state, site == blr ? 7 : 30, dest + stride);
        if (jit)
            WaitForJit(state, site - 4, budget, source.data(), region ? 2 : 1);
        else
            Run(state, site - 4, budget);
        const auto* block = Lookup(state, site - 4, source.data());
        assert(block && block->HasRegionContext() == region);
        if (!jit)
            assert(block->header.entry == block->FirstOp()->handler);
    };
    warm_source(blr);
    warm_source(ret);
    auto& blr_link = BranchLink(*Lookup(state, blr, source.data()));
    auto& ret_link = BranchLink(*Lookup(state, ret, source.data()));

    const auto target = [&](unsigned i) { return Lookup(state, dest + stride * i, targets.data()); };
    auto* cache = state->mmu.code_cache().arm_indirect_targets.get();
    assert(cache);
    blr_link = ret_link = BlockLink(&ArmBlock::Invalid);
    cache->Clear();
    branch(blr, 1, 1);
    branch(blr, 2, 2);
    branch(ret, 3, 3);
    branch(ret, 4, 4);
    branch(ret, 2, 2);
    assert(LoadBlockLink(blr_link) == target(2));
    assert(LoadBlockLink(ret_link) == target(4));
    assert(cache->Find(dest + stride) == target(1) && cache->Find(dest + 3 * stride) == target(3));
    for (unsigned i = 0; i < 4; ++i) {
        branch(blr, 1, 1);
        branch(blr, 2, 2);
        branch(ret, 2, 2);
        branch(ret, 3, 3);
        branch(ret, 4, 4);
        // A cache hit bypasses the slow resolver and leaves the inline link in place.
        assert(LoadBlockLink(blr_link) == target(2) && LoadBlockLink(ret_link) == target(4));
    }
    branch(blr, collision, 7);
    assert(cache->Find(dest + stride) == target(collision));
    branch(blr, 1, 1);
    assert(cache->Find(dest + stride) == target(1));
    branch(blr, 2, 2);

    // An aliased write invalidates the destination while the source stays live.
    const uint32_t changed = add_x1 | (5u << 10);
    const auto* stale = target(1);
#if FIBERCPU_AARCH64_SMP
    AArch64_MemProtect(state, Alias, PageBytes, 3);
#endif
    AArch64_MemWrite(state, Alias + stride, reinterpret_cast<const uint8_t*>(&changed), sizeof(changed));
    assert(!stale->IsValid());
#if FIBERCPU_AARCH64_SMP
    AArch64_MemProtect(state, Alias, PageBytes, 1);
#endif
    branch(blr, 1, 5);
    branch(blr, 2, 2);
    blr_link = BlockLink(&ArmBlock::Invalid);
    branch(blr, 1, 5);
    assert(cache->Find(dest + stride) == target(1));

    AArch64_MemProtect(state, dest, PageBytes, 1);
    branch(blr, 1, 0, true);
    AArch64_MemUnmap(state, dest, PageBytes);
    branch(ret, 3, 0, true);
    Put(replacement.data() + stride, std::array{add_x1 | (6u << 10), loop});
    assert(AArch64_MemMapHostPage(state, dest, replacement.data(), 5));
    branch(blr, 1, 6);
    blr_link = BlockLink(&ArmBlock::Invalid);
    branch(blr, 1, 6);
    assert(cache->Find(dest + stride) == Lookup(state, dest + stride, replacement.data()));

    auto generation = state->mmu.code_cache().generation;
    bool requested_reset = false;
    X86_SetInterruptHook(
        state, 0x80,
        [](EmuState* cpu, uint32_t, void* userdata) {
            *static_cast<bool*>(userdata) = true;
            X86_ResetAllCodeCache(cpu);
            return 1;
        },
        &requested_reset);
    Run(state, svc, 1);
    X86_SetInterruptHook(state, 0x80, nullptr, nullptr);
    assert(requested_reset && state->mmu.code_cache().pending_flush);
    assert(state->mmu.code_cache().generation == generation && cache->Find(dest + stride) == &ArmBlock::Invalid);
    branch(blr, 1, 6);
    assert(state->mmu.code_cache().generation != generation);

    generation = state->mmu.code_cache().generation;
    X86_ResetAllCodeCache(state);
    assert(state->mmu.code_cache().generation != generation && !state->mmu.code_cache().arm_indirect_targets);
    branch(blr, 1, 6);
    AArch64_MemUnmap(state, Alias, PageBytes);
    AArch64_MemUnmap(state, Pc, 2 * PageBytes);
}

void CheckMemory(EmuState* state) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{}, data{};
    alignas(PageBytes) std::array<uint8_t, PageBytes> next{};
    const auto address = Pc + PageBytes - 16;
    const std::array loop{0x91000421u,  // add x1, x1, #1
                          0xf9400043u,  // ldr x3, [x2]
                          0xf9000083u,  // str x3, [x4]
                          0x14000001u}; // b .+4, cross the page boundary
    Put(code.data() + PageBytes - sizeof(loop), loop);
    Put(next.data(), std::array{0x14000000u}); // b .
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, Pc + PageBytes, next.data(), 5));
    assert(AArch64_MemMapHostPage(state, Data, data.data(), 3));
    constexpr uint64_t magic = 0xc0ffeecafe123456;
    std::memcpy(data.data(), &magic, sizeof(magic));
    AArch64_RegWrite(state, 2, Data);
    AArch64_RegWrite(state, 4, Data + 8);
    WaitForJit(state, address, 12, code.data(), 1);
    AArch64_RegWrite(state, 1, 0);
    Run(state, address, 4);
    uint64_t stored = 0;
    std::memcpy(&stored, data.data() + 8, sizeof(stored));
    assert(stored == magic);
    assert(AArch64_RegRead(state, 1) == 1 && AArch64_RegRead(state, 32) == Pc + PageBytes);

    AArch64_RegWrite(state, 2, Data - PageBytes);
    Run(state, address, 4);
    assert(X86_GetFaultVector(state) == 14 && AArch64_GetFaultAddress(state) == Data - PageBytes);
    assert(AArch64_RegRead(state, 1) == 2 && AArch64_RegRead(state, 32) == address + 4);

    AArch64_RegWrite(state, 2, Data);
    AArch64_MemProtect(state, Data, PageBytes, 1);
    Run(state, address, 4);
    assert(X86_GetFaultVector(state) == 14 && AArch64_GetFaultAddress(state) == Data + 8);
    assert(AArch64_RegRead(state, 1) == 3 && AArch64_RegRead(state, 32) == address + 8);

    AArch64_MemUnmap(state, Data, PageBytes);
    AArch64_MemUnmap(state, Pc, 2 * PageBytes);
}

void CheckMemoryAddressBounds(EmuState* state) {
    constexpr uint64_t top = fiberish::mem::ArmTaskSize;
    constexpr uint64_t sentinel_address = 0x0000'0fff'ffff'f000;
    constexpr uint64_t wrapped_address = 0xffff'ffff'ffff'ffff;
    static_assert(fiberish::mem::ArmPageTag(sentinel_address) == fiberish::mem::kInvalidMicroTlbTag);

    alignas(PageBytes) std::array<uint8_t, PageBytes> code{}, low{}, high{};
    low.fill(0x5a);
    const std::array loads{0x39400043u, 0x79400043u, 0xb9400043u, 0xf9400043u, 0x3dc00043u};
    const std::array stores{0x39000083u, 0x79000083u, 0xb9000083u, 0xf9000083u, 0x3d800083u};
    for (size_t i = 0; i < loads.size(); ++i) {
        // Load from x2, store to x4, and loop on the counter in x0.
        Put(code.data() + 16 * i, std::array{loads[i], stores[i], 0xf1000400u, 0x54ffffa1u});
    }
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, 0, low.data(), 3));

    for (size_t i = 0; i < loads.size(); ++i) {
        const auto width = size_t{1} << i;
        const auto pc = Pc + 16 * i;
        AArch64_RegWrite(state, 2, 0);
        AArch64_RegWrite(state, 4, 16);
        WaitForJit(state, pc, 16, code.data(), 1);
        const auto run_once = [&](uint64_t read, uint64_t write) {
            AArch64_RegWrite(state, 0, 1);
            AArch64_RegWrite(state, 2, read);
            AArch64_RegWrite(state, 4, write);
            Run(state, pc, 4);
        };
        const auto check_fault = [&](uint64_t address) {
            run_once(address, 16);
            assert(X86_GetFaultVector(state) == 14 && AArch64_GetFaultAddress(state) == address);
            assert(AArch64_RegRead(state, 32) == pc);
            run_once(0, address);
            assert(X86_GetFaultVector(state) == 14 && AArch64_GetFaultAddress(state) == address);
            assert(AArch64_RegRead(state, 32) == pc + 4);
        };

        // The tag would match an empty entry if it were zero-extended.
        check_fault(sentinel_address);
        check_fault(0xffff'ffff'ffff'f000);
        check_fault(wrapped_address);
        // SMP metadata bits in a populated TLB tag are never address bits.
        check_fault(uint64_t{1} << 42);
        check_fault(uint64_t{1} << 43);
        // The low 32 tag bits match the populated entry for guest page zero.
        check_fault(uint64_t{1} << 44);
        check_fault(top);

        high.fill(0);
        assert(AArch64_MemMapHostPage(state, Data, high.data(), 3));
        run_once(0, top - width);
        assert(AArch64_RegRead(state, 32) == pc + 16);
        assert(std::equal(high.end() - width, high.end(), low.begin()));
        std::fill_n(low.begin() + 16, width, 0);
        run_once(top - width, 16);
        assert(AArch64_RegRead(state, 32) == pc + 16);
        assert(std::equal(low.begin() + 16, low.begin() + 16 + width, low.begin()));
        if (width > 1) {
            check_fault(top - 1);
            if (width > 4)
                check_fault(top - 4);
        }
        if (width <= 4) {
            run_once(top - 4, 16);
            assert(AArch64_RegRead(state, 32) == pc + 16);
        }
        AArch64_MemUnmap(state, Data, PageBytes);
    }
    AArch64_MemUnmap(state, 0, PageBytes);
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckCompactSlots(EmuState* state) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    Put(code.data(), std::array{0x10ffffe5u,   // adr x5, .-4
                                0x580001e2u,   // ldr x2, Pc + 64
                                0x32010043u,   // orr w3, w2, #0x80000000
                                0xb25c0064u,   // orr x4, x3, #0x1000000000
                                0xb2410086u,   // orr x6, x4, #0x8000000000000000
                                0xd360fcc7u,   // lsr x7, x6, #32
                                0x17fffffau}); // b Pc
    Put(code.data() + 64, std::array{0x12345678u, 0x90abcdefu});
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    WaitForJit(state, Pc, 21, code.data(), 1);
    constexpr uint64_t expected[] = {0x90ab'cdef'1234'5678, 0x9234'5678, 0x10'9234'5678, Pc - 4,
                                     0x8000'0010'9234'5678, 0x8000'0010};
    for (unsigned i = 0; i < std::size(expected); ++i)
        AArch64_RegWrite(state, i + 2, 0);
    Run(state, Pc, 7);
    for (unsigned i = 0; i < std::size(expected); ++i)
        assert(AArch64_RegRead(state, i + 2) == expected[i]);
    assert(AArch64_RegRead(state, 32) == Pc);
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckRegisterAndRefetch(EmuState* state, bool region) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    Put(code.data(), std::array{0xd51b4208u,   // msr nzcv, x8
                                0x9a8900a5u,   // csel x5, x5, x9, eq
                                0x14000001u,   // b .+4
                                0x4f00e460u,   // movi v0.16b, #3
                                0x4e208401u,   // add v1.16b, v0.16b, v0.16b
                                0x1e642862u,   // fadd d2, d3, d4
                                0x1e632040u,   // fcmp d2, d3
                                0xd5033fdfu,   // isb
                                0xd53b4206u,   // mrs x6, nzcv
                                0x14000000u}); // b .
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    AArch64_RegWrite(state, 8, 0x40000000);
    AArch64_RegWrite(state, 70, std::bit_cast<uint64_t>(1.0));
    AArch64_RegWrite(state, 72, std::bit_cast<uint64_t>(2.0));
    WaitForJit(state, Pc, 8, code.data(), region ? 2 : 1);
    WaitForJit(state, Pc + 12, 5, code.data(), region ? 2 : 1);
    const auto* block = Lookup(state, Pc + 12, code.data());
    assert(block->inst_count() == 5);
    if (region) {
        const auto* first = Lookup(state, Pc, code.data());
        assert(first->header.entry != block->header.entry);
        assert(first->RegionContext() && first->RegionContext() == block->RegionContext());
    }

    AArch64_RegWrite(state, 5, 42);
    AArch64_RegWrite(state, 9, 77);
    AArch64_RegWrite(state, 6, UINT64_MAX);
    Run(state, Pc, 8);
    assert(AArch64_RegRead(state, 32) == Pc + 32);
    assert(AArch64_RegRead(state, 5) == 42 && AArch64_RegRead(state, 6) == UINT64_MAX);
    assert(AArch64_RegRead(state, 66) == 0x0606060606060606 && AArch64_RegRead(state, 67) == 0x0606060606060606);
    assert(AArch64_RegRead(state, 68) == std::bit_cast<uint64_t>(3.0));
    assert(state->arm->nzcv == 0x20000000);
    Run(state, Pc + 32, 1);
    assert(AArch64_RegRead(state, 6) == 0x20000000);
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckAtomicAndSystemReplay(EmuState* state) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{}, data{};
    Put(code.data(), std::array{0xc85f7c6au,   // ldxr x10, [x3]
                                0xc80b7c62u,   // stxr w11, x2, [x3]
                                0xf8e2006au,   // ldaddal x2, x10, [x3]
                                0xd50b7423u,   // dc zva, x3
                                0x14000000u}); // b .
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, Data, data.data(), 3));
    AArch64_RegWrite(state, 2, 17);
    AArch64_RegWrite(state, 3, Data);
    for (unsigned i = 0; i < 4; ++i)
        WaitForJit(state, Pc + i * 4, 1, code.data(), 1);

    constexpr uint64_t initial = 5;
    AArch64_MemWrite(state, Data, reinterpret_cast<const uint8_t*>(&initial), sizeof(initial));
    Run(state, Pc, 2);
    assert(AArch64_RegRead(state, 10) == initial && AArch64_RegRead(state, 11) == 0);
    assert(AArch64_RegRead(state, 32) == Pc + 8);
    Run(state, Pc + 8, 1);
    uint64_t stored = 0;
    std::memcpy(&stored, data.data(), sizeof(stored));
    assert(AArch64_RegRead(state, 10) == 17 && stored == 34);
    Run(state, Pc + 12, 1);
    for (unsigned i = 0; i < 32; ++i)
        assert(!data[i]);

    AArch64_MemProtect(state, Data, PageBytes, 1);
    AArch64_RegWrite(state, 11, 83);
    Run(state, Pc, 2);
    assert(X86_GetFaultVector(state) == 14 && AArch64_GetFaultAddress(state) == Data);
    assert(AArch64_RegRead(state, 32) == Pc + 4 && AArch64_RegRead(state, 11) == 83);
    Run(state, Pc + 12, 1);
    assert(X86_GetFaultVector(state) == 14 && AArch64_GetFaultAddress(state) == Data);
    assert(AArch64_RegRead(state, 32) == Pc + 12);

    AArch64_MemUnmap(state, Data, PageBytes);
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckExclusiveAcrossRegion(EmuState* state) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{}, atomics{}, data{};
    Put(code.data(), std::array{0xf9000082u,         // str x2, [x4]
                                0x14000007u});       // b Pc + 32
    Put(code.data() + 32, std::array{0xf9000482u,    // str x2, [x4, #8]
                                     0x140003fbu});  // b Pc + PageBytes + 16
    Put(atomics.data(), std::array{0xc85f7c6au,      // ldxr x10, [x3]
                                   0x17fffbffu});    // b Pc
    Put(atomics.data() + 16, std::array{0xc80b7c62u, // stxr w11, x2, [x3]
                                        0x14000000u});
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, Pc + PageBytes, atomics.data(), 5));
    assert(AArch64_MemMapHostPage(state, Data, data.data(), 3));
    AArch64_RegWrite(state, 2, 0);
    AArch64_RegWrite(state, 3, Data);
    AArch64_RegWrite(state, 4, Data);
    // Decode both members before the region reaches its hot threshold.
    Run(state, Pc + 32, 1);
    WaitForJit(state, Pc, 4, code.data(), 2);
    assert(Lookup(state, Pc, code.data())->RegionContext() == Lookup(state, Pc + 32, code.data())->RegionContext());

    // Store the same value back so STXR can fail only if the store cleared the monitor.
    for (const bool overlap : {false, true}) {
        AArch64_RegWrite(state, 4, Data + (overlap ? 0 : 8));
        AArch64_RegWrite(state, 11, UINT64_MAX);
        Run(state, Pc + PageBytes, 7);
        assert(AArch64_RegRead(state, 32) == Pc + PageBytes + 20);
        assert(AArch64_RegRead(state, 10) == 0 && AArch64_RegRead(state, 11) == unsigned(overlap));
    }
    AArch64_MemUnmap(state, Data, PageBytes);
    AArch64_MemUnmap(state, Pc, 2 * PageBytes);
}

void CheckVectorStructureReplay(EmuState* state) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{}, data{};
    Put(code.data(), std::array{0x4cdfa063u,   // ld1 {v3.16b, v4.16b}, [x3], #32
                                0x4c9fa063u}); // st1 {v3.16b, v4.16b}, [x3], #32
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, Data, data.data(), 3));
    for (unsigned i = 0; i < 32; ++i)
        data[i] = uint8_t(i);
    AArch64_RegWrite(state, 3, Data);
    WaitForJit(state, Pc, 1, code.data(), 1);
    WaitForJit(state, Pc + 4, 1, code.data(), 1);

    AArch64_RegWrite(state, 3, Data);
    Run(state, Pc, 1);
    assert(AArch64_RegRead(state, 3) == Data + 32);
    assert(AArch64_RegRead(state, 70) == 0x0706050403020100);
    assert(AArch64_RegRead(state, 73) == 0x1f1e1d1c1b1a1918);
    Run(state, Pc + 4, 1);
    assert(AArch64_RegRead(state, 3) == Data + 64);
    assert(std::memcmp(data.data(), data.data() + 32, 32) == 0);

    AArch64_RegWrite(state, 3, Data + PageBytes - 16);
    Run(state, Pc, 1);
    assert(X86_GetFaultVector(state) == 14 && AArch64_RegRead(state, 32) == Pc);
    assert(AArch64_RegRead(state, 3) == Data + PageBytes - 16);
    assert(AArch64_RegRead(state, 70) == 0x0706050403020100);
    assert(AArch64_RegRead(state, 73) == 0x1f1e1d1c1b1a1918);

    AArch64_MemUnmap(state, Data, PageBytes);
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckJitIntegerFlags(EmuState* state) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    constexpr std::array words{0x2b020023u,  // adds w3, w1, w2
                               0x6b020023u,  // subs w3, w1, w2
                               0x6a020023u,  // ands w3, w1, w2
                               0x3a020023u,  // adcs w3, w1, w2
                               0x7a020023u,  // sbcs w3, w1, w2
                               0x7a420025u}; // ccmp w1, w2, #5, eq
    constexpr uint32_t wide = 0x80000000u;
    for (size_t i = 0; i < words.size(); ++i) {
        Put(code.data() + i * 16, std::array{words[i], 0x17ffffffu}); // b to the flag setter
        Put(code.data() + i * 16 + 8, std::array{words[i] | wide, 0x17ffffffu});
    }
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));

    for (unsigned width : {32u, 64u}) {
        const auto sign = uint64_t{1} << (width - 1);
        const auto mask = sign | (sign - 1);
        const auto check = [&](unsigned op, uint64_t left, uint64_t right, uint32_t initial, uint64_t result,
                               uint32_t flags) {
            const auto pc = Pc + op * 16 + (width == 64 ? 8 : 0);
            WaitForJit(state, pc, 2, code.data(), 1);
            AArch64_RegWrite(state, 1, left);
            AArch64_RegWrite(state, 2, right);
            AArch64_RegWrite(state, 3, UINT64_MAX);
            state->arm->nzcv = initial;
            Run(state, pc, 2);
            assert(AArch64_RegRead(state, 3) == result && state->arm->nzcv == flags);
        };
        check(0, sign - 1, 1, 0, sign, Negative | Overflow);
        check(0, mask, 1, 0, 0, Zero | Carry);
        check(1, sign, 1, 0, sign - 1, Carry | Overflow);
        check(1, 0, 1, 0, mask, Negative);
        check(2, sign, mask, Carry | Overflow, sign, Negative);
        check(2, sign, 1, Carry | Overflow, 0, Zero);
        check(3, sign - 1, 0, Carry, sign, Negative | Overflow);
        check(3, mask, 0, Carry, 0, Zero | Carry);
        check(3, mask, 0, 0, mask, Negative);
        check(4, sign, 0, 0, sign - 1, Carry | Overflow);
        check(4, 0, mask, 0, 0, Zero);
        check(4, 0, 0, Carry, 0, Zero | Carry);
        check(5, sign, 1, Zero, UINT64_MAX, Carry | Overflow);
        check(5, sign, 1, 0, UINT64_MAX, Zero | Overflow);
    }
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckJitFlagConsumers(EmuState* state) {
    using namespace std::string_view_literals;
    constexpr auto options = "JitMode=off\0"sv;
    char error[256]{};
    auto* run = X86_CreateRun(options.data(), options.size(), error, sizeof(error));
    assert(run);
    auto* reference = X86_CreateForRun(run);
    assert(reference);
    AArch64_Reset(reference);

    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    constexpr std::array producers{
        0x2b020023u, // adds w3, w1, w2
        0x6b020023u, // subs w3, w1, w2
        0x3a020023u, // adcs w3, w1, w2
        0x7a020023u, // sbcs w3, w1, w2
        0x2b02003fu, // cmn w1, w2
        0x7100043fu, // cmp w1, #1
        0x6b224c3fu, // cmp w1, w2, uxtw #3
        0x7200003fu, // tst w1, #1
        0x6a020423u, // ands w3, w1, w2, lsl #1
        0x6a220023u, // bics w3, w1, w2
    };
    constexpr auto conditions = 14u;
    constexpr auto count = producers.size() + 2 * conditions;
    constexpr auto steps = conditions + 3;
    static_assert(count * steps * 4 <= PageBytes);
    constexpr std::array<uint64_t, 9> inputs{
        0, 1, 2, 0x7fffffff, 0x80000000, UINT32_MAX, INT64_MAX, uint64_t{1} << 63, UINT64_MAX,
    };
    for (auto width_bit : {0u, 0x80000000u}) {
        for (unsigned op = 0; op < count; ++op) {
            const auto producer = op < producers.size()
                                      ? producers[op]
                                      : ((op - producers.size() < conditions ? 0x7a420025u : 0x3a420825u) |
                                         (((op - producers.size()) % conditions) << 12));
            std::array<uint32_t, steps> words{};
            words.front() = producer | width_bit;
            for (unsigned cond = 0; cond < conditions; ++cond) {
                // Rotate through CSEL, CSINC, CSINV and CSNEG.
                words[1 + cond] =
                    0x1a820020u | width_bit | ((cond & 1) << 10) | ((cond & 2) << 29) | (cond << 12) | (cond + 4);
            }
            words[steps - 2] = 0xd53b4212u; // mrs x18, nzcv
            words.back() = 0x14000000u | ((1u - steps) & 0x03ffffffu);
            Put(code.data() + op * steps * 4, words);
        }
        assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
        assert(AArch64_MemMapHostPage(reference, Pc, code.data(), 5));
        for (unsigned op = 0; op < count; ++op) {
            const auto pc = Pc + op * steps * 4;
            WaitForJit(state, pc, steps, code.data(), 1);
            for (auto left : inputs) {
                for (auto right : inputs) {
                    for (unsigned flags = 0; flags < 16; ++flags) {
                        for (auto* cpu : {state, reference}) {
                            cpu->arm->x = {};
                            AArch64_RegWrite(cpu, 1, left);
                            AArch64_RegWrite(cpu, 2, right);
                            AArch64_RegWrite(cpu, 3, UINT64_MAX);
                            cpu->arm->nzcv = flags << 28;
                            Run(cpu, pc, steps);
                        }
                        assert(state->arm->pc == pc && state->arm->pc == reference->arm->pc);
                        assert(state->arm->x == reference->arm->x && state->arm->nzcv == reference->arm->nzcv);
                    }
                }
            }
        }
        AArch64_MemUnmap(reference, Pc, PageBytes);
        AArch64_MemUnmap(state, Pc, PageBytes);
    }
    X86_Destroy(reference);
    X86_DestroyRun(run);
}

void CheckRegionNZCVJoin(EmuState* state) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    Put(code.data(), std::array{0xb4000200u,                       // cbz x0, Pc + 0x40
                                0xeb02003fu,                       // cmp x1, x2
                                0x1400001eu});                     // b Pc + 0x80
    Put(code.data() + 0x40, std::array{0xea02003fu, 0x1400000fu}); // tst x1, x2; b Pc + 0x80
    Put(code.data() + 0x80, std::array{0x9a82d023u,                // csel x3, x1, x2, le
                                       0x9a1f03e4u,                // adc x4, xzr, xzr
                                       0x17ffffdeu});              // b Pc
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    Run(state, Pc + 0x40, 1);
    Run(state, Pc + 0x80, 1);
    WaitForJit(state, Pc, 6, code.data(), 3);

    AArch64_RegWrite(state, 1, 4);
    AArch64_RegWrite(state, 2, 3);
    const auto check = [&](uint64_t entry, unsigned budget, uint32_t flags, uint64_t selected, uint64_t carry) {
        Run(state, entry, budget);
        assert(state->arm->pc == Pc && state->arm->nzcv == flags);
        assert(state->arm->x[3] == selected && state->arm->x[4] == carry);
    };
    AArch64_RegWrite(state, 0, 1);
    check(Pc, 6, Carry, 3, 1);
    AArch64_RegWrite(state, 0, 0);
    check(Pc, 6, Zero, 4, 0);
    state->arm->nzcv = Negative;
    check(Pc + 0x80, 3, Negative, 4, 0);

    Run(state, Pc, 3);
    assert(state->arm->pc == Pc + 0x80 && state->arm->nzcv == Zero);
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckStandaloneReuse(EmuState* state) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    constexpr uint64_t Other = 128;
    const std::array words{0x1000000eu,  // adr x14, .
                           0x14000002u}; // b .+8
    Put(code.data(), words);
    Put(code.data() + Other, words);
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    WaitForJit(state, Pc, 2, code.data(), 1);
    auto* first = Lookup(state, Pc, code.data());
    const auto before = X86_GetLLVMJitBlockCount();
    WaitForJit(state, Pc + Other, 2, code.data(), 1);
    assert(X86_GetLLVMJitBlockCount() == before);
    assert(Lookup(state, Pc + Other, code.data())->header.entry == first->header.entry);

    Run(state, Pc + Other, 2);
    assert(AArch64_RegRead(state, 14) == Pc + Other);
    assert(AArch64_RegRead(state, 32) == Pc + Other + 12);
    Run(state, Pc, 2);
    assert(AArch64_RegRead(state, 14) == Pc);
    assert(AArch64_RegRead(state, 32) == Pc + 12);
    AArch64_MemUnmap(state, Pc, PageBytes);
}

#if FIBERCPU_AARCH64_SMP
struct LoadReplay {
    HandlerFunc handler;
    unsigned calls = 0;
};
thread_local LoadReplay* load_replay;

FIBERCPU_AARCH64_HANDLER_ABI int64_t ObserveLoadReplay(A64_HANDLER_PARAMS) {
    ++load_replay->calls;
    ATTR_MUSTTAIL return load_replay->handler(A64_HANDLER_ARGS);
}

void CheckSoloSharedScalarLoads(EmuState* state) {
    using namespace fiberish::mem;
    constexpr uint64_t native_page = Data - PageBytes;
    constexpr uint64_t slow_page = Data;
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    alignas(PageBytes) std::array<uint8_t, PageBytes> aligned{0x81, 0x92, 0xa3, 0xb4};
    alignas(PageBytes) std::array<uint8_t, PageBytes + 1> unaligned{0, 0x5a, 0xa5};
    aligned[PageBytes - 2] = 0x61;
    aligned.back() = 0x6b;
    if (!ArmNativeMemory(aligned.data(), 0)) return;

    constexpr std::array loads{0x3865c88eu,  // ldrb w14, [x4, w5, sxtw]
                               0x7865588eu,  // ldrh w14, [x4, w5, uxtw #1]
                               0x38e5c88eu,  // ldrsb w14, [x4, w5, sxtw]
                               0x78a5588eu}; // ldrsh x14, [x4, w5, uxtw #1]
    constexpr std::array<uint64_t, loads.size()> expected{0x92, 0xb4a3, 0xffffff92, 0xffffffffffffb4a3};
    for (size_t i = 0; i < loads.size(); ++i)
        Put(code.data() + 16 * i, std::array{loads[i], 0x14000000u}); // b .
    // A preceding byte read warms the register micro-TLB when enabled.
    Put(code.data(), std::array{0x3865c88fu, loads[0], 0x14000000u});
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, native_page, aligned.data(), 1));
    assert(AArch64_MemMapHostPage(state, slow_page, unaligned.data() + 1, 1));
    AArch64_RegWrite(state, 5, 0x1'0000'0001);

    const auto run_load = [&](size_t i, uint64_t address) {
        const auto pc = Pc + 16 * i;
        const auto* block = Lookup(state, pc, code.data());
        const auto* first = block->FirstOp();
        auto* slot = const_cast<DecodedOp*>(i == 0 ? first->NextOp() : first);
        assert(slot->GuestIndex() == (i == 0 ? 1 : 0) && block->header.entry != first->handler);
        // The compiled entry sends a replay to the decoded load handler.
        LoadReplay replay{slot->handler};
        load_replay = &replay;
        slot->handler = &ObserveLoadReplay;
        AArch64_RegWrite(state, 4, address);
        AArch64_RegWrite(state, 14, 0xfeed);
        RunSolo(state, pc, i == 0 ? 3 : 2);
        slot->handler = replay.handler;
        load_replay = nullptr;
        return replay.calls;
    };

    for (size_t i = 0; i < loads.size(); ++i) {
        AArch64_RegWrite(state, 4, native_page);
        WaitForJit(state, Pc + 16 * i, i == 0 ? 3 : 2, code.data(), 1, true);
        assert(!state->arm_mmu->shared_memory);
        const auto vpn = ArmPageTag(native_page);
        assert(state->arm_mmu->tlb.read_tlb[vpn & TLB_INDEX_MASK].ReadTag() == (vpn | ArmSharedAccessBit));
        assert(run_load(i, native_page) == 0);
        assert(X86_GetFaultVector(state) == -1 && AArch64_RegRead(state, 14) == expected[i]);
    }

    constexpr size_t halfword = 1;
    AArch64_RegWrite(state, 5, 0);
    const auto check_halfword = [&](uint64_t address, uint16_t value, unsigned replays) {
        assert(run_load(halfword, address) == replays);
        assert(X86_GetFaultVector(state) == -1 && AArch64_RegRead(state, 14) == value);
    };
    check_halfword(slow_page - 2, 0x6b61, 0);
    check_halfword(native_page + 1, 0xa392, 1);
    check_halfword(slow_page, 0xa55a, 1);
    const auto slow_vpn = ArmPageTag(slow_page);
    assert(state->arm_mmu->tlb.read_tlb[slow_vpn & TLB_INDEX_MASK].ReadTag() ==
           (slow_vpn | ArmSharedAccessBit | ArmSharedSlowBit));
    check_halfword(slow_page, 0xa55a, 1);
    check_halfword(slow_page - 1, 0x5a6b, 1);
    for (auto address : {native_page - PageBytes, ArmTaskSize - 1, native_page | (uint64_t{1} << 44),
                         native_page | (uint64_t{1} << 43), native_page | (uint64_t{1} << 42)}) {
        assert(run_load(halfword, address) == 1);
        assert(X86_GetFaultVector(state) == 14 && AArch64_GetFaultAddress(state) == address);
        assert(AArch64_RegRead(state, 32) == Pc + 16 * halfword && AArch64_RegRead(state, 14) == 0xfeed);
    }
    AArch64_MemUnmap(state, native_page, 2 * PageBytes);
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckMemoryModeTransition(EmuState* solo) {
    constexpr uint64_t entry = Pc + 8 * PageBytes;
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    alignas(PageBytes) std::array<uint64_t, PageBytes / 8> data{};
    Put(code.data(), std::array{0xf9400041u, 0x91000421u, 0xf9000041u, 0x17fffffdu});
    assert(AArch64_MemMapHostPage(solo, entry, code.data(), 5));
    constexpr auto data_permissions =
        static_cast<uint8_t>(fiberish::mem::Property::RW | fiberish::mem::Property::StableBacking);
    assert(AArch64_MemMapHostPage(solo, Data, data.data(), data_permissions));
    auto* shared = X86_Clone(solo, 1);
    assert(shared);
    const auto run_in_mode = [&](EmuState* state, bool sharing, int lane = -1) {
        const auto expected = data[0] + 1;
        AArch64_RegWrite(state, 2, Data);
        AArch64_RegWrite(state, 32, entry);
        const auto ran = lane < 0 ? AArch64_RunSliceWithMemoryMode(state, 4, 0, sharing)
                                 : AArch64_RunSliceOnVirtualCpu(state, 4, 0, lane, 2, 0);
        assert(ran);
        assert(X86_GetFaultVector(state) == -1 && data[0] == expected);
    };
    const auto wait_in_mode = [&](EmuState* state, bool sharing) -> HandlerFunc {
        const auto timeout = std::chrono::steady_clock::now() + std::chrono::seconds(10);
        do {
            run_in_mode(state, sharing);
            const auto* block = Lookup(state, entry, code.data());
            if (block && block->header.entry != block->FirstOp()->handler) return block->header.entry;
            std::this_thread::sleep_for(std::chrono::milliseconds(2));
        } while (std::chrono::steady_clock::now() < timeout);
        return nullptr;
    };
    const auto solo_entry = wait_in_mode(solo, false);
    const auto* serial_block = Lookup(solo, entry, code.data());
    run_in_mode(shared, false);
    assert(Lookup(shared, entry, code.data()) == serial_block);

    const auto shared_entry = wait_in_mode(shared, true);
    assert(solo_entry && shared_entry && solo_entry != shared_entry);
    const auto* parallel_block = Lookup(shared, entry, code.data());
    assert(parallel_block != serial_block);

    // Each cache keeps its installed code when the engine changes modes.
    run_in_mode(shared, false);
    assert(Lookup(shared, entry, code.data()) == serial_block);
    assert(serial_block->header.entry != serial_block->FirstOp()->handler);
    run_in_mode(shared, true);
    assert(Lookup(shared, entry, code.data()) == parallel_block);
    assert(parallel_block->header.entry != parallel_block->FirstOp()->handler);

    run_in_mode(solo, true, 0);
    const auto* first_lane = Lookup(solo, entry, code.data());
    assert(first_lane && first_lane != serial_block && first_lane != parallel_block);
    run_in_mode(shared, true, 0);
    assert(Lookup(shared, entry, code.data()) == first_lane);
    assert(shared->mmu.code_cache().block_budget_bytes == solo->mmu.core_handle()->code_cache.block_budget_bytes / 2);
    run_in_mode(shared, true, 1);
    const auto* second_lane = Lookup(shared, entry, code.data());
    assert(second_lane && second_lane != first_lane);
    auto* fork = X86_Clone(solo, 0);
    assert(fork);
    run_in_mode(fork, true, 0);
    assert(Lookup(fork, entry, code.data()) != first_lane);
    X86_Destroy(fork);

    // A shootdown reaches all serial and parallel caches on their next slice.
    AArch64_ResetCodeCacheByRange(shared, entry, PageBytes);
    run_in_mode(solo, true, 0);
    run_in_mode(solo, false);
    run_in_mode(shared, true);
    assert(!serial_block->IsValid() && !parallel_block->IsValid() && !first_lane->IsValid() && !second_lane->IsValid());

    X86_Destroy(shared);
    run_in_mode(solo, true, 1);
    AArch64_MemUnmap(solo, entry, PageBytes);
    AArch64_MemUnmap(solo, Data, PageBytes);
}

#if FIBERCPU_GUEST_I386
void CheckMixedOwnerLLVMExecution(X86_RunContext* run) {
    constexpr uint32_t I386Pc = 0x400000;
    alignas(PageBytes) std::array<uint8_t, PageBytes> i386_code{0xcd, 0x80}; // int 0x80
    alignas(PageBytes) std::array<uint8_t, PageBytes> arm_code{};
    alignas(PageBytes) std::array<uint64_t, PageBytes / 8> data{};
    Put(arm_code.data(), std::array{0xf9400041u, 0x91000421u, 0xf9000041u, 0x17fffffdu});
    auto* owner = X86_CreateForRun(run);
    auto* worker = X86_CreateForRun(run);
    auto* stop = AArch64_CreateRoundStop();
    assert(owner && worker && stop);
    AArch64_Reset(worker);
    assert(X86_MemMapHostPage(owner, I386Pc, i386_code.data(), 5));
    assert(AArch64_MemMapHostPage(worker, Pc, arm_code.data(), 5));
    assert(AArch64_MemMapHostPage(worker, Data, data.data(), 3 | 64));
    X86_SetEIP(owner, I386Pc);
    AArch64_RegWrite(worker, 2, Data);

    struct WorkerState {
        EmuState* state;
        const uint8_t* code;
        uint64_t* count;
        AArch64_RoundStop* stop;
    } worker_state{worker, arm_code.data(), data.data(), stop};
    X86_SetInterruptHook(owner, 0x80, [](EmuState* owner_state, uint32_t, void* userdata) {
        const auto& work = *static_cast<const WorkerState*>(userdata);
        // The owner is still inside x86 native execution and holds the shared
        // JIT execution gate. The ARM lane must be able to run and retire.
        std::thread arm_thread([&] {
            const auto execute = [&] {
                const auto expected = *work.count + 1;
                AArch64_RegWrite(work.state, 32, Pc);
                assert(AArch64_RunCooperativeSlice(work.state, 4, 0, 1, 2, 1, work.stop));
                assert(X86_GetFaultVector(work.state) == -1 && *work.count == expected);
            };
            const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(10);
            do {
                execute();
                const auto* block = Lookup(work.state, Pc, work.code);
                if (block && block->header.entry != block->FirstOp()->handler) {
                    execute();
                    return;
                }
                std::this_thread::sleep_for(std::chrono::milliseconds(2));
            } while (std::chrono::steady_clock::now() < deadline);
            assert(false && "LLVM did not install a mixed worker entry");
        });
        arm_thread.join();
        X86_EmuYield(owner_state);
        return 1;
    }, &worker_state);
    assert(X86_Run(owner, 0, 1) && data[0] >= 2);
    X86_Destroy(worker);
    X86_Destroy(owner);
    AArch64_DestroyRoundStop(stop);
}
#endif
#endif

void CheckDetachedPeerTeardown(X86_RunContext* run) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    const std::array loop{0x91002821u,  // add x1, x1, #10
                          0x91003042u,  // add x2, x2, #12
                          0xf1000400u,  // subs x0, x0, #1
                          0x54ffffa1u,  // b.ne .-12
                          0x14000000u}; // b .
    Put(code.data(), loop);
    auto* peer = X86_CreateForRun(run);
    assert(peer);
    AArch64_Reset(peer);
    assert(AArch64_MemMapHostPage(peer, Pc, code.data(), 5));
    AArch64_RegWrite(peer, 0, 128);
    Run(peer, Pc, 64);
    X86_Destroy(peer);
}
} // namespace

int main(int argc, char** argv) {
    using namespace std::string_view_literals;
    const auto mode = argc > 1 ? std::string_view(argv[1]) : ""sv;
    const bool region = mode.empty() || mode == "region"sv;
    const bool jit = mode != "off"sv;
    auto options = "JitHotThreshold=1\0"sv;
    if (!jit)
        options = "JitMode=off\0"sv;
    else if (mode == "region"sv)
        options = "JitMode=region\0JitHotThreshold=1\0"sv;
    else if (!mode.empty())
        options = "JitMode=exact\0JitHotThreshold=1\0"sv;
    char error[256]{};
    auto* run = X86_CreateRun(options.data(), options.size(), error, sizeof(error));
    if (!run)
        std::fprintf(stderr, "%s\n", error);
    assert(run);
    auto* state = X86_CreateForRun(run);
    assert(state);
    AArch64_Reset(state);
    CheckIndirectTargets(state, jit, region);
    if (!jit) {
        X86_Destroy(state);
        X86_DestroyRun(run);
        return 0;
    }
    const auto before = X86_GetLLVMJitBlockCount();
    CheckLoop(state, region);
    CheckBudgetModes(state, region);
    CheckConditionalFallthrough(state, region);
    CheckLocalConditionLayout(state);
    CheckMemory(state);
    CheckMemoryAddressBounds(state);
    CheckCompactSlots(state);
    CheckRegisterAndRefetch(state, region);
    CheckAtomicAndSystemReplay(state);
    CheckVectorStructureReplay(state);
    CheckJitIntegerFlags(state);
    CheckJitFlagConsumers(state);
    if (region) {
        CheckRegionNZCVJoin(state);
        CheckMultiplePageRegions();
        CheckRegionInstructionLimit();
        CheckRegionRejectedRoot();
        CheckRegionReplay(state);
        CheckRegionLoadTemporaries(state);
        CheckExclusiveAcrossRegion(state);
        CheckRegionOverlappingFallthrough(state);
        CheckRegionExternalLink(state, false);
        CheckRegionExternalLink(state, true);
    } else {
        CheckStandaloneReuse(state);
    }
#if FIBERCPU_AARCH64_SMP
    CheckSoloSharedScalarLoads(state);
    CheckMemoryModeTransition(state);
#if FIBERCPU_GUEST_I386
    CheckMixedOwnerLLVMExecution(run);
#endif
#endif
    CheckDetachedPeerTeardown(run);
    assert(X86_GetLLVMJitBlockCount() > before && X86_GetLLVMJitLiveBlockCount() > 0);
    X86_Destroy(state);
    X86_DestroyRun(run);
    assert(X86_GetLLVMJitLiveBlockCount() == 0);
}
