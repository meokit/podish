#include "bindings.h"
#include "mem/i386_atomic.h"
#include "tlb_bootstrap.h"

#include <array>
#include <barrier>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <initializer_list>
#include <memory>
#include <thread>

namespace {

constexpr uint32_t Code = 0x10000;
constexpr uint32_t Data = 0x20000;
constexpr uint32_t Alias = 0x40000;
constexpr uint32_t Page = 4096;
constexpr uint8_t Stable = 1 << 6;
constexpr uint32_t Arithmetic = 0x8d5;
constexpr uint32_t InputFlags = 0x603;

enum Registers { Eax, Ecx, Edx, Ebx, Esp, Ebp, Esi, Edi };
constexpr int FsSegment = 4;

using State = std::unique_ptr<EmuState, decltype(&X86_Destroy)>;
using Stop = std::unique_ptr<GuestSmp_RoundStop, decltype(&GuestSmp_DestroyRoundStop)>;

struct Fixture {
    alignas(Page) std::array<std::byte, Page> code{}, data{};
    State state{X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS), X86_Destroy};
    Stop stop{GuestSmp_CreateRoundStop(), GuestSmp_DestroyRoundStop};

    bool Start(std::initializer_list<uint8_t> bytes) {
        if (!state || !stop)
            return false;
        std::memcpy(code.data(), bytes.begin(), bytes.size());
        return X86_MemMapHostPage(state.get(), Code, code.data(), 5 | Stable) &&
               X86_MemMapHostPage(state.get(), Data, data.data(), 3 | Stable) &&
               X86_ResolvePtrForWrite(state.get(), Data) && X86_PrepareParallelCodeCache(state.get(), 2);
    }

    bool StepLive(uint32_t address) {
        X86_SetEIP(state.get(), Code);
        X86_RegWrite(state.get(), Edi, address);
        GuestSmp_BeginRound(stop.get(), 0, 0);
        return X86_RunCooperativeSlice(state.get(), 1, 0, 2, stop.get()) != 0;
    }

    template <typename T>
    void Put(unsigned offset, T value) {
        std::memcpy(data.data() + offset, &value, sizeof(value));
    }

    template <typename T>
    T Load(unsigned offset) const {
        T value;
        std::memcpy(&value, data.data() + offset, sizeof(value));
        return value;
    }

    bool Fail(const char* test) const {
        if (!state) {
            std::fprintf(stderr, "%s: engine creation failed\n", test);
            return false;
        }
        std::fprintf(stderr,
                     "%s: eip=%08x status=%d fault=%d retry=%d eax=%08x ecx=%08x edx=%08x flags=%08x data=%016llx\n",
                     test, X86_GetEIP(state.get()), X86_GetStatus(state.get()), X86_GetFaultVector(state.get()),
                     X86_ParallelOwnerRetryRequested(state.get()), X86_RegRead(state.get(), Eax),
                     X86_RegRead(state.get(), Ecx), X86_RegRead(state.get(), Edx), X86_GetEFLAGS(state.get()),
                     static_cast<unsigned long long>(Load<uint64_t>(0)));
        return false;
    }
};

bool WidthsAndFlags() {
    {
        Fixture vm;
        // LOCK ADC [EDI], immediate byte. CF from prior state is an input.
        if (!vm.Start({0xf0, 0x80, 0x17, 0}))
            return vm.Fail("ADC setup");
        vm.Put<uint8_t>(1, 0xff);
        X86_SetEFLAGS(vm.state.get(), InputFlags);
        if (!vm.StepLive(Data + 1) || X86_ParallelOwnerRetryRequested(vm.state.get()) ||
            X86_GetEIP(vm.state.get()) != Code + 4 || vm.Load<uint8_t>(1) != 0 ||
            (X86_GetEFLAGS(vm.state.get()) & Arithmetic) != 0x55)
            return vm.Fail("ADC");
    }
    {
        Fixture vm;
        // Memory XCHG is atomic without F0. AH is a source and a destination.
        if (!vm.Start({0x86, 0x27}))
            return vm.Fail("XCHG setup");
        vm.Put<uint8_t>(3, 0x15);
        X86_RegWrite(vm.state.get(), Eax, 0x1234ab78);
        X86_SetEFLAGS(vm.state.get(), InputFlags);
        if (!vm.StepLive(Data + 3) || X86_ParallelOwnerRetryRequested(vm.state.get()) ||
            X86_GetEIP(vm.state.get()) != Code + 2 || vm.Load<uint8_t>(3) != 0xab ||
            X86_RegRead(vm.state.get(), Eax) != 0x12341578 || X86_GetEFLAGS(vm.state.get()) != InputFlags)
            return vm.Fail("XCHG");
    }
    {
        Fixture vm;
        // An unaligned word fits a 4-byte host container. Prove neighbor bytes
        // survive a mask-preserving CAS on AArch64.
        if (!vm.Start({0xf0, 0x66, 0x0f, 0xc1, 0x0f}))
            return vm.Fail("unaligned XADD setup");
        vm.Put<uint32_t>(0, 0xc2ffffa1);
        X86_RegWrite(vm.state.get(), Ecx, 0x98760001);
        if (!vm.StepLive(Data + 1) || X86_ParallelOwnerRetryRequested(vm.state.get()) ||
            vm.Load<uint32_t>(0) != 0xc20000a1 || X86_RegRead(vm.state.get(), Ecx) != 0x9876ffff ||
            (X86_GetEFLAGS(vm.state.get()) & Arithmetic) != 0x55)
            return vm.Fail("unaligned XADD");
    }
    {
        Fixture vm;
        // CMPXCHG8B updates ZF and the two accumulator registers on failure.
        if (!vm.Start({0xf0, 0x0f, 0xc7, 0x0f}))
            return vm.Fail("CMPXCHG8B setup");
        vm.Put<uint64_t>(0, 0x1122334455667788ull);
        X86_SetEFLAGS(vm.state.get(), InputFlags | 0x40);
        X86_RegWrite(vm.state.get(), Ebx, 0xfedcba98u);
        X86_RegWrite(vm.state.get(), Ecx, 0x10203040u);
        if (!vm.StepLive(Data) || X86_ParallelOwnerRetryRequested(vm.state.get()) ||
            vm.Load<uint64_t>(0) != 0x1122334455667788ull || X86_GetEFLAGS(vm.state.get()) != InputFlags ||
            X86_RegRead(vm.state.get(), Eax) != 0x55667788u || X86_RegRead(vm.state.get(), Edx) != 0x11223344u)
            return vm.Fail("CMPXCHG8B failure flags");
        if (!vm.StepLive(Data) || X86_ParallelOwnerRetryRequested(vm.state.get()) ||
            vm.Load<uint64_t>(0) != 0x10203040fedcba98ull || X86_GetEFLAGS(vm.state.get()) != (InputFlags | 0x40))
            return vm.Fail("CMPXCHG8B success flags");
    }
    {
        Fixture vm;
        // A negative bit register selects the previous full word, bit 15.
        if (!vm.Start({0xf0, 0x66, 0x0f, 0xab, 0x0f}))
            return vm.Fail("BTS setup");
        X86_RegWrite(vm.state.get(), Ecx, 0x1111ffffu);
        X86_SetEFLAGS(vm.state.get(), InputFlags);
        if (!vm.StepLive(Data + 2) || X86_ParallelOwnerRetryRequested(vm.state.get()) ||
            vm.Load<uint32_t>(0) != 0x8000 || X86_GetEFLAGS(vm.state.get()) != (InputFlags & ~1u))
            return vm.Fail("negative BTS offset");
    }
    {
        Fixture vm;
        // Address-size override wraps BX+SI before adding the FS base.
        // LOCK ADD word [FS:BX+SI], sign-extended immediate -1.
        if (!vm.Start({0x64, 0x67, 0x66, 0xf0, 0x83, 0x00, 0xff}))
            return vm.Fail("address override setup");
        vm.Put<uint32_t>(0, 0xc20001a1);
        X86_RegWrite(vm.state.get(), Ebx, 0x7654ffff);
        X86_RegWrite(vm.state.get(), Esi, 0x32100002);
        X86_SegBaseWrite(vm.state.get(), FsSegment, Data);
        if (!vm.StepLive(Data) || X86_ParallelOwnerRetryRequested(vm.state.get()) ||
            X86_GetEIP(vm.state.get()) != Code + 7 || vm.Load<uint32_t>(0) != 0xc20000a1 ||
            (X86_GetEFLAGS(vm.state.get()) & Arithmetic) != 0x55)
            return vm.Fail("wrapped 16-bit address");
    }
    return true;
}

bool InvalidRegisterLockAndReadOnlyCompare() {
    {
        Fixture vm;
        if (!vm.Start({0xf0, 0x87, 0xc0}))
            return vm.Fail("register LOCK setup");
        X86_SetEIP(vm.state.get(), Code);
        if (!X86_Run(vm.state.get(), Code + 3, 1) || X86_GetEIP(vm.state.get()) != Code ||
            X86_GetFaultVector(vm.state.get()) != 6)
            return vm.Fail("register LOCK must raise #UD");
    }
    {
        Fixture vm;
        // The comparison is unequal, but CMPXCHG still needs write access.
        if (!vm.Start({0xf0, 0x0f, 0xb1, 0x0f}))
            return false;
        vm.Put<uint32_t>(0, 3);
        X86_RegWrite(vm.state.get(), Eax, 1);
        X86_RegWrite(vm.state.get(), Ecx, 2);
        X86_SetEFLAGS(vm.state.get(), InputFlags);
        X86_MemProtect(vm.state.get(), Data, Page, 1);
        if (!vm.StepLive(Data) || !X86_ParallelOwnerRetryRequested(vm.state.get()) ||
            !X86_Run(vm.state.get(), Code + 4, 1) || X86_GetEIP(vm.state.get()) != Code ||
            X86_GetFaultVector(vm.state.get()) != 14 || vm.Load<uint32_t>(0) != 3 ||
            X86_RegRead(vm.state.get(), Eax) != 1 || X86_GetEFLAGS(vm.state.get()) != InputFlags)
            return vm.Fail("failed compare on read-only memory");
    }
    return true;
}

bool AmdSameLineOrdinaryTransfers() {
#if (defined(__x86_64__) || defined(_M_X64)) && (defined(__clang__) || defined(__GNUC__))
    using namespace fiberish::mem::i386_atomic_detail;
    if (HostVendor != X86Vendor::Amd || HostCacheLineBytes < 16)
        return true;

    // This dword straddles the AMD MOV granule within one host cache line.
    constexpr unsigned offset = 5;
    constexpr uint32_t initial = 0x87126208;
    constexpr uint32_t replacement = 0x295374ab;
    {
        Fixture vm;
        if (!vm.Start({0x8b, 0x07}))
            return vm.Fail("ordinary MOV load setup");
        vm.Put<uint32_t>(offset, initial);
        X86_SetEFLAGS(vm.state.get(), InputFlags);
        if (!vm.StepLive(Data + offset) || X86_ParallelOwnerRetryRequested(vm.state.get()) ||
            X86_GetEIP(vm.state.get()) != Code + 2 || X86_RegRead(vm.state.get(), Eax) != initial ||
            vm.Load<uint32_t>(offset) != initial || X86_GetEFLAGS(vm.state.get()) != InputFlags)
            return vm.Fail("ordinary MOV native load");

        // Revocation must discard the cached write proof. The read itself is
        // still legal and succeeds on the owner without a host write cycle.
        X86_MemProtect(vm.state.get(), Data, Page, 1);
        X86_RegWrite(vm.state.get(), Eax, replacement);
        if (!vm.StepLive(Data + offset) || !X86_ParallelOwnerRetryRequested(vm.state.get()) ||
            X86_GetEIP(vm.state.get()) != Code || X86_RegRead(vm.state.get(), Eax) != replacement ||
            !X86_Run(vm.state.get(), Code + 2, 1) || X86_RegRead(vm.state.get(), Eax) != initial ||
            vm.Load<uint32_t>(offset) != initial)
            return vm.Fail("ordinary MOV revoked write proof");
    }
    {
        Fixture vm;
        if (!vm.Start({0x89, 0x07}))
            return vm.Fail("ordinary MOV store setup");
        vm.Put<uint8_t>(offset - 1, 0x36);
        vm.Put<uint32_t>(offset, initial);
        vm.Put<uint8_t>(offset + sizeof(initial), 0xfd);
        X86_RegWrite(vm.state.get(), Eax, replacement);
        X86_SetEFLAGS(vm.state.get(), InputFlags);
        if (!vm.StepLive(Data + offset) || X86_ParallelOwnerRetryRequested(vm.state.get()) ||
            X86_GetEIP(vm.state.get()) != Code + 2 || vm.Load<uint32_t>(offset) != replacement ||
            vm.Load<uint8_t>(offset - 1) != 0x36 || vm.Load<uint8_t>(offset + sizeof(initial)) != 0xfd ||
            X86_RegRead(vm.state.get(), Eax) != replacement || X86_GetEFLAGS(vm.state.get()) != InputFlags)
            return vm.Fail("ordinary MOV native store");
    }
#endif
    return true;
}

bool BoundaryAndFault() {
    Fixture vm;
    // LOCK XADD [EDI], ECX must preserve GPR and flags until its full write can commit.
    if (!vm.Start({0xf0, 0x0f, 0xc1, 0x0f}))
        return false;
    unsigned split = 63;
#if (defined(__x86_64__) || defined(_M_X64)) && (defined(__clang__) || defined(__GNUC__))
    if (const auto line = fiberish::mem::i386_atomic_detail::HostCacheLineBytes; line && line < Page)
        split = line - 1;
#endif
    vm.Put<uint32_t>(split, 0x12345678);
    X86_RegWrite(vm.state.get(), Ecx, 1);
    X86_SetEFLAGS(vm.state.get(), InputFlags);
    if (!vm.StepLive(Data + split) || !X86_ParallelOwnerRetryRequested(vm.state.get()) ||
        X86_GetEIP(vm.state.get()) != Code || vm.Load<uint32_t>(split) != 0x12345678 ||
        X86_RegRead(vm.state.get(), Ecx) != 1 || X86_GetEFLAGS(vm.state.get()) != InputFlags)
        return vm.Fail("split host line live retry");
    if (!X86_Run(vm.state.get(), Code + 4, 1) || vm.Load<uint32_t>(split) != 0x12345679 ||
        X86_RegRead(vm.state.get(), Ecx) != 0x12345678 || X86_GetEIP(vm.state.get()) != Code + 4)
        return vm.Fail("split host line owner completion");

    // Map the same backing twice. The atomic value straddles guest pages
    // even though the two halves live at opposite ends of one host page.
    if (!X86_MemMapHostPage(vm.state.get(), Data + Page, vm.data.data(), 1 | Stable))
        return false;
    vm.Put<uint16_t>(Page - 2, 0xffff);
    vm.Put<uint16_t>(0, 0x1234);
    X86_RegWrite(vm.state.get(), Ecx, 1);
    X86_SetEFLAGS(vm.state.get(), InputFlags);
    if (!vm.StepLive(Data + Page - 2) || !X86_ParallelOwnerRetryRequested(vm.state.get()) ||
        !X86_Run(vm.state.get(), Code + 4, 1) || X86_GetFaultVector(vm.state.get()) != 14 ||
        X86_GetEIP(vm.state.get()) != Code || vm.Load<uint16_t>(Page - 2) != 0xffff || vm.Load<uint16_t>(0) != 0x1234 ||
        X86_RegRead(vm.state.get(), Ecx) != 1 || X86_GetEFLAGS(vm.state.get()) != InputFlags)
        return vm.Fail("second guest page read-only");
    X86_MemProtect(vm.state.get(), Data + Page, Page, 3);
    if (X86_Run(vm.state.get(), Code + 4, 1) && X86_GetEIP(vm.state.get()) == Code + 4 &&
        vm.Load<uint16_t>(Page - 2) == 0 && vm.Load<uint16_t>(0) == 0x1235 &&
        X86_RegRead(vm.state.get(), Ecx) == 0x1234ffff)
        return true;
    return vm.Fail("aliased cross-page owner completion");
}

bool UnalignedQword() {
    Fixture vm;
    if (!vm.Start({0xf0, 0x0f, 0xc7, 0x0f}))
        return vm.Fail("unaligned CMPXCHG8B setup");
    vm.Put<uint8_t>(0, 0x46);
    vm.Put<uint64_t>(1, 0x1122334455667788ull);
    vm.Put<uint8_t>(9, 0x64);
    X86_RegWrite(vm.state.get(), Eax, 0x55667788u);
    X86_RegWrite(vm.state.get(), Edx, 0x11223344u);
    X86_RegWrite(vm.state.get(), Ebx, 0xfedcba98u);
    X86_RegWrite(vm.state.get(), Ecx, 0x10203040u);
    const auto target = fiberish::mem::PrepareI386AtomicTarget<uint64_t>(vm.data.data() + 1, Data + 1);
    if (!vm.StepLive(Data + 1))
        return vm.Fail("unaligned CMPXCHG8B live entry");
    if (!target) {
        if (!X86_ParallelOwnerRetryRequested(vm.state.get()) || X86_GetEIP(vm.state.get()) != Code ||
            vm.Load<uint64_t>(1) != 0x1122334455667788ull || !X86_Run(vm.state.get(), Code + 4, 1))
            return vm.Fail("unaligned CMPXCHG8B owner retry");
    } else if (X86_ParallelOwnerRetryRequested(vm.state.get())) {
        return vm.Fail("unaligned CMPXCHG8B native path");
    }
    if (X86_GetEIP(vm.state.get()) != Code + 4 || vm.Load<uint64_t>(1) != 0x10203040fedcba98ull ||
        vm.Load<uint8_t>(0) != 0x46 || vm.Load<uint8_t>(9) != 0x64 || !(X86_GetEFLAGS(vm.state.get()) & 0x40))
        return vm.Fail("unaligned CMPXCHG8B value or adjacent bytes");
    std::printf("unaligned qword storage=%u\n", static_cast<unsigned>(target.kind));
    return true;
}

bool MultipleStoresYieldBeforeFirstWrite() {
    alignas(Page) std::array<std::byte, Page> lower{};
    Fixture vm;
    if (!vm.Start({0x60}))
        return vm.Fail("PUSHA setup");
    X86_RegWrite(vm.state.get(), Eax, 0x01020304);
    X86_RegWrite(vm.state.get(), Ecx, 0x05060708);
    X86_RegWrite(vm.state.get(), Esp, Data + 8);
    X86_SetEFLAGS(vm.state.get(), InputFlags);
    vm.Put<uint64_t>(0, 0xaaaaaaaa55555555ull);
    if (!vm.StepLive(Data) || !X86_ParallelOwnerRetryRequested(vm.state.get()) || X86_GetEIP(vm.state.get()) != Code ||
        X86_RegRead(vm.state.get(), Esp) != Data + 8 || X86_GetEFLAGS(vm.state.get()) != InputFlags ||
        vm.Load<uint64_t>(0) != 0xaaaaaaaa55555555ull)
        return vm.Fail("PUSHA must defer before writing to the first page");
    if (!X86_MemMapHostPage(vm.state.get(), Data - Page, lower.data(), 3 | Stable))
        return vm.Fail("PUSHA lower stack page setup");
    if (!X86_Run(vm.state.get(), Code + 1, 1) || X86_GetEIP(vm.state.get()) != Code + 1 ||
        X86_RegRead(vm.state.get(), Esp) != Data - 24 || vm.Load<uint32_t>(0) != 0x05060708 ||
        vm.Load<uint32_t>(4) != 0x01020304)
        return vm.Fail("PUSHA must complete on the owner");
    return true;
}

bool RepResumesAtFirstUncommittedElement(bool clean_mapped_page) {
    alignas(Page) std::array<std::byte, Page> next{};
    Fixture vm;
    if (!vm.Start({0xf3, 0xa4}))
        return vm.Fail("REP MOVSB setup");
    if (clean_mapped_page && !X86_MemMapHostPage(vm.state.get(), Data + Page, next.data(), 3 | Stable))
        return vm.Fail("REP MOVSB clean page setup");
    vm.Put<uint32_t>(0, 0x14131211);
    X86_RegWrite(vm.state.get(), Esi, Data);
    X86_RegWrite(vm.state.get(), Ecx, 4);
    X86_SetEFLAGS(vm.state.get(), InputFlags & ~0x400u);
    X86_SetEIP(vm.state.get(), Code);
    X86_RegWrite(vm.state.get(), Edi, Data + Page - 2);
    GuestSmp_BeginRound(vm.stop.get(), 0, 0);
    if (!X86_RunCooperativeSlice(vm.state.get(), 16, 0, 2, vm.stop.get()))
        return vm.Fail("REP MOVSB live entry");
    const bool expected_stop = clean_mapped_page ? X86_ParallelOwnerRetryRequested(vm.state.get()) != 0
                                                 : X86_GetFaultVector(vm.state.get()) == 14 &&
                                                       X86_GetFaultAddress(vm.state.get()) == Data + Page;
    if (!expected_stop || X86_GetEIP(vm.state.get()) != Code || X86_RegRead(vm.state.get(), Esi) != Data + 2 ||
        X86_RegRead(vm.state.get(), Edi) != Data + Page || X86_RegRead(vm.state.get(), Ecx) != 2 ||
        vm.Load<uint16_t>(Page - 2) != 0x1211)
        return vm.Fail("REP MOVSB worker progress");
    // Change the already committed bytes between slices to detect replaying them.
    vm.Put<uint16_t>(Page - 2, 0x9291);
    if (!clean_mapped_page && !X86_MemMapHostPage(vm.state.get(), Data + Page, next.data(), 3 | Stable))
        return vm.Fail("REP MOVSB second page install");
    if (!X86_Run(vm.state.get(), Code + 2, 16) || X86_GetEIP(vm.state.get()) != Code + 2 ||
        X86_RegRead(vm.state.get(), Ecx) != 0 || vm.Load<uint16_t>(Page - 2) != 0x9291 || next[0] != std::byte{0x13} ||
        next[1] != std::byte{0x14})
        return vm.Fail("REP MOVSB owner completion");
    return true;
}

bool CpuidAndMfenceInLiveSlice() {
    Fixture vm;
    if (!vm.Start({0x0f, 0xa2, 0x0f, 0xae, 0xf0}))
        return vm.Fail("CPUID and MFENCE setup");
    X86_SetEIP(vm.state.get(), Code);
    X86_RegWrite(vm.state.get(), Eax, 1);
    GuestSmp_BeginRound(vm.stop.get(), 0, 0);
    if (!X86_RunCooperativeSlice(vm.state.get(), 2, 1, 2, vm.stop.get()) ||
        X86_ParallelOwnerRetryRequested(vm.state.get()) || X86_GetEIP(vm.state.get()) != Code + 5 ||
        X86_RegRead(vm.state.get(), Ebx) >> 16 != 0x0102 || !(X86_RegRead(vm.state.get(), Edx) & (1u << 28)))
        return vm.Fail("CPUID topology and MFENCE");
    return true;
}

bool ConcurrentAlias(unsigned offset, bool overlap = false) {
    // lock xadd [edi], eax; mov eax,1; dec ecx; jnz start
    Fixture vm;
    if (!vm.Start({0xf0, 0x0f, 0xc1, 0x07, 0xb8, 1,    0, 0, 0, 0x49, 0x75, 0xf4, 0xeb, 0xfe, 0x90, 0x90,
                   0xf0, 0x66, 0x0f, 0xc1, 0x07, 0xb8, 1, 0, 0, 0,    0x49, 0x75, 0xf3, 0xeb, 0xfe}))
        return false;
    if (!X86_MemMapHostPage(vm.state.get(), Alias, vm.data.data(), 3 | Stable) ||
        !X86_ResolvePtrForWrite(vm.state.get(), Alias))
        return false;
    State peer{X86_Clone(vm.state.get(), 1), X86_Destroy};
    if (!peer)
        return false;
    GuestSmp_BeginRound(vm.stop.get(), 0, 0);
    const uint32_t iterations = overlap ? 9'000 : 40'000;
    std::array<bool, 2> ran{};
    std::barrier ready(2);
    const auto run = [&](EmuState* cpu, int lane, uint32_t address) {
        const bool word = overlap && lane == 1;
        X86_SetEIP(cpu, Code + (word ? 16 : 0));
        X86_RegWrite(cpu, Edi, address + offset + (word ? 1 : 0));
        X86_RegWrite(cpu, Ecx, iterations);
        X86_RegWrite(cpu, Eax, 1);
        ready.arrive_and_wait();
        ran[lane] = X86_RunCooperativeSlice(cpu, 4 * iterations + 32, lane, 2, vm.stop.get()) &&
                    !X86_ParallelOwnerRetryRequested(cpu) && X86_RegRead(cpu, Ecx) == 0;
    };
    std::thread worker(run, peer.get(), 1, Alias);
    run(vm.state.get(), 0, Data);
    worker.join();
    // The unaligned word at byte one adds 256 to the same dword.
    const uint32_t expected = iterations * (overlap ? 257 : 2);
    if (ran[0] && ran[1] && vm.Load<uint32_t>(offset) == expected)
        return true;
    std::fprintf(
        stderr, "alias offset=%u overlap=%d reached=%u/%u ran=%d,%d eip=%08x,%08x ecx=%u,%u retry=%d,%d status=%d,%d\n",
        offset, overlap, vm.Load<uint32_t>(offset), expected, ran[0], ran[1], X86_GetEIP(vm.state.get()),
        X86_GetEIP(peer.get()), X86_RegRead(vm.state.get(), Ecx), X86_RegRead(peer.get(), Ecx),
        X86_ParallelOwnerRetryRequested(vm.state.get()), X86_ParallelOwnerRetryRequested(peer.get()),
        X86_GetStatus(vm.state.get()), X86_GetStatus(peer.get()));
    return false;
}

template <bool Direct>
double CompareRmw(unsigned offset) {
    using namespace fiberish::mem;
    alignas(128) std::array<std::byte, 128> memory{};
    const auto target = PrepareI386AtomicTarget<uint32_t>(memory.data() + offset, offset);
    if (!target)
        return -1;
    using clock = std::chrono::steady_clock;
    constexpr unsigned iterations = 250'000;
    std::barrier ready(2);
    std::barrier finished(2);
    const auto run = [&] {
        ready.arrive_and_wait();
        for (unsigned i = 0; i < iterations; ++i) {
            if constexpr (Direct)
                I386NativeLockedExchange<uint32_t, true>(target, 1);
            else
                I386NativeLockedRmw<uint32_t>(target, [](uint32_t previous) { return previous + 1; });
        }
        finished.arrive_and_wait();
    };
    std::thread worker(run);
    const auto begin = clock::now();
    run();
    const auto elapsed = std::chrono::duration<double, std::nano>(clock::now() - begin).count();
    worker.join();
    uint32_t result;
    std::memcpy(&result, memory.data() + offset, sizeof(result));
    return result == 2 * iterations ? elapsed / result : -1;
}

int Measure() {
    for (unsigned offset : {0, 1}) {
        const auto warm_cas = CompareRmw<false>(offset);
        const auto warm_direct = CompareRmw<true>(offset);
        if (warm_cas < 0 || warm_direct < 0)
            return 1;
        for (unsigned pair = 0; pair < 5; ++pair) {
            double cas, direct;
            if (pair % 2 == 0) {
                cas = CompareRmw<false>(offset);
                direct = CompareRmw<true>(offset);
            } else {
                direct = CompareRmw<true>(offset);
                cas = CompareRmw<false>(offset);
            }
            if (cas < 0 || direct < 0)
                return 1;
            std::printf("offset=%u pair=%u cas_ns=%.3f direct_ns=%.3f\n", offset, pair + 1, cas, direct);
        }
    }
    return 0;
}

} // namespace

int main(int argc, char**) {
    FkTlbBootstrap();
    if (argc > 1)
        return Measure();
    if (!WidthsAndFlags()) {
        std::fputs("i386 locked widths or flags failed\n", stderr);
        return 1;
    }
    if (!BoundaryAndFault() || !UnalignedQword() || !InvalidRegisterLockAndReadOnlyCompare() ||
        !AmdSameLineOrdinaryTransfers()) {
        std::fputs("i386 split or guest page retry failed\n", stderr);
        return 1;
    }
    if (!MultipleStoresYieldBeforeFirstWrite() || !RepResumesAtFirstUncommittedElement(false) ||
        !RepResumesAtFirstUncommittedElement(true) || !CpuidAndMfenceInLiveSlice())
        return 1;
    if (!ConcurrentAlias(0) || !ConcurrentAlias(1) || !ConcurrentAlias(0, true)) {
        std::fputs("i386 concurrent alias RMW failed\n", stderr);
        return 1;
    }
    return 0;
}
