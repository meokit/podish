#include "bindings.h"
#include "tlb_bootstrap.h"

#undef NDEBUG
#include <array>
#include <atomic>
#include <barrier>
#include <cassert>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string_view>
#include <thread>

namespace {
constexpr size_t Page = 4096;
constexpr uint64_t Code = 0x10000;
constexpr uint64_t Data = 0x20000;
constexpr uint64_t Iterations = 100'000;

template <class T>
void TestCounter(X86_RunContext* run, std::string_view name, const uint32_t* instructions, size_t count) {
    alignas(Page) std::array<uint32_t, Page / 4> code{};
    alignas(Page) std::array<T, Page / sizeof(T)> backing{};
    std::memcpy(code.data(), instructions, count * sizeof(uint32_t));
    auto* engine = X86_CreateForRun(run);
    assert(engine);
    AArch64_Reset(engine);
    assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));
    assert(AArch64_MemMapHostPage(engine, Data, backing.data(), 3));
    AArch64_RegWrite(engine, 1, 1);
    AArch64_RegWrite(engine, 3, Data);

    const auto counter = std::atomic_ref<T>(backing[0]);
    const auto execute = [&](uint64_t iterations) {
        AArch64_RegWrite(engine, 12, iterations);
        AArch64_RegWrite(engine, 32, Code);
        assert(AArch64_Run(engine, Code + count * 4, iterations * 128, 0));
        assert(X86_GetFaultVector(engine) == -1);
        assert(AArch64_RegRead(engine, 32) == Code + count * 4);
        assert(AArch64_RegRead(engine, 12) == 0);
    };
    execute(100); // Warm decode/JIT and both data TLB permissions.
    counter.store(0, std::memory_order_relaxed);
    std::barrier start(2);
    std::atomic<bool> done{false};
    uint64_t host_updates = 0;
    std::thread host([&] {
        start.arrive_and_wait();
        do {
            counter.fetch_add(1, std::memory_order_relaxed);
            ++host_updates;
        } while (host_updates < Iterations * 8 && !done.load(std::memory_order_relaxed));
    });
    start.arrive_and_wait();
    execute(Iterations);
    done.store(true, std::memory_order_relaxed);
    host.join();
    const auto actual = counter.load(std::memory_order_relaxed);
    const auto expected = host_updates + Iterations;
    std::printf("%.*s: guest=%llu host=%llu actual=%llu expected=%llu\n", int(name.size()), name.data(),
                static_cast<unsigned long long>(Iterations), static_cast<unsigned long long>(host_updates),
                static_cast<unsigned long long>(actual), static_cast<unsigned long long>(expected));
    std::fflush(stdout);
    assert(actual == expected);
    X86_Destroy(engine);
}
// A native consumer must see the payload before the guest's publication
// store, and the guest must wait until the consumer releases the slot.
void TestPublication(X86_RunContext* run, std::string_view name, const uint32_t* instructions, size_t count) {
    constexpr uint64_t Messages = 10'000;
    struct alignas(Page) Shared {
        uint64_t first;
        uint64_t second;
        alignas(64) uint32_t full;
    };
    alignas(Page) std::array<uint32_t, Page / 4> code{};
    Shared backing{};
    std::memcpy(code.data(), instructions, count * sizeof(uint32_t));
    auto* engine = X86_CreateForRun(run);
    assert(engine);
    AArch64_Reset(engine);
    assert(AArch64_MemMapHostPage(engine, Code, code.data(), 5));
    assert(AArch64_MemMapHostPage(engine, Data, &backing, 3));
    AArch64_RegWrite(engine, 1, 1);
    AArch64_RegWrite(engine, 2, ~uint64_t{1});
    AArch64_RegWrite(engine, 3, Data);
    AArch64_RegWrite(engine, 4, 1);
    AArch64_RegWrite(engine, 5, Data + offsetof(Shared, full));
    AArch64_RegWrite(engine, 12, Messages);
    AArch64_RegWrite(engine, 32, Code);

    auto full = std::atomic_ref<uint32_t>(backing.full);
    std::barrier start(2);
    std::atomic<bool> done{false};
    uint64_t consumed = 0;
    std::thread host([&] {
        start.arrive_and_wait();
        for (uint64_t sequence = 1; sequence <= Messages; ++sequence) {
            while (full.load(std::memory_order_acquire) == 0) {
                if (done.load(std::memory_order_acquire)) {
                    // Check again after observing completion: the guest's final
                    // publication may have happened after the first load.
                    if (full.load(std::memory_order_acquire) == 0)
                        return;
                    break;
                }
            }
            assert(backing.first == sequence && backing.second == ~sequence);
            ++consumed;
            full.store(0, std::memory_order_release);
        }
    });
    start.arrive_and_wait();
    assert(AArch64_Run(engine, Code + count * 4, Messages * 2048, 0));
    done.store(true, std::memory_order_release);
    host.join();
    assert(X86_GetFaultVector(engine) == -1);
    assert(AArch64_RegRead(engine, 32) == Code + count * 4);
    assert(consumed == Messages);
    std::printf("%.*s: %llu messages verified\n", int(name.size()), name.data(),
                static_cast<unsigned long long>(consumed));
    X86_Destroy(engine);
}

} // namespace

int main(int argc, char** argv) {
    FkTlbBootstrap();
    using namespace std::string_view_literals;
    const auto mode = argc > 1 ? std::string_view(argv[1]) : "off"sv;
    const auto options = mode == "exact"    ? "JitMode=exact\0JitHotThreshold=1\0JitWorkers=0\0"sv
                         : mode == "region" ? "JitMode=region\0JitHotThreshold=1\0JitWorkers=0\0"sv
                                            : "JitMode=off\0"sv;
    char error[512]{};
    auto* run = X86_CreateRun(options.data(), options.size(), error, sizeof(error));
    assert(run);
    constexpr std::array lse{
        0xf8e1006au, // ldaddal x1, x10, [x3]
        0xf100058cu, // subs x12, x12, #1
        0x54ffffc1u, // b.ne start
    };
    constexpr std::array exclusive{
        0xc85ffc6au, // ldaxr x10, [x3]
        0x9100054au, // add x10, x10, #1
        0xc80bfc6au, // stlxr w11, x10, [x3]
        0x35ffffabu, // cbnz w11, start
        0xf100058cu, // subs x12, x12, #1
        0x54ffff61u, // b.ne start
    };
    constexpr std::array lse32{
        0xb8e1006au, // ldaddal w1, w10, [x3]
        0xf100058cu, // subs x12, x12, #1
        0x54ffffc1u, // b.ne start
    };
    constexpr std::array exclusive32{
        0x885ffc6au, // ldaxr w10, [x3]
        0x1100054au, // add w10, w10, #1
        0x880bfc6au, // stlxr w11, w10, [x3]
        0x35ffffabu, // cbnz w11, start
        0xf100058cu, // subs x12, x12, #1
        0x54ffff61u, // b.ne start
    };
    TestCounter<uint32_t>(run, "LSE32", lse32.data(), lse32.size());
    TestCounter<uint32_t>(run, "LL/SC32", exclusive32.data(), exclusive32.size());
    TestCounter<uint64_t>(run, "LSE64", lse.data(), lse.size());
    TestCounter<uint64_t>(run, "LL/SC64", exclusive.data(), exclusive.size());
    constexpr std::array publish{
        0x88dffcaau, // ldar w10, [x5]
        0x35ffffeau, // cbnz w10, start
        0xf9000061u, // str x1, [x3]
        0xf9000462u, // str x2, [x3, #8]
        0x889ffca4u, // stlr w4, [x5]
        0x91000421u, // add x1, x1, #1
        0xd1000442u, // sub x2, x2, #1
        0xf100058cu, // subs x12, x12, #1
        0x54ffff01u, // b.ne start
    };
    constexpr std::array publish_barrier{
        0xb94000aau, // ldr w10, [x5]
        0x35ffffeau, // cbnz w10, start
        0xd5033bbfu, // dmb ish
        0xf9000061u, // str x1, [x3]
        0xf9000462u, // str x2, [x3, #8]
        0xd5033bbfu, // dmb ish
        0xb90000a4u, // str w4, [x5]
        0x91000421u, // add x1, x1, #1
        0xd1000442u, // sub x2, x2, #1
        0xf100058cu, // subs x12, x12, #1
        0x54fffec1u, // b.ne start
    };
    TestPublication(run, "LDAR/STLR", publish.data(), publish.size());
    TestPublication(run, "DMB", publish_barrier.data(), publish_barrier.size());
    X86_DestroyRun(run);
}
