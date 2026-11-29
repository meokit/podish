#pragma once

#include <algorithm>
#include <bit>
#include <cstddef>
#include <cstdint>

namespace fiberish::mem {

// Region wrappers pass the member ordinal in the low bits of the table address.
template <typename BlockT, size_t Capacity = BlockT::MaxRegionMembers>
struct alignas(std::bit_ceil(std::max(size_t{16}, Capacity))) PageRegion {
    static constexpr size_t MaxMembers = Capacity;
    static constexpr size_t MemberMask = std::bit_ceil(std::max(size_t{16}, Capacity)) - 1;

    BlockT* members[MaxMembers]{};
    size_t count = 0;
    uint64_t guest_page = 0;
};

}  // namespace fiberish::mem
