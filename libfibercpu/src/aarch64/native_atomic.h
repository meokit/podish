#pragma once

#include <bit>
#include <type_traits>

#include "aarch64/memory.h"

namespace fiberish::aarch64::detail {

enum class NativeAtomic : uint8_t {
    Add,
    Clear,
    Xor,
    Set,
    SignedMax,
    SignedMin,
    UnsignedMax,
    UnsignedMin,
    Swap,
    CompareSwap,
    ExclusiveLoad,
    ExclusiveStore,
    Load,
    Store,
    Generic
};

#if FIBERCPU_AARCH64_SMP
struct AtomicBinding {
    NativeAtomic action = NativeAtomic::Generic;
    uint8_t bytes = 0;
    uint8_t order = 0;  // acquire in bit 1, release in bit 0
};

constexpr AtomicBinding NativeAtomicBinding(const DecodedInstruction& op) {
    const auto bytes = uint8_t(op.width / 8);
    const auto order = [](bool acquire, bool release) { return uint8_t(2 * acquire + release); };
    if (op.kind == Kind::LoadStoreAtomic) {
        return {NativeAtomic(op.operation), bytes, order(Field(op.word, 23, 1) && op.rd != 31, Field(op.word, 22, 1))};
    }
    const bool load = op.operation == Load;
    const bool ordered = Field(op.word, 15, 1) || op.mode == Acquire;
    switch (op.mode) {
        case CompareSwap:
            return {NativeAtomic::CompareSwap, bytes, order(Field(op.word, 22, 1), Field(op.word, 15, 1))};
        case Exclusive:
            return {load ? NativeAtomic::ExclusiveLoad : NativeAtomic::ExclusiveStore, bytes,
                    order(load && ordered, !load && ordered)};
        case Ordered:
        case Acquire:
            return {load ? NativeAtomic::Load : NativeAtomic::Store, bytes, order(load && ordered, !load && ordered)};
        default:
            return {};
    }
}

constexpr std::memory_order NativeOrder(unsigned order) {
    constexpr std::array orders{std::memory_order_relaxed, std::memory_order_release, std::memory_order_acquire,
                                std::memory_order_acq_rel};
    return orders[order];
}

template <NativeAtomic action, class T, unsigned order, class Registers>
inline StepResult ExecuteNativeAtomic(State& state, const DecodedInstruction& op, uint64_t address,
                                      const Registers& registers, void* host) {
    constexpr unsigned width = sizeof(T) * 8;
    constexpr auto acquire = NativeOrder(order & 2);
    constexpr auto release = NativeOrder(order & 1);
    constexpr auto ordering = NativeOrder(order);
    if constexpr (action == NativeAtomic::ExclusiveStore) {
        if ((op.rm != 31 && op.rm == op.rd) || (op.rn != 31 && op.rm == op.rn)) return Undefined(state.pc);
        const bool match = state.exclusive_size == sizeof(T) && state.exclusive_address == address;
        state.ClearExclusive();
        if (!match) {
            registers.Write(op.rm, 32, 1);
            return {};
        }
    }

    const auto atomic = std::atomic_ref<T>(*static_cast<T*>(host));
    if constexpr (action == NativeAtomic::Load || action == NativeAtomic::ExclusiveLoad) {
        const T value = atomic.load(acquire);
        if constexpr (action == NativeAtomic::ExclusiveLoad) {
            state.exclusive_address = address;
            state.exclusive_size = sizeof(T);
            std::memcpy(state.exclusive_value.data(), &value, sizeof(T));
        }
        registers.Write(op.rd, 64, value);
    } else if constexpr (action == NativeAtomic::Store) {
        atomic.store(T(registers.Read(op.rd, width)), release);
        ClearOverlappingExclusive(state, address, sizeof(T));
    } else if constexpr (action == NativeAtomic::CompareSwap) {
        T expected = T(registers.Read(op.rm, width));
        const T desired = T(registers.Read(op.rd, width));
        if (atomic.compare_exchange_strong(expected, desired, ordering, acquire))
            ClearOverlappingExclusive(state, address, sizeof(T));
        registers.Write(op.rm, 64, expected);
    } else if constexpr (action == NativeAtomic::ExclusiveStore) {
        T expected;
        std::memcpy(&expected, state.exclusive_value.data(), sizeof(T));
        const T desired = T(registers.Read(op.rd, width));
        // The value-based reservation has the same ABA behavior as the pair path.
        // Preserve acquire ordering on success so an ABA against a newer writer's
        // release store cannot bypass the preceding LDAXR/barrier before a critical section.
        constexpr auto store_order =
            release == std::memory_order_release ? std::memory_order_acq_rel : std::memory_order_acquire;
        const bool success = atomic.compare_exchange_strong(expected, desired, store_order, std::memory_order_relaxed);
        registers.Write(op.rm, 32, !success);
    } else {
        const T operand = T(registers.Read(op.rm, width));
        T previous;
        if constexpr (action == NativeAtomic::Add) {
            previous = atomic.fetch_add(operand, ordering);
        } else if constexpr (action == NativeAtomic::Clear) {
            previous = atomic.fetch_and(T(~operand), ordering);
        } else if constexpr (action == NativeAtomic::Xor) {
            previous = atomic.fetch_xor(operand, ordering);
        } else if constexpr (action == NativeAtomic::Set) {
            previous = atomic.fetch_or(operand, ordering);
        } else if constexpr (action == NativeAtomic::Swap) {
            previous = atomic.exchange(operand, ordering);
        } else {
            constexpr bool is_signed = action == NativeAtomic::SignedMax || action == NativeAtomic::SignedMin;
            constexpr bool maximum = action == NativeAtomic::SignedMax || action == NativeAtomic::UnsignedMax;
            using Value = std::conditional_t<is_signed, std::make_signed_t<T>, T>;
            const auto ordered_atomic = std::atomic_ref<Value>(*static_cast<Value*>(host));
            const auto input = std::bit_cast<Value>(operand);
            Value observed;
            if constexpr (requires { ordered_atomic.fetch_max(input, ordering); }) {
                if constexpr (maximum)
                    observed = ordered_atomic.fetch_max(input, ordering);
                else
                    observed = ordered_atomic.fetch_min(input, ordering);
            } else {
                observed = ordered_atomic.load(std::memory_order_relaxed);
                Value desired;
                do {
                    desired = maximum ? std::max(input, observed) : std::min(input, observed);
                } while (!ordered_atomic.compare_exchange_weak(observed, desired, ordering, acquire));
            }
            previous = std::bit_cast<T>(observed);
        }
        ClearOverlappingExclusive(state, address, sizeof(T));
        registers.Write(op.rd, 64, previous);
    }
    return {};
}

template <NativeAtomic action, class T, class Select>
constexpr auto SelectAtomicOrder(unsigned order, const Select& select) {
    switch (order) {
        case 1:
            return select.template operator()<action, T, 1>();
        case 2:
            return select.template operator()<action, T, 2>();
        case 3:
            return select.template operator()<action, T, 3>();
        default:
            return select.template operator()<action, T, 0>();
    }
}

template <NativeAtomic action, class Select>
constexpr auto SelectAtomicWidth(AtomicBinding binding, const Select& select) {
    switch (binding.bytes) {
        case 1:
            return SelectAtomicOrder<action, uint8_t>(binding.order, select);
        case 2:
            return SelectAtomicOrder<action, uint16_t>(binding.order, select);
        case 4:
            return SelectAtomicOrder<action, uint32_t>(binding.order, select);
        default:
            return SelectAtomicOrder<action, uint64_t>(binding.order, select);
    }
}

template <Kind kind, class Select>
constexpr auto SelectAtomic(AtomicBinding binding, const Select& select) {
    if constexpr (kind == Kind::LoadStoreAtomic) {
        switch (binding.action) {
            case NativeAtomic::Add:
                return SelectAtomicWidth<NativeAtomic::Add>(binding, select);
            case NativeAtomic::Clear:
                return SelectAtomicWidth<NativeAtomic::Clear>(binding, select);
            case NativeAtomic::Xor:
                return SelectAtomicWidth<NativeAtomic::Xor>(binding, select);
            case NativeAtomic::Set:
                return SelectAtomicWidth<NativeAtomic::Set>(binding, select);
            case NativeAtomic::SignedMax:
                return SelectAtomicWidth<NativeAtomic::SignedMax>(binding, select);
            case NativeAtomic::SignedMin:
                return SelectAtomicWidth<NativeAtomic::SignedMin>(binding, select);
            case NativeAtomic::UnsignedMax:
                return SelectAtomicWidth<NativeAtomic::UnsignedMax>(binding, select);
            case NativeAtomic::UnsignedMin:
                return SelectAtomicWidth<NativeAtomic::UnsignedMin>(binding, select);
            case NativeAtomic::Swap:
                return SelectAtomicWidth<NativeAtomic::Swap>(binding, select);
            default:
                break;
        }
    } else {
        switch (binding.action) {
            case NativeAtomic::CompareSwap:
                return SelectAtomicWidth<NativeAtomic::CompareSwap>(binding, select);
            case NativeAtomic::ExclusiveLoad:
                return SelectAtomicWidth<NativeAtomic::ExclusiveLoad>(binding, select);
            case NativeAtomic::ExclusiveStore:
                return SelectAtomicWidth<NativeAtomic::ExclusiveStore>(binding, select);
            case NativeAtomic::Load:
                return SelectAtomicWidth<NativeAtomic::Load>(binding, select);
            case NativeAtomic::Store:
                return SelectAtomicWidth<NativeAtomic::Store>(binding, select);
            default:
                break;
        }
    }
    return select.template operator()<NativeAtomic::Generic, void, 0>();
}
#endif

}  // namespace fiberish::aarch64::detail
