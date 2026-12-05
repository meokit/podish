#include "jit/wasm_runtime.h"

#include <emscripten/em_js.h>
#include <cassert>
#include <utility>

namespace fiberish {

// ============================================================================
// JS / WebAssembly Runtime Bridge (CoreCLR-compatible wasmTable + wasmMemory)
// ============================================================================

// clang-format off
EM_JS(int, fiber_wasm_table_pool_grow_js, (int pool_size), {
    var tbl = (typeof wasmTable !== 'undefined')
                  ? wasmTable
                  : (typeof __indirect_function_table !== 'undefined' ? __indirect_function_table : null);
    if (!tbl || typeof wasmMemory === 'undefined') return -1;
    try {
        return tbl.grow(pool_size);
    } catch (e) {
        console.error('[WasmJIT] table.grow failed:', e);
        return -1;
    }
});

EM_JS(int, fiber_wasm_compile_and_install_js,
      (int table_slot, const uint8_t* ptr, int len, int read_slow_idx, int write_slow_idx), {
          var tbl = (typeof wasmTable !== 'undefined')
                        ? wasmTable
                        : (typeof __indirect_function_table !== 'undefined' ? __indirect_function_table : null);
          if (!tbl || typeof wasmMemory === 'undefined') return 0;
          try {
              var bytes = (typeof SharedArrayBuffer !== 'undefined' && HEAPU8.buffer instanceof SharedArrayBuffer)
                              ? HEAPU8.slice(ptr, ptr + len)
                              : HEAPU8.subarray(ptr, ptr + len);
              var mod = new WebAssembly.Module(bytes);
              var imports = {
                  env : {
                      memory : wasmMemory,
                      __indirect_function_table : tbl,
                  }
              };
              if (read_slow_idx >= 0) imports.env.read_slow = tbl.get(read_slow_idx);
              if (write_slow_idx >= 0) imports.env.write_slow = tbl.get(write_slow_idx);
              var inst = new WebAssembly.Instance(mod, imports);
              tbl.set(table_slot, inst.exports.f);
              return 1;
          } catch (e) {
              console.error('[WasmJIT] compile/instantiate failed (len=' + len + '):', e);
              return 0;
          }
      });

EM_JS(void, fiber_wasm_table_clear_slot_js, (int table_slot), {
    var tbl = (typeof wasmTable !== 'undefined')
                  ? wasmTable
                  : (typeof __indirect_function_table !== 'undefined' ? __indirect_function_table : null);
    if (tbl) tbl.set(table_slot, null);
});

EM_JS(double, fiber_wasm_now_ms_js, (),
      { return (typeof performance !== 'undefined' && performance.now) ? performance.now() : Date.now(); });
// clang-format on

int fiber_wasm_table_pool_grow(int pool_size) { return fiber_wasm_table_pool_grow_js(pool_size); }

int fiber_wasm_compile_and_install(int table_slot, const uint8_t* bytes, int size, int read_slow_idx,
                                   int write_slow_idx) {
    return fiber_wasm_compile_and_install_js(table_slot, bytes, size, read_slow_idx, write_slow_idx);
}

void fiber_wasm_table_clear_slot(int table_slot) { fiber_wasm_table_clear_slot_js(table_slot); }

double fiber_wasm_now_ms() { return fiber_wasm_now_ms_js(); }

bool WasmTablePool::Contains(uintptr_t slot) const {
    return base_ >= 0 && slot - static_cast<uintptr_t>(base_) < Size();
}

bool WasmTablePool::Grow(uint32_t capacity) {
    if (base_ >= 0) return true;
    slots_.reserve(capacity);
    free_slots_.reserve(capacity);
    const int base = fiber_wasm_table_pool_grow(static_cast<int>(capacity));
    if (base < 0) return false;

    slots_.resize(capacity);
    base_ = base;
    RebuildFreeSlots();
    return true;
}

void WasmTablePool::RebuildFreeSlots() {
    free_slots_.clear();
    for (uint32_t offset = Size(); offset > 0; --offset) free_slots_.push_back(base_ + static_cast<int>(offset - 1));
    eviction_cursor_ = 0;
    next_allocation_order_ = 0;
}

int WasmTablePool::Acquire(uint32_t capacity, void* owner, const void* arena) {
    if (!Grow(capacity) || free_slots_.empty()) return -1;
    const int slot = free_slots_.back();
    free_slots_.pop_back();
    slots_[slot - base_] = {owner, arena, next_allocation_order_++};
    if (arena) ++arena_counts_[arena];
    return slot;
}

int WasmTablePool::NextVictim(const void* arena) {
    if (slots_.empty() || !free_slots_.empty()) return -1;
    if (!arena) {
        for (uint32_t scanned = 0; scanned < Size(); ++scanned) {
            const auto offset = eviction_cursor_;
            eviction_cursor_ = (offset + 1) % Size();
            if (!slots_[offset].arena) return base_ + static_cast<int>(offset);
        }
        return -1;
    }

    if (!arena_counts_.contains(arena)) return -1;
    uint32_t victim = Size();
    for (uint32_t offset = 0; offset < Size(); ++offset) {
        const auto& slot = slots_[offset];
        if (slot.arena == arena && (victim == Size() || slot.allocation_order < slots_[victim].allocation_order))
            victim = offset;
    }
    return victim == Size() ? -1 : base_ + static_cast<int>(victim);
}

void* WasmTablePool::ReplaceOwner(int slot, void* owner) {
    assert(Contains(slot) && slots_[slot - base_].owner);
    auto& entry = slots_[slot - base_];
    entry.allocation_order = next_allocation_order_++;
    return std::exchange(entry.owner, owner);
}

bool WasmTablePool::Release(int slot, const void* expected_owner) {
    if (!Contains(slot)) return false;
    auto& entry = slots_[slot - base_];
    if (!entry.owner || entry.owner != expected_owner) return false;
    if (entry.arena) {
        auto found = arena_counts_.find(entry.arena);
        assert(found != arena_counts_.end() && found->second);
        if (--found->second == 0) arena_counts_.erase(found);
    }
    entry = {};
    fiber_wasm_table_clear_slot(slot);
    free_slots_.push_back(slot);
    return true;
}

void WasmTablePool::ReleaseArena(const void* arena) {
    for (uint32_t offset = 0; offset < Size(); ++offset) {
        const auto& entry = slots_[offset];
        if (entry.owner && entry.arena == arena) Release(base_ + static_cast<int>(offset), entry.owner);
    }
    assert(!arena || !arena_counts_.contains(arena));
}

void WasmTablePool::Reset(void (*detach)(void*, int, void*), void* context) {
    for (uint32_t offset = 0; offset < Size(); ++offset) {
        auto& entry = slots_[offset];
        if (!entry.owner) continue;
        const int slot = base_ + static_cast<int>(offset);
        detach(entry.owner, slot, context);
        entry = {};
        fiber_wasm_table_clear_slot(slot);
    }
    arena_counts_.clear();
    RebuildFreeSlots();
}

}  // namespace fiberish
