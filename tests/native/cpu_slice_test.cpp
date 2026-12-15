#include "bindings.h"
#include "tlb_bootstrap.h"

#undef NDEBUG
#include <array>
#include <barrier>
#include <cassert>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <thread>

namespace {

constexpr size_t Page = 4096;
constexpr uint8_t Stable = 1u << 6;

#if FIBERCPU_AARCH64_SMP || FIBERCPU_I386_SMP
using Stop = GuestSmp_RoundStop*;
#else
using Stop = void*;
#endif
constexpr uint32_t kServiceStop = 1u;
constexpr uint32_t kUrgentStop = 2u;

FiberCpuSliceRequestV1 MakeRequest(uint64_t cpu, uint32_t kind, uint64_t stop = 0) {
    FiberCpuSliceRequestV1 request{};
    request.size = sizeof(FiberCpuSliceRequestV1);
    request.version = FIBER_CPU_SLICE_ABI_VERSION;
    request.kind = kind;
    request.cpu = cpu;
    request.stop = stop;
    request.task = 0x1122334455667788ULL;
    request.dispatch_generation = 17;
    request.address_space_generation = 23;
    request.lane = 0;
    request.lane_count = 1;
    request.pinned_cpu = 0;
    return request;
}

struct CallbackCounts {
    unsigned x86_fault = 0;
    unsigned arm_fault = 0;
    unsigned interrupt = 0;
    unsigned syscall = 0;
    unsigned mem = 0;
    unsigned arm_mem = 0;
    unsigned log = 0;
};

int CountX86Fault(EmuState*, uint32_t, int, void* userdata) {
    ++static_cast<CallbackCounts*>(userdata)->x86_fault;
    return 0;
}

int CountArmFault(EmuState*, uint64_t, int, void* userdata) {
    ++static_cast<CallbackCounts*>(userdata)->arm_fault;
    return 0;
}

int CountInterrupt(EmuState*, uint32_t, void* userdata) {
    ++static_cast<CallbackCounts*>(userdata)->interrupt;
    return 1;
}

int CountSyscall(EmuState*, X86_SyscallFrame*, void* userdata) {
    ++static_cast<CallbackCounts*>(userdata)->syscall;
    return 1;
}

void CountMem(EmuState*, uint32_t, uint32_t, int, uint64_t, void* userdata) {
    ++static_cast<CallbackCounts*>(userdata)->mem;
}

void CountArmMem(EmuState*, uint64_t, uint32_t, int, uint64_t, void* userdata) {
    ++static_cast<CallbackCounts*>(userdata)->arm_mem;
}

void CountLog(int, const char*, void* userdata) {
    ++static_cast<CallbackCounts*>(userdata)->log;
}

void InstallCounters(EmuState* state, CallbackCounts& counts, bool arm, bool generic_mem = true) {
    X86_SetExtendedFaultCallback(state, CountX86Fault, &counts);
    X86_SetInterruptHook(state, 0x80, CountInterrupt, &counts);
    X86_SetInterruptHook(state, 3, CountInterrupt, &counts);
    X86_SetInterruptHook(state, 6, CountInterrupt, &counts);
    X86_SetSyscallFrameHook(state, CountSyscall, &counts);
    if (generic_mem)
        X86_SetMemHook(state, CountMem, &counts);
    X86_SetLogCallback(state, CountLog, &counts);
    if (arm) {
        AArch64_SetExtendedFaultCallback(state, CountArmFault, &counts);
        AArch64_SetMemHook(state, CountArmMem, &counts);
    }
}

bool CountersUntouched(const CallbackCounts& c) {
    return c.x86_fault == 0 && c.arm_fault == 0 && c.interrupt == 0 && c.syscall == 0 && c.mem == 0 && c.arm_mem == 0 &&
           c.log == 0;
}

void TestAbiHandshakeAndValidation() {
    assert(sizeof(FiberCpuSliceRequestV1) == FIBER_CPU_SLICE_REQUEST_SIZE);
    assert(sizeof(FiberCpuSliceResultV1) == FIBER_CPU_SLICE_RESULT_SIZE);
    assert(FiberCpu_SliceEntryV1(0, sizeof(FiberCpuSliceRequestV1), sizeof(FiberCpuSliceResultV1)) == nullptr);
    assert(FiberCpu_SliceEntryV1(2, sizeof(FiberCpuSliceRequestV1), sizeof(FiberCpuSliceResultV1)) == nullptr);
    assert(FiberCpu_SliceEntryV1(1, sizeof(FiberCpuSliceRequestV1) - 8, sizeof(FiberCpuSliceResultV1)) == nullptr);
    assert(FiberCpu_SliceEntryV1(1, sizeof(FiberCpuSliceRequestV1), sizeof(FiberCpuSliceResultV1) - 8) == nullptr);
    const auto entry = FiberCpu_SliceEntryV1(1, sizeof(FiberCpuSliceRequestV1), sizeof(FiberCpuSliceResultV1));
    assert(entry == &FiberCpu_RunSliceV1);

    FiberCpuSliceResultV1 result{};
    assert(FiberCpu_RunSliceV1(nullptr, &result) == 0);
    assert(result.size == sizeof(FiberCpuSliceResultV1));
    assert(result.version == FIBER_CPU_SLICE_ABI_VERSION);
    assert(result.exit == FIBER_CPU_SLICE_EXIT_FAILURE);
    assert(result.fault_vector == -1);
    assert(result.interrupt_vector == -1);
    assert(result.consumed_work == 0);
    assert(result.i386_claim_request == UINT64_MAX);
    assert(sizeof(FiberCpuSliceRequestV1) == 112);
    assert(sizeof(FiberCpuSliceResultV1) == 144);

    auto request = MakeRequest(1, FIBER_CPU_SLICE_AARCH64_PLAIN);
    assert(FiberCpu_RunSliceV1(&request, nullptr) == 0);

    const auto rejected = [&](FiberCpuSliceRequestV1 bad) {
        FiberCpuSliceResultV1 out{};
        assert(entry(&bad, &out) == 0);
        assert(out.size == sizeof(FiberCpuSliceResultV1));
        assert(out.version == FIBER_CPU_SLICE_ABI_VERSION);
        assert(out.exit == FIBER_CPU_SLICE_EXIT_FAILURE);
        assert(out.consumed_work == 0);
        return out;
    };

    auto bad = request;
    bad.size -= 8;
    rejected(bad);
    bad = request;
    bad.version = 2;
    rejected(bad);
    bad = request;
    bad.cpu = 0;
    rejected(bad);
    bad = request;
    bad.kind = 0;
    rejected(bad);
    bad = request;
    bad.kind = 99;
    rejected(bad);
    bad = request;
    bad.flags = FIBER_CPU_SLICE_FLAG_MIXED_OWNER;
    rejected(bad);
    bad = request;
    bad.budget = 0;
    rejected(bad);

    // Cooperative and round kinds validate lanes, stop and cache lane before
    // touching the CPU state. cpu == 1 is never dereferenced on these paths.
    bad = MakeRequest(1, FIBER_CPU_SLICE_AARCH64_COOPERATIVE, 1);
    bad.budget = 16;
    bad.lane = 1;
    bad.lane_count = 2;
    bad.cache_lane = 1;
    {
        FiberCpuSliceResultV1 out{};
        // Shape is valid, but the build may or may not support SMP; only
        // rejection paths with a zero stop are guaranteed CPU-free here.
        auto no_stop = bad;
        no_stop.stop = 0;
        rejected(no_stop);
        auto bad_lane = bad;
        bad_lane.lane = 2;
        rejected(bad_lane);
        auto bad_cache = bad;
        bad_cache.cache_lane = 2;
        rejected(bad_cache);
        auto bad_count = bad;
        bad_count.lane_count = 1;
        bad_count.lane = 0;
        rejected(bad_count);
        auto bad_flags = bad;
        bad_flags.flags = FIBER_CPU_SLICE_FLAG_EXCLUSIVE_DATA;
        rejected(bad_flags);
        auto bad_kernel = bad;
        bad_kernel.kernel_enter = 0x1000;
        rejected(bad_kernel);
        auto bad_kernel2 = bad;
        bad_kernel2.kernel_enter = 0x1000;
        bad_kernel2.kernel_task = 0x2000;
        bad_kernel2.kernel_futex = 0x3000;
        bad_kernel2.kernel_round = 0x4000;
        bad_kernel2.flags = FIBER_CPU_SLICE_FLAG_STEPPING;
        rejected(bad_kernel2);
    }
    bad = MakeRequest(1, FIBER_CPU_SLICE_I386_COOPERATIVE, 1);
    bad.budget = 16;
    bad.lane = 0;
    bad.lane_count = 1;
    rejected(bad);
    bad.stop = 0;
    rejected(bad);
    bad = MakeRequest(1, FIBER_CPU_SLICE_I386_PLAIN);
    bad.flags = FIBER_CPU_SLICE_FLAG_STEPPING;
    rejected(bad);
    bad = MakeRequest(1, FIBER_CPU_SLICE_AARCH64_SOLO, 0);
    bad.budget = 16;
    bad.flags = FIBER_CPU_SLICE_FLAG_SHARED_MEMORY;
    rejected(bad);

    // Capability-bit shape rules: local futex resume is AARCH64_COOPERATIVE
    // only and cannot combine with stepping or mixed-owner lanes.
    bad = MakeRequest(1, FIBER_CPU_SLICE_AARCH64_PLAIN);
    bad.budget = 16;
    bad.flags = FIBER_CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME;
    rejected(bad);
    bad = MakeRequest(1, FIBER_CPU_SLICE_AARCH64_COOPERATIVE, 1);
    bad.budget = 16;
    bad.lane = 1;
    bad.lane_count = 2;
    bad.cache_lane = 1;
    bad.flags = FIBER_CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME | FIBER_CPU_SLICE_FLAG_STEPPING;
    rejected(bad);
    bad.flags = FIBER_CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME | FIBER_CPU_SLICE_FLAG_MIXED_OWNER;
    rejected(bad);
    bad = MakeRequest(1, FIBER_CPU_SLICE_I386_COOPERATIVE, 1);
    bad.budget = 16;
    bad.lane_count = 2;
    bad.flags = FIBER_CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME;
    rejected(bad);
#if defined(__EMSCRIPTEN__) || FIBERCPU_BROWSER_SMP
    bad = MakeRequest(1, FIBER_CPU_SLICE_AARCH64_PLAIN);
    bad.budget = 16;
    bad.flags = FIBER_CPU_SLICE_FLAG_NATIVE_SERVICES;
    rejected(bad);
#endif

#if UINTPTR_MAX < UINT64_MAX
    bad = MakeRequest(1, FIBER_CPU_SLICE_I386_PLAIN);
    bad.cpu = (uint64_t{1} << 40) | 1;
    rejected(bad);
    bad = MakeRequest(1, FIBER_CPU_SLICE_I386_PLAIN);
    bad.stop = uint64_t{1} << 32;
    rejected(bad);
    bad = MakeRequest(1, FIBER_CPU_SLICE_I386_PLAIN);
    bad.kernel_round = uint64_t{1} << 32;
    rejected(bad);
#endif
}

#if FIBERCPU_GUEST_AARCH64 && FIBERCPU_AARCH64_SMP
constexpr uint64_t ArmCode = 0x1'0000'0000ULL;
constexpr uint64_t ArmData = 0x2'0000'0000ULL;

struct ArmFixture {
    alignas(Page) std::array<uint32_t, Page / 4> code{};
    alignas(Page) std::array<uint64_t, Page / 8> data{};
    EmuState* state = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    Stop stop = AArch64_CreateRoundStop();

    ArmFixture() {
        assert(state && stop);
        AArch64_Reset(state);
        assert(AArch64_MemMapHostPage(state, ArmCode, code.data(), 5));
    }
    ~ArmFixture() {
        if (state)
            X86_Destroy(state);
        if (stop)
            AArch64_DestroyRoundStop(stop);
    }
    void SyncCode() {
        AArch64_ResetCodeCacheByRange(state, ArmCode, Page);
    }
    void Begin(uint64_t pc, uint64_t budget = 0) {
        AArch64_BeginBudgetRound(stop, 0);
        AArch64_RegWrite(state, 32, pc);
        (void)budget;
    }
    FiberCpuSliceResultV1 Run(FiberCpuSliceRequestV1 request, bool expect_accepted = true) {
        FiberCpuSliceResultV1 result{};
        const int32_t ok = FiberCpu_RunSliceV1(&request, &result);
        assert((ok != 0) == expect_accepted);
        return result;
    }
};

void TestAArch64CooperativeBudgetStepAndEcho() {
    ArmFixture fixture;
    fixture.code[0] = 0x91000400u; // add x0, x0, #1
    fixture.code[1] = 0x17ffffffu; // b start

    auto request = MakeRequest(reinterpret_cast<uint64_t>(fixture.state), FIBER_CPU_SLICE_AARCH64_COOPERATIVE,
                               reinterpret_cast<uint64_t>(fixture.stop));
    request.budget = 1000;
    request.lane = 1;
    request.lane_count = 2;
    request.cache_lane = 1;
    request.pinned_cpu = 1;
    fixture.Begin(ArmCode);
    auto result = fixture.Run(request);
    assert(result.exit == FIBER_CPU_SLICE_EXIT_BUDGET);
    assert(result.status == 1); // Stopped
    assert(result.pc == ArmCode || result.pc == ArmCode + 4);
    assert(result.fault_vector == -1);
    assert(result.stop_requested == 0);
    assert(AArch64_RegRead(fixture.state, 0) > 0);
    assert(result.task == request.task && result.dispatch_generation == request.dispatch_generation);
    assert(result.address_space_generation == request.address_space_generation);
    assert(result.lane == 1 && result.pinned_cpu == 1);
    assert(result.consumed_work == 2 * static_cast<uint32_t>(AArch64_RegRead(fixture.state, 0)));
    assert(result.consumed_work == 1000);

    // A stepping slice retires exactly one instruction and keeps the Running
    // status return convention accepted.
    AArch64_RegWrite(fixture.state, 0, 0);
    fixture.Begin(ArmCode);
    request.flags = FIBER_CPU_SLICE_FLAG_STEPPING;
    request.budget = 1;
    result = fixture.Run(request);
    assert(result.exit == FIBER_CPU_SLICE_EXIT_BUDGET);
    assert(result.status == 0); // Running
    assert(result.pc == ArmCode + 4 && AArch64_RegRead(fixture.state, 0) == 1);
    assert(result.stop_requested == 0);
    assert(result.consumed_work == 1);

    // Straight-line work reports the exact retired instruction count up to
    // an observable terminating control flow (the deferred SVC), independent
    // of where the cooperative block budget would otherwise cut a block.
    for (size_t i = 0; i < 4; ++i)
        fixture.code[i] = 0x91000400u;
    fixture.code[4] = 0xd4000001u; // svc #0
    fixture.SyncCode();
    AArch64_RegWrite(fixture.state, 0, 0);
    fixture.Begin(ArmCode);
    request.flags = 0;
    request.budget = 32;
    result = fixture.Run(request);
    assert(result.exit == FIBER_CPU_SLICE_EXIT_SERVICE);
    assert(result.interrupt_vector == 0x80);
    assert(result.pc == ArmCode + 20 && result.interrupt_pc == ArmCode + 20);
    assert(AArch64_RegRead(fixture.state, 0) == 4);
    assert(result.deferred_interrupts == 1);
    assert(result.consumed_work == 5);
}

void TestAArch64FaultAndRetryPc() {
    ArmFixture fixture;
    fixture.code[0] = 0xf9400001u; // ldr x1, [x0]
    fixture.code[1] = 0x17ffffffu; // b start
    AArch64_RegWrite(fixture.state, 0, ArmData);
    CallbackCounts counts;
    InstallCounters(fixture.state, counts, true);

    auto request = MakeRequest(reinterpret_cast<uint64_t>(fixture.state), FIBER_CPU_SLICE_AARCH64_COOPERATIVE,
                               reinterpret_cast<uint64_t>(fixture.stop));
    request.budget = 64;
    request.lane = 1;
    request.lane_count = 2;
    request.cache_lane = 1;
    fixture.Begin(ArmCode);
    auto result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_FAULT);
    assert(result.status == 2); // Fault
    assert(result.fault_vector == 14);
    assert(result.fault_address == ArmData);
    assert(result.fault_access == 0); // read fault, no restartable bit because a mem hook is installed
    assert(result.fault_pc == ArmCode);
    assert(result.pc == ArmCode); // synchronous fault keeps the retry PC
    assert(result.deferred_faults == 1);
    assert((result.stop_requested & kServiceStop) != 0);

    // A store fault reports write access and keeps the retry PC.
    fixture.code[0] = 0xb9000001u; // str w1, [x0]
    fixture.code[1] = 0x17ffffffu;
    fixture.SyncCode();
    fixture.data.fill(0);
    AArch64_RegWrite(fixture.state, 0, ArmData);
    AArch64_RegWrite(fixture.state, 1, 0x12345678u);
    fixture.Begin(ArmCode);
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_FAULT);
    assert(result.fault_vector == 14 && result.fault_address == ArmData);
    assert(result.fault_access == 1);
    assert(result.fault_pc == ArmCode && result.pc == ArmCode);
    assert(result.deferred_faults == 1);
    assert(fixture.data[0] == 0);

    // Without a memory hook the data fault is restartable as well.
    AArch64_SetExtendedFaultCallback(fixture.state, nullptr, nullptr);
    AArch64_SetMemHook(fixture.state, nullptr, nullptr);
    X86_SetMemHook(fixture.state, nullptr, nullptr);
    fixture.Begin(ArmCode);
    result = fixture.Run(request);
    assert(result.exit == FIBER_CPU_SLICE_EXIT_FAULT);
    assert(result.fault_access == 5); // write | restartable
    assert(result.fault_pc == ArmCode);
    assert(counts.arm_fault == 0 && counts.interrupt == 0 && counts.syscall == 0);
    assert(counts.mem == 0 && counts.arm_mem == 0 && counts.log == 0);
}

void TestAArch64YieldAndStopClassification() {
    ArmFixture fixture;
    fixture.code[0] = 0xd4000001u; // svc #0
    fixture.code[1] = 0x91000400u; // add x0, x0, #1
    fixture.code[2] = 0x17fffffeu; // b start
    CallbackCounts counts;
    InstallCounters(fixture.state, counts, true);

    auto request = MakeRequest(reinterpret_cast<uint64_t>(fixture.state), FIBER_CPU_SLICE_AARCH64_COOPERATIVE,
                               reinterpret_cast<uint64_t>(fixture.stop));
    request.budget = 32;
    request.lane = 1;
    request.lane_count = 2;
    request.cache_lane = 1;

    fixture.Begin(ArmCode);
    auto result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_SERVICE);
    assert(result.status == 3); // Yield
    assert(result.interrupt_vector == 0x80);
    assert(result.interrupt_pc == ArmCode + 4);
    assert(result.pc == ArmCode + 4);
    assert(result.deferred_interrupts == 1);
    assert(result.consumed_work == 1);
    assert(AArch64_RegRead(fixture.state, 0) == 0);
    assert((result.stop_requested & kServiceStop) != 0);

    // Resume at the advanced PC: the deferred SVC is not replayed.
    fixture.Begin(result.pc);
    request.budget = 1;
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_BUDGET);
    assert(result.pc == ArmCode + 8);
    assert(AArch64_RegRead(fixture.state, 0) == 1);
    assert(result.consumed_work == 1);

    // A pre-set urgent stop returns promptly and keeps callbacks untouched.
    fixture.code[0] = 0x91000400u;
    fixture.code[1] = 0x17ffffffu;
    fixture.SyncCode();
    AArch64_RegWrite(fixture.state, 0, 0);
    AArch64_BeginBudgetRound(fixture.stop, 0);
    AArch64_RequestUrgentRoundStop(fixture.stop);
    AArch64_RegWrite(fixture.state, 32, ArmCode);
    request.budget = 4096;
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_STOP);
    assert((result.stop_requested & kUrgentStop) != 0);
    assert(AArch64_RegRead(fixture.state, 0) < 4096);

    // A service stop already set before the lane starts still lets the first
    // checkpoint retire and is reported as a service exit.
    AArch64_RegWrite(fixture.state, 0, 0);
    AArch64_BeginBudgetRound(fixture.stop, 0);
    AArch64_RegWrite(fixture.state, 32, ArmCode);
    AArch64_SetRoundStop(fixture.stop, 1);
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_SERVICE);
    assert((result.stop_requested & kServiceStop) != 0);
    assert(AArch64_RegRead(fixture.state, 0) > 0);

    // Non-worker execution still invokes the installed fault and interrupt
    // callbacks normally.
    fixture.code[0] = 0xf9400001u; // ldr x1, [x0]
    fixture.code[1] = 0x17ffffffu;
    fixture.SyncCode();
    AArch64_RegWrite(fixture.state, 0, ArmData);
    AArch64_RegWrite(fixture.state, 32, ArmCode);
    assert(AArch64_RunSliceWithMemoryMode(fixture.state, 8, 0, 0) != 0);
    assert(counts.arm_fault == 1);
    assert(X86_GetFaultVector(fixture.state) == 14);
}

void TestAArch64SoloAndPlainModes() {
    ArmFixture fixture;
    fixture.code[0] = 0x91000400u; // add x0, x0, #1
    fixture.code[1] = 0x17ffffffu; // b start

    auto request = MakeRequest(reinterpret_cast<uint64_t>(fixture.state), FIBER_CPU_SLICE_AARCH64_SOLO,
                               reinterpret_cast<uint64_t>(fixture.stop));
    request.budget = 2000;
    fixture.Begin(ArmCode);
    auto result = fixture.Run(request);
    assert(result.exit == FIBER_CPU_SLICE_EXIT_BUDGET);
    assert(result.status == 1); // Stopped
    assert(AArch64_RegRead(fixture.state, 0) > 0);
    assert(result.pc == ArmCode || result.pc == ArmCode + 4);

    // Plain single-core memory mode: both direct and shared modes must work and
    // accept the stepping flag.
    request.kind = FIBER_CPU_SLICE_AARCH64_PLAIN;
    request.stop = 0;
    const std::array<uint32_t, 2> plain_flags{0u, uint32_t{FIBER_CPU_SLICE_FLAG_SHARED_MEMORY}};
    for (const uint32_t flags : plain_flags) {
        AArch64_RegWrite(fixture.state, 0, 0);
        AArch64_RegWrite(fixture.state, 32, ArmCode);
        request.flags = flags;
        request.budget = 512;
        result = fixture.Run(request);
        assert(result.exit == FIBER_CPU_SLICE_EXIT_BUDGET);
        assert(result.status == 1); // Stopped
        assert(AArch64_RegRead(fixture.state, 0) > 0);
        assert(result.stop_requested == 0);
        assert(result.pc == ArmCode || result.pc == ArmCode + 4);
    }
    AArch64_RegWrite(fixture.state, 0, 0);
    AArch64_RegWrite(fixture.state, 32, ArmCode);
    request.flags = FIBER_CPU_SLICE_FLAG_STEPPING;
    request.budget = 1;
    result = fixture.Run(request);
    assert(result.exit == FIBER_CPU_SLICE_EXIT_BUDGET);
    assert(result.status == 0); // Running
    assert(result.pc == ArmCode + 4 && AArch64_RegRead(fixture.state, 0) == 1);

    // Urgent stop requested before a solo slice is honored.
    AArch64_BeginBudgetRound(fixture.stop, 0);
    AArch64_RequestUrgentRoundStop(fixture.stop);
    AArch64_RegWrite(fixture.state, 0, 0);
    AArch64_RegWrite(fixture.state, 32, ArmCode);
    request.kind = FIBER_CPU_SLICE_AARCH64_SOLO;
    request.stop = reinterpret_cast<uint64_t>(fixture.stop);
    request.flags = 0;
    request.budget = 2000;
    result = fixture.Run(request);
    assert(result.exit == FIBER_CPU_SLICE_EXIT_STOP);
    assert((result.stop_requested & kUrgentStop) != 0);
}

void TestAArch64LocalResumeAndNativeServices() {
    ArmFixture fixture;
    fixture.code[0] = 0x14000000u; // b .
    auto request = MakeRequest(reinterpret_cast<uint64_t>(fixture.state), FIBER_CPU_SLICE_AARCH64_COOPERATIVE,
                               reinterpret_cast<uint64_t>(fixture.stop));
    request.budget = 16;
    request.lane = 1;
    request.lane_count = 2;
    request.cache_lane = 1;

    AArch64_RegWrite(fixture.state, 0, 0x1234);
    fixture.Begin(ArmCode);
    request.flags = FIBER_CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME;
    auto result = fixture.Run(request);
    assert(result.exit == FIBER_CPU_SLICE_EXIT_BUDGET);
    assert(AArch64_RegRead(fixture.state, 0) == 0);

    // Without the flag x0 is preserved.
    AArch64_RegWrite(fixture.state, 0, 0x1234);
    fixture.Begin(ArmCode);
    request.flags = 0;
    result = fixture.Run(request);
    assert(result.exit == FIBER_CPU_SLICE_EXIT_BUDGET);
    assert(AArch64_RegRead(fixture.state, 0) == 0x1234);

    // Rejected requests never clear x0.
    AArch64_RegWrite(fixture.state, 0, 0x1234);
    auto bad = MakeRequest(reinterpret_cast<uint64_t>(fixture.state), FIBER_CPU_SLICE_AARCH64_PLAIN);
    bad.budget = 16;
    bad.flags = FIBER_CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME;
    FiberCpuSliceResultV1 refused{};
    assert(FiberCpu_RunSliceV1(&bad, &refused) == 0);
    assert(refused.exit == FIBER_CPU_SLICE_EXIT_FAILURE);
    assert(refused.consumed_work == 0);
    assert(AArch64_RegRead(fixture.state, 0) == 0x1234);
    bad = request;
    bad.flags = FIBER_CPU_SLICE_FLAG_LOCAL_FUTEX_RESUME | FIBER_CPU_SLICE_FLAG_STEPPING;
    bad.budget = 1;
    assert(FiberCpu_RunSliceV1(&bad, &refused) == 0);
    assert(AArch64_RegRead(fixture.state, 0) == 0x1234);

    // NATIVE_SERVICES calls the installed handlers as event callbacks, while
    // the default remains fully deferred.
    ArmFixture native;
    native.code[0] = 0xd4000001u; // svc #0
    native.code[1] = 0x91000400u; // add x0, x0, #1
    native.code[2] = 0x17fffffeu; // b start
    CallbackCounts counts;
    X86_SetInterruptHook(native.state, 0x80, CountInterrupt, &counts);
    auto native_request = MakeRequest(reinterpret_cast<uint64_t>(native.state), FIBER_CPU_SLICE_AARCH64_COOPERATIVE,
                                      reinterpret_cast<uint64_t>(native.stop));
    native_request.budget = 30;
    native_request.lane = 1;
    native_request.lane_count = 2;
    native_request.cache_lane = 1;
    native_request.flags = FIBER_CPU_SLICE_FLAG_NATIVE_SERVICES;
    native.Begin(ArmCode);
    auto native_result = native.Run(native_request);
    assert(counts.interrupt > 0);
    assert(native_result.exit == FIBER_CPU_SLICE_EXIT_BUDGET);
    assert(native_result.deferred_interrupts == 0 && native_result.interrupt_vector == -1);

    // Installed fault callbacks are also invoked when NATIVE_SERVICES is set.
    native.code[0] = 0xf9400001u; // ldr x1, [x0]
    native.code[1] = 0x17ffffffu;
    native.SyncCode();
    AArch64_SetExtendedFaultCallback(native.state, CountArmFault, &counts);
    AArch64_RegWrite(native.state, 0, ArmData);
    native.Begin(ArmCode);
    native_request.budget = 8;
    native_result = native.Run(native_request);
    assert(counts.arm_fault == 1);
    assert(native_result.exit == FIBER_CPU_SLICE_EXIT_FAULT);
    assert(native_result.deferred_faults == 0 && native_result.fault_vector == 14);
}

#if !FIBERCPU_BROWSER_SMP
struct KernelProbe {
    const void* expected_task;
    const void* expected_futex;
    const void* expected_round;
    uint64_t expected_read_address;
    uint32_t expected_word;
    int action;
    unsigned calls = 0;
    unsigned read_failures = 0;
    uint32_t mode = 0;
    Stop stop = nullptr;
};

KernelProbe* g_kernel_probe = nullptr;

int AArch64ProbeKernel(const void* task, const void* futex, void* round, void* cpu, AArch64_KernelRead read,
                       uint64_t pc_after, const uint64_t* x, uint64_t* result) {
    auto& probe = *g_kernel_probe;
    ++probe.calls;
    assert(task == probe.expected_task);
    assert(futex == probe.expected_futex);
    assert(round == probe.expected_round);
    assert(pc_after == ArmCode + 4);
    uint32_t word = 0;
    if (!read(cpu, probe.expected_read_address, &word) || word != probe.expected_word)
        ++probe.read_failures;
    if (!read(cpu, probe.expected_read_address, nullptr))
        ++probe.read_failures;
    if (read(cpu, probe.expected_read_address + Page, &word))
        ++probe.read_failures;
    auto* kernel_round = static_cast<KernelRound*>(round);
    if (probe.mode == 0) {
        *result = x[0] + x[1];
        kernel_round->last_pc = pc_after;
        return 1; // ARM_KERNEL_RETURN
    }
    if (probe.mode == 1) {
        kernel_round->address = x[0];
        kernel_round->ticket = 0x1234;
        kernel_round->mask = 1;
        return 2; // ARM_KERNEL_PARK
    }
    if (probe.mode == 2) {
        kernel_round->address = x[0];
        kernel_round->woken = 1;
        kernel_round->mask = 1;
        return 3; // ARM_KERNEL_WAKE
    }
    if (probe.mode == 4) {
        *result = x[0];
        kernel_round->last_pc = pc_after;
        AArch64_RequestUrgentRoundStop(probe.stop);
        return 1; // ARM_KERNEL_RETURN, then urgent stop after the consumed SVC
    }
    return 0; // ARM_KERNEL_FALLBACK
}

void TestAArch64KernelSliceEntry() {
    ArmFixture fixture;
    fixture.code[0] = 0xd4000001u; // svc #0
    fixture.code[1] = 0x91000400u; // add x0, x0, #1
    fixture.code[2] = 0x17fffffeu; // b start
    fixture.data[0] = 0x12345678u;
    assert(AArch64_MemMapHostPage(fixture.state, ArmData, fixture.data.data(), 1 | Stable));

    KernelProbe probe{};
    uint64_t task_token = 1;
    uint64_t futex_token = 2;
    KernelRound round{};
    g_kernel_probe = &probe;
    probe.expected_task = &task_token;
    probe.expected_futex = &futex_token;
    probe.expected_round = &round;
    probe.expected_read_address = ArmData;
    probe.expected_word = 0x12345678u;
    probe.mode = 0;
    probe.stop = fixture.stop;

    auto request = MakeRequest(reinterpret_cast<uint64_t>(fixture.state), FIBER_CPU_SLICE_AARCH64_COOPERATIVE,
                               reinterpret_cast<uint64_t>(fixture.stop));
    request.budget = 60;
    request.lane = 1;
    request.lane_count = 2;
    request.cache_lane = 1;
    request.kernel_enter = reinterpret_cast<uint64_t>(&AArch64ProbeKernel);
    request.kernel_task = reinterpret_cast<uint64_t>(&task_token);
    request.kernel_futex = reinterpret_cast<uint64_t>(&futex_token);
    request.kernel_round = reinterpret_cast<uint64_t>(&round);
    fixture.Begin(ArmCode);
    auto result = fixture.Run(request);
    assert(result.exit == FIBER_CPU_SLICE_EXIT_BUDGET);
    assert(probe.calls > 0 && probe.read_failures == 0);
    assert(round.last_pc == ArmCode + 4);
    assert(result.pc == ArmCode || result.pc == ArmCode + 4);
    assert(AArch64_RegRead(fixture.state, 0) > 0);
    assert(result.consumed_work == probe.calls * 3); // svc + add + branch per kernel call

    // PARK hands the wait to the owner with the advanced PC and WAIT exit.
    probe.mode = 1;
    probe.calls = 0;
    round = {};
    AArch64_RegWrite(fixture.state, 0, ArmData);
    fixture.Begin(ArmCode);
    result = fixture.Run(request);
    assert(probe.calls == 1);
    assert(result.exit == FIBER_CPU_SLICE_EXIT_WAIT);
    assert(result.status == 3); // Yield
    assert(result.pc == ArmCode + 4);
    assert(round.ticket == 0x1234 && round.address == ArmData);
    assert((result.stop_requested & kServiceStop) != 0);

    // A WAKE with pending owner callbacks is a service exit, not a replay.
    probe.mode = 2;
    probe.calls = 0;
    round = {};
    fixture.Begin(ArmCode);
    result = fixture.Run(request);
    assert(probe.calls == 1);
    assert(result.exit == FIBER_CPU_SLICE_EXIT_SERVICE);
    assert(result.status == 3);
    assert(result.pc == ArmCode + 4);
    assert(round.woken == 1 && round.address == ArmData);
    assert(result.consumed_work == 1);

    // Urgent stop requested from the kernel entry stops after the consumed SVC.
    probe.mode = 4;
    probe.calls = 0;
    round = {};
    fixture.Begin(ArmCode);
    result = fixture.Run(request);
    assert(probe.calls == 1);
    assert(result.exit == FIBER_CPU_SLICE_EXIT_STOP);
    assert((result.stop_requested & kUrgentStop) != 0);
    assert(result.pc == ArmCode + 4 && result.consumed_work == 1);
    AArch64_BeginBudgetRound(fixture.stop, 0);

    // Fallback leaves registers/memory untouched and defers the SVC to the
    // owner: managed syscall-frame and interrupt callbacks stay untouched.
    probe.mode = 3;
    probe.calls = 0;
    round = {};
    CallbackCounts counts;
    InstallCounters(fixture.state, counts, true);
    request.budget = 9;
    AArch64_RegWrite(fixture.state, 0, 0);
    fixture.Begin(ArmCode);
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(probe.calls == 1);
    assert(result.exit == FIBER_CPU_SLICE_EXIT_SERVICE);
    assert(result.interrupt_vector == 0x80 && result.interrupt_pc == ArmCode + 4);
    assert(result.pc == ArmCode + 4 && result.status == 3);
    assert(result.deferred_interrupts == 1);
    assert(result.consumed_work == 1);
    assert(AArch64_RegRead(fixture.state, 0) == 0);
    X86_SetInterruptHook(fixture.state, 0x80, nullptr, nullptr);
    X86_SetSyscallFrameHook(fixture.state, nullptr, nullptr);
    AArch64_SetExtendedFaultCallback(fixture.state, nullptr, nullptr);
    AArch64_SetMemHook(fixture.state, nullptr, nullptr);
    X86_SetMemHook(fixture.state, nullptr, nullptr);
    X86_SetLogCallback(fixture.state, nullptr, nullptr);
    g_kernel_probe = nullptr;
}
#endif
#endif

#if FIBERCPU_GUEST_I386
constexpr uint32_t X86Code = 0x10000;
constexpr uint32_t X86Data = 0x20000;

struct X86Fixture {
    alignas(Page) std::array<uint8_t, Page> code{};
    alignas(Page) std::array<uint8_t, Page> data{};
    EmuState* state = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
#if FIBERCPU_I386_SMP
    Stop stop = GuestSmp_CreateRoundStop();
#endif

    X86Fixture() {
        assert(state);
#if FIBERCPU_I386_SMP
        assert(stop);
#endif
        assert(X86_MemMapHostPage(state, X86Code, code.data(), 5 | Stable));
        assert(X86_MemMapHostPage(state, X86Data, data.data(), 3 | Stable));
        assert(X86_ResolvePtrForWrite(state, X86Data));
#if FIBERCPU_I386_SMP
        assert(X86_PrepareParallelCodeCache(state, 2));
#endif
    }
    ~X86Fixture() {
        if (state)
            X86_Destroy(state);
#if FIBERCPU_I386_SMP
        if (stop)
            GuestSmp_DestroyRoundStop(stop);
#endif
    }
    void Emit(const uint8_t* bytes, size_t size) {
        assert(size <= code.size());
        std::memcpy(code.data(), bytes, size);
        X86_ResetCodeCacheByRange(state, X86Code, Page);
    }
    void Begin() {
        X86_SetEIP(state, X86Code);
#if FIBERCPU_I386_SMP
        GuestSmp_BeginRound(stop, 0, 0);
#endif
    }
    FiberCpuSliceResultV1 Run(FiberCpuSliceRequestV1 request) {
        FiberCpuSliceResultV1 result{};
        assert(FiberCpu_RunSliceV1(&request, &result) != 0);
        return result;
    }
};

#if FIBERCPU_I386_SMP
void TestI386CooperativeBudgetSvcFaultAndRetry() {
    X86Fixture fixture;
    CallbackCounts counts;
    InstallCounters(fixture.state, counts, false, false);
    const uint8_t loop[] = {0x40, 0xeb, 0xfd}; // inc eax; jmp start
    fixture.Emit(loop, sizeof(loop));
    fixture.Begin();
    auto request = MakeRequest(reinterpret_cast<uint64_t>(fixture.state), FIBER_CPU_SLICE_I386_COOPERATIVE,
                               reinterpret_cast<uint64_t>(fixture.stop));
    request.budget = 100;
    request.lane = 1;
    request.lane_count = 2;
    request.cache_lane = 7; // ignored for i386
    request.pinned_cpu = 1;
    auto result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_BUDGET);
    assert(result.status == 1); // Stopped
    assert(result.fault_vector == -1 && result.stop_requested == 0);
    assert(result.task == request.task && result.lane == 1 && result.pinned_cpu == 1);
    assert(X86_RegRead(fixture.state, 0) > 0);
    assert(X86_GetEIP(fixture.state) == X86Code || X86_GetEIP(fixture.state) == X86Code + 1);
    assert(result.consumed_work == request.budget);

    // int 0x80 advances EIP before deferring; installed callbacks stay untouched.
    const uint8_t svc[] = {0xb8, 17, 0, 0, 0, 0xcd, 0x80, 0x41, 0xeb, 0xfb};
    fixture.Emit(svc, sizeof(svc));
    X86_RegWrite(fixture.state, 1, 5);
    fixture.Begin();
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_SERVICE);
    assert(result.status == 3); // Yield
    assert(result.interrupt_vector == 0x80 && result.interrupt_pc == X86Code + 7);
    assert(result.pc == X86Code + 7 && X86_RegRead(fixture.state, 0) == 17);
    assert(result.deferred_interrupts == 1);
    assert(result.consumed_work == 2);
    assert((result.stop_requested & kServiceStop) != 0);

    // Re-entering resumes at the advanced PC, increments ECX, and returns to
    // the interrupt.
    GuestSmp_BeginRound(fixture.stop, 0, 0);
    X86_SetEIP(fixture.state, static_cast<uint32_t>(result.pc));
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_SERVICE);
    assert(result.interrupt_vector == 0x80 && result.pc == X86Code + 7);
    assert(X86_RegRead(fixture.state, 1) == 6);

    // A cooperative data fault is deferred with its address, access and retry PC.
    const uint8_t load[] = {0x8b, 0x07}; // mov eax, [edi]
    fixture.Emit(load, sizeof(load));
    const uint32_t Unmapped = X86Data + Page;
    fixture.Begin();
    X86_RegWrite(fixture.state, 7, Unmapped);
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_FAULT);
    assert(result.status == 2);
    assert(result.fault_vector == 14);
    assert(result.fault_address == Unmapped);
    assert((result.fault_access & 1) == 0);
    assert(result.fault_pc == X86Code && result.pc == X86Code);
    assert(result.deferred_faults == 1);

    // Invalid opcode defers vector 6 instead of calling the installed hook.
    const uint8_t ud2[] = {0x0f, 0x0b};
    fixture.Emit(ud2, sizeof(ud2));
    fixture.Begin();
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_SERVICE);
    assert(result.interrupt_vector == 6 && result.status == 3);
    assert(result.interrupt_pc == X86Code && result.pc == X86Code);

    // A read-only store defers to the owner through OWNER_RETRY.
    const uint8_t locked_cmp[] = {0xf0, 0x0f, 0xb1, 0x0f}; // lock cmpxchg [edi], ecx
    fixture.Emit(locked_cmp, sizeof(locked_cmp));
    uint32_t value = 3;
    std::memcpy(fixture.data.data(), &value, sizeof(value));
    X86_MemProtect(fixture.state, X86Data, Page, 1);
    X86_SetEIP(fixture.state, X86Code);
    X86_RegWrite(fixture.state, 0, 1);
    X86_RegWrite(fixture.state, 1, 2);
    X86_RegWrite(fixture.state, 7, X86Data);
    GuestSmp_BeginRound(fixture.stop, 0, 0);
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_SERVICE);
    assert((result.flags & FIBER_CPU_SLICE_RESULT_OWNER_RETRY) != 0);
    assert(result.pc == X86Code);

    // The cooperative admission rule stays intact: an installed memory hook
    // refuses the slice before any callback runs.
    X86_SetMemHook(fixture.state, CountMem, &counts);
    fixture.Emit(loop, sizeof(loop));
    fixture.Begin();
    FiberCpuSliceResultV1 refused{};
    assert(FiberCpu_RunSliceV1(&request, &refused) == 0);
    assert(refused.exit == FIBER_CPU_SLICE_EXIT_FAILURE);
    assert(refused.consumed_work == 0);
    assert(counts.mem == 0);
    X86_SetMemHook(fixture.state, nullptr, nullptr);
}

#if defined(__aarch64__) || defined(_M_ARM64)
void TestI386OwnerWindowAndRetry() {
    X86Fixture fixture;
    CallbackCounts counts;
    InstallCounters(fixture.state, counts, false);
    const uint8_t svc[] = {0xcd, 0x80, 0x41, 0xeb, 0xfb}; // int 0x80; inc ecx; jmp int
    fixture.Emit(svc, sizeof(svc));
    fixture.Begin();
    auto request = MakeRequest(reinterpret_cast<uint64_t>(fixture.state), FIBER_CPU_SLICE_I386_OWNER_WINDOW,
                               reinterpret_cast<uint64_t>(fixture.stop));
    request.budget = 256;
    request.lane = 0;
    request.lane_count = 2;
    auto result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_SERVICE);
    assert(result.interrupt_vector == 0x80 && result.interrupt_pc == X86Code + 2);
    assert(result.pc == X86Code + 2);

    GuestSmp_BeginRound(fixture.stop, 0, 0);
    X86_SetEIP(fixture.state, static_cast<uint32_t>(result.pc));
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_SERVICE);
    assert(result.interrupt_vector == 0x80 && result.pc == X86Code + 2);
    assert(X86_RegRead(fixture.state, 1) == 1);

    // Urgent stop checked at the owner-window boundary leaves the PC intact.
    const uint8_t loop[] = {0x41, 0xeb, 0xfd};
    fixture.Emit(loop, sizeof(loop));
    fixture.Begin();
    GuestSmp_RequestUrgentStop(fixture.stop);
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_STOP);
    assert(result.pc == X86Code && X86_RegRead(fixture.state, 1) == 1);
    assert(result.consumed_work == 0);

    // I386_RETRY retires one instruction through the cooperative retry entry.
    const uint8_t inc[] = {0x40, 0x40}; // inc eax; inc eax
    fixture.Emit(inc, sizeof(inc));
    X86_SetEIP(fixture.state, X86Code);
    X86_RegWrite(fixture.state, 0, 0);
    request = MakeRequest(reinterpret_cast<uint64_t>(fixture.state), FIBER_CPU_SLICE_I386_RETRY);
    request.lane = 0;
    request.lane_count = 2;
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_BUDGET);
    assert(X86_RegRead(fixture.state, 0) == 1 && X86_GetEIP(fixture.state) == X86Code + 1);
    assert(result.consumed_work == 1);
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_BUDGET);
    assert(X86_RegRead(fixture.state, 0) == 2 && X86_GetEIP(fixture.state) == X86Code + 2);
    assert(result.consumed_work == 1);
}
#endif
#endif

void TestI386PlainAndStep() {
    X86Fixture fixture;
    CallbackCounts counts;
    InstallCounters(fixture.state, counts, false);
    const uint8_t loop[] = {0x40, 0xeb, 0xfd}; // inc eax; jmp start
    fixture.Emit(loop, sizeof(loop));
    X86_SetEIP(fixture.state, X86Code);
    X86_RegWrite(fixture.state, 0, 0);
    auto request = MakeRequest(reinterpret_cast<uint64_t>(fixture.state), FIBER_CPU_SLICE_I386_PLAIN);
    request.budget = 100;
    request.lane = 0;
    request.lane_count = 1;
    auto result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_BUDGET);
    assert(result.status == 1); // Stopped
    assert(result.stop_requested == 0 && result.fault_vector == -1);
    assert(X86_RegRead(fixture.state, 0) > 0);
    assert(result.consumed_work == 100);

    // I386_STEP retires exactly one instruction and accepts status 0.
    const uint8_t inc[] = {0x40, 0x40};
    fixture.Emit(inc, sizeof(inc));
    X86_SetEIP(fixture.state, X86Code);
    X86_RegWrite(fixture.state, 0, 0);
    request = MakeRequest(reinterpret_cast<uint64_t>(fixture.state), FIBER_CPU_SLICE_I386_STEP);
    request.lane = 0;
    request.lane_count = 1;
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_BUDGET);
    assert(result.status == 0); // Running
    assert(X86_RegRead(fixture.state, 0) == 1 && X86_GetEIP(fixture.state) == X86Code + 1);
    assert(result.consumed_work == 1);

    // Plain int 0x80 defers the vector without calling installed handlers.
    const uint8_t svc[] = {0xcd, 0x80};
    fixture.Emit(svc, sizeof(svc));
    X86_SetEIP(fixture.state, X86Code);
    request = MakeRequest(reinterpret_cast<uint64_t>(fixture.state), FIBER_CPU_SLICE_I386_PLAIN);
    request.budget = 8;
    request.lane = 0;
    request.lane_count = 1;
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_SERVICE);
    assert(result.status == 3);
    assert(result.interrupt_vector == 0x80 && result.interrupt_pc == X86Code + 2);
    assert(result.pc == X86Code + 2 && result.deferred_interrupts == 1);
    assert(result.consumed_work == 1);

    // Plain data faults report access, address and retry PC.
    const uint8_t load[] = {0x8b, 0x07}; // mov eax, [edi]
    fixture.Emit(load, sizeof(load));
    X86_SetEIP(fixture.state, X86Code);
    const uint32_t Unmapped = X86Data + Page;
    X86_RegWrite(fixture.state, 7, Unmapped);
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_FAULT);
    assert(result.status == 2 && result.fault_vector == 14);
    assert(result.fault_address == Unmapped && (result.fault_access & 1) == 0);
    assert(result.fault_pc == X86Code && result.pc == X86Code);
    assert(result.deferred_faults == 1);

    const uint8_t store[] = {0x89, 0x07}; // mov [edi], eax
    fixture.Emit(store, sizeof(store));
    X86_SetEIP(fixture.state, X86Code);
    X86_RegWrite(fixture.state, 0, 0x12345678u);
    X86_RegWrite(fixture.state, 7, Unmapped);
    result = fixture.Run(request);
    assert(CountersUntouched(counts));
    assert(result.exit == FIBER_CPU_SLICE_EXIT_FAULT);
    assert(result.fault_address == Unmapped && (result.fault_access & 1) != 0);
    assert(result.fault_pc == X86Code);

    // Non-worker plain execution still calls the installed callbacks.
    fixture.Emit(svc, sizeof(svc));
    X86_SetEIP(fixture.state, X86Code);
    assert(X86_Run(fixture.state, X86Code + 2, 8) != 0);
    assert(counts.syscall == 1);

    fixture.Emit(load, sizeof(load));
    X86_SetEIP(fixture.state, X86Code);
    X86_RegWrite(fixture.state, 7, Unmapped);
    assert(X86_Run(fixture.state, 0, 8) != 0);
    assert(counts.x86_fault == 1);
    assert(X86_GetStatus(fixture.state) == 2 && X86_GetFaultVector(fixture.state) == 14);
}

void TestI386NativeServices() {
    X86Fixture fixture;
    const uint8_t svc_loop[] = {0xcd, 0x80, 0x40, 0xeb, 0xfb};
    fixture.Emit(svc_loop, sizeof(svc_loop));
    CallbackCounts counts;
    X86_SetInterruptHook(fixture.state, 0x80, CountInterrupt, &counts);
    X86_SetExtendedFaultCallback(fixture.state, CountX86Fault, &counts);
    auto request = MakeRequest(reinterpret_cast<uint64_t>(fixture.state), FIBER_CPU_SLICE_I386_PLAIN);
    request.budget = 20;
    request.lane = 0;
    request.lane_count = 1;
    request.flags = FIBER_CPU_SLICE_FLAG_NATIVE_SERVICES;
    fixture.Begin();
    auto result = fixture.Run(request);
    assert(counts.interrupt > 0);
    assert(result.exit == FIBER_CPU_SLICE_EXIT_BUDGET);
    assert(result.deferred_interrupts == 0 && result.interrupt_vector == -1);

    const uint8_t load[] = {0x8b, 0x07}; // mov eax, [edi]
    fixture.Emit(load, sizeof(load));
    fixture.Begin();
    X86_RegWrite(fixture.state, 7, X86Data + Page);
    request.budget = 8;
    result = fixture.Run(request);
    assert(counts.x86_fault == 1);
    assert(result.exit == FIBER_CPU_SLICE_EXIT_FAULT);
    assert(result.deferred_faults == 0 && result.fault_vector == 14);
}
#endif

#if FIBERCPU_AARCH64_SMP && FIBERCPU_I386_SMP && FIBERCPU_GUEST_AARCH64 && FIBERCPU_GUEST_I386
void TestMixedCohortUrgentStop() {
#if FIBERCPU_GUEST_AARCH64
    ArmFixture arm;
    arm.code[0] = 0xd4000001u; // svc #0
    arm.code[1] = 0x91000400u; // add x0, x0, #1
    arm.code[2] = 0x17fffffeu; // b start
    X86Fixture x86;
    const uint8_t loop[] = {0x41, 0xeb, 0xfd}; // inc ecx; jmp start
    x86.Emit(loop, sizeof(loop));
    CallbackCounts arm_counts, x86_counts;
    InstallCounters(arm.state, arm_counts, true);
    InstallCounters(x86.state, x86_counts, false, false);

    AArch64_BeginBudgetRound(arm.stop, 0);
    AArch64_RegWrite(arm.state, 32, ArmCode);
    AArch64_RegWrite(arm.state, 0, 0);
    X86_SetEIP(x86.state, X86Code);
    X86_RegWrite(x86.state, 1, 0);

    auto arm_request = MakeRequest(reinterpret_cast<uint64_t>(arm.state), FIBER_CPU_SLICE_AARCH64_COOPERATIVE,
                                   reinterpret_cast<uint64_t>(arm.stop));
    arm_request.budget = 1'000'000;
    arm_request.flags = FIBER_CPU_SLICE_FLAG_MIXED_OWNER;
    arm_request.lane = 1;
    arm_request.lane_count = 2;
    arm_request.cache_lane = 1;
    arm_request.pinned_cpu = 1;
    auto x86_request = MakeRequest(reinterpret_cast<uint64_t>(x86.state), FIBER_CPU_SLICE_I386_COOPERATIVE,
                                   reinterpret_cast<uint64_t>(arm.stop));
    x86_request.budget = 1'000'000'000ULL;
    x86_request.lane = 0;
    x86_request.lane_count = 2;
    x86_request.pinned_cpu = 0;

    std::barrier start(2);
    FiberCpuSliceResultV1 arm_result{}, x86_result{};
    bool arm_ok = false, x86_ok = false;
    std::thread worker([&] {
        start.arrive_and_wait();
        arm_ok = FiberCpu_RunSliceV1(&arm_request, &arm_result) != 0;
    });
    start.arrive_and_wait();
    x86_ok = FiberCpu_RunSliceV1(&x86_request, &x86_result) != 0;
    worker.join();
    assert(arm_ok && x86_ok);
    assert(CountersUntouched(arm_counts) && CountersUntouched(x86_counts));
    assert(arm_result.exit == FIBER_CPU_SLICE_EXIT_SERVICE);
    assert(arm_result.interrupt_vector == 0x80 && arm_result.interrupt_pc == ArmCode + 4);
    assert(arm_result.pc == ArmCode + 4 && arm_result.status == 3);
    assert(arm_result.deferred_interrupts == 1);
    assert(x86_result.exit == FIBER_CPU_SLICE_EXIT_SERVICE);
    assert((x86_result.stop_requested & kServiceStop) != 0);
    assert(x86_result.status == 1);
    assert(X86_RegRead(x86.state, 1) > 0);
    assert(x86_result.task == x86_request.task && arm_result.task == arm_request.task);
    assert(arm_result.lane == 1 && x86_result.lane == 0);

    // Mixed urgent stop from a shared round flag stops both lanes promptly.
    arm.code[0] = 0x91000400u; // add x0, x0, #1
    arm.code[1] = 0x17ffffffu; // b start
    arm.SyncCode();
    AArch64_BeginBudgetRound(arm.stop, 0);
    AArch64_RequestUrgentRoundStop(arm.stop);
    AArch64_RegWrite(arm.state, 32, ArmCode);
    AArch64_RegWrite(arm.state, 0, 0);
    X86_SetEIP(x86.state, X86Code);
    X86_RegWrite(x86.state, 1, 0);
    std::barrier urgent_start(2);
    FiberCpuSliceResultV1 arm_urgent{}, x86_urgent{};
    std::thread urgent_worker([&] {
        urgent_start.arrive_and_wait();
        arm_ok = FiberCpu_RunSliceV1(&arm_request, &arm_urgent) != 0;
    });
    urgent_start.arrive_and_wait();
    x86_ok = FiberCpu_RunSliceV1(&x86_request, &x86_urgent) != 0;
    urgent_worker.join();
    assert(arm_ok && x86_ok);
    assert(CountersUntouched(arm_counts) && CountersUntouched(x86_counts));
    assert(arm_urgent.exit == FIBER_CPU_SLICE_EXIT_STOP);
    assert((arm_urgent.stop_requested & kUrgentStop) != 0);
    assert(x86_urgent.exit == FIBER_CPU_SLICE_EXIT_STOP);
    assert((x86_urgent.stop_requested & kUrgentStop) != 0);
#endif
}
#endif

} // namespace

int main() {
    FkTlbBootstrap();
    TestAbiHandshakeAndValidation();
#if FIBERCPU_GUEST_AARCH64 && FIBERCPU_AARCH64_SMP
    TestAArch64CooperativeBudgetStepAndEcho();
    TestAArch64FaultAndRetryPc();
    TestAArch64YieldAndStopClassification();
    TestAArch64SoloAndPlainModes();
    TestAArch64LocalResumeAndNativeServices();
#if !FIBERCPU_BROWSER_SMP
    TestAArch64KernelSliceEntry();
#endif
#endif
#if FIBERCPU_GUEST_I386
    TestI386PlainAndStep();
    TestI386NativeServices();
#if FIBERCPU_I386_SMP
    TestI386CooperativeBudgetSvcFaultAndRetry();
#if defined(__aarch64__) || defined(_M_ARM64)
    TestI386OwnerWindowAndRetry();
#endif
#endif
#endif
#if FIBERCPU_AARCH64_SMP && FIBERCPU_I386_SMP && FIBERCPU_GUEST_AARCH64 && FIBERCPU_GUEST_I386
    TestMixedCohortUrgentStop();
#endif
    std::puts("cpu_slice_test: ok");
    return 0;
}
