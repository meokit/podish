#include "mem/i386_shared_memory.h"
#include "mem/i386_atomic.h"

namespace fiberish::mem {
namespace {
template <bool Store, typename T>
bool TransferUnaligned(void* guest, T& value, [[maybe_unused]] bool can_host_rmw) {
    using namespace i386_atomic_detail;
    auto* address = static_cast<std::byte*>(guest);
    const auto bits = reinterpret_cast<uintptr_t>(address);
#if (defined(__x86_64__) || defined(_M_X64)) && (defined(__clang__) || defined(__GNUC__))
    const bool intel_atomic = HostVendor == X86Vendor::Intel && HostCacheLineBytes &&
                              (bits & (HostCacheLineBytes - 1)) + sizeof(T) <= HostCacheLineBytes;
    const bool amd_atomic = HostVendor == X86Vendor::Amd && (bits & 7) + sizeof(T) <= 8;
    if (intel_atomic || amd_atomic) {
        if constexpr (Store)
            i386_atomic_detail::Store(address, value);
        else
            value = Load<T>(address);
        return true;
    }
    // AMD's ordinary MOV guarantee stops at the aligned 8-byte boundary.
    // A same-host-line locked machine operand can span it. XADD of zero
    // also requires writable backing, even though it keeps the bytes.
    if ((Store || can_host_rmw) && HostVendor == X86Vendor::Amd && HostCacheLineBytes &&
        (bits & (HostCacheLineBytes - 1)) + sizeof(T) <= HostCacheLineBytes) {
        if constexpr (Store)
            (void)DirectExchange<T, false>(address, value);
        else
            value = DirectExchange<T, true>(address, 0);
        return true;
    }
#endif
    // An aligned container lies wholly within this pinned backing page. Get
    // one snapshot, or retry masked CAS without replacing neighbors' bytes.
    if constexpr (sizeof(T) < 8) {
        const auto offset = bits & 7;
        if (offset + sizeof(T) <= 8) {
            std::atomic_ref<uint64_t> word(*reinterpret_cast<uint64_t*>(address - offset));
            const unsigned shift = static_cast<unsigned>(offset * 8);
            constexpr uint64_t mask = (uint64_t{1} << (sizeof(T) * 8)) - 1;
            if constexpr (Store) {
                auto previous = word.load(std::memory_order_relaxed);
                const auto replacement = uint64_t{value} << shift;
                while (!word.compare_exchange_weak(previous, (previous & ~(mask << shift)) | replacement,
                                                   std::memory_order_release, std::memory_order_relaxed)) {
                }
            } else {
                value = static_cast<T>((word.load(std::memory_order_acquire) >> shift) & mask);
            }
            return true;
        }
    }
#if defined(__aarch64__) && defined(__SIZEOF_INT128__) && (defined(__APPLE__) || defined(__linux__))
    if constexpr (LockFreeWide) {
        const auto offset = bits & 15;
        if (HostHasLse && offset + sizeof(T) <= 16) {
            // Cooperative TLB fills guarantee alignment of the backing base.
            auto* storage = reinterpret_cast<Wide*>(address - offset);
            const unsigned shift = static_cast<unsigned>(offset * 8);
            constexpr Wide mask = (Wide{1} << (sizeof(T) * 8)) - 1;
            if constexpr (Store) {
                auto previous = __atomic_load_n(storage, __ATOMIC_RELAXED);
                const auto replacement = Wide{value} << shift;
                while (!__atomic_compare_exchange_n(storage, &previous, (previous & ~(mask << shift)) | replacement,
                                                    true, __ATOMIC_RELEASE, __ATOMIC_RELAXED)) {
                }
            } else {
                value = static_cast<T>((__atomic_load_n(storage, __ATOMIC_ACQUIRE) >> shift) & mask);
            }
            return true;
        }
    }
#endif
    return false;
}

template <bool Write, typename Buffer>
bool Transfer(GuestAddr address, void* host, Buffer* buffer, unsigned width, bool can_host_rmw = false) {
    const auto copy = [&]<typename T>() {
        T value{};
        if constexpr (Write) std::memcpy(&value, buffer, sizeof(T));
        if (!TransferUnaligned<Write>(host, value, can_host_rmw)) {
            // Preserve atomicity inside one guest cache line, regardless of
            // the host backing's alignment or native atomic container size.
            // The caller has already checked that the span stays in one page.
            constexpr unsigned line_size = 64;
            const unsigned first = line_size - (address & (line_size - 1));
            if (first >= sizeof(T)) return false;
            auto* backing = static_cast<std::byte*>(host);
            auto* data = reinterpret_cast<std::byte*>(&value);
            I386SharedTransferParts<Write>(backing, data, first);
            I386SharedTransferParts<Write>(backing + first, data + first, sizeof(T) - first);
        }
        if constexpr (!Write) std::memcpy(buffer, &value, sizeof(T));
        return true;
    };
    switch (width) {
        case 2:
            return copy.template operator()<uint16_t>();
        case 4:
            return copy.template operator()<uint32_t>();
        case 8:
            return copy.template operator()<uint64_t>();
        default:
            return false;
    }
}
}  // namespace

extern "C" bool FiberI386SharedUnalignedLoad(GuestAddr address, void* host, void* buffer, unsigned width,
                                             bool can_host_rmw) {
    return Transfer<false>(address, host, buffer, width, can_host_rmw);
}

extern "C" bool FiberI386SharedUnalignedStore(GuestAddr address, void* host, const void* buffer, unsigned width) {
    return Transfer<true>(address, host, buffer, width);
}
}  // namespace fiberish::mem
