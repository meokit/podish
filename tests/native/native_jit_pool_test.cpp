#undef NDEBUG
#include <array>
#include <atomic>
#include <cassert>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <source_location>
#include <string_view>
#include <thread>

#include "bindings.h"
#include "jit/native_jit_pool.h"
#include "runtime_options.h"
#include "state.h"
#include "tlb_bootstrap.h"

using namespace fiberish;
using namespace std::literals;

namespace {

using Status = NativeJitTicket::Status;

template <class Predicate>
void Until(Predicate done, std::source_location caller = std::source_location::current()) {
    const auto deadline = std::chrono::steady_clock::now() + 5s;
    while (!done()) {
        if (std::chrono::steady_clock::now() >= deadline) {
            std::fprintf(stderr, "Timed out in %s at line %u\n", caller.function_name(), caller.line());
            std::abort();
        }
        std::this_thread::yield();
    }
}

void CheckManyPublishers() {
    auto pool = NativeJitPool::Create(4, 1024 * 1024);
    assert(pool);
    std::atomic<unsigned> compiled{0};
    constexpr unsigned count = 2048;
    constexpr unsigned recipes = 17;
    std::array<std::shared_ptr<const NativeJitTicket>, count> tickets;
    {
        std::array<std::jthread, 4> publishers;
        for (unsigned j = 0; j < publishers.size(); ++j) {
            publishers[j] = std::jthread([&, j] {
                auto mailbox = std::make_shared<NativeJitMailbox>();
                for (unsigned i = j; i < count; i += publishers.size()) {
                    Until([&] {
                        tickets[i] = pool->Submit(
                            [&, recipe = i % recipes] {
                                return NativeJitPlan{std::to_string(recipe), [&](NativeJitCodeWriter& writer) {
                                                         ++compiled;
                                                         const std::array<uint8_t, 32> bytes{};
                                                         const auto* code = writer.Install(bytes);
                                                         assert(code);
                                                         return NativeJitCode{
                                                             {reinterpret_cast<uintptr_t>(code)}, {}, 0};
                                                     }};
                            },
                            mailbox);
                        return bool(tickets[i]);
                    });
                }
            });
        }
    }
    for (unsigned i = 0; i < count; ++i) {
        Until([&] { return tickets[i]->GetStatus() != Status::Pending; });
        assert(tickets[i]->GetStatus() == Status::Ready);
        assert(tickets[i]->Code().entries == tickets[i % recipes]->Code().entries);
    }
    assert(compiled == recipes);
}

auto QueueSlab(NativeJitPool& pool, unsigned key, const std::atomic<bool>* proceed = nullptr) {
    return pool.Submit(
        [key, proceed] {
            if (proceed)
                proceed->wait(false);
            return NativeJitPlan{"slab" + std::to_string(key),
                                 [](NativeJitCodeWriter& writer) {
                                     static constexpr std::array<uint8_t, 64 * 1024> bytes{};
                                     const auto* code = writer.Install(bytes);
                                     return code ? NativeJitCode{{reinterpret_cast<uintptr_t>(code)}, {}, 0}
                                                 : NativeJitCode{};
                                 },
                                 key};
        },
        std::make_shared<NativeJitMailbox>());
}

void CheckPartialReclamation() {
    auto pool = NativeJitPool::Create(1, 4 * 64 * 1024);
    assert(pool);
    const auto before = pool->Generation();
    uintptr_t hot;
    {
        const NativeJitExecution lease(pool);
        for (unsigned i = 1; i <= 4; ++i) {
            auto ticket = QueueSlab(*pool, i);
            Until([&] { return ticket && ticket->GetStatus() == Status::Ready; });
        }
        auto* ready = pool->FindReadyCode(1);
        assert(ready);
        hot = ready->code->entries.front();
        assert(QueueSlab(*pool, 5));
        Until([&] { return pool->FlushRequested(); });
        assert(before == pool->Generation());
    }
    // Keep using slab 1 as the hand wraps repeatedly. Reusing an ID
    // must not bring back a recipe from its previous occupant.
    for (unsigned cycle = 1; cycle <= 12; ++cycle) {
        const NativeJitExecution lease(pool);
        assert(before + cycle == pool->Generation());
        auto* ready = pool->FindReadyCode(1);
        assert(ready && ready->code->entries.front() == hot);
        for (unsigned i = 2; i <= cycle + 1; ++i)
            assert(!pool->FindReadyCode(i));
        auto installed = QueueSlab(*pool, cycle + 4);
        Until([&] { return installed && installed->GetStatus() == Status::Ready; });
        assert(pool->Generation() == before + cycle);
        if (cycle == 12)
            break;
        assert(QueueSlab(*pool, cycle + 5));
        Until([&] { return pool->FlushRequested(); });
    }
}

void CheckFlushBarrier() {
    auto pool = NativeJitPool::Create(1, 64 * 1024);
    assert(pool);
    std::atomic<bool> proceed{false};
    std::atomic<bool> resumed{false};
    std::shared_ptr<const NativeJitTicket> queued;
    std::jthread new_guest;
    const auto before = pool->Generation();
    {
        const NativeJitExecution one(pool);
        const NativeJitExecution two(pool);
        const auto first = QueueSlab(*pool, 1);
        assert(first);
        Until([&] { return first->GetStatus() != Status::Pending; });
        assert(first->GetStatus() == Status::Ready);
        const auto* ready = pool->FindReadyCode(1);
        assert(ready && ready->key == "slab1" && ready->code == &first->Code());
        const auto second = QueueSlab(*pool, 2, &proceed);
        assert(second);
        queued = QueueSlab(*pool, 3);
        assert(queued);
        proceed.store(true);
        proceed.notify_one();
        Until([&] { return pool->FlushRequested(); });
        assert(pool->Generation() == before && !QueueSlab(*pool, 4));
        assert(queued->GetStatus() == Status::Pending);
        new_guest = std::jthread([&] {
            const NativeJitExecution enter(pool);
            assert(enter.Generation() == before + 1);
            assert(!pool->FindReadyCode(1));
            resumed.store(true);
        });
    }
    new_guest.join();
    assert(resumed && pool->Generation() == before + 1);
    assert(queued->GetStatus() == Status::Canceled);
    const auto next = QueueSlab(*pool, 3);
    assert(next);
    Until([&] { return next->GetStatus() != Status::Pending; });
    assert(next->GetStatus() == Status::Ready);
}

using Cpu = std::unique_ptr<EmuState, decltype(&X86_Destroy)>;

#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_JIT_X64 && !FIBERCPU_AARCH64_WASM_JIT
void CheckSharedArmLinks(bool region) {
    char error[256]{};
    const auto mode = region ? "JitMode=region\0JitHotThreshold=1\0JitWorkers=2\0JitArenaSize=512k\0"sv
                             : "JitMode=exact\0JitHotThreshold=1\0JitWorkers=2\0JitArenaSize=512k\0"sv;
    std::unique_ptr<X86_RunContext, decltype(&X86_DestroyRun)> run(
        X86_CreateRun(mode.data(), mode.size(), error, sizeof error), X86_DestroyRun);
    assert(run);

    constexpr uint64_t first = 0x10000, second = 0x30000, page_size = 4096;
    // add x8, #1; add x8, #2; bl next page; add x8, #8; b .
    alignas(page_size) std::array<uint32_t, 1024> code{0x91000508, 0x91000908, 0x940003fe, 0x91002108, 0x14000000};
    if (region) {
        // The first BL writes LR inside the region. The second BL must spill its newer return address.
        code = {0x91000508, 0x91000908, 0x94000001, 0x91001108, 0x91002108, 0x940003fb, 0x91004108, 0x14000000};
    }
    // Two additions followed by ret.
    alignas(page_size) std::array<uint32_t, 1024> callee{0x91004108, 0x91008108, 0xd65f03c0};
    alignas(page_size) std::array<uint32_t, 1024> replacement{0x91010108, 0x91020108, 0xd65f03c0};
    const auto make_cpu = [&](uint64_t pc) {
        Cpu cpu(X86_CreateForRun(run.get()), X86_Destroy);
        AArch64_Reset(cpu.get());
        assert(AArch64_MemMapHostPage(cpu.get(), pc, code.data(), 5));
        assert(AArch64_MemMapHostPage(cpu.get(), pc + page_size, callee.data(), 5));
        return cpu;
    };
    auto left = make_cpu(first);
    auto right = make_cpu(second);
    const unsigned budget = region ? 11 : 8;
    const unsigned return_offset = region ? 24 : 12;
    const unsigned unchanged = region ? 79 : 59;
    const auto execute = [&](EmuState& cpu, uint64_t pc, uint64_t expected) {
        AArch64_RegWrite(&cpu, 8, 0);
        AArch64_RegWrite(&cpu, 30, 0);
        AArch64_RegWrite(&cpu, 32, pc);
        assert(AArch64_RunSliceWithMemoryMode(&cpu, budget, 0, 0));
        assert(AArch64_RegRead(&cpu, 8) == expected);
        assert(AArch64_RegRead(&cpu, 30) == pc + return_offset);
        assert(AArch64_RegRead(&cpu, 32) == pc + return_offset + 4);
    };
    const auto entry = [&](EmuState& cpu, uint64_t pc, const auto& backing, bool require_region = false) {
        const auto* block = cpu.mmu.lookup_arm_block(pc, reinterpret_cast<const uint8_t*>(backing.data()));
        if (!block || (require_region && !block->RegionContext()) || block->header.entry == block->FirstOp()->handler)
            return fiberish::aarch64::detail::HandlerFunc{};
        return block->header.entry;
    };
    Until([&] {
        execute(*left, first, unchanged);
        execute(*right, second, unchanged);
        return entry(*left, first, code, region) && entry(*right, second, code, region) &&
               entry(*left, first + page_size, callee) && entry(*right, second + page_size, callee);
    });
    // A region's members depend on which blocks were decoded before its
    // job ran. The exact prefixes have the same recipe at both addresses.
    if (!region)
        assert(entry(*left, first, code) == entry(*right, second, code));
    assert(entry(*left, first + page_size, callee) == entry(*right, second + page_size, callee));
    execute(*left, first, unchanged);
    execute(*right, second, unchanged);

    assert(AArch64_MemMapHostPage(left.get(), first + page_size, replacement.data(), 5));
    execute(*left, first, unchanged + 144);
    execute(*right, second, unchanged);

    const auto pool = run->options->native_jit;
    const auto before = pool->Generation();
    for (unsigned i = 0; i < 9 && pool->Generation() == before; ++i) {
        const auto ticket = QueueSlab(*pool, i);
        if (!ticket)
            break;
        Until([&] { return ticket->GetStatus() != Status::Pending; });
    }
    Until([&] { return pool->Generation() != before; });
    execute(*left, first, unchanged + 144);
    execute(*right, second, unchanged);
}

void CheckReadyOnlyArmFlush() {
    if (const auto* enabled = std::getenv("FIBERCPU_ARM_FAST_READY_PREFIX"); enabled && std::strcmp(enabled, "1"))
        return;
    constexpr auto mode = "JitMode=exact\0JitHotThreshold=1\0JitWorkers=1\0JitArenaSize=512k\0"sv;
    char error[256]{};
    std::unique_ptr<X86_RunContext, decltype(&X86_DestroyRun)> run(
        X86_CreateRun(mode.data(), mode.size(), error, sizeof error), X86_DestroyRun);
    assert(run);
    constexpr uint64_t pc = 0x10000, page_size = 4096;
    alignas(page_size) std::array<uint32_t, page_size / sizeof(uint32_t)> code{
        0x91000442, // add x2, x2, #1
        0x91000442, // add x2, x2, #1
        0xd4200000, // brk
    };
    const auto make_cpu = [&] {
        Cpu cpu(X86_CreateForRun(run.get()), X86_Destroy);
        assert(cpu);
        AArch64_Reset(cpu.get());
        assert(AArch64_MemMapHostPage(cpu.get(), pc, code.data(), 5));
        return cpu;
    };
    const auto lookup = [&](EmuState& cpu) {
        return cpu.mmu.lookup_arm_block(pc, reinterpret_cast<const uint8_t*>(code.data()));
    };
    const auto execute = [&](EmuState& cpu, unsigned budget) {
        AArch64_RegWrite(&cpu, 2, 0);
        AArch64_RegWrite(&cpu, 32, pc);
        assert(AArch64_RunSliceWithMemoryMode(&cpu, budget, 0, 0));
        assert(AArch64_RegRead(&cpu, 2) == (budget == 1 ? 1 : 2));
    };
    auto left = make_cpu();
    Until([&] {
        execute(*left, 3);
        const auto* block = lookup(*left);
        return block && (block->flags & aarch64::detail::BasicBlock::FastJitFlag);
    });
    auto right = make_cpu();
    execute(*right, 3);
    const auto* adopted = lookup(*right);
    assert(adopted && adopted->header.entry == lookup(*left)->header.entry);
    assert(adopted->flags & aarch64::detail::BasicBlock::FastJitFlag);
    // This address space has a native entry without an async publisher.
    assert(!right->mmu.code_cache().arm_direct_jit);

    const auto pool = run->options->native_jit;
    const auto before = pool->Generation();
    for (unsigned i = 0; i < 9 && pool->Generation() == before; ++i) {
        const auto ticket = QueueSlab(*pool, i);
        if (!ticket)
            break;
        Until([&] { return ticket->GetStatus() != Status::Pending; });
    }
    Until([&] { return pool->Generation() != before; });
    // An adopted hot prefix survives the first pressure event. Leave
    // this cache idle until the original slab ID has been recycled.
    execute(*right, 1);
    assert(lookup(*right) == adopted && adopted->header.entry == lookup(*left)->header.entry);
    const auto slab = adopted->native_slab;
    const auto generation = right->mmu.code_cache().native_jit_generation;
    bool recycled = false;
    for (unsigned i = 10; i < 48 && !recycled; ++i) {
        const NativeJitExecution lease(pool);
        const auto ticket = QueueSlab(*pool, i);
        assert(ticket);
        Until([&] { return ticket->GetStatus() != Status::Pending; });
        recycled = ticket->GetStatus() == Status::Ready && ticket->Code().slab == slab;
    }
    assert(recycled);
    {
        const NativeJitExecution lease(pool);
        assert(lease.Generation() > generation + 1 && !pool->SlabSurvived(slab, generation));
        right->mmu.sync_native_jit_generation(lease.Generation());
        assert(lookup(*right) == adopted);
        assert(adopted->header.entry == adopted->FirstOp()->handler);
        assert(!(adopted->flags & aarch64::detail::BasicBlock::FastJitFlag));
    }
    execute(*right, 3);
}
#endif

void CheckGuestCaches() {
    char error[256]{};
    constexpr auto mode = "JitMode=region\0JitHotThreshold=32\0JitWorkers=2\0JitArenaSize=512k\0"sv;
    std::unique_ptr<X86_RunContext, decltype(&X86_DestroyRun)> run(
        X86_CreateRun(mode.data(), mode.size(), error, sizeof error), X86_DestroyRun);
    assert(run);
    const auto pool = run->options->native_jit;
    constexpr uint32_t pc = 0x10000;

#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
    alignas(4096) std::array<uint32_t, 1024> arm_code{0x91000421, 0x14000001, 0x91000821, 0x91001021, 0x17fffffc};
#if FIBERCPU_AARCH64_JIT_X64
    constexpr auto alias = pc;
#else
    constexpr auto alias = pc + 0x4000;
#endif
    const auto make_arm = [&](uint64_t address) {
        Cpu cpu(X86_CreateForRun(run.get()), X86_Destroy);
        AArch64_Reset(cpu.get());
        assert(AArch64_MemMapHostPage(cpu.get(), address, arm_code.data(), 5));
        return cpu;
    };
    auto arm_first = make_arm(pc);
    auto arm_second = make_arm(alias);
    const auto warm_arm = [&](EmuState& cpu, uint64_t address) {
        AArch64_RegWrite(&cpu, 1, 0);
        AArch64_RegWrite(&cpu, 32, address);
        assert(AArch64_RunSliceWithMemoryMode(&cpu, 20, 0, 0));
        assert(AArch64_RegRead(&cpu, 1) >= 28);
    };
    const auto arm_block = [&](EmuState& cpu, uint64_t address) {
        return cpu.mmu.lookup_arm_block(address, reinterpret_cast<const uint8_t*>(arm_code.data()));
    };
    const auto arm_entry = [&](EmuState& cpu, uint64_t address) {
        const auto* block = arm_block(cpu, address);
        return block && block->RegionContext() ? block->header.entry : nullptr;
    };
    const auto prepare_region = [&](EmuState& cpu, uint64_t address) {
        warm_arm(cpu, address);
        const auto* root = arm_block(cpu, address);
        const auto* successor = arm_block(cpu, address + 8);
        assert(root && successor);
        // Both processes must submit the same recipe for the entry addresses
        // to match. Decode both members, then make only the chosen root hot.
        successor->header.chain.jit_hot_count = 0;
        root->header.chain.jit_hot_count = 1;
    };
    prepare_region(*arm_first, pc);
    prepare_region(*arm_second, alias);
    Until([&] {
        warm_arm(*arm_first, pc);
        warm_arm(*arm_second, alias);
        return arm_entry(*arm_first, pc) && arm_entry(*arm_second, alias);
    });
    assert(arm_entry(*arm_first, pc) == arm_entry(*arm_second, alias));
    warm_arm(*arm_first, pc);
    const auto* arm_decoded = arm_block(*arm_first, pc);
    const auto hot_entry = arm_decoded->header.entry;
    const auto hot_region = arm_decoded->RegionContext();
    const auto arm_decode_generation = arm_first->mmu.code_cache().generation;
#endif

#if FIBERCPU_I386_NATIVE_JIT
    alignas(4096) std::array<uint8_t, 4096> x86_code{0xb8, 2, 0, 0, 0, 0x83, 0xc0, 3, 0x83, 0xc0, 7};
    const auto make_x86 = [&] {
        Cpu cpu(X86_CreateForRun(run.get()), X86_Destroy);
        assert(X86_MemMapHostPage(cpu.get(), pc, x86_code.data(), 5));
        return cpu;
    };
    auto x86_first = make_x86();
    auto x86_second = make_x86();
    const auto warm_x86 = [&](EmuState& cpu) {
        X86_SetEIP(&cpu, pc);
        assert(X86_Run(&cpu, pc + 11, 32));
        assert(X86_RegRead(&cpu, 0) == 12);
    };
    const auto x86_body = [&](EmuState& cpu) {
        const auto* block = cpu.mmu.lookup_cached_block(pc);
        uintptr_t address = 0;
        if (block && block->NativeJitContext())
            std::memcpy(&address, block->NativeJitContext(), sizeof(address));
        return address;
    };
    warm_x86(*x86_first);
    warm_x86(*x86_second);
    Until([&] {
        warm_x86(*x86_first);
        warm_x86(*x86_second);
        return x86_body(*x86_first) && x86_body(*x86_second);
    });
    assert(x86_body(*x86_first) == x86_body(*x86_second));
    const auto* x86_decoded = x86_first->mmu.lookup_cached_block(pc);
    const auto x86_decode_generation = x86_first->mmu.code_cache().generation;
#endif

    const auto old = pool->Generation();
    for (unsigned i = 0; i < 9 && pool->Generation() == old; ++i) {
        const auto ticket = QueueSlab(*pool, i);
        if (!ticket)
            break;
        Until([&] { return ticket->GetStatus() != Status::Pending; });
    }
    Until([&] { return pool->Generation() != old; });
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
    {
        const NativeJitExecution execution(pool);
        arm_first->mmu.sync_native_jit_generation(execution.Generation());
        assert(arm_first->mmu.code_cache().generation == arm_decode_generation);
        assert(arm_first->mmu.lookup_arm_block(pc, reinterpret_cast<const uint8_t*>(arm_code.data())) == arm_decoded);
        assert(arm_decoded->RegionContext() == hot_region && arm_decoded->header.entry == hot_entry);
    }
    Until([&] {
        warm_arm(*arm_first, pc);
        warm_arm(*arm_second, alias);
        return arm_entry(*arm_first, pc) && arm_entry(*arm_second, alias);
    });
    assert(arm_first->mmu.code_cache().native_jit_generation == pool->Generation());
    assert(arm_second->mmu.code_cache().native_jit_generation == pool->Generation());
#endif
#if FIBERCPU_I386_NATIVE_JIT
    {
        const NativeJitExecution execution(pool);
        x86_first->mmu.sync_native_jit_generation(execution.Generation());
        assert(x86_first->mmu.code_cache().generation == x86_decode_generation);
        assert(x86_first->mmu.lookup_cached_block(pc) == x86_decoded);
        assert(!x86_decoded->NativeJitContext() && x86_decoded->entry == x86_decoded->FirstOp()->handler);
    }
    Until([&] {
        warm_x86(*x86_first);
        warm_x86(*x86_second);
        return x86_body(*x86_first) && x86_body(*x86_second);
    });
    assert(x86_first->mmu.code_cache().native_jit_generation == pool->Generation());
    assert(x86_second->mmu.code_cache().native_jit_generation == pool->Generation());
#endif

#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT && FIBERCPU_I386_NATIVE_JIT
    // Exercise the actual dispatch polls, including unbounded native runs.
    alignas(4096) std::array<uint32_t, 1024> arm_loop{0xd4000001, 0x14000000}; // svc #0; b .
    alignas(4096) std::array<uint8_t, 4096> x86_loop{0xcd, 0x80, 0xeb, 0xfe};  // int $0x80; jmp .
    assert(AArch64_MemMapHostPage(arm_first.get(), pc, arm_loop.data(), 5));
    assert(X86_MemMapHostPage(x86_first.get(), pc, x86_loop.data(), 5));
    std::atomic<unsigned> entered{0};
    std::atomic<unsigned> stopped{0};
    const auto start = +[](EmuState*, uint32_t, void* opaque) {
        ++*static_cast<std::atomic<unsigned>*>(opaque);
        return 1;
    };
    X86_SetInterruptHook(arm_first.get(), 0x80, start, &entered);
    X86_SetInterruptHook(x86_first.get(), 0x80, start, &entered);
    const auto before = pool->Generation();
    std::jthread arm_vcpu([&] {
        AArch64_RegWrite(arm_first.get(), 32, pc);
        assert(AArch64_Run(arm_first.get(), 0, 0, 0));
        assert(AArch64_RegRead(arm_first.get(), 32) == pc + 4);
        ++stopped;
    });
    std::jthread x86_vcpu([&] {
        X86_SetEIP(x86_first.get(), pc);
        assert(X86_Run(x86_first.get(), 0, 0));
        assert(X86_GetEIP(x86_first.get()) == pc + 2);
        ++stopped;
    });
    Until([&] { return entered == 2; });
    assert(stopped == 0);
    for (unsigned i = 0; i < 9 && pool->Generation() == before; ++i) {
        const auto ticket = QueueSlab(*pool, i);
        if (!ticket)
            break;
        Until([&] { return ticket->GetStatus() != Status::Pending; });
    }
    Until([&] { return pool->Generation() != before && stopped == 2; });
#endif
}

} // namespace

int main() {
    FkTlbBootstrap();
    CheckGuestCaches();
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_JIT_X64 && !FIBERCPU_AARCH64_WASM_JIT
    CheckSharedArmLinks(false);
    CheckSharedArmLinks(true);
    CheckReadyOnlyArmFlush();
#endif
    CheckManyPublishers();
    CheckPartialReclamation();
    CheckFlushBarrier();
}
