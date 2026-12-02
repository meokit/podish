#pragma once

#include <array>
#include <cstddef>

namespace fiberish {

// The block header provides the full address tag and validity. Probed blocks
// stay allocated until the code cache is reset.
template <class BlockType, class AddressType, auto IndexFn, BlockType* EmptyEntry, unsigned CacheBits = 8>
class IndirectBranchCache {
public:
    static constexpr unsigned IndexBits = CacheBits;
    static constexpr std::size_t Capacity = std::size_t{1} << IndexBits;

    IndirectBranchCache() { Clear(); }

    void Clear() { targets_.fill(EmptyEntry); }
    BlockType*& Slot(AddressType address) { return targets_[Index(address)]; }
    BlockType* Find(AddressType address) const { return targets_[Index(address)]; }
    void Insert(AddressType address, BlockType* block) { Slot(address) = block; }

private:
    static constexpr std::size_t Index(AddressType address) { return IndexFn(address) & (Capacity - 1); }

    std::array<BlockType*, Capacity> targets_;
};

}  // namespace fiberish
