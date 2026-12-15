#include "aarch64_engine.h"

#include <algorithm>
#include <atomic>
#include <cstdlib>
#include <cstring>
#include <limits>
#include "aarch64/aarch64.h"
#include "aarch64/baked.h"
#include "aarch64/dispatch.h"
#include "bindings.h"
#include "guest_round_stop.h"
#if FIBERCPU_BROWSER_SMP
#include "browser_host_control.h"
#endif
#include "mem/mmu_impl.h"
#include "runtime_options.h"
#include "state.h"
#include "worker_defer.h"
#if FIBERCPU_AARCH64_JIT
#include "jit/arm_direct_jit.h"
#if !FIBERCPU_AARCH64_WASM_JIT
#include "jit/native_jit_pool.h"
#endif
#endif

namespace fiberish {
namespace {
using aarch64::Access;
using aarch64::Vector128;

template <class T, bool Write>
bool Transfer(EmuState& engine, uint64_t address, void* bytes) {
    if constexpr (Write) {
        T value;
        std::memcpy(&value, bytes, sizeof value);
        return engine.mmu.write_arm_no_utlb<T>(address, value).has_value();
    } else {
        auto value = engine.mmu.read_arm_no_utlb<T>(address);
        if (!value) return false;
        std::memcpy(bytes, &*value, sizeof(T));
        return true;
    }
}

template <bool Write>
bool TransferBytes(EmuState& engine, uint64_t address, void* bytes, size_t size) {
    if (!mem::ArmAddressRangeValid(address, size)) return false;
    switch (size) {
        case 1:
            return Transfer<uint8_t, Write>(engine, address, bytes);
        case 2:
            return Transfer<uint16_t, Write>(engine, address, bytes);
        case 4:
            return Transfer<uint32_t, Write>(engine, address, bytes);
        case 8:
            return Transfer<uint64_t, Write>(engine, address, bytes);
        case 16:
            return Transfer<Vector128, Write>(engine, address, bytes);
        default: {
            if (size == 0 || size > 64) return false;
            // Validate every destination before a multi-register transfer can modify guest memory.
            const auto last = address + size - 1;
            if (mem::ArmPageTag(address) != mem::ArmPageTag(last)) {
                constexpr auto perm = Write ? mem::Property::Write : mem::Property::Read;
                if (!engine.mmu.resolve_arm_ptr(address, perm) || !engine.mmu.resolve_arm_ptr(last, perm)) return false;
            }
            auto* data = static_cast<uint8_t*>(bytes);
            uint32_t offset = 0;
            for (; offset + 16 <= size; offset += 16)
                if (!Transfer<Vector128, Write>(engine, address + offset, data + offset)) return false;
            for (; offset < size; ++offset)
                if (!Transfer<uint8_t, Write>(engine, address + offset, data + offset)) return false;
            return true;
        }
    }
}

bool Read(void* opaque, uint64_t address, void* dest, size_t size, Access access) {
    auto& engine = *static_cast<EmuState*>(opaque);
    if (access != Access::Execute) return TransferBytes<false>(engine, address, dest, size);
    if (!mem::ArmAddressRangeValid(address, size) || size != 4 || (address & 3)) return false;
    auto source = engine.mmu.translate_arm_exec(&engine, address);
    if (!source) return false;
    mem::ArmSharedLoad(dest, source, 4, address);
    return true;
}

inline void CopyFast(void* dest, const void* source, size_t size) {
    switch (size) {
        case 1:
            std::memcpy(dest, source, 1);
            break;
        case 2:
            std::memcpy(dest, source, 2);
            break;
        case 4:
            std::memcpy(dest, source, 4);
            break;
        case 8:
            std::memcpy(dest, source, 8);
            break;
        case 16:
            std::memcpy(dest, source, 16);
            break;
        case 32:
            std::memcpy(dest, source, 32);
            break;
        default:
            std::memcpy(dest, source, size);
            break;
    }
}

bool IsFastSpan(uint64_t address, size_t size) {
    return address < mem::ArmTaskSize && size && size <= 64 &&
           size <= aarch64::detail::PageBytes - (address & aarch64::detail::PageMask);
}

bool ReadFast(void* opaque, uint64_t address, void* dest, size_t size) {
    if (!IsFastSpan(address, size)) return false;
    auto& engine = *static_cast<EmuState*>(opaque);
    bool needs_atomic = false;
    const auto* source = engine.mmu.try_arm_cached_data_page<false>(address, &needs_atomic);
    if (!source) return false;
#if FIBERCPU_AARCH64_SMP
    if (needs_atomic)
        mem::ArmSharedLoad(dest, source, size, address);
    else
#endif
        CopyFast(dest, source, size);
    return true;
}

bool WriteFast(void* opaque, uint64_t address, const void* source, size_t size) {
    if (!IsFastSpan(address, size)) return false;
    auto& engine = *static_cast<EmuState*>(opaque);
    bool needs_atomic = false;
    auto* dest = engine.mmu.try_arm_cached_data_page<true>(address, &needs_atomic);
    if (!dest) return false;
#if FIBERCPU_AARCH64_SMP
    if (needs_atomic)
        mem::ArmSharedStore(dest, source, size, address);
    else
#endif
        CopyFast(dest, source, size);
    return true;
}

const uint8_t* ExecutablePage(void* opaque, uint64_t address) {
    auto& engine = *static_cast<EmuState*>(opaque);
    if (engine.mem_hook || engine.mmu.has_arm_mem_hook() || address >= mem::ArmTaskSize ||
        (address & aarch64::detail::PageMask))
        return nullptr;
    return reinterpret_cast<const uint8_t*>(engine.mmu.try_arm_executable_page(address));
}

aarch64::detail::BasicBlock* LookupCachedBlock(void* opaque, uint64_t pc, const uint8_t* executable) {
    if (!executable) executable = ExecutablePage(opaque, pc & ~aarch64::detail::PageMask);
    if (!executable) return nullptr;
    return static_cast<EmuState*>(opaque)->mmu.lookup_arm_block(pc, executable);
}

void* AllocateBlock(void* opaque, size_t size, uint64_t pc) {
    return static_cast<EmuState*>(opaque)->mmu.try_allocate_arm_block_bytes(size, pc);
}

void CacheBlock(void* opaque, aarch64::detail::BasicBlock* block) {
    auto& engine = *static_cast<EmuState*>(opaque);
    engine.mmu.cache_arm_block(block);
#if FIBERCPU_AARCH64_JIT
    InitializeArmDirectBlock(engine, *block);
#endif
}

bool Write(void* opaque, uint64_t address, const void* source, size_t size) {
    return TransferBytes<true>(*static_cast<EmuState*>(opaque), address, const_cast<void*>(source), size);
}

#if FIBERCPU_AARCH64_HOST_ATOMICS
void* ResolveAtomic(void* opaque, uint64_t address, bool read, bool write) {
    auto& engine = *static_cast<EmuState*>(opaque);
    const auto permission =
        (read ? mem::Property::Read : mem::Property::None) | (write ? mem::Property::Write : mem::Property::None);
    return engine.mmu.resolve_arm_ptr(address, permission).value_or(nullptr);
}

void TraceAtomic(void* opaque, uint64_t address, const void* data, size_t size, bool write) {
    static_cast<EmuState*>(opaque)->mmu.trace_arm_atomic(address, data, size, write);
}
#endif

uint64_t* ArmSlot(aarch64::State& cpu, int index) {
    if (index >= 0 && index < 31) return &cpu.x[index];
    switch (index) {
        case 31:
            return &cpu.sp;
        case 32:
            return &cpu.pc;
        case 33:
            return &cpu.tpidr_el0;
        case 38:
            return &cpu.tpidrro_el0;
        case 39:
            return &cpu.exclusive_address;
    }
    if (index >= 64 && index < 128) {
        auto& vec = cpu.v[(index - 64) / 2];
        return (index & 1) ? &vec.hi : &vec.lo;
    }
    return nullptr;
}

// An engine entry may end halfway through a block (budget, fault or debugger).
// Commit its retired prefix before control returns to the caller.
class ArmCapture {
    std::shared_ptr<ArmInstructionProfile> counts;
    std::vector<uint32_t> block;
    uint64_t next_pc = 0;

public:
    explicit ArmCapture(const std::shared_ptr<ArmInstructionProfile>& profile) : counts(profile) {
        block.reserve(aarch64::detail::BlockMax);
    }
    void FlushBlock() {
        if (block.empty()) return;
        std::lock_guard guard(counts->mutex);
        ++counts->blocks[block];
        auto start = block.begin();
        bool pair_start = false;
        for (auto it = start; it != block.end(); ++it) {
            const uint32_t word = *it;
            const bool baked = aarch64::CanBake(word);
            if (baked) {
                ++counts->words[word];
                if (pair_start) ++counts->pairs[(uint64_t{it[-1]} << 32) | word];
            }
            const auto kind = aarch64::detail::DecodeFields(word).kind;
            pair_start = kind >= aarch64::Kind::Address && kind <= aarch64::Kind::Multiply;
            if (!aarch64::CanFollowInBakedSequence(word) || it + 1 == block.end()) {
                const auto end = baked ? it + 1 : it;
                if (end - start >= 3) ++counts->sequences[std::vector<uint32_t>(start, end)];
                start = it + 1;
            }
        }
        block.clear();
    }

    static void Record(void* context, uint64_t pc, uint32_t word, bool can_follow) {
        auto& capture = *static_cast<ArmCapture*>(context);
        if (pc != capture.next_pc) capture.FlushBlock();
        capture.block.push_back(word);
        capture.next_pc = pc + 4;
        if (!can_follow || capture.block.size() == aarch64::detail::BlockMax ||
            (capture.next_pc & aarch64::detail::PageMask) == 0)
            capture.FlushBlock();
    }
};

#if FIBERCPU_AARCH64_SMP
struct ArmRoundPoll {
    EmuState& engine;
    const std::atomic<unsigned>* stop;
    unsigned stop_mask;
#if FIBERCPU_BROWSER_SMP
    uint32_t irq_sequence = stop ? BrowserInterruptSequence() : 0;
#endif
    const std::atomic<unsigned>* continuing = nullptr;
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
    const NativeJitPool* jit = nullptr;
#endif

    [[nodiscard]] bool InitialPeersFinished() const {
        return continuing && continuing->load(std::memory_order_relaxed) == 0;
    }

    [[nodiscard]] bool StopRequested() const {
#if FIBERCPU_BROWSER_SMP
        // Only the owner drains IRQ bits, after the barrier.
        if (irq_sequence != BrowserInterruptSequence()) {
            if (WorkerDeferActive(&engine)) engine.worker_deferral.browser_stop_pending = true;
            return true;
        }
#endif
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
        if (jit && jit->FlushRequested()) return true;
#endif
        return (stop->load(std::memory_order_relaxed) & stop_mask) != 0;
    }

    static aarch64::Stop Check(void* context) {
        const auto& poll = *static_cast<ArmRoundPoll*>(context);
        if (poll.engine.mmu.code_cache_flush_pending()) return aarch64::Stop::CooperativeCachePressure;
        if (poll.StopRequested() || poll.InitialPeersFinished()) return aarch64::Stop::CooperativePause;
        return aarch64::Stop::Continue;
    }
};
#endif
}  // namespace

#if FIBERCPU_AARCH64_BAKED
aarch64::detail::HandlerFunc FindBakedArmHandler(const aarch64::DecodedInstruction&, bool omit_nzcv);
aarch64::detail::HandlerFunc FindBakedArmPair(uint32_t first, uint32_t second, uint32_t dead);
decltype(aarch64::Profile::resolve_partial_pair) GetBakedArmPartialPairResolver();
aarch64::detail::HandlerFunc FindBakedArmSequence(const uint32_t* words, unsigned count, unsigned* matched,
                                                  uint32_t dead);
#if FIBERCPU_AARCH64_SMP
namespace baked_arm_shared {
aarch64::detail::HandlerFunc FindBakedArmHandler(const aarch64::DecodedInstruction&, bool omit_nzcv);
aarch64::detail::HandlerFunc FindBakedArmPair(uint32_t first, uint32_t second, uint32_t dead);
decltype(aarch64::Profile::resolve_partial_pair) GetBakedArmPartialPairResolver();
aarch64::detail::HandlerFunc FindBakedArmSequence(const uint32_t* words, unsigned count, unsigned* matched,
                                                  uint32_t dead);
}  // namespace baked_arm_shared
#endif
#endif

#if FIBERCPU_AARCH64_SMP && !FIBERCPU_BROWSER_SMP
static int ReadKernelWord(void* cpu, uint64_t address, uint32_t* word) {
    return static_cast<EmuState*>(cpu)->mmu.copy_arm_guest_no_fault<false>(address, word ? sizeof(*word) : 1, word);
}
#endif

template <bool Cooperative>
static int RunArmEngineImpl(EmuState& engine, uint64_t end_pc, uint64_t budget, bool step, bool block_budget,
                            bool shared_memory, [[maybe_unused]] const std::atomic<unsigned>* stop,
                            [[maybe_unused]] bool mixed_owner = false,
                            [[maybe_unused]] std::atomic<unsigned>* initial_lanes = nullptr,
                            [[maybe_unused]] uint64_t extra_limit = 0,
                            [[maybe_unused]] const AArch64_Kernel* kernel = nullptr) {
    if (!engine.arm) AArch64_Reset(&engine);
#if FIBERCPU_AARCH64_WASM_JIT
#if FIBERCPU_BROWSER_SMP
    if (!shared_memory)
#endif
        ArmWasmJitPoll();
#endif
    auto& cpu = *engine.arm;
    if (engine.worker_deferral.local_futex_resume) cpu.x[0] = 0;
    engine.status = EmuStatus::Running;
    engine.fault_vector = 0xff;
    engine.arm_fault_address = 0;
    RestartableMemoryFaultScope restartable(&engine);
#if !FIBERCPU_AARCH64_SMP
    if (!step) cpu.ClearExclusive();
#endif
#if FIBERCPU_AARCH64_JIT
    const bool shared_flat = ArmDirectSharedEnabled();
#if FIBERCPU_AARCH64_SMP
    const bool can_jit_memory = !shared_memory || shared_flat;
#else
    constexpr bool can_jit_memory = true;
#endif
    const bool jit_enabled = can_jit_memory && ArmDirectJitEnabled(engine);
#if FIBERCPU_AARCH64_WASM_JIT
    constexpr bool flat = false;
#else
    const bool flat = jit_enabled;
#endif
#else
    constexpr bool shared_flat = false;
    constexpr bool flat = false;
#endif
    aarch64::Memory memory{&engine,
                           Read,
                           Write,
                           ExecutablePage,
                           ReadFast,
                           WriteFast,
                           engine.mmu.arm_data_tlb(shared_memory, flat, shared_flat),
                           LookupCachedBlock,
                           AllocateBlock,
                           CacheBlock};
#if FIBERCPU_AARCH64_HOST_ATOMICS
    memory.resolve_atomic = ResolveAtomic;
    memory.trace_atomic = TraceAtomic;
#endif
#ifdef ENABLE_TLB_STATS
    memory.stats = &engine.mmu.stats;
    memory.dispatch_stats = &engine.mmu.dispatch_stats;
#endif
#if FIBERCPU_AARCH64_HOT_PROFILE
    memory.hot_profile = engine.arm_hot_profile.get();
    if (memory.hot_profile) memory.hot_profile->generation = engine.mmu.code_cache().generation;
#endif
    aarch64::Profile profile{};
#if FIBERCPU_AARCH64_SMP
    profile.shared_memory = shared_memory;
#endif
#if FIBERCPU_AARCH64_BAKED
    profile.resolve = FindBakedArmHandler;
    profile.resolve_pair = FindBakedArmPair;
    profile.resolve_partial_pair = GetBakedArmPartialPairResolver();
    profile.resolve_sequence = FindBakedArmSequence;
#endif
    const auto& options = engine.mmu.code_cache().run_options;
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
    const auto* jit = options ? options->native_jit.get() : nullptr;
    if (jit) memory.jit_references = jit->ReferenceBits();
#endif
    std::optional<ArmCapture> capture;
    if (options && options->arm_profile) {
        profile.context = &capture.emplace(options->arm_profile);
        profile.record = ArmCapture::Record;
    }
#if FIBERCPU_AARCH64_JIT
#if !FIBERCPU_AARCH64_WASM_JIT
    memory.retain_region_context = flat && ArmDirectRegionEnabled(engine);
#endif
#if FIBERCPU_AARCH64_SMP && FIBERCPU_AARCH64_LINKED_BLOCK_CACHE
    memory.shared_memory = shared_memory;
#endif
    memory.track_jit_entries = jit_enabled;
#if FIBERCPU_AARCH64_BLOCK_CACHE_PROFILE
    memory.track_jit_entries |= can_jit_memory && options && options->profile;
#endif
    if (memory.track_jit_entries) {
        memory.observe_hot_block = [](void* opaque, aarch64::detail::BasicBlock& block) {
            ObserveArmDirectHotBlock(*static_cast<EmuState*>(opaque), block);
        };
    }
#endif
#if FIBERCPU_AARCH64_SMP && FIBERCPU_AARCH64_BAKED
    if constexpr (Cooperative) {
#if FIBERCPU_AARCH64_JIT
        if (shared_memory && !memory.track_jit_entries) {
#else
        if (shared_memory) {
#endif
            profile.baked_shared_memory = true;
            profile.resolve = baked_arm_shared::FindBakedArmHandler;
            profile.resolve_pair = baked_arm_shared::FindBakedArmPair;
            profile.resolve_partial_pair = baked_arm_shared::GetBakedArmPartialPairResolver();
            profile.resolve_sequence = baked_arm_shared::FindBakedArmSequence;
        }
    }
#endif
#if FIBERCPU_AARCH64_JIT && FIBERCPU_AARCH64_BAKED
    if (jit_enabled && options && options->jit_mode == JitMode::Exact && !options->arm_profile) {
        enum class Baking { Full, NoSequences, NoFusions, None };
        static const auto baking = [] {
            const auto* value = std::getenv("FIBERCPU_ARM_FAST_BAKING");
            if (!value) {
#if FIBERCPU_AARCH64_JIT_X64 || FIBERCPU_AARCH64_WASM_JIT
                return Baking::Full;
#else
                return Baking::None;
#endif
            }
            if (std::strcmp(value, "no-sequences") == 0) return Baking::NoSequences;
            if (std::strcmp(value, "no-fusions") == 0) return Baking::NoFusions;
            if (std::strcmp(value, "none") == 0) return Baking::None;
            return Baking::Full;
        }();
        if (baking >= Baking::NoSequences) profile.resolve_sequence = nullptr;
        if (baking >= Baking::NoFusions) {
            profile.resolve_pair = nullptr;
            profile.resolve_partial_pair = nullptr;
        }
        if (baking == Baking::None) profile.resolve = nullptr;
    }
#endif
    uint64_t remaining = budget ? budget : UINT64_MAX;
#if FIBERCPU_AARCH64_SMP
    uint64_t remaining_round = remaining;
    auto checkpoint = kArmRoundCheckpoint;
    auto poll_interval = shared_memory ? kArmRoundPollInterval : kArmSoloUrgentPollInterval;
#if FIBERCPU_BROWSER_SMP
    if (browser_lane) {
        checkpoint = 32768;
        poll_interval = kArmSoloUrgentPollInterval;
    }
#endif
    unsigned stop_mask = kGuestRoundUrgentIngress;
    if constexpr (Cooperative) {
        // Keep the solo memory mode and dispatcher budget. Only a shared round
        // has periodic outer checkpoints for code publication and peers.
        if (shared_memory) remaining = std::min(remaining_round, checkpoint);
        if (!mixed_owner && (stop->load(std::memory_order_relaxed) & kGuestRoundServiceStop) == 0)
            stop_mask |= kGuestRoundServiceStop;
    }
    ArmRoundPoll round_poll{engine, stop, stop_mask};
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
    round_poll.jit = jit;
#endif
    const aarch64::CooperativePoll stop_poll{poll_interval, &round_poll, ArmRoundPoll::Check};
#endif
    while (engine.status == EmuStatus::Running && remaining && (!end_pc || cpu.pc != end_pc)) {
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
        if (jit) {
            if (!step && jit->FlushRequested()) break;
            engine.mmu.sync_native_jit_generation(jit->Generation());
            if (flat) PublishArmDirectBlocks(engine);
        }
#endif
        if (engine.mmu.code_cache_flush_pending()) {
            engine.status = EmuStatus::CachePressure;
            break;
        }
        const auto mode = block_budget ? aarch64::BudgetMode::Block : aarch64::BudgetMode::Exact;
#if FIBERCPU_AARCH64_TAIL_DISPATCH
        memory.indirect_targets = nullptr;
        if (!engine.mmu.has_arm_mem_hook() && !engine.mem_hook && !profile.record) {
            auto& targets = engine.mmu.code_cache().arm_indirect_targets;
            if (!targets) targets = std::make_unique<aarch64::detail::IndirectBranchCache>();
            memory.indirect_targets = targets.get();
        }
#endif
        auto result = [&] {
#if FIBERCPU_AARCH64_SMP
            if constexpr (Cooperative) return aarch64::RunCooperative(cpu, memory, remaining, profile, stop_poll);
#endif
            auto slice = end_pc ? 1 : remaining;
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
            // Keep the ordinary interactive slice intact. The cap also
            // gives unbounded API calls a chance to leave for a JIT flush.
            if (jit) slice = std::min<uint64_t>(slice, 250000);
#endif
            return aarch64::Run(cpu, memory, slice, profile, mode);
        }();
#if FIBERCPU_AARCH64_HOT_PROFILE
        if (memory.hot_profile) memory.hot_profile->retired += result.executed;
#endif
        WorkerAddConsumedWork(&engine, result.executed);
        remaining -= std::min(remaining, result.executed);
#if FIBERCPU_AARCH64_SMP
        if constexpr (Cooperative) {
            if (result.reason == aarch64::Stop::CooperativeCachePressure) {
                // An urgent flush is different from running out of space
                // while decoding. Do not retire a fallback instruction.
                engine.status = EmuStatus::CachePressure;
                break;
            }
            if (result.reason == aarch64::Stop::CooperativePause) break;
        }
#endif
        const bool cache_pressure = result.reason == aarch64::Stop::CachePressure;
        if (cache_pressure && remaining) {
            // As with x86's stack decoder, retire one instruction even when a single
            // block is larger than the configured budget.
            auto uncached = memory;
            uncached.executable_page = nullptr;
            result = aarch64::Run(cpu, uncached, 1, profile);
#if FIBERCPU_AARCH64_HOT_PROFILE
            if (memory.hot_profile) memory.hot_profile->retired += result.executed;
#endif
            WorkerAddConsumedWork(&engine, result.executed);
            remaining -= result.executed;
        }
        if (engine.status != EmuStatus::Running) break;
        switch (result.reason) {
            case aarch64::Stop::Syscall:
                cpu.ClearExclusive();
#if FIBERCPU_BROWSER_SMP
                if (browser_lane) {
                    auto& context = browser_lane->slice->kernel;
                    uint64_t value = 0;
                    const auto action = fk_browser_svc(&context, cpu.pc, cpu.x.data(), &value);
                    // A parked wait keeps the original arguments for signal restart.
                    if (action == ARM_KERNEL_RETURN || action == ARM_KERNEL_WAKE) cpu.x[0] = value;
                    if (action == ARM_KERNEL_RETURN) break;
                    // A handoff has already mutated the futex table. Never replay its SVC.
                    BrowserDefer(action == ARM_KERNEL_PARK || action == ARM_KERNEL_WAKE ? 3 : 1);
                    engine.status = EmuStatus::Yield;
                    if (WorkerDeferActive(&engine)) {
                        engine.worker_deferral.browser_service_pending = true;
                        if (action == ARM_KERNEL_FALLBACK) WorkerDeferInterrupt(&engine, 0x80);
                    }
                    break;
                }
#endif
#if FIBERCPU_AARCH64_SMP && !FIBERCPU_BROWSER_SMP
                if constexpr (Cooperative) {
                    if (kernel) {
                        uint64_t value = 0;
                        const int action = kernel->enter(kernel->task, kernel->futex, kernel->round, &engine,
                                                         ReadKernelWord, cpu.pc, cpu.x.data(), &value);
                        if (action != ARM_KERNEL_FALLBACK) {
                            // A parked WAIT needs the original registers for
                            // owner-side suspension and signal restart.
                            if (action != ARM_KERNEL_PARK) cpu.x[0] = value;
                            if (action != ARM_KERNEL_RETURN) engine.status = EmuStatus::Yield;
                            break;
                        }
                        // The host may change policy or task state. Re-enter
                        // Rust only after the next slice's eligibility check.
                        kernel = nullptr;
                    }
                }
#endif
                if (WorkerDeferActive(&engine)) {
                    // The consumed SVC has already advanced PC. Do not call
                    // managed syscall-frame or interrupt handlers on a worker.
                    WorkerDeferInterrupt(&engine, 0x80);
                    break;
                }
                if (engine.syscall_frame_handler) {
                    X86_SyscallFrame frame{};
                    frame.pc_after = cpu.pc;
                    std::copy_n(cpu.x.begin(), 6, frame.arguments);
                    frame.number = static_cast<uint32_t>(cpu.x[8]);
                    const bool handled =
                        engine.syscall_frame_handler(&engine, &frame, engine.syscall_frame_userdata) != 0;
                    if (!handled)
                        engine.status = EmuStatus::Fault;
                    else if (frame.flags & X86_SYSCALL_RESULT_VALID)
                        cpu.x[0] = frame.result;
                } else if (!engine.hooks.on_interrupt(&engine, 0x80)) {
                    engine.status = EmuStatus::Fault;
                }
                break;
            case aarch64::Stop::Budget:
                break;
            default:
                engine.arm_fault_address = result.address;
                engine.fault_addr = static_cast<uint32_t>(result.address);
                engine.fault_vector = result.reason == aarch64::Stop::Fault        ? 14
                                      : result.reason == aarch64::Stop::Alignment  ? 11
                                      : result.reason == aarch64::Stop::Breakpoint ? 3
                                                                                   : 6;
                engine.status = EmuStatus::Fault;
                if (WorkerDeferActive(&engine) && !engine.worker_deferral.fault_pending) {
                    const bool write = result.access == aarch64::Access::Write;
                    const bool execute = result.access == aarch64::Access::Execute;
                    const uint32_t access =
                        (write ? 1u : 0u) | (execute ? 2u : 0u) |
                        ((execute || (engine.can_restart_memory_fault && !engine.mmu.has_arm_mem_hook())) ? 4u : 0u);
                    WorkerDeferFault(&engine, access, result.address);
                }
                break;
        }
        if (cache_pressure && engine.status == EmuStatus::Running && (!end_pc || cpu.pc != end_pc))
            engine.status = EmuStatus::CachePressure;
#if FIBERCPU_AARCH64_SMP
        if constexpr (Cooperative) {
            // The SVC has advanced PC and its handler has committed the
            // return value. Complete owner-only or fault exits as usual.
            if (engine.status == EmuStatus::Running && result.reason == aarch64::Stop::Syscall &&
                (round_poll.StopRequested() || round_poll.InitialPeersFinished()))
                break;
            if (shared_memory && !remaining && engine.status == EmuStatus::Running) {
#if FIBERCPU_BROWSER_SMP
                if (browser_lane && browser_lane->Expired()) break;
#endif
                // Preserve the earlier per-chunk budget and block overshoot.
                remaining_round -= std::min(remaining_round, checkpoint);
                if (stop->load(std::memory_order_relaxed) || round_poll.InitialPeersFinished()) break;
                if (!remaining_round) {
                    if (!initial_lanes || round_poll.continuing) break;
                    // A finished lane can use otherwise idle time while a peer
                    // still owes its original budget. The last such peer ends these continuations.
                    // The scheduler still joins every lane before mutating mappings.
                    if (initial_lanes->fetch_sub(1, std::memory_order_relaxed) == 1) break;
                    remaining_round = extra_limit ? extra_limit : budget;
                    if (!remaining_round || initial_lanes->load(std::memory_order_relaxed) == 0) break;
                    round_poll.continuing = initial_lanes;
                }
                round_poll.stop_mask |= kGuestRoundServiceStop;
                if (capture) capture->FlushBlock();
                remaining = std::min(remaining_round, checkpoint);
            }
        }
#endif
    }
    if (capture) capture->FlushBlock();
    if (!step && engine.status == EmuStatus::Running) engine.status = EmuStatus::Stopped;
    return step ? static_cast<int>(engine.status) : 1;
}

int RunArmEngine(EmuState& engine, uint64_t end_pc, uint64_t budget, bool step, bool block_budget, bool shared_memory) {
    return RunArmEngineImpl<false>(engine, end_pc, budget, step, block_budget, shared_memory, nullptr);
}

#if FIBERCPU_AARCH64_SMP
int RunCooperativeArmRound(EmuState& state, uint64_t budget, bool shared_memory, const std::atomic<unsigned>& stop,
                           bool mixed_owner, std::atomic<unsigned>* initial_lanes, uint64_t extra_limit,
                           const AArch64_Kernel* kernel) {
    // An owner service stop can arrive while mixed ARM lanes are entering.
    // Keep their first outer checkpoint for that stop. Urgent host ingress
    // uses the first short poll regardless of when the request arrived.
    return RunArmEngineImpl<true>(state, 0, budget, false, true, shared_memory, &stop, mixed_owner, initial_lanes,
                                  extra_limit, kernel);
}
#endif
}  // namespace fiberish

int AArch64_PollWasmJit() {
#if FIBERCPU_AARCH64_WASM_JIT
    fiberish::ArmWasmJitPoll();
    return fiberish::ArmWasmJitNeedsEventLoop() ? 1 : 0;
#else
    return 0;
#endif
}

int AArch64_DumpHotProfile(EmuState* state, char* buffer, size_t capacity) {
#if FIBERCPU_AARCH64_HOT_PROFILE
    if (!state || !buffer || !capacity) return -1;
    if (!state->arm_hot_profile) state->arm_hot_profile = std::make_shared<fiberish::aarch64::HotProfile>();
    auto& p = *state->arm_hot_profile;
    ++p.epoch;
    std::string output;
    const auto field = [&](const char* name, uint64_t value) {
        output += name;
        output += '=';
        output += std::to_string(value);
        output += ' ';
    };
    field("retired", p.retired);
    field("entries", p.entries);
    field("jit_entries", p.jit_entries);
    field("decode_hits", p.decode_hits);
    field("decode_misses", p.decode_misses);
    field("decode_timing_samples", p.decode_timing_samples);
    field("decode_sample_ns", p.decode_sample_ns);
    field("eligible", p.eligible_blocks);
    field("ineligible", p.ineligible_blocks);
    field("attempts", p.attempts);
    field("empty", p.empty);
    field("denied", p.denied);
    field("installs", p.installs);
    field("install_failure", p.install_failure);
    field("bytes", p.bytes);
    field("build_ns", p.build_ns);
    field("denied_build_ns", p.denied_build_ns);
    field("install_ns", p.install_ns);
    const auto array = [&](const char* name, const auto& counts) {
        output += name;
        output += '=';
        for (unsigned i = 0; i < counts.size(); ++i) {
            if (!counts[i]) continue;
            output += std::to_string(i);
            output += ':';
            output += std::to_string(counts[i]);
            output += ',';
        }
        output += ' ';
    };
    array("first_samples", p.first_samples);
    array("jit_first_samples", p.jit_first_samples);
    array("ineligible_kinds", p.ineligible);
    array("stops", p.stops);
    array("empty_stops", p.empty_stops);
    array("unsupported_prefix", p.unsupported_prefix);
    auto samples = p.blocks;
    std::ranges::sort(samples, [](const auto& a, const auto& b) { return a.count - a.error > b.count - b.error; });
    output += "hot_blocks=";
    for (unsigned i = 0; i < 12 && samples[i].count; ++i) {
        const auto& s = samples[i];
        // decimal PC/hash, estimate/lower bound, observed intervals, cache generations
        for (uint64_t value :
             {s.pc, s.hash, s.count, s.count - s.error, uint64_t(s.epochs), s.first_generation, s.last_generation}) {
            output += std::to_string(value);
            output += ':';
        }
        output += ',';
    }
    output += ' ';
#if FIBERCPU_AARCH64_WASM_JIT
    output += fiberish::ArmWasmGlobalProfile();
#endif
    if (output.size() >= capacity) return -1;
    std::memcpy(buffer, output.data(), output.size());
    buffer[output.size()] = 0;
    return int(output.size());
#else
    (void)state;
    (void)buffer;
    (void)capacity;
    return -1;
#endif
}

void AArch64_Reset(EmuState* state) {
    state->mmu.enable_arm_address_space();
    if (!state->arm)
        state->arm = std::make_shared<fiberish::aarch64::State>();
    else {
        auto* frame = state->arm->active_run;
        *state->arm = {};
        state->arm->active_run = frame;
    }
}

uint32_t AArch64_ReadSyscall(EmuState* state, uint64_t* arguments) {
    if (!state->arm) {
        std::fill_n(arguments, 6, uint64_t{0});
        return 0;
    }
    std::copy_n(state->arm->x.begin(), 6, arguments);
    return static_cast<uint32_t>(state->arm->x[8]);
}

uint64_t AArch64_RegRead(EmuState* state, int index) {
    if (index == 37) return state->arm_fault_address;
    if (!state->arm) return 0;
    auto& cpu = *state->arm;
    if (auto slot = fiberish::ArmSlot(cpu, index)) return *slot;
    switch (index) {
        case 34:
            return cpu.nzcv;
        case 35:
            return cpu.fpcr;
        case 36:
            return cpu.fpsr;
        case 40:
            return cpu.exclusive_size;
        case 41:
        case 42: {
            uint64_t value;
            std::memcpy(&value, cpu.exclusive_value.data() + (index - 41) * 8, 8);
            return value;
        }
        default:
            return 0;
    }
}

void AArch64_RegWrite(EmuState* state, int index, uint64_t value) {
    if (!state->arm) AArch64_Reset(state);
    auto& cpu = *state->arm;
    if (auto slot = fiberish::ArmSlot(cpu, index))
        *slot = value;
    else if (index == 34)
        cpu.nzcv = value & 0xf0000000;
    else if (index == 35)
        cpu.fpcr = static_cast<uint32_t>(value);
    else if (index == 36)
        cpu.fpsr = static_cast<uint32_t>(value);
    else if (index == 40)
        cpu.exclusive_size = static_cast<uint8_t>(value);
    else if (index == 41 || index == 42)
        std::memcpy(cpu.exclusive_value.data() + (index - 41) * 8, &value, 8);
}
