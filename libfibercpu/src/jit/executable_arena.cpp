#include "jit/executable_arena.h"

#include <iterator>
#include <limits>
#include <utility>

#include <asmjit/core/virt_mem.h>
#ifdef __APPLE__
#include <libkern/OSCacheControl.h>
#include <pthread.h>
#include <sys/mman.h>
#endif

namespace fiberish {
namespace {

constexpr size_t kDefaultArenaBytes = 128 * 1024 * 1024;

struct SharedArena {
    std::mutex mutex;
    std::shared_ptr<ExecutableArena> instance;
};

SharedArena& ArenaState() {
    static SharedArena state;
    return state;
}

}  // namespace

ExecutableArena::Region::Region(std::shared_ptr<ExecutableArena> arena, size_t offset, size_t size)
    : arena_(std::move(arena)), offset_(offset), size_(size) {}

ExecutableArena::Region::~Region() { arena_->Release(offset_, size_); }

ExecutableArena::ExecutableArena(uint8_t* code, size_t capacity) : code_{code, {{0, capacity}}}, capacity_(capacity) {}

ExecutableArena::~ExecutableArena() {
#ifndef __APPLE__
    asmjit::VirtMem::DualMapping mapping{code_.base, code_.writable};
    (void)asmjit::VirtMem::release_dual_mapping(mapping, capacity_);
#else
    munmap(code_.base, capacity_);
#endif
}

std::shared_ptr<ExecutableArena> ExecutableArena::Shared(size_t requested_bytes) {
    const size_t page_size = asmjit::VirtMem::info().page_size;
    if (requested_bytes > std::numeric_limits<size_t>::max() - (page_size - 1)) return {};
    const size_t rounded = (requested_bytes + page_size - 1) & ~(page_size - 1);

    auto& state = ArenaState();
    std::lock_guard lock(state.mutex);
    if (state.instance) {
        if (rounded && rounded != state.instance->capacity_) return {};
        return state.instance;
    }

    const size_t capacity = rounded ? rounded : kDefaultArenaBytes;
#ifndef __APPLE__
    asmjit::VirtMem::DualMapping mapping{};
    if (asmjit::VirtMem::alloc_dual_mapping(asmjit::Out(mapping), capacity, asmjit::VirtMem::MemoryFlags::kAccessRWX) !=
        asmjit::Error::kOk)
        return {};
    if (asmjit::VirtMem::protect(mapping.rx, capacity, asmjit::VirtMem::MemoryFlags::kNone) != asmjit::Error::kOk) {
        (void)asmjit::VirtMem::release_dual_mapping(mapping, capacity);
        return {};
    }
    state.instance = std::shared_ptr<ExecutableArena>(new ExecutableArena(static_cast<uint8_t*>(mapping.rx), capacity));
    state.instance->code_.writable = static_cast<uint8_t*>(mapping.rw);
#else
    const auto map_code = [capacity](void* hint) -> uint8_t* {
        // A single virtual address lets Rosetta invalidate translated code
        // when the x64 backend recycles space in this arena.
        void* memory =
            mmap(hint, capacity, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANON | MAP_JIT, -1, 0);
        return memory == MAP_FAILED ? nullptr : static_cast<uint8_t*>(memory);
    };
    auto* code = map_code(nullptr);
    if (!code) return {};
    state.instance = std::shared_ptr<ExecutableArena>(new ExecutableArena(code, capacity));
#endif
    return state.instance;
}

ExecutableArena::Usage ExecutableArena::SharedUsage() {
    auto& state = ArenaState();
    std::lock_guard lock(state.mutex);
    if (!state.instance) return {};
    const auto& arena = *state.instance;
    std::lock_guard arena_lock(arena.mutex_);
    return {arena.capacity_, arena.used_bytes_};
}

std::unique_ptr<ExecutableArena::Region> ExecutableArena::Reserve(size_t bytes) {
    if (!bytes || bytes > capacity_) return {};
    const size_t page_size = asmjit::VirtMem::info().page_size;
    const size_t size = (bytes + page_size - 1) & ~(page_size - 1);
    std::lock_guard lock(mutex_);
    if (size > capacity_ - used_bytes_) return {};
    auto& free_ranges = code_.free_ranges;
    for (auto it = free_ranges.begin(); it != free_ranges.end(); ++it) {
        if (it->second < size) continue;
        const auto [offset, available] = *it;
#ifndef __APPLE__
        if (asmjit::VirtMem::protect(code_.base + offset, size, asmjit::VirtMem::MemoryFlags::kAccessRX) !=
            asmjit::Error::kOk)
            return {};
#endif
        free_ranges.erase(it);
        if (available > size) free_ranges.emplace(offset + size, available - size);
        used_bytes_ += size;
        return std::unique_ptr<Region>(new Region(shared_from_this(), offset, size));
    }
    return {};
}

void ExecutableArena::Release(size_t offset, size_t size) {
#ifndef __APPLE__
    // Retiring the executable view also invalidates translations that
    // cannot observe writes made through the writable alias.
    if (asmjit::VirtMem::protect(code_.base + offset, size, asmjit::VirtMem::MemoryFlags::kNone) != asmjit::Error::kOk)
        return;
#endif
    std::lock_guard lock(mutex_);
    used_bytes_ -= size;
    auto& free_ranges = code_.free_ranges;
    auto next = free_ranges.lower_bound(offset);
    if (next != free_ranges.begin()) {
        const auto prev = std::prev(next);
        if (prev->first + prev->second == offset) {
            offset = prev->first;
            size += prev->second;
            free_ranges.erase(prev);
        }
    }
    if (next != free_ranges.end() && offset + size == next->first) {
        size += next->second;
        free_ranges.erase(next);
    }
    free_ranges.emplace(offset, size);
}

#ifndef __APPLE__
ScopedJitWrite::ScopedJitWrite() = default;
ScopedJitWrite::~ScopedJitWrite() = default;

void FlushJitInstructions(void* writable, void* executable, size_t bytes) {
    if (writable != executable) asmjit::VirtMem::flush_instruction_cache(writable, bytes);
    asmjit::VirtMem::flush_instruction_cache(executable, bytes);
}
#else
ScopedJitWrite::ScopedJitWrite() {
    if (pthread_jit_write_protect_supported_np()) pthread_jit_write_protect_np(0);
}

ScopedJitWrite::~ScopedJitWrite() {
    if (pthread_jit_write_protect_supported_np()) pthread_jit_write_protect_np(1);
}

void FlushJitInstructions(void*, void* executable, size_t bytes) { sys_icache_invalidate(executable, bytes); }
#endif

}  // namespace fiberish
