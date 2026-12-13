#pragma once

#include <array>
#include <atomic>
#include <cstring>
#include <type_traits>
#include "aarch64/block.h"

namespace fiberish::aarch64::detail {

// Pool-local cache of freshly lowered operations, before any link or JIT
// publication. Never copy an executing block or its backing page pointer.
// Only the shared-memory, non-region JIT mode uses these templates.
struct BrowserDecodeCache {
    static constexpr unsigned IndexBits = 15;
    static constexpr unsigned Slots = 1u << IndexBits;
    static constexpr unsigned MaxBytes = 256;
    struct Entry {
        std::atomic_flag busy{};
        uint16_t size = 0;
        uint8_t count, units, flags, producer;
        uint64_t pc;
        decltype(Profile::resolve) resolve;
        decltype(Profile::resolve_pair) pair;
        decltype(Profile::resolve_partial_pair) partial;
        decltype(Profile::resolve_sequence) sequence;
        uint32_t words[BlockMax];
        std::byte ops[MaxBytes];
    };
    std::array<Entry, Slots> entries;

    Entry& At(uint64_t pc) {
        const auto hash = uint32_t((pc >> 2) ^ (pc >> 32)) * 2654435769u;
        return entries[hash >> (32 - IndexBits)];
    }

    struct Snapshot {
        uint16_t size;
        uint8_t count, units, flags, producer;
        std::byte ops[MaxBytes];
    };

    // Never wait on another vCPU, and never hold a lock over an allocator,
    // JIT callback or cache-pressure exit.
    bool Load(uint64_t pc, const uint8_t* code, const Profile& profile, Snapshot& out) {
        auto& slot = At(pc);
        if (slot.busy.test_and_set(std::memory_order_acquire)) return false;
        const bool hit = slot.size && slot.pc == pc && slot.resolve == profile.resolve &&
                         slot.pair == profile.resolve_pair && slot.partial == profile.resolve_partial_pair &&
                         slot.sequence == profile.resolve_sequence &&
                         !std::memcmp(code, slot.words, slot.count * sizeof(uint32_t));
        if (hit) {
            out.size = slot.size;
            out.count = slot.count;
            out.units = slot.units;
            out.flags = slot.flags;
            out.producer = slot.producer;
            std::memcpy(out.ops, slot.ops, slot.size);
        }
        slot.busy.clear(std::memory_order_release);
        return hit;
    }

    void Store(const BasicBlock& block, size_t size, const uint32_t* words, const Profile& profile, int producer) {
        static_assert(std::is_trivially_copyable_v<DecodedOpWithDataSlot>);
        const auto bytes = size - sizeof(BasicBlock);
        if (bytes > MaxBytes) return;
        auto& slot = At(block.start_pc());
        if (slot.busy.test_and_set(std::memory_order_acquire)) return;
        slot.pc = block.start_pc();
        slot.resolve = profile.resolve;
        slot.pair = profile.resolve_pair;
        slot.partial = profile.resolve_partial_pair;
        slot.sequence = profile.resolve_sequence;
        slot.producer = producer;
        slot.count = block.inst_count();
        slot.flags = block.flags;
        slot.units = block.sentinel_slot_index;
        slot.size = bytes;
        std::memcpy(slot.words, words, slot.count * sizeof(uint32_t));
        std::memcpy(slot.ops, block.FirstOp(), bytes);
        slot.busy.clear(std::memory_order_release);
    }
};
static_assert(sizeof(BrowserDecodeCache) <= 14 * 1024 * 1024);
}  // namespace fiberish::aarch64::detail
