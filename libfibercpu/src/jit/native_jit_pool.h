#pragma once

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <functional>
#include <memory>
#include <span>
#include <string>
#include <string_view>
#include <vector>

namespace fiberish {

class NativeJitPool;

// Executable slabs belong to the run. Each worker appends to its own slab.
class NativeJitCodeWriter {
public:
    uint8_t* Install(std::span<const uint8_t> code);
    ~NativeJitCodeWriter();

private:
    friend class NativeJitPool;
    explicit NativeJitCodeWriter(NativeJitPool& pool);
    struct Storage;
    std::unique_ptr<Storage> storage_;
};

struct NativeJitCode {
    std::vector<uintptr_t> entries;
    std::vector<uint16_t> arm_page_offsets;
    size_t prefix_instructions = 0;
    uint32_t slab = 0;  // one-based, valid only under the generation lease
};

struct NativeJitPlan {
    std::string key;
    std::function<NativeJitCode(NativeJitCodeWriter&)> compile;
    uint64_t reuse_hint = 0;
};

struct NativeJitReadyCode {
    uint64_t hint;
    std::string_view key;
    const NativeJitCode* code;
};

struct NativeJitMailbox {
    std::atomic<bool> ready{false};
};

class NativeJitTicket {
public:
    enum class Status : uint8_t { Pending, Ready, Unavailable, Canceled };

    Status GetStatus() const { return status_.load(std::memory_order_acquire); }
    // Read only after observing Ready.
    const NativeJitCode& Code() const { return *code_; }

private:
    friend class NativeJitPool;
    std::shared_ptr<const NativeJitCode> code_;
    std::shared_ptr<NativeJitMailbox> mailbox_;
    std::atomic<Status> status_{Status::Pending};
    void Complete(Status status, std::shared_ptr<const NativeJitCode> code = {});
};

class NativeJitPool {
public:
    using Prepare = std::function<NativeJitPlan()>;

    static std::shared_ptr<NativeJitPool> Create(unsigned workers, size_t code_budget) noexcept;
    ~NativeJitPool();

    // The caller continues interpreting when the bounded queue is full.
    bool CanSubmit() const;
    std::shared_ptr<const NativeJitTicket> Submit(Prepare prepare, std::shared_ptr<NativeJitMailbox> mailbox);
    // The guest must hold a NativeJitExecution lease and check the recipe key.
    const NativeJitReadyCode* FindReadyCode(uint64_t hint) const;
    std::atomic<uint8_t>* ReferenceBits() const;
    // Under a guest lease. Also handles caches that skipped multiple generations.
    bool SlabSurvived(uint32_t slab, uint64_t previous_generation) const;
    bool FlushRequested() const;
    uint64_t Generation() const;
    void Stop();

private:
    explicit NativeJitPool(unsigned workers, size_t code_budget);
    friend class NativeJitCodeWriter;
    friend class NativeJitExecution;
    struct State;
    std::unique_ptr<State> state_;
    void RunWorker(unsigned index);
    void EnterGuest();
    void LeaveGuest();
};

// A guest holds this lease until all native frames for its slice have unwound.
class NativeJitExecution {
public:
    explicit NativeJitExecution(std::shared_ptr<NativeJitPool> pool);
    ~NativeJitExecution();
    NativeJitExecution(const NativeJitExecution&) = delete;
    NativeJitExecution& operator=(const NativeJitExecution&) = delete;

    uint64_t Generation() const { return pool_ ? pool_->Generation() : 0; }
    bool FlushRequested() const { return pool_ && pool_->FlushRequested(); }

private:
    std::shared_ptr<NativeJitPool> pool_;
};

}  // namespace fiberish
