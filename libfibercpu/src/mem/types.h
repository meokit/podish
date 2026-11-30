#pragma once
#include <bit>
#include <cstddef>
#include <cstdint>
#include <expected>

#if FIBERCPU_I386_SMP && (defined(__aarch64__) || defined(_M_ARM64))
#define FIBERCPU_I386_PRIVATE_CLAIMS 1
#else
#define FIBERCPU_I386_PRIVATE_CLAIMS 0
#endif

namespace fiberish::mem {

#ifdef PAGE_SIZE
#undef PAGE_SIZE
#endif

#ifdef PAGE_MASK
#undef PAGE_MASK
#endif

enum class FaultCode : uint8_t {
    None = 0,
    PageFault = 14,
    GeneralProtection = 13,
    InvalidOpcode = 6,
};

template <typename T>
using MemResult = std::expected<T, FaultCode>;

using GuestAddr = uint32_t;
using HostAddr = std::byte*;

// Constants
constexpr size_t PAGE_SHIFT = 12;
constexpr size_t PAGE_SIZE = 1 << PAGE_SHIFT;  // 4096
constexpr size_t PAGE_MASK = PAGE_SIZE - 1;

constexpr uint64_t ArmTaskSize = uint64_t{1} << 39;
constexpr uint32_t ArmPageTag(uint64_t address) { return static_cast<uint32_t>(address >> PAGE_SHIFT); }
constexpr bool ArmAddressRangeValid(uint64_t address, uint64_t size) {
    return address < ArmTaskSize && size <= ArmTaskSize - address;
}

// Permission and Property Bits
enum class Property : uint32_t {
    None = 0,
    Read = 1 << 0,
    Write = 1 << 1,
    Exec = 1 << 2,
    Dirty = 1 << 3,
#if FIBERCPU_I386_SMP
    // Pooled anonymous RAM, with no live file or external host view.
    I386AnonymousBacking = 1 << 4,
#endif
    ForceWriteSlow = 1 << 5,
    // Private runtime allocation with a unique host virtual address. Raw
    // host mappings and file views have no such aliasing guarantee.
    StableBacking = 1 << 6,
#if FIBERCPU_AARCH64_SMP
    // Executable backing currently has a guest writable alias.
    ArmCodeMutable = 1 << 7,
    // Executable TLB entry admits only temporary lane-local decoded blocks.
    ArmCodeStaged = 1 << 8,
#endif
#if FIBERCPU_I386_PRIVATE_CLAIMS
    I386PrivateClaim = 1 << 9,
#endif
    Valid = 1 << 11,
    // Combinations
    RW = Read | Write,
    RX = Read | Exec,
    RWX = Read | Write | Exec
};

// Alias for backward compatibility if needed, though we prefer Property
using Perm = Property;

constexpr Property operator|(Property lhs, Property rhs) {
    return static_cast<Property>(static_cast<uint32_t>(lhs) | static_cast<uint32_t>(rhs));
}

constexpr Property operator&(Property lhs, Property rhs) {
    return static_cast<Property>(static_cast<uint32_t>(lhs) & static_cast<uint32_t>(rhs));
}

constexpr Property operator~(Property v) { return static_cast<Property>(~static_cast<uint32_t>(v)); }

constexpr bool has_property(Property target, Property check) {
    return (static_cast<uint32_t>(target) & static_cast<uint32_t>(check)) == static_cast<uint32_t>(check);
}

// Keep has_perm as an alias
constexpr bool has_perm(Property target, Property check) { return has_property(target, check); }
}  // namespace fiberish::mem
