#include "mem/arm_shared_memory.h"

#if FIBERCPU_AARCH64_HOST_ATOMICS
#include <algorithm>
#include <array>
#include <mutex>

#if defined(_MSC_VER)
#include <intrin.h>
#elif defined(__x86_64__)
#include <cpuid.h>
#endif

namespace fiberish::mem {
namespace {

struct alignas(16) ArmPair {
    uint64_t lo;
    uint64_t hi;
};

#if defined(__x86_64__) || defined(_M_X64)
bool HasNativePairs() {
#if defined(_MSC_VER)
    int info[4];
    __cpuid(info, 1);
    return (info[2] & (1 << 13)) != 0;
#else
    unsigned eax, ebx, ecx, edx;
    return __get_cpuid(1, &eax, &ebx, &ecx, &edx) && (ecx & bit_CMPXCHG16B);
#endif
}
#endif

template <class T>
bool NativeCompareExchange(void* host, void* expected, const void* desired) {
    T old_value, new_value;
    std::memcpy(&old_value, expected, sizeof(T));
    std::memcpy(&new_value, desired, sizeof(T));
    const bool exchanged = std::atomic_ref<T>(*static_cast<T*>(host))
                               .compare_exchange_strong(old_value, new_value, std::memory_order_relaxed);
    std::memcpy(expected, &old_value, sizeof(T));
    return exchanged;
}

bool NativeCompareExchangePair(void* host, void* expected, const void* desired) {
#if defined(_M_ARM64) || (defined(_M_X64) && !defined(__clang__))
    alignas(16) long long old_value[2];
    long long new_value[2];
    std::memcpy(old_value, expected, 16);
    std::memcpy(new_value, desired, 16);
    const bool exchanged =
        _InterlockedCompareExchange128(static_cast<long long*>(host), new_value[1], new_value[0], old_value) != 0;
    std::memcpy(expected, old_value, 16);
    return exchanged;
#elif defined(__x86_64__) || defined(_M_X64)
    ArmPair old_value, new_value;
    std::memcpy(&old_value, expected, 16);
    std::memcpy(&new_value, desired, 16);
    unsigned char exchanged;
    __asm__ __volatile__("lock cmpxchg16b %1; sete %0"
                         : "=q"(exchanged), "+m"(*static_cast<ArmPair*>(host)), "+a"(old_value.lo), "+d"(old_value.hi)
                         : "b"(new_value.lo), "c"(new_value.hi)
                         : "cc", "memory");
    std::memcpy(expected, &old_value, 16);
    return exchanged != 0;
#elif defined(__aarch64__)
    if constexpr (FiberArmNativePairs) {
        unsigned __int128 old_value, new_value;
        std::memcpy(&old_value, expected, 16);
        std::memcpy(&new_value, desired, 16);
        const bool exchanged = __atomic_compare_exchange_n(static_cast<unsigned __int128*>(host), &old_value, new_value,
                                                           false, __ATOMIC_RELAXED, __ATOMIC_RELAXED);
        std::memcpy(expected, &old_value, 16);
        return exchanged;
    }
#endif
    return false;  // Only called when the host has lock-free pair operations.
}

std::mutex& ArmMemoryStripe(const void* location) {
    constexpr size_t StripeCount = 256;
    static std::array<std::mutex, StripeCount> stripes;
    const auto granule = reinterpret_cast<uintptr_t>(location) >> 4;
    // Without native pair atomics, all shared accesses take the fallback.
    // A common lock also synchronizes distinct host views of one file range.
    const auto index = ArmNativeScalars && FiberArmNativePairs ? (granule ^ (granule >> 12)) & (StripeCount - 1) : 0;
    return stripes[index];
}

// The caller supplies at most 16 bytes, spanning at most two host granules.
template <class Action>
bool WithArmMemoryLocked(const void* location, size_t size, Action action) {
    auto& first = ArmMemoryStripe(location);
    auto& last = ArmMemoryStripe(static_cast<const uint8_t*>(location) + size - 1);
    if (&first == &last) {
        std::lock_guard<std::mutex> guard(first);
        return action();
    }
    std::scoped_lock<std::mutex, std::mutex> guard(first, last);
    return action();
}

template <bool write>
void ArmLockedCopy(void* dest, const void* source, size_t size) {
    auto* d = static_cast<uint8_t*>(dest);
    const auto* s = static_cast<const uint8_t*>(source);
    for (size_t at = 0; at < size; at += 16) {
        const auto count = std::min(size - at, size_t{16});
        WithArmMemoryLocked(write ? d + at : s + at, count, [&] {
            std::memcpy(d + at, s + at, count);
            return true;
        });
    }
}

template <bool write>
void ArmSharedCopySlow(void* dest, const void* source, size_t size, uint64_t address) {
    if (!ArmNativeAtomicMemory(write ? dest : source, address, size)) {
        ArmLockedCopy<write>(dest, source, size);
        return;
    }
    auto* d = static_cast<uint8_t*>(dest);
    const auto* s = static_cast<const uint8_t*>(source);
    while (size) {
        size_t count;
        if (size >= 8 && !(address & 7)) {
            ArmCopyWord<uint64_t, write>(d, s);
            count = 8;
        } else if (size >= 4 && !(address & 3)) {
            ArmCopyWord<uint32_t, write>(d, s);
            count = 4;
        } else if (size >= 2 && !(address & 1)) {
            ArmCopyWord<uint16_t, write>(d, s);
            count = 2;
        } else {
            ArmCopyWord<uint8_t, write>(d, s);
            count = 1;
        }
        d += count;
        s += count;
        address += count;
        size -= count;
    }
}

}  // namespace

#if defined(__x86_64__) || defined(_M_X64)
extern "C" const bool FiberArmNativePairs = HasNativePairs();
#endif

extern "C" void FiberArmSharedLoadSlow(void* dest, const void* source, size_t size, uint64_t address) {
    ArmSharedCopySlow<false>(dest, source, size, address);
}

extern "C" void FiberArmSharedStoreSlow(void* dest, const void* source, size_t size, uint64_t address) {
    ArmSharedCopySlow<true>(dest, source, size, address);
}

extern "C" bool FiberArmAtomicCompareExchange(void* host, void* expected, const void* desired, size_t size,
                                              uint64_t address) {
    if (ArmNativeAtomicMemory(host, address, size)) {
        switch (size) {
            case 1:
                return NativeCompareExchange<uint8_t>(host, expected, desired);
            case 2:
                return NativeCompareExchange<uint16_t>(host, expected, desired);
            case 4:
                return NativeCompareExchange<uint32_t>(host, expected, desired);
            case 8:
                return NativeCompareExchange<uint64_t>(host, expected, desired);
            default:
                return NativeCompareExchangePair(host, expected, desired);
        }
    }
    return WithArmMemoryLocked(host, size, [&] {
        if (std::memcmp(host, expected, size) == 0) {
            std::memcpy(host, desired, size);
            return true;
        }
        std::memcpy(expected, host, size);
        return false;
    });
}

}  // namespace fiberish::mem
#endif
