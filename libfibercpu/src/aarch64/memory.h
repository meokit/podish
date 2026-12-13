#pragma once

#include <algorithm>
#include <atomic>
#include <cstring>

#include "aarch64/dispatch.h"
#include "aarch64/integer.h"
#include "mem/arm_shared_memory.h"
#include "mem/tlb.h"

namespace fiberish::aarch64::detail {

template <class T, bool atomic = false>
inline T ReadLittle(const void* data) {
    T value;
    if constexpr (atomic) {
        value = std::atomic_ref<T>(*const_cast<T*>(static_cast<const T*>(data))).load(std::memory_order_relaxed);
    } else {
        std::memcpy(&value, data, sizeof(value));
    }
    if constexpr (std::endian::native == std::endian::big) value = std::byteswap(value);
    return value;
}

template <class T, bool atomic = false>
inline void WriteLittle(void* data, T value) {
    if constexpr (std::endian::native == std::endian::big) value = std::byteswap(value);
    if constexpr (atomic)
        std::atomic_ref<T>(*static_cast<T*>(data)).store(value, std::memory_order_relaxed);
    else
        std::memcpy(data, &value, sizeof(value));
}

constexpr StepResult Fault(uint64_t address, Access access) { return {Stop::Fault, access, 0, address}; }

constexpr StepResult Alignment(uint64_t address, Access access) { return {Stop::Alignment, access, 0, address}; }

constexpr StepResult Undefined(uint64_t pc) { return {Stop::Undefined, Access::Execute, 0, pc}; }

// Linux enables top-byte ignore for EL0 data accesses. The guest address-space
// check still applies to all remaining bits.
constexpr uint64_t UntagDataAddress(uint64_t address) { return SignExtend(address & Ones(56), 56); }

inline bool ReadMemory(const Memory& memory, uint64_t address, void* data, size_t bytes, Access access = Access::Read) {
    if (access != Access::Execute) address = UntagDataAddress(address);
    return mem::ArmAddressRangeValid(address, bytes) && memory.read &&
           memory.read(memory.context, address, data, bytes, access);
}

inline void ClearOverlappingExclusive(State& state, uint64_t address, size_t bytes) {
    if (state.exclusive_size != 0) [[unlikely]] {
        if (address - state.exclusive_address < state.exclusive_size || state.exclusive_address - address < bytes)
            state.ClearExclusive();
    }
}

inline bool WriteMemory(State& state, const Memory& memory, uint64_t address, const void* data, size_t bytes) {
    address = UntagDataAddress(address);
    if (!mem::ArmAddressRangeValid(address, bytes) || !memory.write ||
        !memory.write(memory.context, address, data, bytes))
        return false;
    ClearOverlappingExclusive(state, address, bytes);
    return true;
}

template <bool atomic>
inline uint64_t ReadTransferElement(const uint8_t* data, unsigned width) {
    switch (width) {
        case 8:
            return ReadLittle<uint8_t, atomic>(data);
        case 16:
            return ReadLittle<uint16_t, atomic>(data);
        case 32:
            return ReadLittle<uint32_t, atomic>(data);
        default:
            return ReadLittle<uint64_t, atomic>(data);
    }
}

inline uint64_t ReadElement(const uint8_t* data, unsigned width) { return ReadTransferElement<false>(data, width); }

template <bool atomic>
inline void WriteTransferElement(uint8_t* data, unsigned width, uint64_t value) {
    switch (width) {
        case 8:
            WriteLittle<uint8_t, atomic>(data, uint8_t(value));
            break;
        case 16:
            WriteLittle<uint16_t, atomic>(data, uint16_t(value));
            break;
        case 32:
            WriteLittle<uint32_t, atomic>(data, uint32_t(value));
            break;
        default:
            WriteLittle<uint64_t, atomic>(data, value);
            break;
    }
}

inline void WriteElement(uint8_t* data, unsigned width, uint64_t value) {
    WriteTransferElement<false>(data, width, value);
}

template <bool hot>
FIBERCPU_FORCE_INLINE uint64_t ReadTransferRegister(const State& state, unsigned reg, bool use_sp,
                                                    [[maybe_unused]] const HotRegisters* pinned) {
    if constexpr (hot) return pinned->Read(reg, 64, use_sp);
    return ReadRegister(state, reg, 64, use_sp);
}

template <bool hot>
FIBERCPU_FORCE_INLINE void WriteTransferRegister(State& state, unsigned reg, unsigned width, uint64_t value,
                                                 bool use_sp, [[maybe_unused]] const HotRegisters* pinned) {
    if constexpr (hot) {
        pinned->Write(reg, width, value, use_sp);
        return;
    }
    WriteRegister(state, reg, width, value, use_sp);
}

template <bool hot = false, bool atomic = false>
FIBERCPU_FORCE_INLINE void StoreRegister(const State& state, uint8_t* data, unsigned reg, unsigned width, bool vector,
                                         const HotRegisters* pinned = nullptr) {
    if (vector) {
        WriteTransferElement<atomic>(data, width, state.v[reg].lo);
        if (width == 128) WriteLittle<uint64_t, atomic>(data + 8, state.v[reg].hi);
    } else {
        WriteTransferElement<atomic>(data, width, ReadTransferRegister<hot>(state, reg, false, pinned));
    }
}

enum class TlbAccess { Any, Direct, SharedNative, SharedNativeScalar };

template <bool write, bool full_tlb_tag = false, TlbAccess access = TlbAccess::Any>
FIBERCPU_FORCE_INLINE bool ProbeDataTlb([[maybe_unused]] const State& state, uint64_t address, unsigned size,
                                        const mem::SoftTlb* data_tlb A64_UTLB_REF_PARAMS, uint8_t*& data,
                                        [[maybe_unused]] bool* shared_memory = nullptr) {
#ifdef ENABLE_TLB_STATS
    auto* stats = state.active_run ? state.active_run->memory.stats : nullptr;
    if (stats) ++(write ? stats->total_writes : stats->total_reads);
#endif
    constexpr bool shared_native = access == TlbAccess::SharedNative || access == TlbAccess::SharedNativeScalar;
    constexpr bool full_address_tag = full_tlb_tag && !shared_native;
    const bool valid_address = [&] {
        if constexpr (access == TlbAccess::SharedNativeScalar) {
            // A single-register transfer (integer or SIMD) is at most 16
            // bytes. With its power-of-two width, alignment prevents a page crossing.
            return (address & (~(mem::ArmTaskSize - 1) | (size - 1))) == 0;
        } else {
            return (full_address_tag || address < mem::ArmTaskSize) && (address & PageMask) <= PageBytes - size;
        }
    }();
    if (valid_address) [[likely]] {
        const auto tag = mem::ArmPageTag(address);
        const auto matches = [&](uint32_t encoded) {
            if constexpr (shared_native) return encoded == (tag | mem::ArmSharedAccessBit);
            const auto stored = access == TlbAccess::Direct ? encoded : mem::ArmTlbPageTag(encoded);
            if constexpr (full_tlb_tag) {
                static_assert(((mem::ArmTaskSize - 1) >> mem::PAGE_SHIFT) <= INT32_MAX);
                static_assert(mem::PAGE_SHIFT > 0 && mem::kInvalidMicroTlbTag == UINT32_MAX);
                // A valid cached VPN sign-extends with zeros. The empty tag
                // sign-extends with ones, outside the range of any shifted address.
                return uint64_t(int64_t(int32_t(stored))) == (address >> mem::PAGE_SHIFT);
            } else {
                return stored == tag;
            }
        };
#if FIBERCPU_AARCH64_MICRO_TLB
        const auto cached = write ? uint32_t(utlb_tags >> 32) : uint32_t(utlb_tags);
        if (matches(cached)) [[likely]] {
#ifdef ENABLE_TLB_STATS
            if (stats) ++(write ? stats->l1_write_hits : stats->l1_read_hits);
#endif
            data = reinterpret_cast<uint8_t*>(utlb_addend + static_cast<uintptr_t>(address));
#if FIBERCPU_AARCH64_SMP
            if (shared_memory) *shared_memory = mem::ArmSharedAccess(cached);
#endif
            return true;
        }
#endif
        const auto index = tag & mem::TLB_INDEX_MASK;
        const auto entry = (write ? data_tlb->write_tlb : data_tlb->read_tlb)[index];
        const auto cached_tag = write ? entry.WriteTag() : entry.ReadTag();
        if (matches(cached_tag)) [[likely]] {
#ifdef ENABLE_TLB_STATS
            if (stats) ++(write ? stats->l2_write_hits : stats->l2_read_hits);
#endif
#if FIBERCPU_AARCH64_MICRO_TLB
            utlb_tags = entry.tags;
            utlb_addend = entry.addend;
#endif
            data = reinterpret_cast<uint8_t*>(entry.addend + static_cast<uintptr_t>(address));
#if FIBERCPU_AARCH64_SMP
            if (shared_memory) *shared_memory = mem::ArmSharedAccess(cached_tag);
#endif
            return true;
        }
    }
#ifdef ENABLE_TLB_STATS
    if (stats) ++(write ? stats->write_misses : stats->read_misses);
#endif
    return false;
}

template <bool hot = false, bool atomic = false>
FIBERCPU_FORCE_INLINE void LoadRegister(State& state, const uint8_t* data, unsigned reg, unsigned width, bool vector,
                                        unsigned operation, const HotRegisters* pinned = nullptr) {
    auto value = ReadTransferElement<atomic>(data, width);
    if (vector) {
        state.v[reg] = {value, width == 128 ? ReadLittle<uint64_t, atomic>(data + 8) : 0};
    } else {
        if (operation == LoadSigned64 || operation == LoadSigned32) value = SignExtend(value, width);
        WriteTransferRegister<hot>(state, reg, operation == LoadSigned32 ? 32 : 64, value, false, pinned);
    }
}

enum class TransferMode { Direct, SharedFast, SharedReplay };

#if FIBERCPU_AARCH64_SMP
template <bool pair, bool touches_pin>
#if defined(_MSC_VER)
__declspec(noinline)
#else
[[gnu::noinline]]
#endif
bool ProbeSharedTransfer(State& state, const DecodedInstruction& op, uint64_t address, unsigned width,
                         unsigned operation, bool vector, const mem::SoftTlb* data_tlb A64_UTLB_REF_PARAMS,
                         const HotRegisters* pinned) {
    const auto bytes = width / 8;
    const auto size = bytes * (pair ? 2 : 1);
    std::array<uint8_t, pair ? 32 : 16> storage;
    auto* data = storage.data();
    uint8_t* host = nullptr;
    if (operation == Store) {
        if (!ProbeDataTlb<true>(state, address, size, data_tlb A64_UTLB_ARGS, host)) return false;
        StoreRegister<touches_pin>(state, data, op.rd, width, vector, pinned);
        if constexpr (pair) StoreRegister<touches_pin>(state, data + bytes, op.ra, width, vector, pinned);
        mem::ArmSharedStore(host, data, size, address);
        ClearOverlappingExclusive(state, address, size);
    } else {
        if (!ProbeDataTlb<false>(state, address, size, data_tlb A64_UTLB_ARGS, host)) return false;
        mem::ArmSharedLoad(data, host, size, address);
        LoadRegister<touches_pin>(state, data, op.rd, width, vector, operation, pinned);
        if constexpr (pair) LoadRegister<touches_pin>(state, data + bytes, op.ra, width, vector, operation, pinned);
    }
    return true;
}
#endif

template <Kind kind, unsigned fixed_width, int fixed_operation, int fixed_mode, int fixed_shift, int fixed_vector,
          bool probe_only, bool touches_pin = probe_only, bool full_tlb_tag = false,
          TransferMode transfer = TransferMode::Direct>
FIBERCPU_FORCE_INLINE StepResult LoadStoreTransfer(State& state, const DecodedInstruction& op, uint64_t literal_address,
                                                   const mem::SoftTlb* data_tlb A64_UTLB_REF_PARAMS,
                                                   const Memory* memory, const HotRegisters* pinned) {
    const unsigned width = fixed_width == 0 ? op.width : fixed_width;
    const unsigned operation = fixed_operation < 0 ? op.operation : fixed_operation;
    const unsigned mode = fixed_mode < 0 ? op.mode : fixed_mode;
    const unsigned shift = fixed_shift < 0 ? op.shift : fixed_shift;
    constexpr bool pair = kind == Kind::LoadStorePair;
    constexpr bool literal = kind == Kind::LoadLiteral;
    constexpr bool atomic = transfer == TransferMode::SharedFast;
    const bool vector = fixed_vector < 0 ? Field(op.word, 26, 1) != 0 : fixed_vector != 0;
    const auto bytes = width / 8;
    const auto access = operation == Store ? Access::Write : Access::Read;
    uint64_t address;
    uint64_t writeback = 0;
    bool update_base = false;

    if constexpr (literal) {
        address = literal_address;
    } else {
        const auto base = ReadTransferRegister<touches_pin>(state, op.rn, true, pinned);
        if (op.rn == 31 && (base & 15)) return Alignment(base, access);
        if constexpr (kind == Kind::LoadStoreRegister) {
            const auto index = ReadTransferRegister<touches_pin>(state, op.rm, false, pinned);
            address = base + Extend(index, mode, shift, 64);
        } else {
            update_base = mode == PostIndex || mode == PreIndex;
            writeback = base + op.immediate;
            address = mode == PostIndex ? base : writeback;
        }
    }
    if (operation == Prefetch) return {};

    // A tagged address misses the data TLB and JIT fast paths and replays here.
    // Keep the original register value for pre- and post-index writeback.
    if constexpr (!probe_only) address = UntagDataAddress(address);

    const auto size = bytes * (pair ? 2 : 1);
#if FIBERCPU_AARCH64_SMP
    [[maybe_unused]] const auto shared_transfer = [&] {
        if (!ProbeSharedTransfer<pair, touches_pin>(state, op, address, width, operation, vector,
                                                    data_tlb A64_UTLB_ARGS, pinned))
            return StepResult{Stop::Replay};
        if (update_base) WriteTransferRegister<touches_pin>(state, op.rn, 64, writeback, true, pinned);
        return StepResult{};
    };
    if constexpr (transfer == TransferMode::SharedReplay) return shared_transfer();
#endif

    bool refetch = false;
    std::array<uint8_t, pair ? 32 : 16> storage;
    // A SharedFast probe supplies its host pointer on every hit and returns
    // on a miss. A stack-buffer input makes LLVM weaken the atomic alignment
    // before it simplifies away the unreachable uses of that input.
    auto* data = probe_only && atomic ? nullptr : storage.data();
    if constexpr (probe_only) {
        constexpr auto tlb_access =
            atomic ? (pair ? TlbAccess::SharedNative : TlbAccess::SharedNativeScalar) : TlbAccess::Direct;
        const bool hit =
            operation == Store
                ? ProbeDataTlb<true, full_tlb_tag, tlb_access>(state, address, size, data_tlb A64_UTLB_ARGS, data)
                : ProbeDataTlb<false, full_tlb_tag, tlb_access>(state, address, size, data_tlb A64_UTLB_ARGS, data);
        if (!hit) [[unlikely]]
            return {Stop::Replay};
#if FIBERCPU_AARCH64_SMP
        if constexpr (atomic && pair) {
            if (address & (bytes - 1)) [[unlikely]]
                return {Stop::Replay};
        }
#endif
    }
    if (operation == Store) {
#if defined(__has_builtin)
#if __has_builtin(__builtin_assume_separate_storage)
        if constexpr (probe_only) __builtin_assume_separate_storage(&state, data);
#endif
#endif
        StoreRegister<touches_pin, atomic>(state, data, op.rd, width, vector, pinned);
        if constexpr (pair) StoreRegister<touches_pin, atomic>(state, data + bytes, op.ra, width, vector, pinned);
        if constexpr (!probe_only) {
            refetch = !mem::ArmAddressRangeValid(address, size) || !memory->write_fast ||
                      !memory->write_fast(memory->context, address, data, size);
            if (refetch && !WriteMemory(state, *memory, address, data, size)) return Fault(address, access);
        }
        ClearOverlappingExclusive(state, address, size);
    } else {
        if constexpr (!probe_only) {
            refetch = !mem::ArmAddressRangeValid(address, size) || !memory->read_fast ||
                      !memory->read_fast(memory->context, address, data, size);
            if (refetch && !ReadMemory(*memory, address, data, size)) return Fault(address, access);
        }
        LoadRegister<touches_pin, atomic>(state, data, op.rd, width, vector, operation, pinned);
        if constexpr (pair)
            LoadRegister<touches_pin, atomic>(state, data + bytes, op.ra, width, vector, operation, pinned);
    }
    if (update_base) WriteTransferRegister<touches_pin>(state, op.rn, 64, writeback, true, pinned);
    return refetch ? StepResult{Stop::Refetch} : StepResult{};
}

template <Kind kind, unsigned width = 0, int operation = -1, int mode = -1, int shift = -1, int vector = -1>
FIBERCPU_FORCE_INLINE StepResult LoadStore(State& state, const Memory& memory, const DecodedInstruction& op) {
    const auto literal_address = kind == Kind::LoadLiteral ? state.pc + op.immediate : 0;
#if FIBERCPU_AARCH64_MICRO_TLB
    uint64_t utlb_tags = mem::InvalidMicroTlbAbiTags();
    uintptr_t utlb_addend = 0;
#endif
    return LoadStoreTransfer<kind, width, operation, mode, shift, vector, false>(
        state, op, literal_address, nullptr A64_UTLB_ARGS, &memory, nullptr);
}

// Only a TLB hit can change guest state. A miss replays the current member.
template <Kind kind, unsigned width = 0, int operation = -1, int mode = -1, int shift = -1, int vector = -1,
          bool TouchesPin = true, bool FullTlbTag = false, TransferMode transfer = TransferMode::Direct>
FIBERCPU_FORCE_INLINE bool ProbeLoadStore(State& state, const DecodedInstruction& op, uint64_t literal_address,
                                          const mem::SoftTlb* data_tlb A64_UTLB_REF_PARAMS A64_HOT_PIN_REF) {
    if constexpr (TouchesPin) {
        const HotRegisters pins{state A64_HANDLER_PIN_ARGS};
        return LoadStoreTransfer<kind, width, operation, mode, shift, vector, true, true, FullTlbTag, transfer>(
                   state, op, literal_address, data_tlb A64_UTLB_ARGS, nullptr, &pins)
                   .reason == Stop::Continue;
    } else {
        return LoadStoreTransfer<kind, width, operation, mode, shift, vector, true, false, FullTlbTag, transfer>(
                   state, op, literal_address, data_tlb A64_UTLB_ARGS, nullptr, nullptr)
                   .reason == Stop::Continue;
    }
}

inline void AcquireFence() { std::atomic_thread_fence(std::memory_order_acquire); }
inline void ReleaseFence() { std::atomic_thread_fence(std::memory_order_release); }

struct CallbackTransfers {
    State& state;
    const Memory& memory;

    bool Read(uint64_t address, void* dest, unsigned size) const { return ReadMemory(memory, address, dest, size); }

    bool Write(uint64_t address, const void* src, unsigned size) const {
        return WriteMemory(state, memory, address, src, size);
    }
};

#if FIBERCPU_AARCH64_HOST_ATOMICS
struct HostAtomicTransfers {
    State& state;
    const void* read;
    void* write;
    const Memory* callbacks = nullptr;

    void Trace(uint64_t address, const void* bytes, unsigned size, bool is_write) const {
        if (callbacks && callbacks->trace_atomic)
            callbacks->trace_atomic(callbacks->context, address, bytes, size, is_write);
    }

    bool Read(uint64_t address, void* dest, unsigned size) const {
        mem::ArmAtomicLoad(dest, read, size, address);
        Trace(address, dest, size, false);
        return true;
    }

    bool Write(uint64_t address, const void* source, unsigned size) const {
        mem::ArmAtomicStore(write, source, size, address);
        ClearOverlappingExclusive(state, address, size);
        Trace(address, source, size, true);
        return true;
    }

    bool CompareExchange(uint64_t address, void* expected, const void* desired, unsigned size) const {
        const bool exchanged = mem::FiberArmAtomicCompareExchange(write, expected, desired, size, address);
        if (exchanged) ClearOverlappingExclusive(state, address, size);
        return exchanged;
    }
};

template <class Transfers>
constexpr bool HasCompareExchange = requires(const Transfers& memory, uint64_t address, void* data, unsigned size) {
    memory.CompareExchange(address, data, data, size);
};
#endif

template <class Registers, class Transfers>
inline StepResult ExclusiveMemoryOp(State& state, const DecodedInstruction& op, uint64_t address,
                                    const Registers& registers, const Transfers& memory) {
    const bool cas = op.mode == CompareSwap || op.mode == CompareSwapPair;
    const bool pair = op.mode == ExclusivePair || op.mode == CompareSwapPair;
    const auto bytes = op.width / 8;
    const unsigned total = bytes * (pair ? 2 : 1);
    const auto access = cas || op.operation == Store ? Access::Write : Access::Read;
    if ((op.rn == 31 && (address & 15)) || (address & (total - 1))) return Alignment(address, access);

    std::array<uint8_t, 16> data;
    if (cas) {
        if (Field(op.word, 15, 1)) ReleaseFence();
        uint64_t actual;
        uint64_t actual2 = 0;
#if FIBERCPU_AARCH64_HOST_ATOMICS
        if constexpr (HasCompareExchange<Transfers>) {
            std::array<uint8_t, 16> desired;
            WriteElement(data.data(), op.width, registers.Read(op.rm, op.width));
            WriteElement(desired.data(), op.width, registers.Read(op.rd, op.width));
            if (pair) {
                WriteElement(data.data() + bytes, op.width, registers.Read(op.rm + 1, op.width));
                WriteElement(desired.data() + bytes, op.width, registers.Read(op.rd + 1, op.width));
            }
            const bool exchanged = memory.CompareExchange(address, data.data(), desired.data(), total);
            actual = ReadElement(data.data(), op.width);
            if (pair) actual2 = ReadElement(data.data() + bytes, op.width);
            memory.Trace(address, data.data(), total, false);
            if (exchanged) memory.Trace(address, desired.data(), total, true);
        } else
#endif
        {
            if (!memory.Read(address, data.data(), total)) return Fault(address, access);
            const auto expected = registers.Read(op.rm, op.width);
            const auto expected2 = pair ? registers.Read(op.rm + 1, op.width) : 0;
            actual = ReadElement(data.data(), op.width);
            if (pair) actual2 = ReadElement(data.data() + bytes, op.width);
            if (expected == actual && expected2 == actual2) {
                WriteElement(data.data(), op.width, registers.Read(op.rd, op.width));
                if (pair) WriteElement(data.data() + bytes, op.width, registers.Read(op.rd + 1, op.width));
                if (!memory.Write(address, data.data(), total)) return Fault(address, access);
            }
        }
        registers.Write(op.rm, 64, actual);
        if (pair) registers.Write(op.rm + 1, 64, actual2);
        if (Field(op.word, 22, 1)) AcquireFence();
        return {};
    }

    const bool exclusive = op.mode == Exclusive || op.mode == ExclusivePair;
    const bool ordered = Field(op.word, 15, 1) || op.mode == Acquire;
    if (op.operation == Load) {
        if (pair && op.rd == op.ra) return Undefined(state.pc);
        if (!memory.Read(address, data.data(), total)) return Fault(address, access);
        if (exclusive) {
            state.exclusive_address = address;
            state.exclusive_size = total;
            std::copy_n(data.data(), total, state.exclusive_value.data());
        }
        if (ordered) AcquireFence();
        registers.Write(op.rd, 64, ReadElement(data.data(), op.width));
        if (pair) registers.Write(op.ra, 64, ReadElement(data.data() + bytes, op.width));
        return {};
    }

    if (exclusive) {
        if ((op.rm != 31 && (op.rm == op.rd || (pair && op.rm == op.ra))) || (op.rn != 31 && op.rm == op.rn))
            return Undefined(state.pc);
        const bool match = state.exclusive_size == total && state.exclusive_address == address;
        state.ClearExclusive();
        if (!match) {
            registers.Write(op.rm, 32, 1);
            return {};
        }
#if FIBERCPU_AARCH64_HOST_ATOMICS
        if constexpr (HasCompareExchange<Transfers>) {
            if (ordered) ReleaseFence();
            auto expected = state.exclusive_value;
            WriteElement(data.data(), op.width, registers.Read(op.rd, op.width));
            if (pair) WriteElement(data.data() + bytes, op.width, registers.Read(op.ra, op.width));
            // A value-based monitor, as in QEMU's AArch64 TCG, detects changed
            // values but allows a remote change followed by restoration (ABA).
            // Re-establish acquire ordering on success so a matching ABA cannot
            // bypass a preceding LDAXR/LDAXP or barrier before a critical section.
            const bool exchanged = memory.CompareExchange(address, expected.data(), data.data(), total);
            if (exchanged) AcquireFence();
            memory.Trace(address, expected.data(), total, false);
            if (exchanged) memory.Trace(address, data.data(), total, true);
            registers.Write(op.rm, 32, exchanged ? 0 : 1);
            return {};
        }
#endif
        if (!memory.Read(address, data.data(), total)) return Fault(address, access);
        if (!std::equal(data.data(), data.data() + total, state.exclusive_value.data())) {
            registers.Write(op.rm, 32, 1);
            return {};
        }
    }
    if (ordered) ReleaseFence();
    WriteElement(data.data(), op.width, registers.Read(op.rd, op.width));
    if (pair) WriteElement(data.data() + bytes, op.width, registers.Read(op.ra, op.width));
    if (!memory.Write(address, data.data(), total)) return Fault(address, access);
    if (exclusive) registers.Write(op.rm, 32, 0);
    return {};
}

inline uint64_t AtomicResult(const DecodedInstruction& op, uint64_t previous, uint64_t operand) {
    switch (op.operation) {
        case 0:
            return previous + operand;
        case 1:
            return previous & ~operand;
        case 2:
            return previous ^ operand;
        case 3:
            return previous | operand;
        case 4:
            return Signed(previous, op.width) > Signed(operand, op.width) ? previous : operand;
        case 5:
            return Signed(previous, op.width) < Signed(operand, op.width) ? previous : operand;
        case 6:
            return std::max(previous, operand);
        case 7:
            return std::min(previous, operand);
        default:
            return operand;
    }
}

template <class Registers, class Transfers>
inline StepResult AtomicMemoryOp(const DecodedInstruction& op, uint64_t address, const Registers& registers,
                                 const Transfers& memory) {
    const unsigned bytes = op.width / 8;
    if ((op.rn == 31 && (address & 15)) || (address & (bytes - 1))) return Alignment(address, Access::Write);
    if (Field(op.word, 22, 1)) ReleaseFence();
    std::array<uint8_t, 8> data;
    if (!memory.Read(address, data.data(), bytes)) return Fault(address, Access::Write);
    auto previous = ReadElement(data.data(), op.width);
    const auto operand = registers.Read(op.rm, op.width);
#if FIBERCPU_AARCH64_HOST_ATOMICS
    if constexpr (HasCompareExchange<Transfers>) {
        std::array<uint8_t, 8> desired;
        while (true) {
            WriteElement(desired.data(), op.width, AtomicResult(op, previous, operand));
            if (memory.CompareExchange(address, data.data(), desired.data(), bytes)) break;
            previous = ReadElement(data.data(), op.width);
        }
        memory.Trace(address, desired.data(), bytes, true);
    } else
#endif
    {
        WriteElement(data.data(), op.width, AtomicResult(op, previous, operand));
        if (!memory.Write(address, data.data(), bytes)) return Fault(address, Access::Write);
    }
    if (Field(op.word, 23, 1) && op.rd != 31) AcquireFence();
    registers.Write(op.rd, 64, previous);
    return {};
}

#if FIBERCPU_AARCH64_HOST_ATOMICS
template <Kind kind>
inline StepResult ResolveAtomic(State& state, const Memory& memory, const DecodedInstruction& op,
                                const ScalarRegisters& registers) {
    constexpr bool lse = kind == Kind::LoadStoreAtomic;
    const auto address = UntagDataAddress(registers.Read(op.rn, 64, true));
    const bool cas = !lse && (op.mode == CompareSwap || op.mode == CompareSwapPair);
    const bool pair = !lse && (op.mode == ExclusivePair || op.mode == CompareSwapPair);
    const bool exclusive = !lse && (op.mode == Exclusive || op.mode == ExclusivePair);
    const bool load = !lse && !cas && op.operation == Load;
    const unsigned size = op.width / 8 * (pair ? 2 : 1);
    const auto access = load ? Access::Read : Access::Write;
    if ((op.rn == 31 && (address & 15)) || (address & (size - 1))) return Alignment(address, access);
    if (exclusive &&
        (load ? (pair && op.rd == op.ra)
              : (op.rm != 31 && (op.rm == op.rd || (pair && op.rm == op.ra))) || (op.rn != 31 && op.rm == op.rn)))
        return Undefined(state.pc);

    void* host = nullptr;
    const bool unmatched_store =
        exclusive && !load && (state.exclusive_size != size || state.exclusive_address != address);
    if (!unmatched_store) {
        if (!mem::ArmAddressRangeValid(address, size)) return Fault(address, access);
        // Keep a matching reservation if the slow path has to defer a write fault.
        // A COW resolver can replace the backing with a copy of the same bytes.
        host = memory.resolve_atomic(memory.context, address, load || exclusive || lse || cas, !load);
        if (!host) return Fault(address, access);
    }
#if FIBERCPU_BROWSER_SMP
    if (browser_lane && !unmatched_store &&
        (((reinterpret_cast<uintptr_t>(host) - address) & 15) || (size > 8 && !browser_lane->pages->Has(host)))) {
        if (size > 8 && !(reinterpret_cast<uintptr_t>(host) & 15)) browser_lane->promote = host;
#if FIBERCPU_BROWSER_BOOT_PROFILE
        if (size > 8)
            ++browser_lane->wide_atomics;
        else
            ++browser_lane->unaligned_backings;
#endif
        BrowserDefer(2);
        return Fault(address, access);
    }
#endif
    const HostAtomicTransfers transfers{state, host, host, &memory};
    if constexpr (lse)
        return AtomicMemoryOp(op, address, registers, transfers);
    else
        return ExclusiveMemoryOp(state, op, address, registers, transfers);
}
#endif

inline StepResult ExclusiveMemory(State& state, const Memory& memory, const DecodedInstruction& op) {
    const ScalarRegisters registers{state};
#if FIBERCPU_AARCH64_HOST_ATOMICS
    if (memory.resolve_atomic) return ResolveAtomic<Kind::LoadStoreExclusive>(state, memory, op, registers);
#endif
    const auto address = UntagDataAddress(registers.Read(op.rn, 64, true));
    return ExclusiveMemoryOp(state, op, address, registers, CallbackTransfers{state, memory});
}

inline StepResult AtomicMemory(State& state, const Memory& memory, const DecodedInstruction& op) {
    const ScalarRegisters registers{state};
#if FIBERCPU_AARCH64_HOST_ATOMICS
    if (memory.resolve_atomic) return ResolveAtomic<Kind::LoadStoreAtomic>(state, memory, op, registers);
#endif
    const auto address = UntagDataAddress(registers.Read(op.rn, 64, true));
    return AtomicMemoryOp(op, address, registers, CallbackTransfers{state, memory});
}

}  // namespace fiberish::aarch64::detail
