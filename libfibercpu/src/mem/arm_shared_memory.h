#pragma once

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include "browser_smp.h"

namespace fiberish::mem {

#if FIBERCPU_AARCH64_HOST_ATOMICS
#if defined(__x86_64__) || defined(_M_X64)
extern "C" const bool FiberArmNativePairs;
#elif defined(_M_ARM64)
inline constexpr bool FiberArmNativePairs = true;
#elif defined(__aarch64__)
inline constexpr bool FiberArmNativePairs = __atomic_always_lock_free(16, nullptr);
#else
inline constexpr bool FiberArmNativePairs = false;
#endif

template <class T>
constexpr bool ArmLockFreeScalar =
    std::atomic_ref<T>::is_always_lock_free && std::atomic_ref<T>::required_alignment <= sizeof(T);
inline constexpr bool ArmNativeScalars = ArmLockFreeScalar<uint8_t> && ArmLockFreeScalar<uint16_t> &&
                                         ArmLockFreeScalar<uint32_t> && ArmLockFreeScalar<uint64_t> &&
                                         ArmLockFreeScalar<int8_t> && ArmLockFreeScalar<int16_t> &&
                                         ArmLockFreeScalar<int32_t> && ArmLockFreeScalar<int64_t>;

extern "C" void FiberArmSharedLoadSlow(void* dest, const void* source, size_t size, uint64_t address);
extern "C" void FiberArmSharedStoreSlow(void* dest, const void* source, size_t size, uint64_t address);
extern "C" bool FiberArmAtomicCompareExchange(void* host, void* expected, const void* desired, size_t size,
                                              uint64_t address);

inline bool ArmNativeMemory(const void* host, uint64_t address) {
    // A full guest page normally has at least 16-byte-aligned host backing.
    // Use the same fallback for every access to a less-aligned mapping.
#if FIBERCPU_BROWSER_SMP
    static_assert(ArmNativeScalars);
    if (browser_lane)
        return ((reinterpret_cast<uintptr_t>(host) - address) & 15) == 0 && !browser_lane->pages->Has(host);
#endif
    return ArmNativeScalars && FiberArmNativePairs && ((reinterpret_cast<uintptr_t>(host) - address) & 15) == 0;
}

// A single guest CPU can still race a native host GPU worker.
inline bool ArmNativeAtomicMemory(const void* host, uint64_t address, size_t size) {
#if FIBERCPU_AARCH64_SMP
    return ArmNativeMemory(host, address);
#else
    return ArmNativeScalars && (size <= 8 || FiberArmNativePairs) &&
           ((reinterpret_cast<uintptr_t>(host) - address) & 15) == 0;
#endif
}

template <class T, bool write>
inline void ArmCopyWord(void* dest, const void* source) {
    // Guest memory can be accessed with several widths. Use the host's naturally
    // aligned atomic instructions for those overlapping raw storage accesses.
    if constexpr (write) {
        T value;
        std::memcpy(&value, source, sizeof(T));
        std::atomic_ref<T>(*static_cast<T*>(dest)).store(value, std::memory_order_relaxed);
    } else {
        const T value =
            std::atomic_ref<T>(*const_cast<T*>(static_cast<const T*>(source))).load(std::memory_order_relaxed);
        std::memcpy(dest, &value, sizeof(T));
    }
}

template <bool write>
inline bool ArmTryNativeCopy(void* dest, const void* source, size_t size, uint64_t address) {
    if (!ArmNativeAtomicMemory(write ? dest : source, address, size) || (address & (size - 1))) return false;
    switch (size) {
        case 1:
            ArmCopyWord<uint8_t, write>(dest, source);
            return true;
        case 2:
            ArmCopyWord<uint16_t, write>(dest, source);
            return true;
        case 4:
            ArmCopyWord<uint32_t, write>(dest, source);
            return true;
        case 8:
            ArmCopyWord<uint64_t, write>(dest, source);
            return true;
        default:
            return false;
    }
}
#endif

#if FIBERCPU_AARCH64_HOST_ATOMICS
inline void ArmAtomicLoad(void* dest, const void* source, size_t size, uint64_t address) {
    if (!ArmTryNativeCopy<false>(dest, source, size, address)) [[unlikely]]
        FiberArmSharedLoadSlow(dest, source, size, address);
}

inline void ArmAtomicStore(void* dest, const void* source, size_t size, uint64_t address) {
    if (!ArmTryNativeCopy<true>(dest, source, size, address)) [[unlikely]]
        FiberArmSharedStoreSlow(dest, source, size, address);
}
#endif

inline void ArmSharedLoad(void* dest, const void* source, size_t size, uint64_t address) {
#if FIBERCPU_AARCH64_SMP
    ArmAtomicLoad(dest, source, size, address);
#else
    (void)address;
    std::memcpy(dest, source, size);
#endif
}

inline void ArmSharedStore(void* dest, const void* source, size_t size, uint64_t address) {
#if FIBERCPU_AARCH64_SMP
    ArmAtomicStore(dest, source, size, address);
#else
    (void)address;
    std::memcpy(dest, source, size);
#endif
}

}  // namespace fiberish::mem
