#undef NDEBUG
#include <algorithm>
#include <array>
#include <bit>
#include <cassert>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <source_location>
#include <string_view>
#include <thread>

#include "aarch64/dispatch.h"
#include "aarch64/integer.h"
#include "bindings.h"
#include "state.h"
#include "tlb_bootstrap.h"

namespace {
using namespace fiberish::aarch64;
using namespace fiberish::aarch64::detail;
using ArmBlock = fiberish::aarch64::detail::BasicBlock;

// Synthetic unlinked target for tests that reset a decoded branch link.
const ArmBlock InvalidLink{};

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

ArmBlock* Lookup(EmuState* state, uint64_t pc, const uint8_t* code) {
    return state->mmu.lookup_arm_block(pc, code);
}

uint64_t& BranchLink(const ArmBlock& block) {
    for (const auto* op = block.FirstOp(); op != block.Sentinel(); op = op->NextOp())
        if (op->Has(HasBranchLink))
            return GetExtraOperands(*op).secondary;
    std::abort();
}

void CheckJitInstalled(EmuState* state, uint64_t pc, unsigned budget, const uint8_t* code, unsigned minimum_size,
                       std::source_location caller = std::source_location::current()) {
    for (unsigned attempt = 0; attempt < 16; ++attempt) {
        AArch64_RegWrite(state, 0, 64);
        Run(state, pc, budget);
        const auto* block = Lookup(state, pc, code);
        if (block && block->header.entry != block->FirstOp()->handler) {
            if (minimum_size == 1)
                return;
            const auto* installed = static_cast<const fiberish::mem::PageRegion<ArmBlock>*>(block->RegionContext());
            if (installed && installed->count >= minimum_size && installed->guest_page == (pc & ~PageMask))
                return;
        }
    }
    const auto* block = Lookup(state, pc, code);
    std::fprintf(stderr, "%s:%u: JIT pc=0x%llx, compiled=%d, expected at least %u members\n", caller.function_name(),
                 caller.line(), static_cast<unsigned long long>(pc),
                 block && block->header.entry != block->FirstOp()->handler, minimum_size);
    assert(false && "The AArch64 JIT did not install the expected entry");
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
    CheckJitInstalled(state, Pc, 32, code.data(), region ? 2 : 1);
    const auto* first = Lookup(state, Pc, code.data());
    const auto* second = Lookup(state, Pc + 16, code.data());
    assert(first && second && !first->HasSentinel() && !second->HasSentinel());
    if (region) {
        assert(first->header.entry != second->header.entry);
        assert(first->RegionContext() == second->RegionContext());
        for (const auto* member : {first, second})
            BranchLink(*member) = BlockLink(&InvalidLink);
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

    CheckJitInstalled(state, Alias, 32, code.data(), region ? 2 : 1);
    const auto* alias = Lookup(state, Alias, code.data());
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
    constexpr auto options = "JitMode=region\0JitHotThreshold=8\0JitWorkers=0\0"sv;
    char error[256]{};
    auto* run = X86_CreateRun(options.data(), options.size(), error, sizeof(error));
    assert(run);
    auto* state = X86_CreateForRun(run);
    assert(state);
    AArch64_Reset(state);
    using Region = fiberish::mem::PageRegion<ArmBlock>;
    constexpr unsigned blocks = Region::MaxMembers + 2;
    constexpr unsigned stride = 12;
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    for (unsigned i = 0; i < blocks; ++i) {
        const auto imm = (i + 1 == blocks ? 1 - 3 * blocks : 1) & 0x03ffffffu;
        Put(code.data() + stride * i,
            std::array{0x91000421u, 0x91000252u, 0x14000000u | imm}); // add x1, #1; add x18, #0; b
    }
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, Alias, code.data(), 5));

    const auto install = [&](uint64_t page) {
        for (unsigned i = 0; i < blocks; ++i)
            Run(state, page + stride * i, 3);
        CheckJitInstalled(state, page, 3, code.data(), Region::MaxMembers);
        const auto* first = Lookup(state, page, code.data());
        const auto* first_region = static_cast<const Region*>(first->RegionContext());
        const auto first_entry = first->header.entry;
        assert(first_region->count == Region::MaxMembers);
        auto second_pc = page;
        while (Lookup(state, second_pc, code.data())->RegionContext() == first_region)
            second_pc += stride;
        CheckJitInstalled(state, second_pc, 3, code.data(), 2);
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
    Run(state, Pc, 3 * blocks);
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

void CheckRegionRejectedRoot() {
    using namespace std::string_view_literals;
    constexpr auto options = "JitMode=region\0JitHotThreshold=8\0JitWorkers=0\0"sv;
    char error[256]{};
    auto* run = X86_CreateRun(options.data(), options.size(), error, sizeof(error));
    assert(run);
    auto* state = X86_CreateForRun(run);
    assert(state);
    AArch64_Reset(state);
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    Put(code.data(), std::array{0x91000421u, 0x91000252u, 0xd4200000u});      // add; add; brk
    Put(code.data() + 16, std::array{0x91000442u, 0x91000252u, 0x14000002u}); // add; add; b Pc + 32
    Put(code.data() + 32, std::array{0x91000463u, 0x91000252u, 0x17fffff6u}); // add; add; b Pc
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    Run(state, Pc + 16, 3);
    Run(state, Pc + 32, 3);
    CheckJitInstalled(state, Pc, 3, code.data(), 1);
    CheckJitInstalled(state, Pc + 16, 6, code.data(), 2);
    const auto* root = Lookup(state, Pc, code.data());
    const auto* first = Lookup(state, Pc + 16, code.data());
    const auto* second = Lookup(state, Pc + 32, code.data());
    assert(!root->RegionContext() && first->RegionContext() && first->RegionContext() == second->RegionContext());
    AArch64_RegWrite(state, 1, 0);
    Run(state, Pc, 3);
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
    CheckJitInstalled(state, Pc, 32, code.data(), 2);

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
    CheckJitInstalled(state, Pc, 32, code.data(), 2);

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
    CheckJitInstalled(state, Pc, 20, code.data(), region ? 2 : 1);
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
    CheckJitInstalled(state, Pc, 20, code.data(), region ? 2 : 1);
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
    CheckJitInstalled(state, Pc, 64, code.data(), 1);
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
                                0x91000252u,   // add x18, x18, #0
                                0x140003fbu}); // b to the next page
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    AArch64_RegWrite(state, 0, 1);
    AArch64_RegWrite(state, 2, 0);
    Run(state, Pc, 2);
    Run(state, Pc + 8, 1);
    assert(Lookup(state, Pc, code.data())->inst_count() == 6);
    assert(Lookup(state, Pc + 8, code.data())->inst_count() == 4);
    CheckJitInstalled(state, Pc, 6, code.data(), 2);

    AArch64_RegWrite(state, 1, UINT64_MAX);
    AArch64_RegWrite(state, 32, Pc);
    assert(AArch64_RunSlice(state, 2));
    assert(AArch64_RegRead(state, 32) == Pc + 8);
    assert(AArch64_RegRead(state, 1) == 0 && state->arm->nzcv == (Zero | Carry));
    assert(AArch64_RunSlice(state, 2));
    assert(AArch64_RegRead(state, 32) == Pc + PageBytes && state->arm->nzcv == Negative);

    AArch64_RegWrite(state, 1, UINT64_MAX);
    Run(state, Pc, 6);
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
    CheckJitInstalled(state, start, 16, code.data(), 2);
    Run(state, external, 2);

    auto* first = Lookup(state, start, code.data());
    auto* second = Lookup(state, second_pc, code.data());
    auto* target = Lookup(state, external, next.data());
    assert(first && second && target && first->header.entry != second->header.entry);
    assert(first->RegionContext() && first->RegionContext() == second->RegionContext());
    assert(!first->HasSentinel() && second->HasSentinel());
    auto& first_exit = BranchLink(*first);
    auto& second_exit = second->Sentinel()->payload;
    first_exit = second_exit = BlockLink(&InvalidLink);
    AArch64_RegWrite(state, 7, external);
    for (unsigned run = 0; run < 2; ++run) {
        AArch64_RegWrite(state, 0, 1);
        AArch64_RegWrite(state, 1, 0);
        Run(state, start, 10);
        assert(AArch64_RegRead(state, 1) == 9 && AArch64_RegRead(state, 32) == external + 4);
        assert(AArch64_RegRead(state, 30) == second_pc);
        assert(LoadBlockLink(first_exit) == &InvalidLink && LoadBlockLink(second_exit) == target);
    }

    AArch64_MemUnmap(state, Pc, 2 * PageBytes);
}

void CheckIndirectTargets(EmuState* state, bool jit) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> source{}, targets{}, replacement{}, conflicting{};
    constexpr uint64_t dest = Pc + PageBytes;
    constexpr unsigned stride = 16;
    constexpr unsigned collision = 5;
    constexpr auto conflicting_page = dest + std::max<size_t>(PageBytes, IndirectBranchCache::Capacity * 4);
    const auto address = [=](unsigned i) { return i == collision ? conflicting_page + stride : dest + stride * i; };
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
    Put(conflicting.data() + stride, std::array{add_x1 | (7u << 10), loop});
    assert(AArch64_MemMapHostPage(state, Pc, source.data(), 5));
    assert(AArch64_MemMapHostPage(state, dest, targets.data(), 5));
    assert(AArch64_MemMapHostPage(state, conflicting_page, conflicting.data(), 5));
#if FIBERCPU_AARCH64_SMP
    assert(AArch64_MemMapHostPage(state, Alias, targets.data(), 1));
#else
    assert(AArch64_MemMapHostPage(state, Alias, targets.data(), 3));
#endif

    const auto branch = [&](uint64_t site, unsigned i, unsigned value, bool fault = false) {
        const auto pc = address(i);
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
    Run(state, address(collision), 2);
    if (jit)
        CheckJitInstalled(state, dest + stride, 2, targets.data(), 1);
    const auto warm_source = [&](uint64_t site) {
        AArch64_RegWrite(state, site == blr ? 7 : 30, dest + stride);
        Run(state, site - 4, budget);
    };
    warm_source(blr);
    warm_source(ret);
    auto& blr_link = BranchLink(*Lookup(state, blr, source.data()));
    auto& ret_link = BranchLink(*Lookup(state, ret, source.data()));

    const auto target = [&](unsigned i) {
        return Lookup(state, address(i), i == collision ? conflicting.data() : targets.data());
    };
    auto* cache = state->mmu.code_cache().arm_indirect_targets.get();
    assert(cache);
    blr_link = ret_link = BlockLink(&InvalidLink);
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
    blr_link = BlockLink(&InvalidLink);
    branch(blr, 1, 5);
    assert(cache->Find(dest + stride) == target(1));

    AArch64_MemProtect(state, dest, PageBytes, 1);
    branch(blr, 1, 0, true);
    AArch64_MemUnmap(state, dest, PageBytes);
    branch(ret, 3, 0, true);
    Put(replacement.data() + stride, std::array{add_x1 | (6u << 10), loop});
    assert(AArch64_MemMapHostPage(state, dest, replacement.data(), 5));
    branch(blr, 1, 6);
    blr_link = BlockLink(&InvalidLink);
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
    assert(state->mmu.code_cache().generation == generation && !cache->Find(dest + stride)->IsValid());
    branch(blr, 1, 6);
    assert(state->mmu.code_cache().generation != generation);

    generation = state->mmu.code_cache().generation;
    X86_ResetAllCodeCache(state);
    assert(state->mmu.code_cache().generation != generation && !state->mmu.code_cache().arm_indirect_targets);
    branch(blr, 1, 6);
    AArch64_MemUnmap(state, Alias, PageBytes);
    AArch64_MemUnmap(state, conflicting_page, PageBytes);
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
    CheckJitInstalled(state, address, 12, code.data(), 1);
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

void CheckUnalignedJitMemory(EmuState* state) {
    constexpr uint64_t code_page = 0x10000, data_page = 0x20000;
    constexpr uint64_t high_page = (uint64_t{1} << 32) + data_page;
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{}, data{}, next{}, high{};
    Put(code.data(), std::array{0x91000421u, 0xf9400043u, 0xf9000083u, 0x14000000u});
    assert(AArch64_MemMapHostPage(state, code_page, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, data_page, data.data(), 3));
    assert(AArch64_MemMapHostPage(state, data_page + PageBytes, next.data(), 3));
    assert(AArch64_MemMapHostPage(state, high_page, high.data(), 3));

    const auto copy = [&](uint64_t from, uint64_t to) {
        AArch64_RegWrite(state, 2, from);
        AArch64_RegWrite(state, 4, to);
        AArch64_RegWrite(state, 32, code_page);
        assert(AArch64_RunSliceWithMemoryMode(state, 4, 0, 0));
        assert(AArch64_RegRead(state, 32) == code_page + 12);
    };
    copy(data_page, data_page + 8);
    const auto* block = Lookup(state, code_page, code.data());
    assert(block && block->header.entry != block->FirstOp()->handler);

    constexpr uint64_t magic = 0xc0ffeecafe123456;
    const auto* bytes = reinterpret_cast<const uint8_t*>(&magic);
    std::memcpy(data.data() + 17, bytes, sizeof(magic));
    copy(data_page + 17, data_page + 33);
    assert(std::memcmp(data.data() + 33, bytes, sizeof(magic)) == 0);
    copy(data_page + 17, data_page + PageBytes - 3);
    assert(std::memcmp(data.data() + PageBytes - 3, bytes, 3) == 0);
    assert(std::memcmp(next.data(), bytes + 3, sizeof(magic) - 3) == 0);
    copy(data_page + PageBytes - 3, data_page + 48);
    assert(std::memcmp(data.data() + 48, bytes, sizeof(magic)) == 0);
    std::memcpy(high.data(), bytes, sizeof(magic));
    copy(high_page, data_page + 64);
    assert(std::memcmp(data.data() + 64, bytes, sizeof(magic)) == 0);
}

void CheckJitStackAlignment(EmuState* state) {
    constexpr uint64_t stack = 0x400'0000;
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    alignas(PageBytes) std::array<uint64_t, PageBytes / 8> frame{};
    constexpr std::array words{
        0xa9bf0fe2u, // stp x2, x3, [sp, #-16]!
        0xf94007e4u, // ldr x4, [sp, #8]
        0x910043ffu, // add sp, sp, #16
        0xf94007e5u, // ldr x5, [sp, #8]
        0x910023ffu, // add sp, sp, #8
        0xf94003e6u, // ldr x6, [sp]
        0x14000000u, // b .
    };
    Put(code.data(), words);
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, stack, reinterpret_cast<uint8_t*>(frame.data()), 3));
    frame[3] = 1234;
    AArch64_RegWrite(state, 2, 56);
    AArch64_RegWrite(state, 3, 78);
    AArch64_RegWrite(state, 6, 99);
    AArch64_RegWrite(state, 31, stack + 16);
    CheckJitInstalled(state, Pc, words.size(), code.data(), 1);
    AArch64_RegWrite(state, 31, stack + 16);
    Run(state, Pc, words.size());
    assert(AArch64_RegRead(state, 4) == 78 && AArch64_RegRead(state, 5) == 1234);
    assert(AArch64_RegRead(state, 6) == 99 && AArch64_RegRead(state, 31) == stack + 24);
    assert(X86_GetFaultVector(state) == 11 && AArch64_RegRead(state, 32) == Pc + 20);
    AArch64_MemUnmap(state, stack, PageBytes);
    AArch64_MemUnmap(state, Pc, PageBytes);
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
        CheckJitInstalled(state, pc, 16, code.data(), 1);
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

        // Tagged accesses side-exit the compiled block and use normal memory replay.
        std::fill_n(low.begin() + 16, width, 0);
        run_once(2ULL << 56, (0xafULL << 56) | 16);
        assert(AArch64_RegRead(state, 32) == pc + 16);
        assert(std::equal(low.begin() + 16, low.begin() + 16 + width, low.begin()));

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
    CheckJitInstalled(state, Pc, 21, code.data(), 1);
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

void CheckRegisterAndRefetch(EmuState* state) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    Put(code.data(), std::array{0x91000252u,   // add x18, x18, #0
                                0x91000273u,   // add x19, x19, #0
                                0xd51b4208u,   // msr nzcv, x8
                                0x9a8900a5u,   // csel x5, x5, x9, eq
                                0x14000001u,   // b .+4
                                0x91000252u,   // add x18, x18, #0
                                0x91000273u,   // add x19, x19, #0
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
    CheckJitInstalled(state, Pc, 12, code.data(), 1);
    CheckJitInstalled(state, Pc + 20, 7, code.data(), 1);

    AArch64_RegWrite(state, 5, 42);
    AArch64_RegWrite(state, 9, 77);
    AArch64_RegWrite(state, 6, UINT64_MAX);
    Run(state, Pc, 12);
    assert(AArch64_RegRead(state, 32) == Pc + 48);
    assert(AArch64_RegRead(state, 5) == 42 && AArch64_RegRead(state, 6) == UINT64_MAX);
    assert(AArch64_RegRead(state, 66) == 0x0606060606060606 && AArch64_RegRead(state, 67) == 0x0606060606060606);
    assert(AArch64_RegRead(state, 68) == std::bit_cast<uint64_t>(3.0));
    assert(state->arm->nzcv == 0x20000000);
    Run(state, Pc + 48, 1);
    assert(AArch64_RegRead(state, 6) == 0x20000000);
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckAtomicAndSystemFallback(EmuState* state) {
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
    Put(code.data(), std::array{0xf9000082u,                     // str x2, [x4]
                                0x91000252u, 0x14000006u});      // b Pc + 32
    Put(code.data() + 32, std::array{0xf9000482u,                // str x2, [x4, #8]
                                     0x91000252u, 0x140003fau}); // b Pc + PageBytes + 16
    Put(atomics.data(), std::array{0xc85f7c6au,                  // ldxr x10, [x3]
                                   0x17fffbffu});                // b Pc
    Put(atomics.data() + 16, std::array{0xc80b7c62u,             // stxr w11, x2, [x3]
                                        0x14000000u});
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, Pc + PageBytes, atomics.data(), 5));
    assert(AArch64_MemMapHostPage(state, Data, data.data(), 3));
    AArch64_RegWrite(state, 2, 0);
    AArch64_RegWrite(state, 3, Data);
    AArch64_RegWrite(state, 4, Data);
    // Decode both members before the region reaches its hot threshold.
    Run(state, Pc + 32, 1);
    CheckJitInstalled(state, Pc, 6, code.data(), 2);
    assert(Lookup(state, Pc, code.data())->RegionContext() == Lookup(state, Pc + 32, code.data())->RegionContext());

    // Store the same value back so STXR can fail only if the store cleared the monitor.
    for (const bool overlap : {false, true}) {
        AArch64_RegWrite(state, 4, Data + (overlap ? 0 : 8));
        AArch64_RegWrite(state, 11, UINT64_MAX);
        Run(state, Pc + PageBytes, 9);
        assert(AArch64_RegRead(state, 32) == Pc + PageBytes + 20);
        assert(AArch64_RegRead(state, 10) == 0 && AArch64_RegRead(state, 11) == unsigned(overlap));
    }
    AArch64_MemUnmap(state, Data, PageBytes);
    AArch64_MemUnmap(state, Pc, 2 * PageBytes);
}

void CheckVectorStructureFallback(EmuState* state) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{}, data{};
    Put(code.data(), std::array{0x4cdfa063u,   // ld1 {v3.16b, v4.16b}, [x3], #32
                                0x4c9fa063u}); // st1 {v3.16b, v4.16b}, [x3], #32
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, Data, data.data(), 3));
    for (unsigned i = 0; i < 32; ++i)
        data[i] = uint8_t(i);
    AArch64_RegWrite(state, 3, Data);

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

void CheckIndexedSaturatingMultiplyFallback(EmuState* state) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    Put(code.data(), std::array{0x910004c6u,   // add x6, x6, #1
                                0x910004e7u,   // add x7, x7, #1
                                0x4f81c042u,   // sqdmulh v2.4s, v2.4s, v1.s[0]
                                0x4f80d084u,   // sqrdmulh v4.4s, v4.4s, v0.s[0]
                                0x91000508u,   // add x8, x8, #1
                                0x14000000u}); // b .
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    CheckJitInstalled(state, Pc, 6, code.data(), 1);
    state->arm->v[0] = {0x40000000, 0};
    state->arm->v[1] = {0x80000000, 0};
    state->arm->v[2] = {0xffffffff80000000, 0x7fffffff00000001};
    state->arm->v[4] = {0x00000003fffffffd, 0x00000001ffffffff};
    state->arm->fpsr = 1u << 1;
    AArch64_RegWrite(state, 6, 0);
    AArch64_RegWrite(state, 7, 0);
    AArch64_RegWrite(state, 8, 0);
    Run(state, Pc, 6);
    assert(AArch64_RegRead(state, 32) == Pc + 20);
    assert(AArch64_RegRead(state, 6) == 1 && AArch64_RegRead(state, 7) == 1 && AArch64_RegRead(state, 8) == 1);
    assert(state->arm->v[2].lo == 0x000000017fffffff && state->arm->v[2].hi == 0x80000001ffffffff);
    assert(state->arm->v[4].lo == 0x00000002ffffffff && state->arm->v[4].hi == 0x0000000100000000);
    assert(state->arm->fpsr == ((1u << 27) | (1u << 1)));
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckThreeSameSaturatingMultiplyFallback(EmuState* state) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    Put(code.data(), std::array{0x910004c6u,   // add x6, x6, #1
                                0x910004e7u,   // add x7, x7, #1
                                0x6e71b431u,   // sqrdmulh v17.8h, v1.8h, v17.8h (libhwui.so+0x33cde4)
                                0x4ea3b442u,   // sqdmulh v2.4s, v2.4s, v3.4s
                                0x7e65b484u,   // sqrdmulh h4, h4, h5
                                0x91000508u,   // add x8, x8, #1
                                0x14000000u}); // b .
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    CheckJitInstalled(state, Pc, 7, code.data(), 1);
    state->arm->v[1] = {0x7fff0003fffd8000, 0x4000c00080000001};
    state->arm->v[17] = {0x8000400040008000, 0x400040007fff4000};
    state->arm->v[2] = {0xffffffff80000000, 0x00000003fffffffd};
    state->arm->v[3] = {0x8000000080000000, 0x4000000040000000};
    state->arm->v[4] = {0x8000800080000003, 0x8000800080008000};
    state->arm->v[5] = {0x8000800080004000, 0x8000800080008000};
    state->arm->fpsr = 1u << 1;
    AArch64_RegWrite(state, 6, 0);
    AArch64_RegWrite(state, 7, 0);
    AArch64_RegWrite(state, 8, 0);
    Run(state, Pc, 7);
    assert(AArch64_RegRead(state, 32) == Pc + 24);
    assert(AArch64_RegRead(state, 6) == 1 && AArch64_RegRead(state, 7) == 1 && AArch64_RegRead(state, 8) == 1);
    assert(state->arm->v[17].lo == 0x80010002ffff7fff && state->arm->v[17].hi == 0x2000e00080010001);
    assert(state->arm->v[2].lo == 0x000000017fffffff && state->arm->v[2].hi == 0x00000001fffffffe);
    assert(state->arm->v[4].lo == 0x0002 && state->arm->v[4].hi == 0);
    assert(state->arm->fpsr == ((1u << 27) | (1u << 1)));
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
        Put(code.data() + i * 32, std::array{0x91000252u, 0x91000273u, words[i], 0x17fffffdu}); // b to the flag setter
        Put(code.data() + i * 32 + 16, std::array{0x91000252u, 0x91000273u, words[i] | wide, 0x17fffffdu});
    }
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));

    for (unsigned width : {32u, 64u}) {
        const auto sign = uint64_t{1} << (width - 1);
        const auto mask = sign | (sign - 1);
        const auto check = [&](unsigned op, uint64_t left, uint64_t right, uint32_t initial, uint64_t result,
                               uint32_t flags) {
            const auto pc = Pc + op * 32 + (width == 64 ? 16 : 0);
            CheckJitInstalled(state, pc, 4, code.data(), 1);
            AArch64_RegWrite(state, 1, left);
            AArch64_RegWrite(state, 2, right);
            AArch64_RegWrite(state, 3, UINT64_MAX);
            state->arm->nzcv = initial;
            Run(state, pc, 4);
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
        0x6b226c3fu, // cmp w1, w2, uxtx #3
        0x6b22ec3fu, // cmp w1, w2, sxtx #3
        0x7200003fu, // tst w1, #1
        0x6a020423u, // ands w3, w1, w2, lsl #1
        0x6a220023u, // bics w3, w1, w2
    };
    constexpr auto conditions = 14u;
    constexpr auto count = producers.size() + 2 * conditions;
    constexpr auto steps = conditions + 5;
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
            words[0] = 0x91000294u; // add x20, x20, #0
            words[1] = 0x910002b5u; // add x21, x21, #0
            words[2] = producer | width_bit;
            for (unsigned cond = 0; cond < conditions; ++cond) {
                // Rotate through CSEL, CSINC, CSINV and CSNEG.
                words[3 + cond] =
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
            CheckJitInstalled(state, pc, steps, code.data(), 1);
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

void CheckJitIntegerPairs(EmuState* state) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    constexpr std::array words{
        0x1b037c43u, // mul w3, w2, w3
        0x0b040063u, // add w3, w3, w4
        0x9b057c65u, // mul x5, x3, x5
        0xcb0500c5u, // sub x5, x6, x5
        0x937ffce7u, // asr x7, x7, #63
        0xea070107u, // ands x7, x8, x7
        0x531f7929u, // lsl w9, w9, #1
        0x4b090149u, // sub w9, w10, w9
        0xd350fd6bu, // lsr x11, x11, #16
        0xca0c016bu, // eor x11, x11, x12
        0x9b117e10u, // mul x16, x16, x17
        0x8b100210u, // add x16, x16, x16, uses the product twice
        0x14000000u, // b .
    };
    Put(code.data(), words);
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    CheckJitInstalled(state, Pc, words.size(), code.data(), 1);
    constexpr uint64_t sign = uint64_t{1} << 63;
    const auto setup = [&] {
        constexpr std::array<uint64_t, 11> inputs{
            5, 0x1'0000'0003, 7, 9, 100, sign, sign | 1, UINT32_MAX, 3, sign, 0x1234,
        };
        for (unsigned i = 0; i < inputs.size(); ++i)
            AArch64_RegWrite(state, i + 2, inputs[i]);
        AArch64_RegWrite(state, 16, 4);
        AArch64_RegWrite(state, 17, 11);
        state->arm->nzcv = Zero | Carry | Overflow;
    };
    setup();
    Run(state, Pc, words.size());
    assert(AArch64_RegRead(state, 3) == 22 && AArch64_RegRead(state, 5) == uint64_t{100} - 22 * 9);
    assert(AArch64_RegRead(state, 7) == (sign | 1) && state->arm->nzcv == Negative);
    assert(AArch64_RegRead(state, 9) == 5);
    assert(AArch64_RegRead(state, 11) == ((sign >> 16) ^ 0x1234));
    assert(AArch64_RegRead(state, 16) == 88);
    setup();
    Run(state, Pc, 1);
    assert(AArch64_RegRead(state, 3) == 15 && AArch64_RegRead(state, 32) == Pc + 4);
    CheckJitInstalled(state, Pc + 4, words.size() - 1, code.data(), 1);
    setup();
    Run(state, Pc + 4, words.size() - 1);
    assert(AArch64_RegRead(state, 3) == 10 && AArch64_RegRead(state, 5) == 10);
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckJitRegisterPressure(EmuState* state) {
    constexpr uint64_t data_pc = 0x1200'0000;
    constexpr unsigned taken = 0x200;
    constexpr unsigned branch = 16;
    constexpr unsigned load = 23;
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    alignas(PageBytes) std::array<uint64_t, PageBytes / sizeof(uint64_t)> data{};
    constexpr auto increment = [](unsigned reg) { return 0x91000400u | (reg << 5) | reg; };
    std::array<uint32_t, 26> words{};
    for (unsigned reg = 2; reg <= 17; ++reg)
        words[reg - 2] = increment(reg);
    words[branch] = 0x37000000u | ((taken / 4 - branch) << 5); // tbnz w0, #0, taken
    for (unsigned reg = 18; reg <= 22; ++reg)
        words[reg - 1] = increment(reg);
    words[22] = 0x8b0202c2u;   // add x2, x22, x2
    words[load] = 0xf9400037u; // ldr x23, [x1]
    words[24] = increment(23);
    words.back() = 0x14000000u; // b .
    Put(code.data(), words);
    Put(code.data() + taken, std::array{increment(24), 0x14000000u});
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, data_pc, reinterpret_cast<uint8_t*>(data.data()), 3));
    data[0] = 1234;
    AArch64_RegWrite(state, 1, data_pc);
    CheckJitInstalled(state, Pc, words.size(), code.data(), 1);

    const auto reset_inputs = [&](uint64_t flag, uint64_t address) {
        AArch64_RegWrite(state, 0, flag);
        AArch64_RegWrite(state, 1, address);
        for (unsigned reg = 2; reg <= 24; ++reg)
            AArch64_RegWrite(state, reg, 100 + reg);
    };
    reset_inputs(1, data_pc);
    Run(state, Pc, words.size());
    for (unsigned reg = 2; reg <= 23; ++reg)
        assert(AArch64_RegRead(state, reg) == 100 + reg + (reg <= 17));
    assert(AArch64_RegRead(state, 24) == 125 && AArch64_RegRead(state, 32) == Pc + taken + 4);

    for (bool fault : {false, true}) {
        reset_inputs(0, fault ? data_pc + PageBytes : data_pc);
        Run(state, Pc, words.size());
        assert(AArch64_RegRead(state, 2) == 226);
        for (unsigned reg = 3; reg <= 22; ++reg)
            assert(AArch64_RegRead(state, reg) == 101 + reg);
        assert(AArch64_RegRead(state, 23) == (fault ? 123 : 1235));
        assert(AArch64_RegRead(state, 24) == 124);
        assert(X86_GetFaultVector(state) == (fault ? 14 : -1));
        if (fault)
            assert(AArch64_RegRead(state, 32) == Pc + load * 4);
    }
    AArch64_MemUnmap(state, data_pc, PageBytes);
    AArch64_MemUnmap(state, Pc, PageBytes);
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
    CheckJitInstalled(state, Pc, 6, code.data(), 3);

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

void CheckRegionLocalRegisters(EmuState* state) {
    constexpr uint64_t data_pc = 0x1300'0000;
    constexpr unsigned second = 0x80;
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    alignas(PageBytes) std::array<uint64_t, PageBytes / sizeof(uint64_t)> data{};
    Put(code.data(), std::array{0x91000442u,            // add x2, x2, #1
                                0x91000673u,            // add x19, x19, #1
                                0x91000694u,            // add x20, x20, #1
                                0x1400001du});          // b second
    Put(code.data() + second, std::array{0x91000842u,   // add x2, x2, #2
                                         0x910006d6u,   // add x22, x22, #1
                                         0xf9400037u,   // ldr x23, [x1]
                                         0xf1000400u,   // subs x0, x0, #1
                                         0x54fffb81u,   // b.ne start
                                         0x14000000u}); // b .
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    assert(AArch64_MemMapHostPage(state, data_pc, reinterpret_cast<uint8_t*>(data.data()), 3));
    data[0] = 4567;
    AArch64_RegWrite(state, 1, data_pc);
    CheckJitInstalled(state, Pc, 18, code.data(), 2);

    const auto reset_inputs = [&](unsigned loops, uint64_t address) {
        AArch64_RegWrite(state, 0, loops);
        AArch64_RegWrite(state, 1, address);
        for (unsigned reg : {2, 19, 20, 22, 23})
            AArch64_RegWrite(state, reg, 100 + reg);
    };
    reset_inputs(2, data_pc);
    Run(state, Pc, 18);
    assert(AArch64_RegRead(state, 2) == 108);
    assert(AArch64_RegRead(state, 19) == 121 && AArch64_RegRead(state, 20) == 122);
    assert(AArch64_RegRead(state, 22) == 124 && AArch64_RegRead(state, 23) == 4567);

    reset_inputs(1, data_pc);
    Run(state, Pc + second, 5);
    assert(AArch64_RegRead(state, 2) == 104);
    assert(AArch64_RegRead(state, 19) == 119 && AArch64_RegRead(state, 20) == 120);
    assert(AArch64_RegRead(state, 22) == 123 && AArch64_RegRead(state, 23) == 4567);

    reset_inputs(2, data_pc + PageBytes);
    Run(state, Pc, 18);
    assert(X86_GetFaultVector(state) == 14 && AArch64_RegRead(state, 32) == Pc + second + 8);
    assert(AArch64_RegRead(state, 0) == 2 && AArch64_RegRead(state, 2) == 105);
    assert(AArch64_RegRead(state, 19) == 120 && AArch64_RegRead(state, 20) == 121);
    assert(AArch64_RegRead(state, 22) == 123 && AArch64_RegRead(state, 23) == 123);
    AArch64_MemUnmap(state, data_pc, PageBytes);
    AArch64_MemUnmap(state, Pc, PageBytes);
}

void CheckStandaloneRelocation(EmuState* state) {
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    constexpr uint64_t Other = 128;
    const std::array words{0x1000000eu,  // adr x14, .
                           0x14000002u}; // b .+8
    Put(code.data(), words);
    Put(code.data() + Other, words);
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    CheckJitInstalled(state, Pc, 2, code.data(), 1);
    CheckJitInstalled(state, Pc + Other, 2, code.data(), 1);

    Run(state, Pc + Other, 2);
    assert(AArch64_RegRead(state, 14) == Pc + Other);
    assert(AArch64_RegRead(state, 32) == Pc + Other + 12);
    Run(state, Pc, 2);
    assert(AArch64_RegRead(state, 14) == Pc);
    assert(AArch64_RegRead(state, 32) == Pc + 12);
    AArch64_MemUnmap(state, Pc, PageBytes);
}

#if FIBERCPU_AARCH64_SMP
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
            if (block && block->header.entry != block->FirstOp()->handler)
                return block->header.entry;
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
void CheckMixedOwnerExecution(X86_RunContext* run) {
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
    X86_SetInterruptHook(
        owner, 0x80,
        [](EmuState* owner_state, uint32_t, void* userdata) {
            const auto& work = *static_cast<const WorkerState*>(userdata);
            // The AArch64 lane must be able to install and run code during the owner callback.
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
                assert(false && "The AArch64 JIT did not install a mixed worker entry");
            });
            arm_thread.join();
            X86_EmuYield(owner_state);
            return 1;
        },
        &worker_state);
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

void CheckAsyncForwardJoin(bool region) {
    using namespace std::string_view_literals;
    const auto options = region ? "JitMode=region\0JitHotThreshold=1\0JitWorkers=2\0"sv
                                : "JitMode=exact\0JitHotThreshold=1\0JitWorkers=2\0"sv;
    char error[256]{};
    auto* run = X86_CreateRun(options.data(), options.size(), error, sizeof(error));
    assert(run);
    auto* state = X86_CreateForRun(run);
    assert(state);
    AArch64_Reset(state);
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{};
    constexpr std::array words{
        0x91000484u, // add x4, x4, #1
        0xb4000060u, // cbz x0, .+12
        0xb1000463u, // adds x3, x3, #1
        0xd37df042u, // lsl x2, x2, #3
        0xca050042u, // eor x2, x2, x5 (join)
        0x91000421u, // add x1, x1, #1
        0x14000001u, // b .+4
        0x910004c6u, // add x6, x6, #1
        0x910004e7u, // add x7, x7, #1
        0x14000000u, // b .
    };
    Put(code.data(), words);
    assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
    for (;;) {
        AArch64_RegWrite(state, 0, 1);
        Run(state, Pc, 7);
        const auto* block = Lookup(state, Pc, code.data());
        if (block && block->header.entry != block->FirstOp()->handler)
            break;
        assert(std::chrono::steady_clock::now() < deadline);
        std::this_thread::sleep_for(std::chrono::milliseconds(2));
    }

    for (const bool taken : {false, true}) {
        const std::array<uint64_t, 8> regs{!taken, 0, 5, 3, 0, 1, 0, 0};
        for (unsigned reg = 0; reg < regs.size(); ++reg)
            AArch64_RegWrite(state, reg, regs[reg]);
        state->arm->nzcv = Negative | Carry;
        Run(state, Pc, 7);
        assert(AArch64_RegRead(state, 1) == 1 && AArch64_RegRead(state, 4) == 1);
        assert(AArch64_RegRead(state, 2) == (taken ? 4 : 41));
        assert(AArch64_RegRead(state, 3) == (taken ? 3 : 4));
        assert(state->arm->nzcv == (taken ? Negative | Carry : 0));
        // The taken branch spends two saved instructions in the next block.
        assert(AArch64_RegRead(state, 6) == taken && AArch64_RegRead(state, 7) == taken);
        assert(AArch64_RegRead(state, 32) == Pc + (taken ? 36 : 28));
    }
    X86_Destroy(state);
    X86_DestroyRun(run);
}

void CheckNativeJitAtomicsAndBarriers(EmuState* state) {
    constexpr uint64_t LowData = 0x2000'0000;
    alignas(PageBytes) std::array<uint8_t, PageBytes> code{}, data{};
    assert(AArch64_MemMapHostPage(state, Data, data.data(), 3));
    AArch64_MemUnmap(state, Data, PageBytes);
    assert(AArch64_MemMapHostPage(state, LowData, data.data(), 3));

    const auto run_block = [&](const auto& words, uint64_t budget) {
        std::memset(code.data(), 0, PageBytes);
        Put(code.data(), words);
        assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
        // Execute multiple passes: decode, trigger JIT compilation, and run compiled native code.
        for (int pass = 0; pass < 4; ++pass) {
            Run(state, Pc, budget);
            assert(X86_GetFaultVector(state) == -1);
        }
#if (defined(__aarch64__) || defined(_M_ARM64)) && !defined(FIBERCPU_AARCH64_STANDARD_THREAD_ABI) &&                   \
    !FIBERCPU_AARCH64_MICRO_TLB && FIBERCPU_AARCH64_PIN_COUNT >= 2 && FIBERCPU_AARCH64_PIN_COUNT <= 3
        const auto* block = Lookup(state, Pc, code.data());
        assert(block && block->header.entry != block->FirstOp()->handler);
#endif
        AArch64_MemUnmap(state, Pc, PageBytes);
    };

    // 1. Barriers, hints, CLREX, LDAR*, LDAPR*, STLR* (8/16/32/64-bit) with NZCV preservation.
    {
        const std::array words{
            0xd5033bbfu, // dmb ish
            0xd50339bfu, // dmb ishld
            0xd5033abfu, // dmb ishst
            0xd5033b9fu, // dsb ish
            0xd503203fu, // yield
            0xd5033f5fu, // clrex
            0xc89ffc61u, // stlr x1, [x3]
            0xc8dffc62u, // ldar x2, [x3]
            0xf8bfc064u, // ldapr x4, [x3]
            0x889ffc65u, // stlr w5, [x3]
            0x88dffc66u, // ldar w6, [x3]
            0x489ffc67u, // stlrh w7, [x3]
            0x48dffc68u, // ldarh w8, [x3]
            0x089ffc69u, // stlrb w9, [x3]
            0x08dffc6au, // ldarb w10, [x3]
            0x38bfc06bu, // ldaprb w11, [x3]
            0x14000000u, // b .
        };
        AArch64_RegWrite(state, 1, 0x1122334455667788ULL);
        AArch64_RegWrite(state, 3, LowData);
        AArch64_RegWrite(state, 5, 0xdeadbeefcafebabeULL);
        AArch64_RegWrite(state, 7, 0xffff1234ULL);
        AArch64_RegWrite(state, 9, 0xffffff5aULL);
        state->arm->nzcv = Negative | Carry;
        run_block(words, words.size());
        assert(AArch64_RegRead(state, 2) == 0x1122334455667788ULL);
        assert(AArch64_RegRead(state, 4) == 0x1122334455667788ULL);
        assert(AArch64_RegRead(state, 6) == 0xcafebabeULL);
        assert(AArch64_RegRead(state, 8) == 0x1234ULL);
        assert(AArch64_RegRead(state, 10) == 0x5aULL);
        assert(AArch64_RegRead(state, 11) == 0x5aULL);
        assert(state->arm->nzcv == (Negative | Carry));
    }

    // 2. CAS* (8/16/32/64-bit, match/mismatch, rm==rn, rm==rd, rm==31) + NZCV preservation.
    {
        const std::array words{
            0xc8e0fc61u, // casal x0, x1, [x3]
            0x88e47c65u, // casa w4, w5, [x3]
            0x48a6fc67u, // caslh w6, w7, [x3]
            0x08a87c69u, // casb w8, w9, [x3]
            0xc8fffc6au, // casal xzr, x10, [x3]
            0x14000000u, // b .
        };
        std::memset(code.data(), 0, PageBytes);
        Put(code.data(), words);
        assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
        for (int pass = 0; pass < 4; ++pass) {
            uint64_t val = 0x1122334455667788ULL;
            std::memcpy(data.data(), &val, sizeof(val));
            AArch64_RegWrite(state, 3, LowData);
            AArch64_RegWrite(state, 0, val); // match -> store x1
            AArch64_RegWrite(state, 1, 0xaabbccdd12345678ULL);
            AArch64_RegWrite(state, 4, 0x99999999ULL); // mismatch -> reads 0x12345678
            AArch64_RegWrite(state, 5, 0x00000001ULL);
            AArch64_RegWrite(state, 6, 0x5678ULL); // match low16 -> store 0x9abc
            AArch64_RegWrite(state, 7, 0xffff9abcULL);
            AArch64_RegWrite(state, 8, 0xbcULL); // match low8 -> store 0xef
            AArch64_RegWrite(state, 9, 0xffffffefULL);
            AArch64_RegWrite(state, 10, 0x7777777777777777ULL); // expected=0 mismatch
            state->arm->nzcv = Zero | Overflow;
            Run(state, Pc, words.size());
            assert(X86_GetFaultVector(state) == -1);
            assert(AArch64_RegRead(state, 0) == 0x1122334455667788ULL);
            assert(AArch64_RegRead(state, 4) == 0x12345678ULL);
            assert(AArch64_RegRead(state, 6) == 0x5678ULL);
            assert(AArch64_RegRead(state, 8) == 0xbcULL);
            std::memcpy(&val, data.data(), sizeof(val));
            assert(val == 0xaabbccdd12349aefULL);
            assert(state->arm->nzcv == (Zero | Overflow));
        }
#if (defined(__aarch64__) || defined(_M_ARM64)) && !defined(FIBERCPU_AARCH64_STANDARD_THREAD_ABI) &&                   \
    !FIBERCPU_AARCH64_MICRO_TLB && FIBERCPU_AARCH64_PIN_COUNT >= 2 && FIBERCPU_AARCH64_PIN_COUNT <= 3
        const auto* block = Lookup(state, Pc, code.data());
        assert(block && block->header.entry != block->FirstOp()->handler);
#endif
        AArch64_MemUnmap(state, Pc, PageBytes);
    }

    // 3. CAS aliasing (rm == rn, rm == rd) and all 9 LoadStoreAtomic ops + rd==31 (STADDL) + rd==rm + rd==rn.
    {
        std::memset(code.data(), 0, PageBytes);
        Put(code.data(), std::array{
                             0xc8e3fc61u, // casal x3, x1, [x3]
                             0xaa0403e3u, // mov x3, x4
                             0xf8e10061u, // ldaddal x1, x1, [x3] (rd == rm)
                             0xf861007fu, // staddl x1, [x3] (rd == 31)
                             0xf8e50063u, // ldaddal x5, x3, [x3] (rd == rn)
                             0x14000000u,
                         });
        assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
        for (int pass = 0; pass < 4; ++pass) {
            uint64_t val = LowData;
            std::memcpy(data.data(), &val, sizeof(val));
            AArch64_RegWrite(state, 3, LowData);
            AArch64_RegWrite(state, 4, LowData);
            AArch64_RegWrite(state, 1, 10);
            AArch64_RegWrite(state, 5, 7);
            Run(state, Pc, 6);
            assert(X86_GetFaultVector(state) == -1);
            assert(AArch64_RegRead(state, 1) == 10); // old value before ldaddal x1,x1 was 10; mem became 20
            // staddl added 10 -> mem became 30; ldaddal x5, x3 returned 30 -> mem became 37
            assert(AArch64_RegRead(state, 3) == 30);
            std::memcpy(&val, data.data(), sizeof(val));
            assert(val == 37);
        }
        AArch64_MemUnmap(state, Pc, PageBytes);
    }

    {
        const std::array words{
            0xb8e10062u, // ldaddal w1, w2, [x3]  (10 + 5 = 15, old=10)
            0xb8e41065u, // ldclral w4, w5, [x3]  (15 & ~3 = 12, old=15)
            0xb8e62067u, // ldeoral w6, w7, [x3]  (12 ^ 6 = 10, old=12)
            0xb8e83069u, // ldsetal w8, w9, [x3]  (10 | 0x80000000 = -2147483638, old=10)
            0xb8ea406bu, // ldsmaxal w10, w11, [x3] (max(signed -2147483638, -5) = -5)
            0xb8ec506du, // ldsminal w12, w13, [x3] (min(signed -5, -20) = -20)
            0xb8ee606fu, // ldumaxal w14, w15, [x3] (max(u32 -20, 100) = u32(-20))
            0xb8e07061u, // lduminal w0, w1, [x3]   (min(u32(-20), 42) = 42)
            0xb8e28064u, // swpal w2, w4, [x3]      (swap 10 -> mem=10, old=42)
            0x14000000u,
        };
        std::memset(code.data(), 0, PageBytes);
        Put(code.data(), words);
        assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
        for (int pass = 0; pass < 4; ++pass) {
            uint32_t val = 10;
            std::memcpy(data.data(), &val, sizeof(val));
            AArch64_RegWrite(state, 3, LowData);
            AArch64_RegWrite(state, 1, 5);
            AArch64_RegWrite(state, 4, 3);
            AArch64_RegWrite(state, 6, 6);
            AArch64_RegWrite(state, 8, 0x80000000u);
            AArch64_RegWrite(state, 10, static_cast<uint32_t>(-5));
            AArch64_RegWrite(state, 12, static_cast<uint32_t>(-20));
            AArch64_RegWrite(state, 14, 100);
            AArch64_RegWrite(state, 0, 42);
            Run(state, Pc, words.size());
            assert(X86_GetFaultVector(state) == -1);
            assert(AArch64_RegRead(state, 2) == 10);
            assert(AArch64_RegRead(state, 5) == 15);
            assert(AArch64_RegRead(state, 7) == 12);
            assert(AArch64_RegRead(state, 9) == 10);
            assert(AArch64_RegRead(state, 11) == 0x8000000au);
            assert(AArch64_RegRead(state, 13) == static_cast<uint32_t>(-5));
            assert(AArch64_RegRead(state, 15) == static_cast<uint32_t>(-20));
            assert(AArch64_RegRead(state, 1) == static_cast<uint32_t>(-20));
            assert(AArch64_RegRead(state, 4) == 42);
            std::memcpy(&val, data.data(), sizeof(val));
            assert(val == 10);
        }
        AArch64_MemUnmap(state, Pc, PageBytes);
    }

    // 4. Native JIT LL/SC: matched success, contended value mismatch, unmatched bailout, and NZCV preservation.
    {
        const std::array words{
            0xc85ffc64u, // ldaxr x4, [x3]
            0xc8057c61u, // stxr w5, x1, [x3]
            0x085ffc66u, // ldaxrb w6, [x3]
            0x0807fc62u, // stlxrb w7, w2, [x3]
            0x14000000u,
        };
        std::memset(code.data(), 0, PageBytes);
        Put(code.data(), words);
        assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
        for (int pass = 0; pass < 4; ++pass) {
            uint64_t val = 0x1020304050607080ULL;
            std::memcpy(data.data(), &val, sizeof(val));
            AArch64_RegWrite(state, 3, LowData);
            AArch64_RegWrite(state, 1, 0x0102030405060708ULL);
            AArch64_RegWrite(state, 2, 0xab);
            state->arm->nzcv = Negative | Zero | Carry | Overflow;
            Run(state, Pc, words.size());
            assert(X86_GetFaultVector(state) == -1);
            assert(AArch64_RegRead(state, 4) == 0x1020304050607080ULL);
            assert(AArch64_RegRead(state, 5) == 0);
            assert(AArch64_RegRead(state, 6) == 0x08);
            assert(AArch64_RegRead(state, 7) == 0);
            assert(state->arm->nzcv == (Negative | Zero | Carry | Overflow));
            std::memcpy(&val, data.data(), sizeof(val));
            assert(val == 0x01020304050607abULL);
        }
        // Contended failure: change memory between ldaxr and stxr (running in 2 steps).
        uint64_t val = 100;
        std::memcpy(data.data(), &val, sizeof(val));
        AArch64_RegWrite(state, 3, LowData);
        AArch64_RegWrite(state, 1, 200);
        AArch64_RegWrite(state, 5, 99);
        state->arm->nzcv = Carry;
        Run(state, Pc, 1); // ldaxr
        assert(AArch64_RegRead(state, 4) == 100);
        val = 101;
        std::memcpy(data.data(), &val, sizeof(val));
        Run(state, Pc + 4, 1); // stxr sees 101 != 100 -> status=1, mem stays 101, NZCV preserved
        assert(AArch64_RegRead(state, 5) == 1);
        assert(state->arm->nzcv == Carry);
        std::memcpy(&val, data.data(), sizeof(val));
        assert(val == 101);
        // Unmatched stxr (no active monitor) returns 1 without faulting even on read-only page.
        AArch64_MemProtect(state, LowData, PageBytes, 1);
        AArch64_RegWrite(state, 5, 99);
        Run(state, Pc + 4, 1);
        assert(X86_GetFaultVector(state) == -1 && AArch64_RegRead(state, 5) == 1);
        AArch64_MemProtect(state, LowData, PageBytes, 3);
        AArch64_MemUnmap(state, Pc, PageBytes);
    }

    // 5. Permission & alignment faults from compiled JIT code, plus exclusive monitor clearing on STLR/CAS/LDADD.
    {
        const std::array words{
            0xc8e0fc61u, // casal x0, x1, [x3]
            0x14000000u,
        };
        std::memset(code.data(), 0, PageBytes);
        Put(code.data(), words);
        assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
        AArch64_RegWrite(state, 3, LowData);
        for (int pass = 0; pass < 4; ++pass) {
            Run(state, Pc, words.size());
            assert(X86_GetFaultVector(state) == -1);
        }
#if (defined(__aarch64__) || defined(_M_ARM64)) && !defined(FIBERCPU_AARCH64_STANDARD_THREAD_ABI) &&                   \
    !FIBERCPU_AARCH64_MICRO_TLB && FIBERCPU_AARCH64_PIN_COUNT >= 2 && FIBERCPU_AARCH64_PIN_COUNT <= 3
        const auto* block = Lookup(state, Pc, code.data());
        assert(block && block->header.entry != block->FirstOp()->handler);
#endif
        // Switch LowData to write-only (2): CAS requires Read+Write, so must fault!
        AArch64_MemProtect(state, LowData, PageBytes, 2);
        Run(state, Pc, words.size());
        assert(X86_GetFaultVector(state) == 14 && AArch64_GetFaultAddress(state) == LowData);
        // Switch LowData to read-only (1): CAS must fault!
        AArch64_MemProtect(state, LowData, PageBytes, 1);
        Run(state, Pc, words.size());
        assert(X86_GetFaultVector(state) == 14 && AArch64_GetFaultAddress(state) == LowData);
        AArch64_MemProtect(state, LowData, PageBytes, 3);
        // Unaligned 64-bit CAS must fault (Stop::Alignment -> vector 11)!
        AArch64_RegWrite(state, 3, LowData + 4);
        Run(state, Pc, words.size());
        assert(X86_GetFaultVector(state) == 11 && AArch64_GetFaultAddress(state) == LowData + 4);
        AArch64_MemUnmap(state, Pc, PageBytes);
    }

    // 6. Overlapping STLR clears an active exclusive monitor even when storing the identical value.
    {
        const std::array words{
            0xc85ffc64u, // ldaxr x4, [x3]
            0xc89ffc64u, // stlr x4, [x3] (same value, must still clear overlapping monitor!)
            0xc8057c61u, // stxr w5, x1, [x3] (must fail with status=1!)
            0x14000000u,
        };
        std::memset(code.data(), 0, PageBytes);
        Put(code.data(), words);
        assert(AArch64_MemMapHostPage(state, Pc, code.data(), 5));
        for (int pass = 0; pass < 4; ++pass) {
            uint64_t val = 55;
            std::memcpy(data.data(), &val, sizeof(val));
            AArch64_RegWrite(state, 3, LowData);
            AArch64_RegWrite(state, 1, 99);
            AArch64_RegWrite(state, 5, 42);
            Run(state, Pc, words.size());
            assert(X86_GetFaultVector(state) == -1);
            assert(AArch64_RegRead(state, 4) == 55);
            assert(AArch64_RegRead(state, 5) == 1);
            std::memcpy(&val, data.data(), sizeof(val));
            assert(val == 55);
        }
        AArch64_MemUnmap(state, Pc, PageBytes);
    }

    AArch64_MemUnmap(state, LowData, PageBytes);
}
} // namespace

int main(int argc, char** argv) {
    FkTlbBootstrap();
    using namespace std::string_view_literals;
    const bool region = argc > 1 && argv[1] == "region"sv;
    const bool jit = argc == 1 || argv[1] != "off"sv;
    const auto options = !jit     ? "JitMode=off\0"sv
                         : region ? "JitMode=region\0JitHotThreshold=1\0JitWorkers=0\0"sv
                                  : "JitMode=exact\0JitHotThreshold=1\0JitWorkers=0\0"sv;
    char error[256]{};
    auto* run = X86_CreateRun(options.data(), options.size(), error, sizeof(error));
    if (!run)
        std::fprintf(stderr, "%s\n", error);
    assert(run);
    auto* state = X86_CreateForRun(run);
    assert(state);
    AArch64_Reset(state);
    if (argc > 1 && argv[1] == "memory"sv) {
        CheckUnalignedJitMemory(state);
        X86_Destroy(state);
        X86_DestroyRun(run);
        return 0;
    }
    CheckIndirectTargets(state, jit);
    if (!jit) {
        X86_Destroy(state);
        X86_DestroyRun(run);
        return 0;
    }
    CheckLoop(state, region);
    CheckBudgetModes(state, region);
    CheckConditionalFallthrough(state, region);
    CheckLocalConditionLayout(state);
    CheckMemory(state);
    CheckJitStackAlignment(state);
    CheckMemoryAddressBounds(state);
    CheckCompactSlots(state);
    CheckRegisterAndRefetch(state);
    CheckAtomicAndSystemFallback(state);
    CheckNativeJitAtomicsAndBarriers(state);
    CheckVectorStructureFallback(state);
    CheckIndexedSaturatingMultiplyFallback(state);
    CheckThreeSameSaturatingMultiplyFallback(state);
    CheckJitIntegerFlags(state);
    CheckJitFlagConsumers(state);
    CheckJitIntegerPairs(state);
    CheckAsyncForwardJoin(region);
    if (region) {
        CheckRegionNZCVJoin(state);
        CheckRegionLocalRegisters(state);
        CheckMultiplePageRegions();
        CheckRegionRejectedRoot();
        CheckRegionReplay(state);
        CheckRegionLoadTemporaries(state);
        CheckExclusiveAcrossRegion(state);
        CheckRegionOverlappingFallthrough(state);
        CheckRegionExternalLink(state, false);
        CheckRegionExternalLink(state, true);
    } else {
        CheckStandaloneRelocation(state);
        CheckJitRegisterPressure(state);
    }
#if FIBERCPU_AARCH64_SMP
    CheckMemoryModeTransition(state);
#if FIBERCPU_GUEST_I386
    CheckMixedOwnerExecution(run);
#endif
#endif
    CheckDetachedPeerTeardown(run);
    X86_Destroy(state);
    X86_DestroyRun(run);
}
