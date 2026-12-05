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

#if FIBERCPU_AARCH64_HOT_PROFILE
EM_JS(void, fiber_wasm_profile_install_js, (int slot, const uint8_t* ptr, int len), {
    var p = globalThis.__podishWasmReuseProfile;
    var now = performance.now();
    if (!p) {
        p = globalThis.__podishWasmReuseProfile = {
            slots: new Map(), hashes: new Map(), installs:0, exact:0, other:0, same:0,
            replaced:0, released:0, replaceAge:[0,0,0,0,0], releaseAge:[0,0,0,0,0],
            bytes:0, matchBytes:0, peakBytes:0, last:now,
            retire:function(slot,replace,now) {
                var old=this.slots.get(slot); if (!old) return;
                var age=now-old.at;
                var bucket=age<1?0:age<10?1:age<100?2:age<1000?3:4;
                if(replace) { this.replaced++; this.replaceAge[bucket]++; }
                else { this.released++; this.releaseAge[bucket]++; }
                var group=this.hashes.get(old.hash); group.delete(slot);
                if(!group.size) this.hashes.delete(old.hash);
                this.slots.delete(slot); this.bytes-=old.bytes.length;
            },
        };
    }
    var bytes=HEAPU8.slice(ptr,ptr+len);
    var h=2166136261;
    for(var i=0;i<len;i++) h=Math.imul(h^bytes[i],16777619);
    var key=(h>>>0)+":"+len;
    var group=p.hashes.get(key), matched=false, other=false;
    if(group) for(var prior of group) {
        var prev=p.slots.get(prior).bytes;
        var equal=true;
        for(var i=0;i<len;i++) if(prev[i]!==bytes[i]) {equal=false;break;}
        if(equal) { matched=true; if(prior!==slot) other=true; }
    }
    p.installs++;
    if(matched) {p.exact++;p.matchBytes+=len; if(other)p.other++;else p.same++;}
    p.retire(slot,true,now);
    group=p.hashes.get(key);
    if(!group) {group=new Set();p.hashes.set(key,group);}
    group.add(slot);p.slots.set(slot,{hash:key,bytes:bytes,at:now});
    p.bytes+=len; p.peakBytes=Math.max(p.peakBytes,p.bytes);
    if(now-p.last>=10000) {
        console.warn("[wasm live reuse profile] "+JSON.stringify({
            installs:p.installs, exact:p.exact, other:p.other, same:p.same, matchBytes:p.matchBytes,
            replaced:p.replaced,released:p.released,replaceAge:p.replaceAge,releaseAge:p.releaseAge,
            live:p.slots.size,liveBytes:p.bytes,peakBytes:p.peakBytes}));
        p.last=now;
    }
});
EM_JS(void, fiber_wasm_profile_clear_js, (int slot), {
    var p=globalThis.__podishWasmReuseProfile;
    if(p) p.retire(slot,false,performance.now());
});
#endif

EM_JS(double, fiber_wasm_now_ms_js, (),
      { return (typeof performance !== 'undefined' && performance.now) ? performance.now() : Date.now(); });
// clang-format on

int fiber_wasm_table_pool_grow(int pool_size) { return fiber_wasm_table_pool_grow_js(pool_size); }

int fiber_wasm_compile_and_install(int table_slot, const uint8_t* bytes, int size, int read_slow_idx,
                                   int write_slow_idx) {
    const int result = fiber_wasm_compile_and_install_js(table_slot, bytes, size, read_slow_idx, write_slow_idx);
#if FIBERCPU_AARCH64_HOT_PROFILE
    if (result) fiber_wasm_profile_install_js(table_slot, bytes, size);
#endif
    return result;
}

void fiber_wasm_table_clear_slot(int table_slot) {
#if FIBERCPU_AARCH64_HOT_PROFILE
    fiber_wasm_profile_clear_js(table_slot);
#endif
    fiber_wasm_table_clear_slot_js(table_slot);
}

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
#if FIBERCPU_AARCH64_HOT_PROFILE
    ProfileRetire(entry, true);
    entry.sample_uses = 0;
#endif
    entry.allocation_order = next_allocation_order_++;
    return std::exchange(entry.owner, owner);
}

bool WasmTablePool::Release(int slot, const void* expected_owner) {
    if (!Contains(slot)) return false;
    auto& entry = slots_[slot - base_];
    if (!entry.owner || entry.owner != expected_owner) return false;
#if FIBERCPU_AARCH64_HOT_PROFILE
    ProfileRetire(entry, false);
#endif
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
#if FIBERCPU_AARCH64_HOT_PROFILE
        ProfileRetire(entry, false);
#endif
        entry = {};
        fiber_wasm_table_clear_slot(slot);
    }
    arena_counts_.clear();
    RebuildFreeSlots();
}

#if FIBERCPU_AARCH64_HOT_PROFILE
namespace {
unsigned UseBucket(uint64_t uses) { return uses == 0 ? 0 : uses == 1 ? 1 : uses < 8 ? 2 : uses < 64 ? 3 : 4; }
}
void WasmTablePool::ProfileEntry(uintptr_t slot) {
    if (!Contains(slot)) return;
    auto& entry = slots_[slot - base_];
    if (!entry.owner) return;
    ++entry.sample_uses;
    ++sampled_uses_;
}
void WasmTablePool::ProfileRetire(const Slot& slot, bool replaced) {
    ++(replaced ? replaced_uses_ : released_uses_)[UseBucket(slot.sample_uses)];
}
std::string WasmTablePool::ProfileSnapshot() const {
    std::array<uint64_t, 5> live{};
    for (const auto& slot : slots_)
        if (slot.owner) ++live[UseBucket(slot.sample_uses)];
    std::string result = "global_samples=" + std::to_string(sampled_uses_) +
                         " global_live=" + std::to_string(LiveSlots()) +
                         " global_arenas=" + std::to_string(arena_counts_.size()) + " ";
    const auto append = [&](const char* name, const auto& counts) {
        result += name;
        result += '=';
        for (auto n : counts) {
            result += std::to_string(n);
            result += ',';
        }
        result += ' ';
    };
    append("global_replaced_uses", replaced_uses_);
    append("global_released_uses", released_uses_);
    append("global_live_uses", live);
    return result;
}
#endif
}  // namespace fiberish
