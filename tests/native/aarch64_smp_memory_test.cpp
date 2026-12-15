#include "aarch64_engine.h"
#include "bindings.h"
#include "common.h"
#if FIBERCPU_AARCH64_JIT
#include "state.h"
#endif
#include "tlb_bootstrap.h"

#undef NDEBUG
#include <array>
#include <atomic>
#include <barrier>
#include <cassert>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <semaphore>
#include <string_view>
#include <thread>
#include <vector>

namespace {

constexpr size_t PageSize = 4096;
constexpr uint64_t Code = 0x1'0000'0000;
constexpr uint64_t Data = 0x2'0000'0000;

bool HasInstalledEntry([[maybe_unused]] EmuState* engine, [[maybe_unused]] uint64_t pc,
                       [[maybe_unused]] const void* code) {
#if FIBERCPU_AARCH64_JIT
    const auto* block = engine->mmu.lookup_arm_block(pc, static_cast<const uint8_t*>(code));
    return block && block->header.entry != block->FirstOp()->handler;
#else
    return false;
#endif
}

void Run(EmuState* engine, uint64_t budget) {
    assert(AArch64_Run(engine, 0, budget, 0));
    assert(X86_GetFaultVector(engine) == -1);
}

void TestContendedUpdates(bool aligned) {
    constexpr uint64_t Iterations = 20'000;
    constexpr std::array exclusive{
        0xc85ffc6au, // ldaxr x10, [x3]
        0x9100054au, // add x10, x10, #1
        0xc80bfc6au, // stlxr w11, x10, [x3]
        0x35ffffabu, // cbnz w11, start
        0xf100058cu, // subs x12, x12, #1
        0x54ffff61u, // b.ne start
    };
    constexpr std::array lse{
        0xf8e1006au, // ldaddal x1, x10, [x3]
        0xf100058cu, // subs x12, x12, #1
        0x54ffffc1u, // b.ne start
    };
    constexpr std::array ordinary{
        0xf9000061u, // str x1, [x3]
        0xf940006au, // ldr x10, [x3]
    };
    constexpr size_t OrdinaryOffset = sizeof exclusive + sizeof lse;
    alignas(PageSize) std::array<uint32_t, PageSize / 4> code{};
    std::memcpy(code.data(), exclusive.data(), sizeof exclusive);
    std::memcpy(code.data() + exclusive.size(), lse.data(), sizeof lse);
    std::memcpy(code.data() + exclusive.size() + lse.size(), ordinary.data(), sizeof ordinary);
    alignas(PageSize) std::array<uint64_t, PageSize / 8 + 1> backing{};
    auto* counter = backing.data() + (aligned ? 0 : 1);

    auto setup = [&](uint64_t address) {
        auto* engine = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
        assert(engine);
        AArch64_Reset(engine);
        assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));
        const uint8_t permissions = aligned ? 3 | 64 : 3;
        assert(AArch64_MemMapHostPage(engine, address, counter, permissions));
        AArch64_RegWrite(engine, 1, 1);
        AArch64_RegWrite(engine, 3, address);
        AArch64_RegWrite(engine, 12, Iterations);
        return engine;
    };
    // Distinct guest addresses and MMU cores exercise host backing identity.
    auto* first = setup(Data);
    auto* second = setup(Data + PageSize);
    AArch64_RegWrite(first, 32, Code + OrdinaryOffset);
    assert(AArch64_RunSliceWithMemoryMode(first, 1, 1, 0) >= 0);
    assert(AArch64_RunSliceWithMemoryMode(first, 1, 1, 0) >= 0);
    assert(AArch64_RegRead(first, 10) == 1);
    assert(*counter == 1);
    std::barrier start(2);
    auto run = [&](EmuState* engine, uint64_t pc, size_t bytes) {
        AArch64_RegWrite(engine, 32, pc);
        start.arrive_and_wait();
        for (unsigned slice = 0; AArch64_RegRead(engine, 32) != pc + bytes && slice < 10'000; ++slice) {
            // A quantum of one forces a slice boundary inside each LL/SC pair.
            Run(engine, 1);
        }
        // Use full slices for contention without stepping on the end-PC check.
        if (AArch64_RegRead(engine, 32) != pc + bytes)
            assert(AArch64_Run(engine, pc + bytes, Iterations * 128, 0));
        assert(X86_GetFaultVector(engine) == -1);
        assert(AArch64_RegRead(engine, 32) == pc + bytes);
        assert(AArch64_RegRead(engine, 12) == 0);
    };
    std::thread worker(run, first, Code, sizeof exclusive);
    run(second, Code + sizeof exclusive, sizeof lse);
    worker.join();
    assert(*counter == 2 * Iterations + 1);
    // Reuse the same engine's cached data mappings and decoded instructions
    // with the opposite memory mode.
    AArch64_RegWrite(first, 1, 2);
    AArch64_RegWrite(first, 32, Code + OrdinaryOffset);
    assert(AArch64_RunSliceWithMemoryMode(first, 1, 1, 1) >= 0);
    assert(AArch64_RunSliceWithMemoryMode(first, 1, 1, 1) >= 0);
    assert(AArch64_RegRead(first, 10) == 2);
    assert(*counter == 2);
    X86_Destroy(first);
    X86_Destroy(second);
}

struct CopyOnWrite {
    void* replacement;
    unsigned faults = 0;
};

int ReplaceOnWrite(EmuState* engine, uint64_t address, int flags, void* context) {
    auto& cow = *static_cast<CopyOnWrite*>(context);
    assert(address == Data && (flags & 1));
    ++cow.faults;
    return AArch64_MemMapHostPage(engine, address, cow.replacement, 3);
}

void TestPairAtomicsFromColdPaths() {
    alignas(PageSize) std::array<uint32_t, PageSize / 4> code{
        0xc87fb46au, // ldaxp x10, x13, [x3]
        0xc82b9062u, // stlxp w11, x2, x4, [x3]
        0x4860fc82u, // caspal x0, x1, x2, x3, [x4]
    };
    alignas(PageSize) std::array<uint64_t, PageSize / 8> original{10, 20};
    alignas(PageSize) auto replacement = original;
    CopyOnWrite cow{replacement.data()};
    auto* engine = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    assert(engine);
    AArch64_Reset(engine);
    assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));
    assert(AArch64_MemMapHostPage(engine, Data, original.data(), 1));
    AArch64_SetExtendedFaultCallback(engine, ReplaceOnWrite, &cow);
    AArch64_RegWrite(engine, 2, 100);
    AArch64_RegWrite(engine, 3, Data);
    AArch64_RegWrite(engine, 4, 200);
    AArch64_RegWrite(engine, 32, Code);
    assert(AArch64_RunSliceWithMemoryMode(engine, 1, 1, 0) >= 0);
    assert(AArch64_RegRead(engine, 10) == 10 && AArch64_RegRead(engine, 13) == 20);
    Run(engine, 1);
    assert(cow.faults == 1);
    assert(AArch64_RegRead(engine, 11) == 0);
    assert(original[0] == 10 && original[1] == 20);
    assert(replacement[0] == 100 && replacement[1] == 200);

    AArch64_RegWrite(engine, 0, 100);
    AArch64_RegWrite(engine, 1, 200);
    AArch64_RegWrite(engine, 2, 300);
    AArch64_RegWrite(engine, 3, 400);
    AArch64_RegWrite(engine, 4, Data);
    Run(engine, 1);
    assert(replacement[0] == 300 && replacement[1] == 400);
    AArch64_RegWrite(engine, 32, Code + 8);
    Run(engine, 1);
    assert(AArch64_RegRead(engine, 0) == 300 && AArch64_RegRead(engine, 1) == 400);
    assert(replacement[0] == 300 && replacement[1] == 400);
    X86_Destroy(engine);
}

void TestNativeScalarAtomics() {
    struct RmwCase {
        uint32_t instruction;
        uint64_t initial;
        uint64_t operand;
        uint64_t previous;
        uint64_t result;
    };
    constexpr uint64_t Discarded = 0x1234;
    constexpr std::array updates{
        RmwCase{0xf8e1006a, 10, 20, 10, 30},                                             // ldaddal x1, x10, [x3]
        RmwCase{0x38e1106a, 0x77e4, 0x3c, 0xe4, 0x77c0},                                 // ldclralb w1, w10, [x3]
        RmwCase{0x78e1206a, 0xa51234, 0xabcd, 0x1234, 0xa5b9f9},                         // ldeoralh w1, w10, [x3]
        RmwCase{0xb8e1306a, 0xfeedface0000f0f0, 0xee00000f, 0xf0f0, 0xfeedfaceee00f0ff}, // ldsetal w1, w10, [x3]
        RmwCase{0xf8e1806a, 17, 42, 17, 42},                                             // swpal x1, x10, [x3]
        RmwCase{0x38e1406a, 0x88ff, 0x7f, 0xff, 0x887f},                                 // ldsmaxalb w1, w10, [x3]
        RmwCase{0x78e1506a, 0x20070, 0xfff0, 0x70, 0x2fff0},                             // ldsminalh w1, w10, [x3]
        RmwCase{0xb8e1606a, 0x20, 0xffffffff, 0x20, 0xffffffff},                         // ldumaxal w1, w10, [x3]
        RmwCase{0xf8e1706a, 0x8000'0000'0000'0000, 17, 0x8000'0000'0000'0000, 17},       // lduminal x1, x10, [x3]
        RmwCase{0xf8e1007f, 20, 1, Discarded, 21},                                       // LDADDAL with Rt == XZR
    };
    constexpr std::array ordered{
        0xc8e1fc62u, // casal x1, x2, [x3]
        0xc8a1fc62u, // casl x1, x2, [x3]
        0xc8dffc6au, // ldar x10, [x3]
        0xc89ffc61u, // stlr x1, [x3]
        0xc85ffc6au, // ldaxr x10, [x3]
        0xc80bfc61u, // stlxr w11, x1, [x3]
    };
    alignas(PageSize) std::array<uint32_t, PageSize / 4> code{};
    for (size_t i = 0; i < updates.size(); ++i)
        code[i] = updates[i].instruction;
    std::memcpy(code.data() + updates.size(), ordered.data(), sizeof ordered);
    alignas(PageSize) std::array<uint64_t, PageSize / 8> data{};
    auto* engine = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    assert(engine);
    AArch64_Reset(engine);
    assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));
    assert(AArch64_MemMapHostPage(engine, Data, data.data(), 3));
    AArch64_RegWrite(engine, 3, Data);
    // Warm both permissions so the atomic's decoded TLB path executes.
    AArch64_MemWrite(engine, Data, reinterpret_cast<const uint8_t*>(data.data()), sizeof(uint64_t));
    auto run_at = [&](size_t instruction) {
        AArch64_RegWrite(engine, 32, Code + instruction * sizeof(uint32_t));
        Run(engine, 1);
    };
    for (size_t i = 0; i < updates.size(); ++i) {
        const auto& test = updates[i];
        data[0] = test.initial;
        AArch64_RegWrite(engine, 1, test.operand);
        AArch64_RegWrite(engine, 10, Discarded);
        run_at(i);
        assert(AArch64_RegRead(engine, 10) == test.previous);
        assert(data[0] == test.result);
    }

    const size_t first = updates.size();
    AArch64_RegWrite(engine, 1, 21);
    AArch64_RegWrite(engine, 2, 35);
    run_at(first);
    assert(data[0] == 35 && AArch64_RegRead(engine, 1) == 21);
    run_at(first + 1);
    assert(data[0] == 35 && AArch64_RegRead(engine, 1) == 35);
    run_at(first + 2);
    assert(AArch64_RegRead(engine, 10) == 35);
    run_at(first + 4);
    assert(AArch64_RegRead(engine, 10) == 35);
    run_at(first + 3); // A same-value STLR still clears the local reservation.
    AArch64_RegWrite(engine, 1, 99);
    run_at(first + 5);
    assert(AArch64_RegRead(engine, 11) == 1 && data[0] == 35);
    run_at(first + 4);
    run_at(first + 5);
    assert(AArch64_RegRead(engine, 11) == 0 && data[0] == 99);
    X86_Destroy(engine);
}

void TestNoFaultGuestCopies() {
    alignas(PageSize) std::array<uint8_t, PageSize> first{};
    alignas(PageSize) std::array<uint8_t, PageSize> second{};
    constexpr uint8_t ReadWriteStable = 3 | 64;
    constexpr uint64_t Cross = Data + PageSize - 2;
    constexpr std::array<uint8_t, 4> input{11, 22, 33, 44};
    auto* engine = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    assert(engine);
    AArch64_Reset(engine);
    assert(AArch64_MemMapHostPage(engine, Data, first.data(), ReadWriteStable));
    assert(!AArch64_CanCopyGuestMemoryNoFault(engine, Data, 1, 1));
    AArch64_MemWrite(engine, Cross, input.data(), 1); // Resolve first write before admitting a worker copy.

    std::array<uint8_t, 4> output{7, 7, 7, 7};
    const auto untouched = output;
    assert(!AArch64_TryReadGuestMemoryNoFault(engine, Cross, output.data(), output.size()));
    assert(output == untouched);
    assert(!AArch64_TryWriteGuestMemoryNoFault(engine, Cross, input.data(), input.size()));
    assert(first[PageSize - 2] == 11 && first[PageSize - 1] == 0);
    assert(X86_GetFaultVector(engine) == -1);

    assert(AArch64_MemMapHostPage(engine, Data + PageSize, second.data(), ReadWriteStable));
    AArch64_MemWrite(engine, Data + PageSize, input.data() + 2, 1);
    assert(AArch64_CanCopyGuestMemoryNoFault(engine, Cross, input.size(), 1));
    assert(AArch64_TryWriteGuestMemoryNoFault(engine, Cross, input.data(), input.size()));
    assert(AArch64_TryReadGuestMemoryNoFault(engine, Cross, output.data(), output.size()));
    assert(output == input);
    AArch64_MemProtect(engine, Data + PageSize, PageSize, 1);
    assert(!AArch64_TryWriteGuestMemoryNoFault(engine, Cross, untouched.data(), untouched.size()));
    assert(first[PageSize - 1] == 22 && second[0] == 33);
    assert(!AArch64_CanCopyGuestMemoryNoFault(engine, (uint64_t{1} << 39) - 1, 2, 0));

    assert(AArch64_MemMapHostPage(engine, Code, first.data(), 5));
    assert(!AArch64_CanCopyGuestMemoryNoFault(engine, Data, 1, 1));
    AArch64_MemUnmap(engine, Code, PageSize);
    assert(AArch64_CanCopyGuestMemoryNoFault(engine, Data, 1, 1));

    int hook_calls = 0;
    AArch64_SetMemHook(
        engine, [](EmuState*, uint64_t, uint32_t, int, uint64_t, void* data) { ++*static_cast<int*>(data); },
        &hook_calls);
    assert(!AArch64_TryReadGuestMemoryNoFault(engine, Cross, output.data(), output.size()));
    assert(!AArch64_TryWriteGuestMemoryNoFault(engine, Cross, input.data(), input.size()));
    assert(hook_calls == 0);
    X86_Destroy(engine);
}

void TestCooperativeRoundCheckpoints() {
    constexpr uint64_t Checkpoint = fiberish::kArmRoundCheckpoint;
    constexpr uint64_t Budget = 2 * Checkpoint + 1;
    constexpr size_t ServiceWord = 8;
    alignas(PageSize) std::array<uint32_t, PageSize / 4> code{0x91000400, 0x17ffffff}; // add x0, x0, #1; b start
    code[ServiceWord] = 0xd4000001;                                                    // svc #0
    auto* engine = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    auto* stop = AArch64_CreateRoundStop();
    assert(engine && stop);
    AArch64_Reset(engine);
    assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));

    const auto reset_loop = [&] {
        AArch64_RegWrite(engine, 0, 0);
        AArch64_RegWrite(engine, 32, Code);
    };
    reset_loop();
    assert(AArch64_RunSliceOnVirtualCpu(engine, Checkpoint, 0, 1, 2, 0));
    const auto first_pc = AArch64_RegRead(engine, 32);
    const auto first_counter = AArch64_RegRead(engine, 0);
    assert(AArch64_RunSliceOnVirtualCpu(engine, Checkpoint, 0, 1, 2, 0));
    assert(AArch64_RunSliceOnVirtualCpu(engine, 1, 0, 1, 2, 0));
    const auto full_pc = AArch64_RegRead(engine, 32);
    const auto full_counter = AArch64_RegRead(engine, 0);

    reset_loop();
    assert(AArch64_RunCooperativeSlice(engine, Budget, 0, 1, 2, 0, stop));
    assert(AArch64_RegRead(engine, 32) == full_pc && AArch64_RegRead(engine, 0) == full_counter);

    // A native service requests a stop for peers, but every peer is still
    // admitted for exactly the first checkpoint, as in the managed loop.
    X86_SetInterruptHook(
        engine, 0x80,
        [](EmuState* state, uint32_t, void*) {
            X86_EmuYield(state);
            return 1;
        },
        nullptr);
    AArch64_RegWrite(engine, 32, Code + 4 * ServiceWord);
    assert(AArch64_RunCooperativeSlice(engine, Budget, 0, 0, 2, 0, stop));
    assert(AArch64_RegRead(engine, 32) == Code + 4 * (ServiceWord + 1));
    reset_loop();
    assert(AArch64_RunCooperativeSlice(engine, Budget, 0, 1, 2, 0, stop));
    assert(AArch64_RegRead(engine, 32) == first_pc && AArch64_RegRead(engine, 0) == first_counter);

    reset_loop();
    assert(AArch64_RunCooperativeSlice(engine, Budget, 1, 1, 2, 0, stop) >= 0);
    assert(AArch64_RegRead(engine, 32) == Code + 4 && AArch64_RegRead(engine, 0) == 1);

    // An urgent producer can publish before a lane enters, alongside an owner
    // service stop. Neither request can replace the other.
    for (const auto mixed : {0, 1}) {
        AArch64_BeginBudgetRound(stop, 0);
        AArch64_RequestUrgentRoundStop(stop);
        AArch64_SetRoundStop(stop, 1);
        AArch64_RequestUrgentRoundStop(stop);
        reset_loop();
        assert(AArch64_RunCooperativeSlice(engine, Budget, 0, 1, 2, mixed, stop));
        assert(AArch64_RegRead(engine, 32) == Code);
        assert(AArch64_RegRead(engine, 0) == fiberish::kArmRoundPollInterval / 2);
    }

    reset_loop();
    assert(AArch64_RunInterruptibleSoloSlice(engine, 3 * fiberish::kArmSoloUrgentPollInterval, stop));
    assert(AArch64_RegRead(engine, 32) == Code);
    assert(AArch64_RegRead(engine, 0) == fiberish::kArmSoloUrgentPollInterval / 2);

    AArch64_BeginBudgetRound(stop, 0);
    reset_loop();
    assert(AArch64_RunInterruptibleSoloSlice(engine, Budget, stop));
    const auto solo_pc = AArch64_RegRead(engine, 32);
    const auto solo_counter = AArch64_RegRead(engine, 0);
    reset_loop();
    assert(AArch64_RunSliceWithMemoryMode(engine, Budget, 0, 0));
    assert(AArch64_RegRead(engine, 32) == solo_pc && AArch64_RegRead(engine, 0) == solo_counter);
    X86_Destroy(engine);
    AArch64_DestroyRoundStop(stop);
}

void TestSelectiveReclaim() {
    constexpr char config[] = "GlobalBlockCacheSize=1m";
    char error[256]{};
    auto* run = X86_CreateRun(config, sizeof(config), error, sizeof(error));
    assert(run);
    auto* cpu = X86_CreateForRun(run);
    assert(cpu);
    AArch64_Reset(cpu);
    alignas(PageSize) std::array<uint32_t, PageSize / 4> code{0x14000000}; // b .
    assert(AArch64_MemMapHostPage(cpu, Code, code.data(), 5));
    AArch64_PrepareParallelCodeCache(cpu, 2, 0);
    auto used = [&] {
        uint64_t bytes, limit, pressure;
        assert(X86_GetRunBlockCacheBudget(run, &bytes, &limit, &pressure, 0));
        return bytes;
    };
    auto execute = [&](int lane) {
        AArch64_RegWrite(cpu, 32, Code);
        if (lane >= 0)
            assert(AArch64_RunSliceOnVirtualCpu(cpu, 1, 0, lane, 2, 0));
        else
            assert(AArch64_RunSliceWithMemoryMode(cpu, 1, 0, lane == -2));
        assert(AArch64_RegRead(cpu, 32) == Code);
        return X86_GetBlockCacheUseStamp(cpu);
    };
    const auto first = execute(0);
    const auto lane_bytes = used();
    const auto serial = execute(-1);
    const auto second = execute(1);
    const auto hot = execute(0);
    assert(lane_bytes && first < serial && serial < second && second < hot);
    assert(!X86_OldestBlockCacheAtSafePoint(cpu, 0, 0));
    assert(X86_OldestBlockCacheAtSafePoint(cpu, 1, 0) == serial);
    const auto total = used();
    assert(!X86_OldestBlockCacheAtSafePoint(cpu, 1, first)); // stale snapshot
    const auto freed = X86_OldestBlockCacheAtSafePoint(cpu, 1, serial);
    assert(freed && used() == total - freed);
    assert(X86_OldestBlockCacheAtSafePoint(cpu, 1, 0) == second);
    execute(0);
    execute(1);
    assert(used() == total - freed); // serial eviction did not publish a reset
    execute(-1);
    assert(used() == total);
    const auto oldest = X86_OldestBlockCacheAtSafePoint(cpu, 1, 0);
    assert(X86_OldestBlockCacheAtSafePoint(cpu, 1, oldest) == lane_bytes);
    execute(1);
    execute(-1);
    assert(used() == total - lane_bytes);
    execute(0);
    assert(used() == total);
    const auto local = execute(-2);
    assert(X86_OldestBlockCacheAtSafePoint(cpu, 0, 0) == local);
    assert(X86_OldestBlockCacheAtSafePoint(cpu, 0, local));
    assert(used() == total);
    assert(X86_ReclaimBlockCacheAtSafePoint(cpu) == total && !used());
    X86_Destroy(cpu);
    X86_DestroyRun(run);
}

void TestExclusiveParallelCacheBudget(const X86_RunContext* jit_run = nullptr) {
    constexpr int LaneCount = 4;
    constexpr uint64_t Budget = 24 * 1024;
    alignas(PageSize) std::array<uint32_t, PageSize / 4> code;
    code.fill(0x14000000); // b . gives a new block at every address
    alignas(PageSize) std::array<uint32_t, PageSize / 4> replacement{0xd2800540, 0x14000000};

    auto* engine = jit_run ? X86_CreateForRun(jit_run) : X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    auto* peer = jit_run ? X86_CreateForRun(jit_run) : X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    assert(engine && peer);
    AArch64_Reset(engine);
    AArch64_Reset(peer);
    X86_SetCodeCacheBudgetBytes(engine, Budget);
    assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));
    auto* mmu = X86_EngineGetMmu(engine);
    assert(mmu && X86_EngineAttachMmu(peer, mmu));
    X86_MmuRelease(mmu);

    const auto fill = [&](int lane) {
        for (size_t index = 0; index < code.size(); ++index) {
            AArch64_RegWrite(engine, 32, Code + 4 * index);
            assert(AArch64_RunSliceOnVirtualCpu(engine, 1, 0, lane, LaneCount, 0));
            if (X86_GetStatus(engine) == int(fiberish::EmuStatus::CachePressure))
                return index;
            assert(X86_GetStatus(engine) == int(fiberish::EmuStatus::Stopped));
        }
        assert(false && "expected the decoded block budget to be reached");
        return size_t{0};
    };

    assert(!AArch64_PrepareParallelCodeCache(engine, LaneCount, 0));
    const auto divided = fill(1);
    assert(divided > 4);

    assert(AArch64_PrepareParallelCodeCache(engine, LaneCount, 1));
    const auto borrowed = fill(0);
    // Slot 1 stays resident, so the loan can use roughly three shares.
    assert(borrowed > divided * 2 && borrowed <= divided * 3 + 3);

    // The owner must trim the oversized slot before both guests can use the
    // address space together. This also exercises its first fresh allocation.
    assert(!AArch64_PrepareParallelCodeCache(peer, LaneCount, 0));
    assert(fill(0) == divided);
    assert(AArch64_MemMapHostPage(engine, Code, replacement.data(), 5));
    std::barrier begin(2);
    const auto run = [&](EmuState* state, int lane) {
        AArch64_RegWrite(state, 32, Code);
        begin.arrive_and_wait();
        assert(AArch64_RunSliceOnVirtualCpu(state, 1, 0, lane, LaneCount, 0));
        assert(AArch64_RegRead(state, 0) == 42);
    };
    std::thread worker(run, peer, 1);
    run(engine, 0);
    worker.join();

    // Reconfigure the lane topology and deny a loan that cannot be split.
    assert(!AArch64_PrepareParallelCodeCache(engine, 1, 1));
    assert(!AArch64_PrepareParallelCodeCache(engine, 65, 1));
    X86_SetCodeCacheBudgetBytes(engine, 1);
    assert(!AArch64_PrepareParallelCodeCache(engine, 2, 1));
    AArch64_RegWrite(engine, 0, 0);
    AArch64_RegWrite(engine, 32, Code);
    assert(AArch64_RunSliceOnVirtualCpu(engine, 2, 0, 0, 2, 0));
    assert(X86_GetStatus(engine) == int(fiberish::EmuStatus::CachePressure));
    assert(AArch64_RegRead(engine, 0) == 42 && AArch64_RegRead(engine, 32) == Code + 4);

    X86_Destroy(peer);
    X86_Destroy(engine);
}

#if FIBERCPU_AARCH64_JIT
void TestArmShootdownOverflow() {
    // A dormant lane must retain unrelated blocks, invalidate a modified
    // backing, and honor a full-reset marker even after the exact ring wraps.
    constexpr uint64_t OtherCode = Code + PageSize;
    alignas(PageSize) std::array<uint32_t, PageSize / 4> code{0xd2800540, 0x14000000};  // mov x0, 42; b .
    alignas(PageSize) std::array<uint32_t, PageSize / 4> other{0xd28000e1, 0x14000000}; // mov x1, 7; b .
    auto* reader = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    auto* publisher = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    assert(reader && publisher);
    AArch64_Reset(reader);
    AArch64_Reset(publisher);
    assert(AArch64_MemMapHostPage(reader, Code, code.data(), 5));
    assert(AArch64_MemMapHostPage(reader, OtherCode, other.data(), 5));
    auto* mmu = X86_EngineGetMmu(reader);
    assert(mmu && X86_EngineAttachMmu(publisher, mmu));
    X86_MmuRelease(mmu);
    assert(!AArch64_PrepareParallelCodeCache(reader, 2, 0));
    auto run = [&](uint64_t pc) {
        AArch64_RegWrite(reader, 32, pc);
        assert(AArch64_RunSliceOnVirtualCpu(reader, 1, 0, 0, 2, 0));
    };
    run(Code);
    run(OtherCode);
    auto lookup = [&](uint64_t pc, const void* page) {
        return reader->mmu.lookup_arm_block(pc, static_cast<const uint8_t*>(page));
    };
    const auto* saved = lookup(OtherCode, other.data());
    assert(saved);

    // Avoid a false positive for OtherCode so its survival is deterministic.
    const auto target =
        fiberish::mem::MmuCore::ArmCodeShootdowns::Hash(reinterpret_cast<uintptr_t>(other.data())) & 32767;
    std::vector<const void*> pages;
    for (uintptr_t address = PageSize; pages.size() < 5000; address += PageSize)
        if ((fiberish::mem::MmuCore::ArmCodeShootdowns::Hash(address) & 32767) != target &&
            address != reinterpret_cast<uintptr_t>(code.data()) && address != reinterpret_cast<uintptr_t>(other.data()))
            pages.push_back(reinterpret_cast<const void*>(address));
    X86_InvalidateCodeCacheHostPages(publisher, pages.data(), pages.size());
    run(OtherCode);
    assert(lookup(OtherCode, other.data()) == saved);

    code[0] = 0xd2800560; // mov x0, 43
    pages.front() = code.data();
    X86_InvalidateCodeCacheHostPages(publisher, pages.data(), pages.size());
    run(Code);
    assert(AArch64_RegRead(reader, 0) == 43);
    assert(lookup(OtherCode, other.data()) == saved);

    // A reset marker predating a ring wrap must still force a full reset.
    const auto generation = reader->mmu.code_cache().generation;
    X86_ResetAllCodeCache(publisher);
    X86_InvalidateCodeCacheHostPages(publisher, pages.data(), pages.size());
    run(OtherCode);
    assert(reader->mmu.code_cache().generation > generation);

    // A reader that falls beyond the bounded summaries must still discard
    // every block. Include the code page in the lost part of the history.
    const auto expired_generation = reader->mmu.code_cache().generation;
    pages.clear();
    pages.push_back(code.data());
    for (uintptr_t address = PageSize; pages.size() < 37000; address += PageSize)
        if (address != reinterpret_cast<uintptr_t>(code.data()) && address != reinterpret_cast<uintptr_t>(other.data()))
            pages.push_back(reinterpret_cast<const void*>(address));
    X86_InvalidateCodeCacheHostPages(publisher, pages.data(), pages.size());
    run(OtherCode);
    assert(reader->mmu.code_cache().generation > expired_generation);

    X86_Destroy(publisher);
    X86_Destroy(reader);
}
#endif

void TestBudgetContinuation(uint64_t extra_limit = 0) {
    constexpr uint64_t Budget = 2 * fiberish::kArmRoundCheckpoint;
    constexpr uint64_t Result = 0x123456789abcdef0;
    alignas(PageSize) std::array<uint32_t, PageSize / 4> fast_loop{0x91000529, 0x17ffffff};
    alignas(PageSize) std::array<uint32_t, PageSize / 4> slow_loop{0xd4000001, 0x91000529, 0x17ffffff};
    alignas(PageSize) std::array<uint32_t, PageSize / 4> prefix{};
    prefix[prefix.size() - 2] = 0xf100058c; // subs x12, x12, #1
    prefix[prefix.size() - 1] = 0x54ffffe1; // b.ne back to subs
    alignas(PageSize) std::array<uint32_t, PageSize / 4> suffix{0xd4000001, 0x91000529, 0x14000000};

    alignas(PageSize) std::array<uint32_t, PageSize / 4> load_suffix{0xf9400020, 0x91000529, 0x17ffffff};
    alignas(PageSize) std::array<uint64_t, PageSize / sizeof(uint64_t)> data{Result};
    enum class Exit { Cap, PeerFinished, StopRequested, LoadFault };
    for (const auto exit : {Exit::Cap, Exit::PeerFinished, Exit::StopRequested, Exit::LoadFault}) {
        auto* first = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
        auto* peer = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
        auto* stop = AArch64_CreateRoundStop();
        assert(first && peer && stop);
        AArch64_Reset(first);
        AArch64_Reset(peer);
        assert(AArch64_MemMapHostPage(peer, Code, slow_loop.data(), 5));
        AArch64_RegWrite(peer, 32, Code);
        if (exit == Exit::Cap) {
            assert(AArch64_MemMapHostPage(first, Code, fast_loop.data(), 5));
            AArch64_RegWrite(first, 32, Code);
        } else {
            assert(AArch64_MemMapHostPage(first, Code, prefix.data(), 5));
            auto& next = exit == Exit::LoadFault ? load_suffix : suffix;
            assert(AArch64_MemMapHostPage(first, Code + PageSize, next.data(), 5));
            AArch64_RegWrite(first, 1, Data);
            AArch64_RegWrite(first, 32, Code + PageSize - 8);
            AArch64_RegWrite(first, 12, Budget / 2);
        }

        struct Gates {
            Exit exit;
            AArch64_RoundStop* stop;
            void* data;
            std::binary_semaphore entered{0}, release{0}, finished{0};
            unsigned first_calls = 0;
            unsigned load_calls = 0;
        } gates{exit, stop, data.data()};
        X86_SetInterruptHook(
            peer, 0x80,
            [](EmuState*, uint32_t, void* opaque) {
                auto& gates = *static_cast<Gates*>(opaque);
                gates.entered.release();
                gates.release.acquire();
                return 1;
            },
            &gates);
        X86_SetInterruptHook(
            first, 0x80,
            [](EmuState* state, uint32_t, void* opaque) {
                auto& gates = *static_cast<Gates*>(opaque);
                ++gates.first_calls;
                if (gates.exit == Exit::PeerFinished) {
                    gates.release.release();
                    assert(gates.finished.try_acquire_for(std::chrono::seconds(5)));
                } else {
                    AArch64_SetRoundStop(gates.stop, 1);
                }
                AArch64_RegWrite(state, 0, Result);
                return 1;
            },
            &gates);

        AArch64_SetExtendedFaultCallback(
            first,
            [](EmuState* state, uint64_t address, int flags, void* opaque) {
                auto& gates = *static_cast<Gates*>(opaque);
                assert(gates.exit == Exit::LoadFault && address == Data && (flags & 3) == 0);
                ++gates.load_calls;
                AArch64_SetRoundStop(gates.stop, 1);
                return AArch64_MemMapHostPage(state, Data, gates.data, 1);
            },
            &gates);

        if (extra_limit)
            AArch64_BeginBudgetRoundWithLimit(stop, 2, extra_limit);
        else
            AArch64_BeginBudgetRound(stop, 2);
        std::thread worker([&] {
            assert(AArch64_RunCooperativeSlice(peer, Budget, 0, 1, 2, 0, stop));
            gates.finished.release();
        });
        assert(gates.entered.try_acquire_for(std::chrono::seconds(5)));
        assert(AArch64_RunCooperativeSlice(first, Budget, 0, 0, 2, 0, stop));
        if (exit != Exit::PeerFinished || gates.first_calls == 0)
            gates.release.release();
        worker.join();
        assert(X86_GetStatus(first) == int(fiberish::EmuStatus::Stopped));
        assert(X86_GetStatus(peer) == int(fiberish::EmuStatus::Stopped));
        if (exit == Exit::Cap) {
            assert(AArch64_RegRead(first, 9) == (Budget + (extra_limit ? extra_limit : Budget)) / 2);
            assert(AArch64_RegRead(peer, 9) == Budget / 2);
        } else if (exit == Exit::LoadFault) {
            assert(gates.load_calls == 1 && AArch64_RegRead(first, 0) == Result);
            const auto increments = AArch64_RegRead(first, 9);
            assert(increments > 0 && increments <= fiberish::kArmRoundPollInterval / 2 + 1);
        } else {
            assert(gates.first_calls == 1 && AArch64_RegRead(first, 0) == Result);
            assert(AArch64_RegRead(first, 32) == Code + PageSize + 4 && AArch64_RegRead(first, 9) == 0);
            AArch64_SetRoundStop(stop, 0);
            assert(AArch64_RunCooperativeSlice(first, 1, 1, 0, 2, 0, stop) >= 0);
            assert(gates.first_calls == 1 && AArch64_RegRead(first, 0) == Result);
            assert(AArch64_RegRead(first, 32) == Code + PageSize + 8 && AArch64_RegRead(first, 9) == 1);
        }
        AArch64_DestroyRoundStop(stop);
        X86_Destroy(first);
        X86_Destroy(peer);
    }
}

void TestPauseAfterCommittedSvc() {
    constexpr uint64_t PauseInterval = fiberish::kArmRoundPollInterval;
    constexpr uint64_t ReturnValue = 0x123456789abcdef0;
    constexpr std::array program{
        0xf100058cu, // subs x12, x12, #1
        0x54ffffe1u, // b.ne start
        0xd503201fu, // nop
        0xd503201fu, // nop
        0xd503201fu, // nop
        0xd4000001u, // svc #0
        0x91000529u, // add x9, x9, #1
        0x14000000u, // b .
    };
    alignas(PageSize) std::array<uint32_t, PageSize / 4> code{};
    std::memcpy(code.data(), program.data(), sizeof program);
    auto* engine = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    auto* stop = AArch64_CreateRoundStop();
    assert(engine && stop);
    AArch64_Reset(engine);
    assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));
    struct Service {
        AArch64_RoundStop* stop;
        unsigned calls = 0;
        bool request = true;
        bool urgent = false;
    } service{stop};
    X86_SetInterruptHook(
        engine, 0x80,
        [](EmuState* state, uint32_t, void* userdata) {
            auto& svc = *static_cast<Service*>(userdata);
            ++svc.calls;
            if (svc.urgent)
                AArch64_RequestUrgentRoundStop(svc.stop);
            if (svc.request)
                AArch64_SetRoundStop(svc.stop, 1);
            AArch64_RegWrite(state, 0, ReturnValue);
            return 1;
        },
        &service);

    // Test both sides of a short budget. The second SVC is reached in
    // the final block after its nominal short budget has turned negative.
    for (const auto count : {PauseInterval / 2 - 3, PauseInterval / 2 - 1}) {
        AArch64_SetRoundStop(stop, 0);
        AArch64_RegWrite(engine, 32, Code);
        AArch64_RegWrite(engine, 12, count);
        AArch64_RegWrite(engine, 9, 0);
        service.calls = 0;
        assert(AArch64_RunCooperativeSlice(engine, 2 * fiberish::kArmRoundCheckpoint, 0, 1, 2, 0, stop));
        assert(X86_GetStatus(engine) == int(fiberish::EmuStatus::Stopped));
        assert(service.calls == 1 && AArch64_RegRead(engine, 0) == ReturnValue);
        assert(AArch64_RegRead(engine, 32) == Code + 24 && AArch64_RegRead(engine, 9) == 0);

        AArch64_SetRoundStop(stop, 0);
        assert(AArch64_RunCooperativeSlice(engine, 1, 1, 1, 2, 0, stop) >= 0);
        assert(AArch64_RegRead(engine, 32) == Code + 28 && AArch64_RegRead(engine, 9) == 1);
        assert(service.calls == 1 && AArch64_RegRead(engine, 0) == ReturnValue);
    }

    // Preset admission and mixed ARM lanes still run a full first
    // checkpoint. With no stop, the same sequence runs.
    for (const auto [preset, mixed] : {std::array{0, 0}, std::array{1, 0}, std::array{0, 1}}) {
        service.request = mixed != 0;
        service.calls = 0;
        AArch64_SetRoundStop(stop, preset);
        AArch64_RegWrite(engine, 32, Code);
        AArch64_RegWrite(engine, 12, PauseInterval);
        AArch64_RegWrite(engine, 9, 0);
        assert(AArch64_RunCooperativeSlice(engine, 2 * fiberish::kArmRoundCheckpoint, 0, 1, 2, mixed, stop));
        assert(service.calls == 1 && AArch64_RegRead(engine, 9) == 1);
        assert(AArch64_RegRead(engine, 0) == ReturnValue);
    }

    service.calls = 0;
    service.request = true;
    AArch64_SetRoundStop(stop, 0);
    AArch64_RegWrite(engine, 32, Code);
    AArch64_RegWrite(engine, 12, fiberish::kArmRoundCheckpoint / 2 + 8);
    AArch64_RegWrite(engine, 9, 0);
    assert(AArch64_RunCooperativeSlice(engine, 2 * fiberish::kArmRoundCheckpoint, 0, 1, 2, 1, stop));
    assert(service.calls == 1 && AArch64_RegRead(engine, 0) == ReturnValue);
    assert(AArch64_RegRead(engine, 32) == Code + 24 && AArch64_RegRead(engine, 9) == 0);

    for (const auto solo : {false, true}) {
        AArch64_BeginBudgetRound(stop, 0);
        service.urgent = true;
        service.calls = 0;
        AArch64_RegWrite(engine, 32, Code);
        AArch64_RegWrite(engine, 12, PauseInterval / 4);
        AArch64_RegWrite(engine, 9, 0);
        const auto budget = 2 * fiberish::kArmRoundCheckpoint;
        if (solo)
            assert(AArch64_RunInterruptibleSoloSlice(engine, budget, stop));
        else
            assert(AArch64_RunCooperativeSlice(engine, budget, 0, 1, 2, 1, stop));
        assert(X86_GetStatus(engine) == int(fiberish::EmuStatus::Stopped));
        assert(service.calls == 1 && AArch64_RegRead(engine, 0) == ReturnValue);
        assert(AArch64_RegRead(engine, 32) == Code + 24 && AArch64_RegRead(engine, 9) == 0);
        assert(AArch64_RunCooperativeSlice(engine, 1, 1, 1, 2, 0, stop) >= 0);
        assert(AArch64_RegRead(engine, 32) == Code + 28 && AArch64_RegRead(engine, 9) == 1);
        assert(service.calls == 1 && AArch64_RegRead(engine, 0) == ReturnValue);
    }
    AArch64_DestroyRoundStop(stop);
    X86_Destroy(engine);
}

void TestShortPausePreservesExclusiveReservation() {
    alignas(PageSize) std::array<uint32_t, PageSize / 4> first{};
    first[first.size() - 4] = 0xf100058c;                                                // subs x12, x12, #1
    first[first.size() - 3] = 0x54ffffe1;                                                // b.ne back to subs
    first[first.size() - 2] = 0xd503201f;                                                // nop
    first[first.size() - 1] = 0xc85ffc29;                                                // ldaxr x9, [x1]
    alignas(PageSize) std::array<uint32_t, PageSize / 4> second{0xc80a7c22, 0x14000000}; // stxr w10, x2, [x1]; b .
    alignas(PageSize) std::array<uint64_t, PageSize / sizeof(uint64_t)> data{17};
    auto* engine = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    auto* stop = AArch64_CreateRoundStop();
    assert(engine && stop);
    AArch64_Reset(engine);
    assert(AArch64_MemMapHostPage(engine, Code, first.data(), 5));
    assert(AArch64_MemMapHostPage(engine, Code + PageSize, second.data(), 5));
    struct LoadFault {
        AArch64_RoundStop* stop;
        void* page;
    } fault{stop, data.data()};
    AArch64_SetExtendedFaultCallback(
        engine,
        [](EmuState* state, uint64_t address, int access, void* userdata) {
            const auto& load = *static_cast<LoadFault*>(userdata);
            assert(address == Data && (access & 3) == 0);
            AArch64_SetRoundStop(load.stop, 1);
            return AArch64_MemMapHostPage(state, Data, load.page, 3 | 64);
        },
        &fault);
    AArch64_RegWrite(engine, 32, Code + PageSize - 16);
    AArch64_RegWrite(engine, 1, Data);
    AArch64_RegWrite(engine, 2, 63);
    AArch64_RegWrite(engine, 12, fiberish::kArmRoundPollInterval / 2 - 1);
    assert(AArch64_RunCooperativeSlice(engine, 2 * fiberish::kArmRoundCheckpoint, 0, 1, 2, 0, stop));
    assert(X86_GetStatus(engine) == int(fiberish::EmuStatus::Stopped));
    assert(AArch64_RegRead(engine, 32) == Code + PageSize && AArch64_RegRead(engine, 9) == 17);
    assert(data[0] == 17);
    AArch64_SetRoundStop(stop, 0);
    assert(AArch64_RunCooperativeSlice(engine, 1, 1, 1, 2, 0, stop) >= 0);
    assert(AArch64_RegRead(engine, 10) == 0 && data[0] == 63);
    AArch64_DestroyRoundStop(stop);
    X86_Destroy(engine);
}

void TestUrgentCachePressureDoesNotRetireExtraInstruction() {
    alignas(PageSize) std::array<uint32_t, PageSize / 4> code{0xf9000020, 0x91000400, 0x17fffffe};
    alignas(PageSize) std::array<uint64_t, PageSize / sizeof(uint64_t)> data{};
    auto* engine = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    auto* stop = AArch64_CreateRoundStop();
    assert(engine && stop);
    AArch64_Reset(engine);
    assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));
    assert(AArch64_MemMapHostPage(engine, Data, data.data(), 3));
    unsigned stores = 0;
    AArch64_SetMemHook(
        engine,
        [](EmuState* state, uint64_t, uint32_t, int write, uint64_t, void* userdata) {
            if (write && ++*static_cast<unsigned*>(userdata) == 1)
                X86_ResetAllCodeCache(state);
        },
        &stores);
    AArch64_RegWrite(engine, 32, Code);
    AArch64_RegWrite(engine, 1, Data);
    assert(AArch64_RunCooperativeSlice(engine, 2 * fiberish::kArmRoundCheckpoint, 0, 1, 2, 0, stop));
    assert(X86_GetStatus(engine) == int(fiberish::EmuStatus::CachePressure));
    const auto completed = fiberish::kArmRoundPollInterval / 3;
    assert(AArch64_RegRead(engine, 0) == completed && data[0] == completed);
    assert(AArch64_RegRead(engine, 32) == Code + 4 && stores == completed + 1);
    AArch64_SetMemHook(engine, nullptr, nullptr);
    AArch64_SetRoundStop(stop, 0);
    assert(AArch64_RunCooperativeSlice(engine, 1, 1, 1, 2, 0, stop) >= 0);
    assert(AArch64_RegRead(engine, 0) == completed + 1 && AArch64_RegRead(engine, 32) == Code + 8);
    AArch64_DestroyRoundStop(stop);
    X86_Destroy(engine);
}

void TestResidentFileFaultInstall() {
    constexpr uint64_t Executable = Data + PageSize;
    constexpr uint64_t WritableAlias = Data + 2 * PageSize;
    alignas(PageSize) std::array<uint32_t, PageSize / 4> code{0xb9400060};        // ldr w0, [x3]
    alignas(PageSize) std::array<uint32_t, PageSize / 4> backing{0xd2800540};     // mov x0, #42
    alignas(PageSize) std::array<uint32_t, PageSize / 4> replacement{0xd28005e0}; // mov x0, #47
    struct Fault {
        uint64_t address;
        void* backing;
        int flags;
        bool allow;
        unsigned calls = 0;
    } fault{Data, backing.data(), 4, true};
    auto* engine = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    assert(engine);
    AArch64_Reset(engine);
    assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));
    assert(!AArch64_TryInstallResidentFileFaultPage(engine, Data, backing.data(), 1, 0));
    AArch64_SetExtendedFaultCallback(
        engine,
        [](EmuState* state, uint64_t address, int flags, void* opaque) {
            auto& fault = *static_cast<Fault*>(opaque);
            assert(address == fault.address && flags == fault.flags);
            ++fault.calls;
            assert(!AArch64_TryInstallResidentFileFaultPage(state, address + PageSize, fault.backing, 5, 0));
            assert(!AArch64_TryInstallResidentFileFaultPage(state, address, fault.backing, 3, 0));
            const auto execute = (flags & 2) != 0;
            if (execute)
                assert(!AArch64_TryInstallResidentFileFaultPage(state, address, fault.backing, 1, 0));
            const auto installed =
                AArch64_TryInstallResidentFileFaultPage(state, address, fault.backing, execute ? 5 : 1, 0);
            assert((installed != 0) == fault.allow);
            return installed;
        },
        &fault);
    AArch64_RegWrite(engine, 3, Data);
    AArch64_RegWrite(engine, 32, Code);
    Run(engine, 1);
    assert(fault.calls == 1 && AArch64_RegRead(engine, 0) == backing[0]);

    // A second VA may execute the same backing while the first VA stays NX.
    fault = {Executable, backing.data(), 6, true};
    AArch64_RegWrite(engine, 32, Executable);
    Run(engine, 1);
    assert(fault.calls == 1 && AArch64_RegRead(engine, 0) == 42);
    for (int i = 0; i < 2; ++i) {
        AArch64_RegWrite(engine, 32, Executable);
        Run(engine, 1);
    }
    assert(fault.calls == 1);

    fault = {Data, backing.data(), 6, false};
    AArch64_RegWrite(engine, 32, Data);
    assert(AArch64_Run(engine, 0, 1, 0));
    assert(fault.calls == 1 && X86_GetFaultVector(engine) == 14);

    AArch64_MemUnmap(engine, Executable, PageSize);
    assert(AArch64_MemMapHostPage(engine, WritableAlias, replacement.data(), 3));
    fault = {Executable, replacement.data(), 6, false};
    AArch64_RegWrite(engine, 32, Executable);
    assert(AArch64_Run(engine, 0, 1, 0));
    assert(fault.calls == 1 && X86_GetFaultVector(engine) == 14);
    AArch64_MemUnmap(engine, WritableAlias, PageSize);
    fault = {Executable, replacement.data(), 6, true};
    AArch64_RegWrite(engine, 32, Executable);
    Run(engine, 1);
    assert(fault.calls == 1 && AArch64_RegRead(engine, 0) == 47);
    X86_Destroy(engine);
}

void TestSharedHalfwordLoad(const X86_RunContext* jit_run) {
    alignas(PageSize) std::array<uint32_t, PageSize / 4> code{
        0xaa0603e4, 0x7840248e, 0x17fffffe,  // mov x4, x6; ldrh w14, [x4], #2; b start
        0xaa0703e5, 0x780024af, 0x17fffffe}; // mov x5, x7; strh w15, [x5], #2; b start
    constexpr uint64_t StorePc = Code + 12;
    constexpr uint64_t Invalid = Data + 2 * PageSize;
    constexpr uint64_t TaskEnd = uint64_t{1} << 39;
    constexpr uint64_t LastPage = TaskEnd - PageSize;
    alignas(PageSize) std::array<uint8_t, PageSize> aligned{0x34, 0x12, 0xa7};
    aligned[PageSize - 2] = 0x61;
    aligned.back() = 0x6b;
    alignas(PageSize) std::array<uint8_t, PageSize> last{};
    last[PageSize - 2] = 0x98;
    last.back() = 0x76;
    alignas(PageSize) std::array<uint8_t, PageSize + 1> unaligned{0, 0xd4, 0xc3};
    auto* engine = jit_run ? X86_CreateForRun(jit_run) : X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    assert(engine);
    AArch64_Reset(engine);
    assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));
    assert(AArch64_MemMapHostPage(engine, Data, aligned.data(), 3));
    assert(AArch64_MemMapHostPage(engine, Data + PageSize, unaligned.data() + 1, 3));
    assert(AArch64_MemMapHostPage(engine, LastPage, last.data(), 3));

    const auto load = [&](uint64_t address, uint16_t expected) {
        AArch64_RegWrite(engine, 32, Code);
        AArch64_RegWrite(engine, 6, address);
        AArch64_RegWrite(engine, 14, 0);
        assert(AArch64_RunSliceWithMemoryMode(engine, 126, 0, 1));
        assert(X86_GetFaultVector(engine) == -1 && AArch64_RegRead(engine, 14) == expected);
        assert(AArch64_RegRead(engine, 4) == address + 2);
    };
    const auto store = [&](uint64_t address, uint16_t value) {
        AArch64_RegWrite(engine, 32, StorePc);
        AArch64_RegWrite(engine, 7, address);
        AArch64_RegWrite(engine, 15, value);
        assert(AArch64_RunSliceWithMemoryMode(engine, 126, 0, 1));
        assert(X86_GetFaultVector(engine) == -1 && AArch64_RegRead(engine, 5) == address + 2);
    };
    load(Data, 0x1234);
    store(Data + 4, 0x8bac);
    if (jit_run) {
        assert(HasInstalledEntry(engine, Code, code.data()));
        assert(HasInstalledEntry(engine, StorePc, code.data()));
    }
    load(Data, 0x1234);
    load(Data + PageSize - 2, 0x6b61);
    load(TaskEnd - 2, 0x7698);
    store(TaskEnd - 2, 0x10ab);
    load(TaskEnd - 2, 0x10ab);
    load(Data + 1, 0xa712);            // odd guest address on native backing
    load(Data + PageSize, 0xc3d4);     // even guest address on a misaligned host page
    load(Data + PageSize - 1, 0xd46b); // crosses both pages
    assert(aligned[3] == 0 && aligned[4] == 0xac && aligned[5] == 0x8b && aligned[6] == 0);
    store(Data + 1, 0xabcd);
    assert(aligned[0] == 0x34 && aligned[1] == 0xcd && aligned[2] == 0xab && aligned[3] == 0);
    store(Data + PageSize, 0x9876);
    assert(unaligned[0] == 0 && unaligned[1] == 0x76 && unaligned[2] == 0x98 && unaligned[3] == 0);
    store(Data + PageSize - 1, 0x5432);
    assert(aligned.back() == 0x32 && unaligned[1] == 0x54 && unaligned[2] == 0x98);

    for (auto address : {Invalid, TaskEnd - 1, TaskEnd, TaskEnd + Data}) {
        AArch64_RegWrite(engine, 32, Code);
        AArch64_RegWrite(engine, 6, address);
        AArch64_RegWrite(engine, 14, 0xfeed);
        AArch64_RunSliceWithMemoryMode(engine, 126, 0, 1);
        assert(X86_GetFaultVector(engine) == 14 && AArch64_RegRead(engine, 32) == Code + 4);
        assert(AArch64_RegRead(engine, 14) == 0xfeed && AArch64_RegRead(engine, 4) == address);
        AArch64_RegWrite(engine, 32, StorePc);
        AArch64_RegWrite(engine, 7, address);
        AArch64_RegWrite(engine, 15, 0xbadc);
        AArch64_RunSliceWithMemoryMode(engine, 126, 0, 1);
        assert(X86_GetFaultVector(engine) == 14 && AArch64_RegRead(engine, 32) == StorePc + 4);
        assert(AArch64_RegRead(engine, 5) == address);
    }
    assert(aligned[0] == 0x34 && aligned[1] == 0xcd);
    assert(last[PageSize - 2] == 0xab && last.back() == 0x10);
    assert(aligned.back() == 0x32 && unaligned[1] == 0x54 && unaligned[2] == 0x98);
    X86_Destroy(engine);
}

void TestSharedResidentFileFaultInstall(std::string_view jit_mode = {}) {
    using namespace std::string_view_literals;
    constexpr uint64_t Next = Data + PageSize;
    constexpr uint64_t Start = Next - 8;
    constexpr uint64_t Alias = Data + 2 * PageSize;
    alignas(PageSize) std::array<uint32_t, PageSize / 4> first_backing{};
    first_backing[PageSize / 4 - 2] = 0xb940006a; // ldr w10, [x3]
    first_backing[PageSize / 4 - 1] = 0x91000400; // add x0, x0, #1
    alignas(PageSize) std::array<uint32_t, PageSize / 4> second_backing{
        0x91000800, 0x14000002, 0, 0x17fffffd}; // add x0, x0, #2; b Next+12; <unused>; b Next
    alignas(PageSize) auto replacement = second_backing;
    replacement[0] = 0xd28005e0; // mov x0, #47
    struct Faults {
        void* first;
        void* second;
        std::barrier<> first_fetch{2};
        std::atomic<unsigned> first_installs{0};
        std::atomic<unsigned> first_reuses{0};
        std::atomic<unsigned> second_installs{0};
    } faults{first_backing.data(), second_backing.data()};

    auto* jit_run = static_cast<X86_RunContext*>(nullptr);
    if (!jit_mode.empty()) {
        const auto config = jit_mode == "region"sv ? "JitMode=region\0JitHotThreshold=1\0JitWorkers=0\0"sv
                                                   : "JitMode=exact\0JitHotThreshold=1\0JitWorkers=0\0"sv;
        char error[256]{};
        jit_run = X86_CreateRun(config.data(), config.size(), error, sizeof(error));
        if (!jit_run)
            std::fprintf(stderr, "%s\n", error);
        assert(jit_run);
    }
    auto* first = jit_run ? X86_CreateForRun(jit_run) : X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    auto* second = jit_run ? X86_CreateForRun(jit_run) : X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    auto* stop = AArch64_CreateRoundStop();
    assert(first && second && stop);
    AArch64_Reset(first);
    AArch64_Reset(second);
    auto* mmu = X86_EngineGetMmu(first);
    assert(mmu && X86_EngineAttachMmu(second, mmu));
    X86_MmuRelease(mmu);
    AArch64_PrepareStagedFaultPages(first);
    for (auto* engine : {first, second}) {
        AArch64_SetExtendedFaultCallback(
            engine,
            [](EmuState* state, uint64_t address, int flags, void* opaque) {
                auto& faults = *static_cast<Faults*>(opaque);
                if (address == Alias) {
                    assert(flags == 6);
                    assert(!AArch64_TryInstallResidentFileFaultPage(state, Alias, faults.second, 5, 1));
                    return 0;
                }
                if (address == Start) {
                    assert(flags == 6);
                    faults.first_fetch.arrive_and_wait();
                    if (AArch64_TryInstallResidentFileFaultPage(state, Data, faults.first, 5, 1))
                        ++faults.first_installs;
                    else {
                        assert(AArch64_ReuseFaultPageForCallback(state, address));
                        ++faults.first_reuses;
                    }
                    return 1;
                }
                assert(address == Next && flags == 4);
                if (AArch64_TryInstallResidentFileFaultPage(state, Next, faults.second, 5, 1))
                    ++faults.second_installs;
                else
                    assert(AArch64_ReuseFaultPageForCallback(state, address));
                return 1;
            },
            &faults);
        AArch64_RegWrite(engine, 3, Next);
        AArch64_RegWrite(engine, 32, Start);
    }

    const auto run = [&](EmuState* engine, int lane, uint64_t budget) {
        assert(AArch64_RunCooperativeSlice(engine, budget, 0, lane, 2, 0, stop));
        assert(X86_GetFaultVector(engine) == -1);
    };
    std::thread peer(run, second, 1, 3);
    run(first, 0, 3);
    peer.join();
    assert(faults.first_installs == 1 && faults.first_reuses == 1 && faults.second_installs == 1);
    const auto any_blocks = [](EmuState* engine) {
        std::array<char, 2048> stats{};
        const auto length = X86_DumpStats(engine, stats.data(), stats.size());
        assert(length > 0 && size_t(length) < stats.size());
        return !std::strstr(stats.data(), "\"block_cache_size\":0,");
    };
    for (auto* engine : {first, second}) {
        assert(AArch64_RegRead(engine, 0) >= 3);
        assert(AArch64_RegRead(engine, 10) == second_backing[0]);
        assert(any_blocks(engine));
        assert(AArch64_CanCopyGuestMemoryNoFault(engine, Data, 2 * PageSize, 0));
        assert(!AArch64_CanCopyGuestMemoryNoFault(engine, Data, 2 * PageSize, 1));
    }
    std::array<AArch64_PageMapping, 2> pages{};
    assert(AArch64_CollectMappedPages(first, Data, 2 * PageSize, pages.data(), pages.size()) == 0);
    const auto check_alias_rejected = [&] {
        AArch64_RegWrite(first, 32, Alias);
        assert(AArch64_RunCooperativeSlice(first, 1, 0, 0, 2, 0, stop));
        assert(X86_GetFaultVector(first) == 14);
        AArch64_SetRoundStop(stop, 0);
    };
    check_alias_rejected(); // backing already reserved in the staged map
    if (jit_run) {
        for (unsigned iteration = 0; iteration < 8; ++iteration) {
            AArch64_RegWrite(first, 32, Next);
            AArch64_RegWrite(second, 32, Next);
            run(first, 0, 128);
            run(second, 1, 128);
        }
        assert(!HasInstalledEntry(first, Next, second_backing.data()));
        assert(!HasInstalledEntry(second, Next, second_backing.data()));
    }
    AArch64_CommitStagedFaultPages(first);
    assert(!any_blocks(first) && !any_blocks(second));
    assert(AArch64_CollectMappedPages(first, Data, 2 * PageSize, pages.data(), pages.size()) == 2);
    check_alias_rejected(); // backing is now indexed by the base table

    for (auto* engine : {first, second}) {
        AArch64_RegWrite(engine, 32, Next);
        run(engine, engine == first ? 0 : 1, 20);
        assert(any_blocks(engine));
        assert(AArch64_RegRead(engine, 0) > 3);
    }
    if (jit_run) {
        assert(HasInstalledEntry(first, Next, second_backing.data()));
        assert(HasInstalledEntry(second, Next, second_backing.data()));
        run(first, 0, 120);
        run(second, 1, 120);
    }
    assert(AArch64_MemMapHostPage(first, Next, replacement.data(), 5));
    for (auto* engine : {first, second}) {
        AArch64_RegWrite(engine, 32, Next);
        run(engine, engine == first ? 0 : 1, 20);
        assert(AArch64_RegRead(engine, 0) == 47);
    }
    AArch64_DestroyRoundStop(stop);
    X86_Destroy(second);
    X86_Destroy(first);
    if (jit_run) {
        TestSharedHalfwordLoad(jit_run);
        TestExclusiveParallelCacheBudget(jit_run);
        X86_DestroyRun(jit_run);
    }
}

void TestExclusiveLockOrderingOnAba(const char* jit_mode = nullptr, bool pair = false) {
    constexpr uint64_t LowCode = 0x0010'0000;
    constexpr uint64_t LowData = 0x0020'0000;
    constexpr uint64_t Iterations = 250'000;
    constexpr std::array scalar_program{
        0x885ffc60u, // lock_loop: ldaxr w0, [x3]
        0x35ffffe0u, //            cbnz w0, lock_loop
        0x9240098eu, //            and x14, x12, #7
        0xaa0d01ceu, //            orr x14, x14, x13
        0xb500008eu, //            cbnz x14, do_stxr
        0xd280018fu, //            mov x15, #12
        0xf10005efu, // delay:     subs x15, x15, #1
        0x54ffffe1u, //            b.ne delay
        0x88117c61u, // do_stxr:   stxr w17, w1, [x3]
        0x35fffef1u, //            cbnz w17, lock_loop
        0xf9402068u, //            ldr x8, [x3, #0x40]
        0xf9404069u, //            ldr x9, [x3, #0x80]
        0xeb09011fu, //            cmp x8, x9
        0x54000080u, //            b.eq same
        0xf940606au, //            ldr x10, [x3, #0xc0]
        0x9100054au, //            add x10, x10, #1
        0xf900606au, //            str x10, [x3, #0xc0]
        0x91000508u, // same:      add x8, x8, #1
        0xf9002068u, //            str x8, [x3, #0x40]
        0xf9004068u, //            str x8, [x3, #0x80]
        0x885f7c60u, // unlock:    ldxr w0, [x3]
        0x51000410u, //            sub w16, w0, #1
        0x8811fc70u, //            stlxr w17, w16, [x3]
        0x35ffffb1u, //            cbnz w17, unlock
        0xf100058cu, //            subs x12, x12, #1
        0x54fffce1u, //            b.ne lock_loop
        0xd4200000u, //            brk #0
    };
    constexpr std::array pair_program{
        0xc87f8860u, // lock_loop: ldaxp x0, x2, [x3]
        0xaa020000u, //            orr x0, x0, x2
        0xb5ffffc0u, //            cbnz x0, lock_loop
        0x9240098eu, //            and x14, x12, #7
        0xaa0d01ceu, //            orr x14, x14, x13
        0xb500008eu, //            cbnz x14, do_stxp
        0xd280018fu, //            mov x15, #12
        0xf10005efu, // delay:     subs x15, x15, #1
        0x54ffffe1u, //            b.ne delay
        0xc8310461u, // do_stxp:   stxp w17, x1, x1, [x3]
        0x35fffed1u, //            cbnz w17, lock_loop
        0xf9402068u, //            ldr x8, [x3, #0x40]
        0xf9404069u, //            ldr x9, [x3, #0x80]
        0xeb09011fu, //            cmp x8, x9
        0x54000080u, //            b.eq same
        0xf940606au, //            ldr x10, [x3, #0xc0]
        0x9100054au, //            add x10, x10, #1
        0xf900606au, //            str x10, [x3, #0xc0]
        0x91000508u, // same:      add x8, x8, #1
        0xf9002068u, //            str x8, [x3, #0x40]
        0xf9004068u, //            str x8, [x3, #0x80]
        0xc87f0860u, // unlock:    ldxp x0, x2, [x3]
        0xd1000410u, //            sub x16, x0, #1
        0xc831c070u, //            stlxp w17, x16, x16, [x3]
        0x35ffffb1u, //            cbnz w17, unlock
        0xf100058cu, //            subs x12, x12, #1
        0x54fffcc1u, //            b.ne lock_loop
        0xd4200000u, //            brk #0
    };
    const auto program_count = pair ? pair_program.size() : scalar_program.size();
    alignas(PageSize) std::array<uint32_t, PageSize / 4> code{};
    if (pair)
        std::memcpy(code.data(), pair_program.data(), sizeof pair_program);
    else
        std::memcpy(code.data(), scalar_program.data(), sizeof scalar_program);
    alignas(PageSize) std::array<uint64_t, PageSize / 8> backing{};

    using namespace std::string_view_literals;
    auto* jit_run = static_cast<X86_RunContext*>(nullptr);
    if (jit_mode) {
        const auto config = "JitMode=exact\0JitHotThreshold=16\0JitWorkers=0\0"sv;
        char error[256]{};
        jit_run = X86_CreateRun(config.data(), config.size(), error, sizeof(error));
        assert(jit_run);
    }

    auto* first = jit_run ? X86_CreateForRun(jit_run) : X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    auto* second = jit_run ? X86_CreateForRun(jit_run) : X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    assert(first && second);
    AArch64_Reset(first);
    AArch64_Reset(second);
    assert(AArch64_MemMapHostPage(first, LowCode, code.data(), 5 | 64));
    assert(AArch64_MemMapHostPage(first, LowData, backing.data(), 3 | 64));
    auto* mmu = X86_EngineGetMmu(first);
    assert(mmu && X86_EngineAttachMmu(second, mmu));
    X86_MmuRelease(mmu);

    for (unsigned id = 0; id < 2; ++id) {
        auto* engine = id == 0 ? first : second;
        AArch64_RegWrite(engine, 1, 1);
        AArch64_RegWrite(engine, 3, LowData);
        AArch64_RegWrite(engine, 12, Iterations);
        AArch64_RegWrite(engine, 13, id);
        AArch64_RegWrite(engine, 32, LowCode);
    }

    const uint64_t end_pc = LowCode + (program_count - 1) * sizeof(uint32_t);
    assert(AArch64_PrepareParallelCodeCache(first, 2, 0) == 0);
    std::barrier start(2);
    auto run = [&](EmuState* engine, int lane) {
        start.arrive_and_wait();
        while (true) {
            assert(AArch64_RunSliceOnVirtualCpu(engine, 500'000, 0, lane, 2, 0));
            const int fault = X86_GetFaultVector(engine);
            if (fault == 3 && AArch64_RegRead(engine, 32) == end_pc)
                break;
            assert(fault == -1);
        }
        assert(AArch64_RegRead(engine, 12) == 0);
    };
    std::thread worker(run, second, 1);
    run(first, 0);
    worker.join();

    const uint64_t a = backing[64 / 8];
    const uint64_t b = backing[128 / 8];
    const uint64_t violations = backing[192 / 8];
    if (a != 2 * Iterations || b != 2 * Iterations || violations != 0) {
        std::fprintf(stderr, "LL/SC ABA ordering violation (%s): a=%llu b=%llu expected=%llu violations=%llu\n",
                     jit_mode ? jit_mode : "off", static_cast<unsigned long long>(a),
                     static_cast<unsigned long long>(b), static_cast<unsigned long long>(2 * Iterations),
                     static_cast<unsigned long long>(violations));
    }
    assert(a == 2 * Iterations);
    assert(b == 2 * Iterations);
    assert(violations == 0);

    X86_Destroy(second);
    X86_Destroy(first);
    if (jit_run)
        X86_DestroyRun(jit_run);
}

#if FIBERCPU_GUEST_I386
void TestMixedBackingConflict() {
    alignas(PageSize) std::array<uint8_t, 2 * PageSize> shared{};
    alignas(PageSize) std::array<uint8_t, PageSize> different{};
    auto* x86 = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    auto* arm = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    assert(x86 && arm);
    AArch64_Reset(arm);
    AArch64_MixedMemoryStamp cached{};
    assert(AArch64_MemMapHostPage(arm, Data, shared.data(), 1));
    constexpr uint32_t X86Address = 0x30000000;
    assert(X86_MemMapHostPage(x86, X86Address, different.data(), 3));
    assert(AArch64_CanShareI386Slice(arm, x86, &cached));

    assert(X86_MemMapHostPage(x86, X86Address, shared.data(), 5));
    assert(AArch64_CanShareI386Slice(arm, x86, &cached));
    AArch64_MemProtect(arm, Data, PageSize, 3);
    assert(!AArch64_CanShareI386Slice(arm, x86, &cached));
    AArch64_MemProtect(arm, Data, PageSize, 5);
    X86_MemProtect(x86, X86Address, PageSize, 3);
    assert(!AArch64_CanShareI386Slice(arm, x86, &cached));
    X86_MemUnmap(x86, X86Address, PageSize);
    assert(AArch64_CanShareI386Slice(arm, x86, &cached));
    assert(X86_MemMapHostPage(x86, X86Address, shared.data() + 32, 3));
    assert(!AArch64_CanShareI386Slice(arm, x86, &cached));
    X86_Destroy(arm);
    X86_Destroy(x86);
}
#endif

#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
void TestJitLseContendedAtomics() {
    constexpr uint64_t LowCode = 0x1000'0000;
    constexpr uint64_t LowData = 0x2000'0000;
    constexpr uint64_t Iterations = 100'000;
    // Two vCPUs contend on a CASA spinlock + STLR unlock while also issuing
    // concurrent LDADDAL and DMB ISH on low addresses so ArmFlatTlb + native JIT run.
    constexpr std::array<uint32_t, 21> program{
        0xd2800000u, // lock:  mov x0, #0
        0x88e07c61u, //        casa w0, w1, [x3]      (expected=0, desired=1)
        0x35ffffc0u, //        cbnz w0, lock
        0xf9402068u, //        ldr x8, [x3, #0x40]
        0xf9404069u, //        ldr x9, [x3, #0x80]
        0xeb09011fu, //        cmp x8, x9
        0x54000080u, //        b.eq same
        0xf940606au, //        ldr x10, [x3, #0xc0]
        0x9100054au, //        add x10, x10, #1
        0xf900606au, //        str x10, [x3, #0xc0]
        0x91000508u, // same:  add x8, x8, #1
        0xf9002068u, //        str x8, [x3, #0x40]
        0xf9004068u, //        str x8, [x3, #0x80]
        0x889ffc7fu, //        stlr wzr, [x3]
        0x9104006bu, //        add x11, x3, #0x100
        0xf8e1016fu, //        ldaddal x1, x15, [x11]
        0xd5033bbfu, //        dmb ish
        0xf100058cu, //        subs x12, x12, #1
        0x54fffdc1u, //        b.ne lock
        0xc8dffc6eu, //        ldar x14, [x11]
        0xd4200000u, //        brk #0
    };
    alignas(PageSize) std::array<uint32_t, PageSize / 4> code{};
    std::memcpy(code.data(), program.data(), sizeof program);
    alignas(PageSize) std::array<uint64_t, PageSize / 8> backing{};

    using namespace std::string_view_literals;
    const auto config = "JitMode=exact\0JitHotThreshold=16\0JitWorkers=0\0"sv;
    char error[256]{};
    auto* jit_run = X86_CreateRun(config.data(), config.size(), error, sizeof(error));
    assert(jit_run);
    auto* first = X86_CreateForRun(jit_run);
    auto* second = X86_CreateForRun(jit_run);
    assert(first && second);
    AArch64_Reset(first);
    AArch64_Reset(second);
    assert(AArch64_MemMapHostPage(first, LowCode, code.data(), 5 | 64));
    assert(AArch64_MemMapHostPage(first, LowData, backing.data(), 3 | 64));
    auto* mmu = X86_EngineGetMmu(first);
    assert(mmu && X86_EngineAttachMmu(second, mmu));
    X86_MmuRelease(mmu);

    for (auto* engine : {first, second}) {
        AArch64_RegWrite(engine, 1, 1);
        AArch64_RegWrite(engine, 3, LowData);
        AArch64_RegWrite(engine, 12, Iterations);
        AArch64_RegWrite(engine, 32, LowCode);
    }

    const uint64_t end_pc = LowCode + (program.size() - 1) * sizeof(uint32_t);
    assert(AArch64_PrepareParallelCodeCache(first, 2, 0) == 0);
    std::barrier start(2);
    auto run = [&](EmuState* engine, int lane) {
        start.arrive_and_wait();
        while (true) {
            assert(AArch64_RunSliceOnVirtualCpu(engine, 500'000, 0, lane, 2, 0));
            const int fault = X86_GetFaultVector(engine);
            if (fault == 3 && AArch64_RegRead(engine, 32) == end_pc)
                break;
            assert(fault == -1);
        }
        assert(AArch64_RegRead(engine, 12) == 0);
    };
    std::thread worker(run, second, 1);
    run(first, 0);
    worker.join();

    assert(backing[0] == 0);
    assert(backing[0x40 / 8] == 2 * Iterations);
    assert(backing[0x80 / 8] == 2 * Iterations);
    assert(backing[0xc0 / 8] == 0);
    assert(backing[0x100 / 8] == 2 * Iterations);
    assert(HasInstalledEntry(first, LowCode, code.data()));

    X86_Destroy(second);
    X86_Destroy(first);
    X86_DestroyRun(jit_run);
}
#endif

} // namespace

#if FIBERCPU_EMBED_SMP_TEST
int RunArmMemoryTests(int argc, char** argv) {
#else
int main(int argc, char** argv) {
    FkTlbBootstrap();
#endif
    if (argc == 2) {
        TestSharedResidentFileFaultInstall(argv[1]);
        return 0;
    }
    TestContendedUpdates(true);
    TestContendedUpdates(false);
    TestExclusiveLockOrderingOnAba(nullptr, false);
    TestExclusiveLockOrderingOnAba(nullptr, true);
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
    TestExclusiveLockOrderingOnAba("exact", false);
    TestExclusiveLockOrderingOnAba("exact", true);
    TestJitLseContendedAtomics();
#endif
    TestPairAtomicsFromColdPaths();
    TestNativeScalarAtomics();
    TestNoFaultGuestCopies();
    TestCooperativeRoundCheckpoints();
    TestResidentFileFaultInstall();
    TestSharedResidentFileFaultInstall();
    TestSharedHalfwordLoad(nullptr);
    TestPauseAfterCommittedSvc();
    TestBudgetContinuation();
    TestBudgetContinuation(1'000'000);
    TestSelectiveReclaim();
    TestExclusiveParallelCacheBudget();
#if FIBERCPU_AARCH64_JIT
    TestArmShootdownOverflow();
#endif
    TestShortPausePreservesExclusiveReservation();
    TestUrgentCachePressureDoesNotRetireExtraInstruction();
#if FIBERCPU_GUEST_I386
    TestMixedBackingConflict();
#endif
    return 0;
}
