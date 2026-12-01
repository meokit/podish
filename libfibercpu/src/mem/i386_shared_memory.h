#pragma once

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>

#include "i386/decoder.h"
#include "mem/types.h"

namespace fiberish::mem {

extern "C" bool FiberI386SharedUnalignedLoad(GuestAddr address, void* host, void* buffer, unsigned width,
                                             bool can_host_rmw);
extern "C" bool FiberI386SharedUnalignedStore(GuestAddr address, void* host, const void* buffer, unsigned width);

#if (defined(__x86_64__) || defined(_M_X64)) && (defined(__clang__) || defined(__GNUC__))
inline constexpr bool I386HasHostMisalignedRmw = true;
#else
inline constexpr bool I386HasHostMisalignedRmw = false;
#endif

// Acquire loads and release stores preserve the load/load, load/store and
// store/store edges required by x86 TSO. Arm64 lowers them to the available
// acquire/release instructions. LOCK and MFENCE separately require full fences.
template <typename T>
FORCE_INLINE T I386SharedLoadWord(const void* source) {
    static_assert(std::atomic_ref<T>::is_always_lock_free);
    return std::atomic_ref<T>(*const_cast<T*>(static_cast<const T*>(source))).load(std::memory_order_acquire);
}

template <typename T>
FORCE_INLINE void I386SharedStoreWord(void* dest, T value) {
    static_assert(std::atomic_ref<T>::is_always_lock_free);
    std::atomic_ref<T>(*static_cast<T*>(dest)).store(value, std::memory_order_release);
}

// Non-atomic guest transfers (such as a cross-page vector access) use the
// largest aligned pieces available. Callers preflight every page first.
template <bool Store>
FORCE_INLINE void I386SharedTransferParts(void* guest, void* buffer, size_t bytes) {
    auto* addr = static_cast<std::byte*>(guest);
    auto* data = static_cast<std::byte*>(buffer);
    while (bytes) {
        const auto transfer = [&]<typename T>() {
            if constexpr (Store) {
                T value;
                std::memcpy(&value, data, sizeof(T));
                I386SharedStoreWord(addr, value);
            } else {
                const auto value = I386SharedLoadWord<T>(addr);
                std::memcpy(data, &value, sizeof(T));
            }
            addr += sizeof(T);
            data += sizeof(T);
            bytes -= sizeof(T);
        };
        const auto bits = reinterpret_cast<uintptr_t>(addr);
        if (bytes >= 8 && (bits & 7) == 0)
            transfer.template operator()<uint64_t>();
        else if (bytes >= 4 && (bits & 3) == 0)
            transfer.template operator()<uint32_t>();
        else if (bytes >= 2 && (bits & 1) == 0)
            transfer.template operator()<uint16_t>();
        else
            transfer.template operator()<uint8_t>();
    }
}

template <size_t Bytes>
struct I386Word;
template <>
struct I386Word<1> {
    using Type = uint8_t;
};
template <>
struct I386Word<2> {
    using Type = uint16_t;
};
template <>
struct I386Word<4> {
    using Type = uint32_t;
};
template <>
struct I386Word<8> {
    using Type = uint64_t;
};

template <bool Store, bool HandleUnaligned = true, typename T>
FORCE_INLINE bool TryI386SharedTransfer(GuestAddr address, void* guest, T& value, bool can_host_rmw = false) {
    constexpr size_t width = sizeof(T);
    if constexpr (width != 1 && width != 2 && width != 4 && width != 8) {
        I386SharedTransferParts<Store>(guest, &value, width);
        return true;
    } else {
        using Word = typename I386Word<width>::Type;
        const auto bits = reinterpret_cast<uintptr_t>(guest);
        if ((bits & (width - 1)) == 0) [[likely]] {
            if constexpr (Store) {
                Word raw;
                std::memcpy(&raw, &value, width);
                I386SharedStoreWord(guest, raw);
            } else {
                const Word raw = I386SharedLoadWord<Word>(guest);
                std::memcpy(&value, &raw, width);
            }
            return true;
        }
        if constexpr (!HandleUnaligned)
            return false;
        else if constexpr (Store)
            return FiberI386SharedUnalignedStore(address, guest, &value, width);
        else
            return FiberI386SharedUnalignedLoad(address, guest, &value, width, can_host_rmw);
    }
}

}  // namespace fiberish::mem
