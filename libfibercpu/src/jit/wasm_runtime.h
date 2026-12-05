#pragma once

#include <cstdint>
#include <unordered_map>
#include <vector>
#if FIBERCPU_AARCH64_HOT_PROFILE
#include <array>
#include <string>
#endif

namespace fiberish {

extern "C" {
int fiber_wasm_table_pool_grow(int pool_size);
int fiber_wasm_compile_and_install(int table_slot, const uint8_t* bytes, int size, int read_slow_idx = -1,
                                   int write_slow_idx = -1);
void fiber_wasm_table_clear_slot(int table_slot);
double fiber_wasm_now_ms();
}

class WasmTablePool {
public:
    // Slot numbers are absolute indices into the indirect function table.
    uint32_t Size() const { return static_cast<uint32_t>(slots_.size()); }
    uint32_t LiveSlots() const { return Size() - static_cast<uint32_t>(free_slots_.size()); }
    bool Contains(uintptr_t slot) const;

    int Acquire(uint32_t capacity, void* owner, const void* arena = nullptr);
    // At capacity, rotate through unscoped slots or pick the oldest slot in
    // the requesting arena.
    int NextVictim(const void* arena = nullptr);
    // Leave the function table entry intact for callers that install first.
    void* ReplaceOwner(int slot, void* owner);
    bool Release(int slot, const void* expected_owner);
    void ReleaseArena(const void* arena);
    void Reset(void (*detach)(void* owner, int slot, void* context), void* context);
#if FIBERCPU_AARCH64_HOT_PROFILE
    void ProfileEntry(uintptr_t slot);
    std::string ProfileSnapshot() const;
#endif

private:
    struct Slot {
        void* owner = nullptr;
        const void* arena = nullptr;
        uint64_t allocation_order = 0;
#if FIBERCPU_AARCH64_HOT_PROFILE
        uint64_t sample_uses = 0;
#endif
    };
#if FIBERCPU_AARCH64_HOT_PROFILE
    void ProfileRetire(const Slot& slot, bool replaced);
    uint64_t sampled_uses_ = 0;
    std::array<uint64_t, 5> replaced_uses_{}, released_uses_{};
#endif

    bool Grow(uint32_t capacity);
    void RebuildFreeSlots();

    int base_ = -1;
    uint32_t eviction_cursor_ = 0;
    uint64_t next_allocation_order_ = 0;
    std::vector<int> free_slots_;
    std::vector<Slot> slots_;
    std::unordered_map<const void*, uint32_t> arena_counts_;
};

}  // namespace fiberish
