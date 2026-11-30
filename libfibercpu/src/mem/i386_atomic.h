#pragma once

#if FIBERCPU_I386_SMP

#include <atomic>
#include <bit>
#include <cstddef>
#include <cstdint>
#include <limits>

#if defined(__x86_64__) || defined(_M_X64)
#if defined(_MSC_VER)
#include <intrin.h>
#else
#include <cpuid.h>
#endif
#elif defined(__aarch64__) && defined(__APPLE__)
#include <sys/sysctl.h>
#elif defined(__aarch64__) && defined(__linux__)
#include <asm/hwcap.h>
#include <sys/auxv.h>
#endif

namespace fiberish::mem {

enum class I386AtomicStorage : uint8_t { None, Direct, Container32, Container64, Container128 };

struct I386AtomicTarget {
    std::byte* storage = nullptr;
    I386AtomicStorage kind = I386AtomicStorage::None;
    unsigned shift = 0;

    explicit operator bool() const { return kind != I386AtomicStorage::None; }
};

namespace i386_atomic_detail {

#if (defined(__x86_64__) || defined(_M_X64)) && (defined(__clang__) || defined(__GNUC__))
inline const unsigned HostCacheLineBytes = [] {
#if defined(_MSC_VER)
    int registers[4] = {};
    __cpuid(registers, 0);
    if (registers[0] < 1) return 0u;
    __cpuid(registers, 1);
    const auto ebx = static_cast<unsigned>(registers[1]);
    const auto edx = static_cast<unsigned>(registers[3]);
#else
    unsigned eax = 0, ebx = 0, ecx = 0, edx = 0;
    if (!__get_cpuid(1, &eax, &ebx, &ecx, &edx)) return 0u;
#endif
    const unsigned size = ((ebx >> 8) & 0xffu) * 8;
    return (edx & (1u << 19)) && std::has_single_bit(size) ? size : 0u;
}();

enum class X86Vendor { Other, Intel, Amd };

inline const auto HostVendor = [] {
    unsigned ebx, ecx, edx;
#if defined(_MSC_VER)
    int registers[4];
    __cpuid(registers, 0);
    ebx = static_cast<unsigned>(registers[1]);
    ecx = static_cast<unsigned>(registers[2]);
    edx = static_cast<unsigned>(registers[3]);
#else
    unsigned eax;
    __cpuid(0, eax, ebx, ecx, edx);
#endif
    if (ebx == 0x756e6547 && ecx == 0x6c65746e && edx == 0x49656e69) return X86Vendor::Intel;
    if (ebx == 0x68747541 && ecx == 0x444d4163 && edx == 0x69746e65) return X86Vendor::Amd;
    return X86Vendor::Other;
}();

// x86 machine operands take a raw address. The compiler memory clobber
// includes those bytes without imposing a C++ alignment requirement.
template <class T>
inline T Load(std::byte* address) {
    T value;
    if constexpr (sizeof(T) == 1)
        asm volatile("movb (%1), %0" : "=q"(value) : "r"(address) : "memory");
    else if constexpr (sizeof(T) == 2)
        asm volatile("movw (%1), %0" : "=r"(value) : "r"(address) : "memory");
    else if constexpr (sizeof(T) == 4)
        asm volatile("movl (%1), %0" : "=r"(value) : "r"(address) : "memory");
    else
        asm volatile("movq (%1), %0" : "=r"(value) : "r"(address) : "memory");
    return value;
}

template <class T>
inline void Store(std::byte* address, T value) {
    if constexpr (sizeof(T) == 1)
        asm volatile("movb %0, (%1)" : : "q"(value), "r"(address) : "memory");
    else if constexpr (sizeof(T) == 2)
        asm volatile("movw %0, (%1)" : : "r"(value), "r"(address) : "memory");
    else if constexpr (sizeof(T) == 4)
        asm volatile("movl %0, (%1)" : : "r"(value), "r"(address) : "memory");
    else
        asm volatile("movq %0, (%1)" : : "r"(value), "r"(address) : "memory");
}

template <class T>
inline bool CompareExchange(std::byte* address, T& expected, T desired) {
    const auto original = expected;
    if constexpr (sizeof(T) == 1)
        asm volatile("lock; cmpxchgb %1, (%2)" : "+a"(expected) : "q"(desired), "r"(address) : "cc", "memory");
    else if constexpr (sizeof(T) == 2)
        asm volatile("lock; cmpxchgw %1, (%2)" : "+a"(expected) : "r"(desired), "r"(address) : "cc", "memory");
    else if constexpr (sizeof(T) == 4)
        asm volatile("lock; cmpxchgl %1, (%2)" : "+a"(expected) : "r"(desired), "r"(address) : "cc", "memory");
    else
        asm volatile("lock; cmpxchgq %1, (%2)" : "+a"(expected) : "r"(desired), "r"(address) : "cc", "memory");
    return expected == original;
}

template <class T, bool Add>
inline T DirectExchange(std::byte* address, T value) {
    if constexpr (Add) {
        if constexpr (sizeof(T) == 1)
            asm volatile("lock; xaddb %0, (%1)" : "+q"(value) : "r"(address) : "cc", "memory");
        else if constexpr (sizeof(T) == 2)
            asm volatile("lock; xaddw %0, (%1)" : "+r"(value) : "r"(address) : "cc", "memory");
        else if constexpr (sizeof(T) == 4)
            asm volatile("lock; xaddl %0, (%1)" : "+r"(value) : "r"(address) : "cc", "memory");
        else
            asm volatile("lock; xaddq %0, (%1)" : "+r"(value) : "r"(address) : "cc", "memory");
    } else {
        if constexpr (sizeof(T) == 1)
            asm volatile("xchgb %0, (%1)" : "+q"(value) : "r"(address) : "memory");
        else if constexpr (sizeof(T) == 2)
            asm volatile("xchgw %0, (%1)" : "+r"(value) : "r"(address) : "memory");
        else if constexpr (sizeof(T) == 4)
            asm volatile("xchgl %0, (%1)" : "+r"(value) : "r"(address) : "memory");
        else
            asm volatile("xchgq %0, (%1)" : "+r"(value) : "r"(address) : "memory");
    }
    return value;
}

inline void LockedFence() {}
#else

template <class T>
inline T Load(std::byte* address) {
    return std::atomic_ref<T>(*reinterpret_cast<T*>(address)).load(std::memory_order_relaxed);
}

template <class T>
inline bool CompareExchange(std::byte* address, T& expected, T desired) {
    return std::atomic_ref<T>(*reinterpret_cast<T*>(address))
        .compare_exchange_strong(expected, desired, std::memory_order_seq_cst);
}

template <class T, bool Add>
inline T DirectExchange(std::byte* address, T value) {
    const auto atomic = std::atomic_ref<T>(*reinterpret_cast<T*>(address));
    if constexpr (Add)
        return atomic.fetch_add(value, std::memory_order_seq_cst);
    else
        return atomic.exchange(value, std::memory_order_seq_cst);
}

// A guest LOCK is a full TSO barrier, including when its comparison fails.
inline void LockedFence() { std::atomic_thread_fence(std::memory_order_seq_cst); }
#endif

#if defined(__aarch64__) && defined(__SIZEOF_INT128__) && (defined(__APPLE__) || defined(__linux__))
using Wide = __uint128_t;
inline constexpr bool LockFreeWide = __atomic_always_lock_free(sizeof(Wide), nullptr);

template <>
inline Wide Load<Wide>(std::byte* address) {
    return __atomic_load_n(reinterpret_cast<Wide*>(address), __ATOMIC_RELAXED);
}

template <>
inline bool CompareExchange<Wide>(std::byte* address, Wide& expected, Wide desired) {
    return __atomic_compare_exchange_n(reinterpret_cast<Wide*>(address), &expected, desired, false,
                                       __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
}

inline const bool HostHasLse = [] {
#if defined(__APPLE__)
    int supported = 0;
    size_t size = sizeof(supported);
    return sysctlbyname("hw.optional.arm.FEAT_LSE", &supported, &size, nullptr, 0) == 0 && supported == 1;
#elif defined(HWCAP_ATOMICS)
    return (getauxval(AT_HWCAP) & HWCAP_ATOMICS) != 0;
#else
    return false;
#endif
}();
#endif

template <class T>
constexpr bool CanUseAligned = std::atomic_ref<T>::is_always_lock_free &&
                               std::atomic_ref<T>::required_alignment <= sizeof(T);

template <class T>
inline I386AtomicTarget Container(std::byte* address, uint32_t guest, size_t size, I386AtomicStorage kind) {
    const auto offset = reinterpret_cast<uintptr_t>(address) % sizeof(T);
    // The full container must be inside this host page backing and mapped
    // with matching alignment. The caller has already pinned the guest RAM.
    if (offset != (guest % sizeof(T)) || offset + size > sizeof(T)) return {};
    return {address - offset, kind, static_cast<unsigned>(offset * 8)};
}

template <class T, class Word, class Transform>
inline T Exchange(std::byte* storage, unsigned shift, Transform& transform) {
    static_assert(sizeof(Word) >= sizeof(T));
    auto observed = Load<Word>(storage);
    for (;;) {
        T previous;
        Word replacement;
        if constexpr (sizeof(T) == sizeof(Word)) {
            previous = observed;
            replacement = transform(previous);
        } else {
            const auto mask = static_cast<Word>(std::numeric_limits<T>::max()) << shift;
            previous = static_cast<T>(observed >> shift);
            replacement = (observed & ~mask) | (static_cast<Word>(transform(previous)) << shift);
        }
        // A racing write to unrelated container bytes changes observed and
        // forces recomputation. Those bytes are never overwritten with stale data.
        if (CompareExchange(storage, observed, replacement)) return previous;
    }
}

}  // namespace i386_atomic_detail

template <class T>
inline I386AtomicTarget PrepareI386AtomicTarget(std::byte* address, uint32_t guest) {
    using namespace i386_atomic_detail;
    static_assert(std::endian::native == std::endian::little);
    const auto host = reinterpret_cast<uintptr_t>(address);
#if (defined(__x86_64__) || defined(_M_X64)) && (defined(__clang__) || defined(__GNUC__))
    (void)guest;
    if (!(host & (sizeof(T) - 1)) ||
        (HostCacheLineBytes && (host & (HostCacheLineBytes - 1)) + sizeof(T) <= HostCacheLineBytes))
        return {address, I386AtomicStorage::Direct};
#else
    if constexpr (CanUseAligned<T>)
        if (!(host & (sizeof(T) - 1))) return {address, I386AtomicStorage::Direct};
#if defined(__aarch64__) || defined(_M_ARM64)
    if constexpr (sizeof(T) < 4 && CanUseAligned<uint32_t>)
        if (auto target = Container<uint32_t>(address, guest, sizeof(T), I386AtomicStorage::Container32)) return target;
    if constexpr (sizeof(T) < 8 && CanUseAligned<uint64_t>)
        if (auto target = Container<uint64_t>(address, guest, sizeof(T), I386AtomicStorage::Container64)) return target;
#if defined(__aarch64__) && defined(__SIZEOF_INT128__) && (defined(__APPLE__) || defined(__linux__))
    if constexpr (LockFreeWide) {
        if (HostHasLse)
            return Container<Wide>(address, guest, sizeof(T), I386AtomicStorage::Container128);
    }
#endif
#else
    (void)guest;
#endif
#endif
    return {};
}

template <class T, class Transform>
inline T I386NativeLockedRmw(I386AtomicTarget target, Transform transform) {
    using namespace i386_atomic_detail;
    LockedFence();
    T previous;
    switch (target.kind) {
        case I386AtomicStorage::Direct:
            if constexpr (CanUseAligned<T>) {
                previous = Exchange<T, T>(target.storage, 0, transform);
                break;
            }
            __builtin_unreachable();
#if defined(__aarch64__) || defined(_M_ARM64)
        case I386AtomicStorage::Container32:
            if constexpr (sizeof(T) < 4 && CanUseAligned<uint32_t>) {
                previous = Exchange<T, uint32_t>(target.storage, target.shift, transform);
                break;
            }
            __builtin_unreachable();
        case I386AtomicStorage::Container64:
            if constexpr (sizeof(T) < 8 && CanUseAligned<uint64_t>) {
                previous = Exchange<T, uint64_t>(target.storage, target.shift, transform);
                break;
            }
            __builtin_unreachable();
#if defined(__aarch64__) && defined(__SIZEOF_INT128__) && (defined(__APPLE__) || defined(__linux__))
        case I386AtomicStorage::Container128:
            if constexpr (LockFreeWide) {
                previous = Exchange<T, Wide>(target.storage, target.shift, transform);
                break;
            }
            __builtin_unreachable();
#endif
#endif
        default:
            __builtin_unreachable();
    }
    LockedFence();
    return previous;
}

template <class T, bool Add>
inline T I386NativeLockedExchange(I386AtomicTarget target, T value) {
    using namespace i386_atomic_detail;
    if constexpr (CanUseAligned<T>) {
        if (target.kind == I386AtomicStorage::Direct) {
            LockedFence();
            const auto previous = DirectExchange<T, Add>(target.storage, value);
            LockedFence();
            return previous;
        }
    }
    return I386NativeLockedRmw<T>(target, [=](T previous) -> T {
        if constexpr (Add)
            return previous + value;
        else
            return value;
    });
}

template <class T>
inline T I386NativeLockedCompareExchange(I386AtomicTarget target, T expected, T desired) {
    using namespace i386_atomic_detail;
    if constexpr (CanUseAligned<T>) {
        if (target.kind == I386AtomicStorage::Direct) {
            LockedFence();
            CompareExchange<T>(target.storage, expected, desired);
            LockedFence();
            return expected;
        }
    }
    return I386NativeLockedRmw<T>(target, [=](T previous) { return previous == expected ? desired : previous; });
}

}  // namespace fiberish::mem

#endif
