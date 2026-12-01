#pragma once

#include <cstddef>
#include <cstdint>
#include <map>
#include <memory>
#include <mutex>

namespace fiberish {

// A process-wide allocation budget for native JIT code.
class ExecutableArena final : public std::enable_shared_from_this<ExecutableArena> {
    struct Pool {
        uint8_t* base;
        std::map<size_t, size_t> free_ranges;
        uint8_t* writable = nullptr;
    };

public:
    struct Usage {
        size_t capacity;
        size_t total;
    };

    class Region {
    public:
        ~Region();
        Region(const Region&) = delete;
        Region& operator=(const Region&) = delete;
        uint8_t* Data() const { return arena_->code_.base + offset_; }
        uint8_t* WritableData() const {
            return (arena_->code_.writable ? arena_->code_.writable : arena_->code_.base) + offset_;
        }
        size_t Size() const { return size_; }

    private:
        friend class ExecutableArena;
        Region(std::shared_ptr<ExecutableArena> arena, size_t offset, size_t size);

        std::shared_ptr<ExecutableArena> arena_;
        const size_t offset_;
        const size_t size_;
    };

    static std::shared_ptr<ExecutableArena> Shared(size_t requested_bytes = 0);
    static Usage SharedUsage();
    ~ExecutableArena();
    std::unique_ptr<Region> Reserve(size_t bytes);

private:
    ExecutableArena(uint8_t* code, size_t capacity);
    void Release(size_t offset, size_t size);

    Pool code_;
    const size_t capacity_;
    mutable std::mutex mutex_;
    size_t used_bytes_ = 0;
};

class ScopedJitWrite {
public:
    ScopedJitWrite();
    ~ScopedJitWrite();
    ScopedJitWrite(const ScopedJitWrite&) = delete;
    ScopedJitWrite& operator=(const ScopedJitWrite&) = delete;
};

void FlushJitInstructions(void* writable, void* executable, size_t bytes);

}  // namespace fiberish
