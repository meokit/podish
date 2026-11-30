#include "bindings.h"
#include "mem/mmu_impl.h"

#include <array>
#include <barrier>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <initializer_list>
#include <memory>
#include <string>
#include <thread>

namespace {

constexpr uint32_t Code = 0x10000;
constexpr uint32_t Data = 0x20000;
constexpr uint32_t Page = 4096;
constexpr uint8_t Stable = 1 << 6;
enum Register { Eax, Ecx, Edx, Ebx, Esp, Ebp, Esi, Edi };

using State = std::unique_ptr<EmuState, decltype(&X86_Destroy)>;
using Stop = std::unique_ptr<GuestSmp_RoundStop, decltype(&GuestSmp_DestroyRoundStop)>;
using Run = std::unique_ptr<X86_RunContext, decltype(&X86_DestroyRun)>;

struct Fixture {
    alignas(Page) std::array<std::byte, Page> code{}, data{};
    State left{nullptr, X86_Destroy};
    State right{nullptr, X86_Destroy};

    bool Start(X86_RunContext* run, bool anonymous = false) {
        left.reset(run ? X86_CreateForRun(run) : X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS));
        if (!left || !X86_MemMapHostPage(left.get(), Code, code.data(), 5 | Stable) ||
            !X86_MemMapHostPage(left.get(), Data, data.data(), 3 | Stable | (anonymous ? 16 : 0)) ||
            !X86_ResolvePtrForWrite(left.get(), Data) || !X86_PrepareParallelCodeCache(left.get(), 2))
            return false;
        right.reset(X86_Clone(left.get(), 1));
        return right != nullptr;
    }

    void Emit(unsigned offset, std::initializer_list<uint8_t> bytes) {
        std::memcpy(code.data() + offset, bytes.begin(), bytes.size());
    }

    uint32_t Read(unsigned offset) const {
        uint32_t value;
        std::memcpy(&value, data.data() + offset, sizeof(value));
        return value;
    }
};

bool RunUntilTrap(EmuState* state, int lane, uint32_t expected_pc, bool exclusive = false) {
    Stop stop{GuestSmp_CreateRoundStop(), GuestSmp_DestroyRoundStop};
    if (!stop) return false;
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(6);
    do {
        GuestSmp_BeginRound(stop.get(), 0, 0);
        const auto execute = exclusive ? X86_RunCooperativeSliceExclusive : X86_RunCooperativeSlice;
        if (!execute(state, 4096, lane, 2, stop.get()) || X86_ParallelOwnerRetryRequested(state)) {
            std::fprintf(stderr, "lane %d yielded at %08x, expected %08x\n", lane, X86_GetEIP(state), expected_pc);
            return false;
        }
        const int fault = X86_GetFaultVector(state);
        if (fault == 6 && X86_GetEIP(state) == expected_pc) return true;
        if (fault >= 0) {
            std::fprintf(stderr, "lane %d fault %d at %08x, expected %08x\n", lane, fault, X86_GetEIP(state),
                         expected_pc);
            return false;
        }
    } while (std::chrono::steady_clock::now() < deadline);
    return false;
}

bool SharedTlbCollisionAndPeerRemap() {
    using namespace fiberish::mem;
    constexpr GuestAddr Colliding = Data + Page * TLB_ENTRIES;
    constexpr uint32_t Initial = 0x11223344;
    constexpr uint32_t Stored = 0x55667788;
    constexpr uint32_t Other = 0x31827564;
    constexpr uint32_t New = 0xa7224391;
    alignas(Page) std::array<std::byte, Page> colliding{}, replacement{};
    Fixture vm;
    vm.Emit(0, {0x0f, 0x0b});
    std::memcpy(vm.data.data(), &Initial, sizeof(Initial));
    std::memcpy(colliding.data(), &Other, sizeof(Other));
    std::memcpy(replacement.data(), &New, sizeof(New));
    if (!vm.Start(nullptr) || !X86_MemMapHostPage(vm.left.get(), Colliding, colliding.data(), 3 | Stable) ||
        !X86_ResolvePtrForWrite(vm.left.get(), Colliding)) return false;

    auto& mmu = vm.left->mmu;
    if (!mmu.select_i386_parallel_cache(0, 2, false)) return false;
    MicroTLB micro;
    const bool first_fill = mmu.resolve_ptr(Data, Property::Read).has_value();
    const auto warm = mmu.read_tlb_only<uint32_t>(Data, &micro);
    // The slow page resolver deliberately replaces L2 without touching the
    // current threaded instruction's micro-TLB. The two addresses collide.
    const bool collision = mmu.resolve_ptr(Colliding, Property::Write).has_value();
    const auto read = mmu.read_tlb_only<uint32_t>(Data, &micro);
    const auto write = mmu.write_tlb_only<uint32_t>(Data, Stored, &micro);
    uint32_t other;
    std::memcpy(&other, colliding.data(), sizeof(other));
    const auto read_collision = mmu.read_tlb_only<uint32_t>(Colliding, &micro);
    const bool refill_old = mmu.resolve_ptr(Data, Property::Read).has_value();
    mmu.deselect_i386_parallel_cache();
    if (!first_fill || !warm || *warm != Initial || !collision || !read || *read != Initial ||
        !write || vm.Read(0) != Stored || other != Other || !read_collision ||
        *read_collision != Other || !refill_old) return false;

    // Simulate the native mapping change made by a COW replacement. The
    // sibling updates shared mappings while neither engine is executing.
    if (!X86_MemMapHostPage(vm.right.get(), Data, replacement.data(), 3 | Stable) ||
        !X86_ResolvePtrForWrite(vm.right.get(), Data) || !mmu.select_i386_parallel_cache(0, 2, false)) return false;
    mmu.sync_runtime_tlb_shootdowns();
    micro.invalidate();
    const auto stale = mmu.read_tlb_only<uint32_t>(Data, &micro);
    const bool refill_new = mmu.resolve_ptr(Data, Property::Read).has_value();
    const auto remapped = mmu.read_tlb_only<uint32_t>(Data, &micro);
    const auto remapped_write = mmu.write_tlb_only<uint32_t>(Data, Initial, &micro);
    mmu.deselect_i386_parallel_cache();
    uint32_t replacement_value;
    std::memcpy(&replacement_value, replacement.data(), sizeof(replacement_value));
    return !stale && refill_new && remapped && *remapped == New && remapped_write &&
           replacement_value == Initial && vm.Read(0) == Stored;
}

bool OrdinaryCrossPageStoreIsPrecise(X86_RunContext* run) {
    alignas(Page) std::array<std::byte, Page> second{};
    Fixture vm;
    vm.Emit(0, {0x89, 0x07, 0x0f, 0x0b});  // mov [edi],eax; ud2
    vm.data[Page - 2] = std::byte{0x77};
    vm.data[Page - 1] = std::byte{0x88};
    second[0] = std::byte{0x99};
    second[1] = std::byte{0xaa};
    if (!vm.Start(run) || !X86_MemMapHostPage(vm.left.get(), Data + Page, second.data(), 1 | Stable)) return false;
    const auto execute = [&](uint32_t address, int expected_vector, uint32_t expected_eip) {
        X86_SetEIP(vm.right.get(), Code);
        X86_RegWrite(vm.right.get(), Edi, address);
        X86_RegWrite(vm.right.get(), Eax, 0x12345678);
        Stop stop{GuestSmp_CreateRoundStop(), GuestSmp_DestroyRoundStop};
        if (!stop) return false;
        GuestSmp_BeginRound(stop.get(), 0, 0);
        return X86_RunCooperativeSlice(vm.right.get(), 4, 1, 2, stop.get()) &&
               !X86_ParallelOwnerRetryRequested(vm.right.get()) && X86_GetFaultVector(vm.right.get()) == expected_vector &&
               X86_GetEIP(vm.right.get()) == expected_eip;
    };
    // Fill both the read and write TLBs for the first page before the fault.
    if (!execute(Data, 6, Code + 2) || !execute(Data + Page - 2, 14, Code)) return false;
    return X86_GetFaultAddress(vm.right.get()) == Data + Page && X86_RegRead(vm.right.get(), Eax) == 0x12345678 &&
           vm.data[Page - 2] == std::byte{0x77} && vm.data[Page - 1] == std::byte{0x88} &&
           second[0] == std::byte{0x99} && second[1] == std::byte{0xaa};
}

bool MessagePassing(X86_RunContext* run) {
    constexpr uint32_t Iterations = 32'000;
    constexpr uint32_t Reader = 64;
    Fixture vm;
    // Writer publishes payload then flag, and waits for the reader's ack.
    vm.Emit(0, {0x89, 0x06, 0x89, 0x07, 0x39, 0x03, 0x75, 0xfc,
                0x40, 0x39, 0xc8, 0x75, 0xf3, 0x0f, 0x0b});
    // Seeing the flag must make payload visible before writing the ack.
    vm.Emit(Reader, {0x39, 0x07, 0x75, 0xfc, 0x39, 0x06, 0x75, 0x09,
                     0x89, 0x03, 0x40, 0x39, 0xc8, 0x75, 0xf1, 0x0f, 0x0b, 0xcc});
    if (!vm.Start(run)) return false;
    const auto setup = [&](EmuState* state, unsigned offset) {
        X86_SetEIP(state, Code + offset);
        X86_RegWrite(state, Eax, 1);
        X86_RegWrite(state, Ecx, Iterations + 1);
        X86_RegWrite(state, Esi, Data);
        X86_RegWrite(state, Edi, Data + 64);
        X86_RegWrite(state, Ebx, Data + 128);
    };
    setup(vm.left.get(), 0);
    setup(vm.right.get(), Reader);
    std::barrier entrance(2);
    bool reader_ok = false;
    std::thread reader([&] {
        entrance.arrive_and_wait();
        reader_ok = RunUntilTrap(vm.right.get(), 1, Code + Reader + 15);
    });
    entrance.arrive_and_wait();
    const bool writer_ok = RunUntilTrap(vm.left.get(), 0, Code + 13);
    reader.join();
    return writer_ok && reader_ok && vm.Read(0) == Iterations && vm.Read(64) == Iterations &&
           vm.Read(128) == Iterations;
}
#if defined(__aarch64__) || defined(_M_ARM64)
bool BoundedOwnerWindowPreservesCommittedInterrupt(X86_RunContext* run) {
    Fixture vm;
    // mov eax,17; int 0x80; inc ecx; jmp to inc
    vm.Emit(0, {0xb8, 17, 0, 0, 0, 0xcd, 0x80, 0x41, 0xeb, 0xfd});
    if (!vm.Start(run)) return false;
    Stop stop{GuestSmp_CreateRoundStop(), GuestSmp_DestroyRoundStop};
    if (!stop) return false;
    struct Callback {
        GuestSmp_RoundStop* stop;
        unsigned calls = 0;
        bool urgent = false;
        bool correct = true;
    } callback{stop.get()};
    X86_SetInterruptHook(vm.left.get(), 0x80, [](EmuState* state, uint32_t vector, void* ptr) {
        auto& callback = *static_cast<Callback*>(ptr);
        ++callback.calls;
        callback.correct &= vector == 0x80 && X86_GetEIP(state) == Code + 7 && X86_RegRead(state, Eax) == 17;
        X86_RegWrite(state, Eax, 42);
        if (callback.urgent) GuestSmp_RequestUrgentStop(callback.stop);
        return 1;
    }, &callback);
    const auto reset = [&] {
        X86_SetEIP(vm.left.get(), Code);
        X86_RegWrite(vm.left.get(), Eax, 0);
        X86_RegWrite(vm.left.get(), Ecx, 0);
        GuestSmp_BeginRound(stop.get(), 0, 0);
    };
    const auto run_window = [&] { return X86_RunI386OwnerWindow(vm.left.get(), 4096, stop.get()) != 0; };

    reset();
    GuestSmp_RequestUrgentStop(stop.get());
    if (!run_window() || callback.calls || X86_GetEIP(vm.left.get()) != Code) return false;

    reset();
    callback.urgent = true;
    if (!run_window() || !callback.correct || callback.calls != 1 ||
        X86_RegRead(vm.left.get(), Eax) != 42 || X86_GetEIP(vm.left.get()) < Code + 7 ||
        X86_RegRead(vm.left.get(), Ecx) > 1025) return false;

    reset();
    callback.urgent = false;
    GuestSmp_RequestServiceStop(stop.get());
    return run_window() && callback.correct && callback.calls == 2 &&
           X86_RegRead(vm.left.get(), Eax) == 42 && X86_RegRead(vm.left.get(), Ecx) > 1025;
}
#endif

bool UnalignedOrdinaryTransfer(X86_RunContext* run) {
    Fixture vm;
    vm.Emit(0, {0x8b, 0x06, 0x89, 0x07, 0x8b, 0x17, 0x0f, 0x0b});
    // Check offsets that fit in aligned eight-byte regions and offsets that
    // cross a guest cache line. Neither transfer may touch its neighbors.
    constexpr std::array offsets{std::pair{1u, 129u}, std::pair{63u, 191u}};
    constexpr uint32_t value = 0x9253478d;
    for (const auto& [source, dest] : offsets) {
        std::memcpy(vm.data.data() + source, &value, sizeof(value));
        vm.data[dest - 1] = std::byte{0xa5};
        vm.data[dest + sizeof(value)] = std::byte{0x5a};
    }
    if (!vm.Start(run)) return false;
    for (const auto& [source, dest] : offsets) {
        X86_SetEIP(vm.right.get(), Code);
        X86_RegWrite(vm.right.get(), Esi, Data + source);
        X86_RegWrite(vm.right.get(), Edi, Data + dest);
        if (!RunUntilTrap(vm.right.get(), 1, Code + 6) || X86_RegRead(vm.right.get(), Edx) != value ||
            vm.Read(dest) != value || vm.data[dest - 1] != std::byte{0xa5} ||
            vm.data[dest + sizeof(value)] != std::byte{0x5a}) return false;
    }
    return true;
}

#if defined(__aarch64__) || defined(_M_ARM64)
bool PrivateClaimTransitions(X86_RunContext* run) {
    constexpr uint32_t Alias = Data + 4 * Page;
    constexpr uint32_t Value = 0x76543210;
    constexpr uint64_t Revoke = uint64_t{1} << 32;
    constexpr uint8_t Anon = 1 << 4;
    alignas(Page) std::array<std::byte, Page> adjacent{}, replacement{};
    Fixture vm;
    Stop stop{GuestSmp_CreateRoundStop(), GuestSmp_DestroyRoundStop};
    vm.Emit(0, {0x8b, 0x07, 0x0f, 0x0b});     // mov eax,[edi]; ud2
    vm.Emit(16, {0x89, 0x07, 0x0f, 0x0b});    // mov [edi],eax; ud2
    vm.Emit(32, {0xf0, 0xff, 0x07, 0x0f, 0x0b}); // lock inc [edi]; ud2
    vm.Emit(64, {0x8b, 0x07, 0x83, 0xc0, 0x07, 0x49, 0x75, 0xf8, 0x0f, 0x0b});
    std::memcpy(vm.data.data() + 13, &Value, sizeof(Value));
    if (!stop || !vm.Start(run, true) ||
        !X86_MemMapHostPage(vm.left.get(), Alias, vm.data.data(), 3 | Stable | Anon) ||
        !X86_MemMapHostPage(vm.left.get(), Alias + Page, adjacent.data(), 3 | Stable | Anon) ||
        !X86_ResolvePtrForWrite(vm.left.get(), Alias) || !X86_ResolvePtrForWrite(vm.left.get(), Alias + Page)) return false;

    const auto setup = [&](EmuState* state, uint32_t opcode, uint32_t address) {
        X86_SetEIP(state, Code + opcode);
        X86_RegWrite(state, Edi, address);
        X86_RegWrite(state, Eax, Value);
        X86_RegWrite(state, Ecx, 32);
    };
    const auto rejected = [&](EmuState* state, int lane, uint32_t opcode, uint32_t address, uint64_t request) {
        setup(state, opcode, address);
        GuestSmp_BeginRound(stop.get(), 0, 0);
        return X86_RunCooperativeSlice(state, 4096, lane, 2, stop.get()) &&
               X86_ParallelOwnerRetryRequested(state) && X86_ParallelPrivateClaimRequest(state) == request &&
               X86_GetEIP(state) == Code + opcode && X86_RegRead(state, Eax) == Value;
    };
    const auto trapped = [&](EmuState* state, int lane, uint32_t opcode, uint32_t address, uint32_t length) {
        setup(state, opcode, address);
        return RunUntilTrap(state, lane, Code + opcode + length);
    };
    const auto claim = [&](EmuState* state, int lane, uint32_t address) {
        return rejected(state, lane, 0, address, address) && X86_ParallelCross16OwnerReplay(state) &&
               X86_ReconcilePrivateClaim(state, 1);
    };
    if (!trapped(vm.right.get(), 1, 64, Alias + 12, 8) || !claim(vm.left.get(), 0, Data + 13)) return false;
    const auto before_jit = X86_GetLLVMJitBlockCount();
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
    do {
        if (!trapped(vm.left.get(), 1, 64, Data + 13, 8) || X86_RegRead(vm.left.get(), Eax) != Value + 7)
            return false;  // A different physical lane sees the owning engine's raw grant.
        if (!run || X86_GetLLVMJitBlockCount() > before_jit) break;
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    } while (std::chrono::steady_clock::now() < deadline);
    // Sibling access to the physical alias revokes before the MOV or LOCK.
    if (!rejected(vm.left.get(), 0, 32, Data + 12, UINT64_MAX) || X86_ParallelCross16OwnerReplay(vm.left.get()) ||
        !rejected(vm.right.get(), 1, 16, Alias + 12, Revoke | (Alias + 12)) ||
        vm.Read(13) != Value || !X86_ReconcilePrivateClaim(vm.right.get(), 0)) return false;
    if (!rejected(vm.left.get(), 1, 0, Data + 13, UINT64_MAX) || !X86_ParallelCross16OwnerReplay(vm.left.get()) ||
        !trapped(vm.right.get(), 0, 32, Alias + 12, 3)) return false;

    // With a foreign claim on the second page, the first two bytes of a
    // split store remain untouched until exact replay. Then both halves work.
    if (!claim(vm.left.get(), 0, Alias + Page + 13)) return false;
    const auto edge = Alias + Page - 2;
    if (!rejected(vm.right.get(), 1, 16, edge, Revoke | (Alias + Page)) ||
        vm.data[Page - 2] != std::byte{0} || !X86_ReconcilePrivateClaim(vm.right.get(), 0) ||
        !trapped(vm.right.get(), 1, 16, edge, 2) || vm.data[Page - 2] != std::byte{0x10} ||
        adjacent[0] != std::byte{0x54}) return false;

    // The raw backing address can be recycled without reviving a grant or
    // returning stale values from either previously cached alias.
    X86_MemUnmap(vm.left.get(), Data, Page);
    X86_MemUnmap(vm.left.get(), Alias, Page);
    if (!X86_MemMapHostPage(vm.left.get(), Data, vm.data.data(), 3 | Stable | Anon) ||
        !X86_ResolvePtrForWrite(vm.left.get(), Data) ||
        !rejected(vm.left.get(), 0, 0, Data + 13, UINT64_MAX)) return false;

    // A valid request becomes stale when the owner replaces the backing.
    if (!X86_MemMapHostPage(vm.left.get(), Alias, replacement.data(), 3 | Stable | Anon) ||
        !X86_ResolvePtrForWrite(vm.left.get(), Alias) ||
        !rejected(vm.left.get(), 0, 0, Alias + 13, Alias + 13) ||
        !X86_MemMapHostPage(vm.left.get(), Alias, vm.data.data(), 3 | Stable | Anon) ||
        X86_ReconcilePrivateClaim(vm.left.get(), 1)) return false;
    return true;
}

bool PrivateClaimForkAndExecutableAliases() {
    constexpr uint32_t Alias = Data + 4 * Page;
    constexpr uint8_t Anon = 1 << 4;
    Fixture vm;
    Stop stop{GuestSmp_CreateRoundStop(), GuestSmp_DestroyRoundStop};
    vm.Emit(0, {0x8b, 0x07, 0x0f, 0x0b});
    vm.data[128] = std::byte{0x0f};
    vm.data[129] = std::byte{0x0b};
    if (!stop || !vm.Start(nullptr, true)) return false;
    X86_SetEIP(vm.left.get(), Code);
    X86_RegWrite(vm.left.get(), Edi, Data + 13);
    GuestSmp_BeginRound(stop.get(), 0, 0);
    if (!X86_RunCooperativeSlice(vm.left.get(), 4096, 0, 2, stop.get()) ||
        X86_ParallelPrivateClaimRequest(vm.left.get()) != Data + 13 ||
        !X86_ReconcilePrivateClaim(vm.left.get(), 1)) return false;
    State fork{X86_Clone(vm.left.get(), 0), X86_Destroy};
    X86_ParallelMemoryStamp stamp{};
    if (!fork || X86_CanRunCooperativePair(vm.left.get(), fork.get(), &stamp)) return false;
#if FIBERCPU_AARCH64_SMP
    State arm{X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS), X86_Destroy};
    AArch64_MixedMemoryStamp mixed{};
    if (!arm || !AArch64_MemMapHostPage(arm.get(), Data, vm.data.data(), 1 | Stable)) return false;
    X86_MemProtect(vm.left.get(), Data, Page, 1);
    if (AArch64_CanShareI386Slice(arm.get(), vm.left.get(), &mixed)) return false;
#endif
    // Introducing executable permissions on an alias revokes direct data
    // before the code can be fetched and reintroduces standard SMC checks.
    if (!X86_MemMapHostPage(vm.left.get(), Alias, vm.data.data(), 5 | Stable)) return false;
    X86_SetEIP(vm.right.get(), Alias + 128);
    if (!RunUntilTrap(vm.right.get(), 1, Alias + 128)) return false;
    X86_MemProtect(vm.left.get(), Data, Page, 3);
    return X86_CanRunCooperativePair(vm.left.get(), fork.get(), &stamp) == 0 &&
           X86_MemMapHostPage(vm.left.get(), Alias, vm.data.data(), 1 | Stable | Anon) &&
           X86_CanRunCooperativePair(vm.left.get(), fork.get(), &stamp) != 0 && !stamp.exclusive_data;
}
#endif

bool ForkedWritableAliasIsIncompatible() {
    Fixture vm;
    if (!vm.Start(nullptr)) return false;
    State fork{X86_Clone(vm.left.get(), 0), X86_Destroy};
    State executable{X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS), X86_Destroy};
    if (!fork || !executable || !X86_MemMapHostPage(executable.get(), Code, vm.data.data(), 5 | Stable))
        return false;
    X86_ParallelMemoryStamp stamp{};
    return !X86_CanRunCooperativePair(fork.get(), executable.get(), &stamp);
}

bool ExclusiveTransferAndAliasScan(X86_RunContext* run) {
    Fixture vm;
    vm.Emit(0, {0x8b, 0x06, 0x89, 0x07, 0x8b, 0x17, 0x0f, 0x0b});
    constexpr unsigned source = 15, dest = 143;
    constexpr uint32_t value = 0x9253478d;
    std::memcpy(vm.data.data() + source, &value, sizeof(value));
    if (!vm.Start(run, true)) return false;
    X86_SetEIP(vm.right.get(), Code);
    X86_RegWrite(vm.right.get(), Esi, Data + source);
    X86_RegWrite(vm.right.get(), Edi, Data + dest);
    if (!RunUntilTrap(vm.right.get(), 1, Code + 6, true) || vm.Read(dest) != value ||
        X86_RegRead(vm.right.get(), Edx) != value) return false;

    Stop stop{GuestSmp_CreateRoundStop(), GuestSmp_DestroyRoundStop};
    if (!stop) return false;
    const auto restart = [&] {
        GuestSmp_BeginRound(stop.get(), 0, 0);
        X86_SetEIP(vm.right.get(), Code);
        X86_RegWrite(vm.right.get(), Eax, 0xfeedface);
    };
#if defined(__aarch64__) || defined(_M_ARM64)
    // This load crosses the largest supported native atomic container while
    // remaining atomic in the guest. A shared re-entry may not reuse the
    // exclusive warm TLB's raw entry.
    restart();
    if (!X86_RunCooperativeSlice(vm.right.get(), 4096, 1, 2, stop.get()) ||
        !X86_ParallelOwnerRetryRequested(vm.right.get()) || !X86_ParallelCross16OwnerReplay(vm.right.get()) ||
        X86_GetEIP(vm.right.get()) != Code ||
        X86_RegRead(vm.right.get(), Eax) != 0xfeedface) return false;
#endif

    State observer{X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS), X86_Destroy};
    State empty{X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS), X86_Destroy};
    if (!observer || !empty || !X86_MemMapHostPage(observer.get(), Code, vm.data.data(), 1 | Stable)) return false;
    X86_ParallelMemoryStamp stamp{};
    if (!X86_CanRunCooperativePair(vm.left.get(), empty.get(), &stamp) || !stamp.exclusive_data ||
        !X86_CanRunCooperativePair(vm.left.get(), observer.get(), &stamp) || stamp.exclusive_data) return false;
    X86_MemProtect(observer.get(), Code, Page, 5);
    if (X86_CanRunCooperativePair(vm.left.get(), observer.get(), &stamp)) return false;
    State fork{X86_Clone(vm.left.get(), 0), X86_Destroy};
    if (!fork || X86_CanRunCooperativePair(fork.get(), observer.get(), &stamp)) return false;
#if FIBERCPU_AARCH64_SMP
    State arm{X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS), X86_Destroy};
    if (!arm || !AArch64_MemMapHostPage(arm.get(), Data, vm.data.data(), 1 | Stable)) return false;
    AArch64_MixedMemoryStamp mixed_stamp{};
    if (AArch64_CanShareI386Slice(arm.get(), vm.left.get(), &mixed_stamp)) return false;
#endif

    // Even the exclusive entry cannot turn an external host mapping into
    // raw accesses. Replacing the same VA must revoke the cached proof.
    if (!X86_MemMapHostPage(vm.left.get(), Data, vm.data.data(), 3)) return false;
    restart();
    return X86_RunCooperativeSliceExclusive(vm.right.get(), 4096, 1, 2, stop.get()) &&
           X86_ParallelOwnerRetryRequested(vm.right.get()) && !X86_ParallelCross16OwnerReplay(vm.right.get()) &&
           X86_GetEIP(vm.right.get()) == Code &&
           X86_RegRead(vm.right.get(), Eax) == 0xfeedface;
}

bool CompileSerialAndCooperativeEntries(X86_RunContext* run) {
    Fixture vm;
    // One hot memory loop has exactly the same recipe in the two caches.
    vm.Emit(0, {0x8b, 0x46, 0x04, 0x83, 0xc0, 0x07, 0x89, 0x46, 0x04,
                0x49, 0x75, 0xf4, 0x0f, 0x0b});
    if (!vm.Start(run)) return false;
    constexpr uint32_t repetitions = 256;
    uint32_t expected = 0;
    const auto wait_for_compilation = [&](EmuState* state, bool cooperative) {
        const auto previous = X86_GetLLVMJitBlockCount();
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        do {
            X86_SetEIP(state, Code);
            X86_RegWrite(state, Ecx, repetitions);
            X86_RegWrite(state, Esi, Data);
            const bool executed = cooperative ? RunUntilTrap(state, 1, Code + 12) :
                X86_Run(state, 0, 4096) && X86_GetFaultVector(state) == 6 && X86_GetEIP(state) == Code + 12;
            expected += 7 * repetitions;
            if (!executed || vm.Read(4) != expected) return false;
            if (X86_GetLLVMJitBlockCount() > previous) return true;
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
        } while (std::chrono::steady_clock::now() < deadline);
        return false;
    };
    return wait_for_compilation(vm.left.get(), false) && wait_for_compilation(vm.right.get(), true);
}

bool AtomicSuffixAndInactiveLaneInvalidation(X86_RunContext* run) {
    constexpr uint32_t Iterations = 32'000;
    Fixture vm;
    // The memory prefix is compilable. LOCK INC remains one scalar guest
    // instruction, and the two selected lanes share its destination.
    vm.Emit(0, {0x8b, 0x06, 0x83, 0xc0, 0x01, 0x89, 0x06, 0xf0, 0xff, 0x07,
                0x49, 0x75, 0xf3, 0x0f, 0x0b});
    if (!vm.Start(run)) return false;
    const auto jit_before = X86_GetLLVMJitBlockCount();
    const auto setup = [&](EmuState* state, unsigned offset, uint32_t count) {
        X86_SetEIP(state, Code);
        X86_RegWrite(state, Ecx, count);
        X86_RegWrite(state, Esi, Data + offset);
        X86_RegWrite(state, Edi, Data + 128);
    };
    setup(vm.left.get(), 0, Iterations);
    setup(vm.right.get(), 64, Iterations);
    std::barrier entrance(2);
    bool peer_ok = false;
    std::thread worker([&] {
        entrance.arrive_and_wait();
        peer_ok = RunUntilTrap(vm.right.get(), 1, Code + 13);
    });
    entrance.arrive_and_wait();
    const bool owner_ok = RunUntilTrap(vm.left.get(), 0, Code + 13);
    worker.join();
    if (!peer_ok || !owner_ok || vm.Read(0) != Iterations || vm.Read(64) != Iterations ||
        vm.Read(128) != 2 * Iterations)
        return false;

    uint32_t extra = 0;
    if (run) {
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        do {
            setup(vm.left.get(), 0, 128);
            if (!RunUntilTrap(vm.left.get(), 0, Code + 13)) return false;
            extra += 128;
            if (X86_GetLLVMJitBlockCount() > jit_before) break;
            std::this_thread::sleep_for(std::chrono::milliseconds(2));
        } while (std::chrono::steady_clock::now() < deadline);
        if (X86_GetLLVMJitBlockCount() == jit_before) return false;
    }

    // Change the former RX backing from the owner while lane 1 is inactive.
    // Its next execution must use the new instruction, even after a JIT warmup.
    X86_MemProtect(vm.left.get(), Code, Page, 3);
    auto* write = static_cast<std::byte*>(X86_ResolvePtrForWrite(vm.left.get(), Code));
    if (!write) return false;
    write[4] = std::byte{3};
    X86_MemProtect(vm.left.get(), Code, Page, 5);
    setup(vm.right.get(), 64, 1);
    return RunUntilTrap(vm.right.get(), 1, Code + 13) && vm.Read(64) == Iterations + 3 &&
           vm.Read(0) == Iterations + extra && vm.Read(128) == 2 * Iterations + extra + 1;
}

}  // namespace

int main(int argc, char** argv) {
    Run run{nullptr, X86_DestroyRun};
    if (argc == 2) {
        std::string options = "JitMode=" + std::string(argv[1]);
        constexpr char Extra[] = "\0JitWorkers=2\0JitHotThreshold=2";
        options.append(Extra, sizeof(Extra));
        char error[256]{};
        run.reset(X86_CreateRun(options.data(), options.size(), error, sizeof(error)));
        if (!run) {
            std::fprintf(stderr, "%s\n", error);
            return 1;
        }
    }
    if (!SharedTlbCollisionAndPeerRemap() || !OrdinaryCrossPageStoreIsPrecise(run.get())) {
        std::fputs("i386 shared TLB collision, remap or cross-page store failed\n", stderr);
        return 1;
    }
    const auto before = X86_GetLLVMJitBlockCount();
#if defined(__aarch64__) || defined(_M_ARM64)
    if (!PrivateClaimTransitions(run.get()) || !PrivateClaimForkAndExecutableAliases()) {
        std::fputs("i386 private claim alias transition failed\n", stderr);
        return 1;
    }
#endif
    if (run && !CompileSerialAndCooperativeEntries(run.get())) {
        std::fputs("i386 serial and cooperative recipes did not compile separately\n", stderr);
        return 1;
    }
#if defined(__aarch64__) || defined(_M_ARM64)
    if (!BoundedOwnerWindowPreservesCommittedInterrupt(run.get())) {
        std::fputs("i386 owner window urgent boundary failed\n", stderr);
        return 1;
    }
#endif
    if (!UnalignedOrdinaryTransfer(run.get()) || !ExclusiveTransferAndAliasScan(run.get()) ||
        !MessagePassing(run.get()) ||
        !AtomicSuffixAndInactiveLaneInvalidation(run.get())) {
        std::fputs("i386 SMP ordinary transfer or lane invalidation failed\n", stderr);
        return 1;
    }
    if (run && X86_GetLLVMJitBlockCount() == before) {
        std::fputs("i386 SMP JIT did not materialize guest code\n", stderr);
        return 1;
    }
    return 0;
}
