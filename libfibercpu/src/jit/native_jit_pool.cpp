#include "jit/native_jit_pool.h"

#include <algorithm>
#include <array>
#include <bit>
#include <cstring>
#include <mutex>
#include <new>
#include <thread>
#include <unordered_map>

#include "jit/executable_arena.h"

namespace fiberish {
namespace {

struct Request {
    NativeJitPool::Prepare prepare;
    std::shared_ptr<NativeJitTicket> ticket;
};

// Michael-Scott queue with permanently allocated nodes. Tagged links make
// a delayed CAS fail after a node is reused; a delayed reader only reads
// atomics. Other threads can advance a tail left behind by a producer.
class RequestQueue {
    static constexpr uint16_t kNodes = 256;
    static constexpr uint64_t kIndexMask = 2 * kNodes - 1;
    struct Node {
        std::atomic<uint64_t> next{0};
        std::atomic<Request*> request{nullptr};
    };
    static_assert(std::atomic<uint64_t>::is_always_lock_free);
    static_assert(std::atomic<Request*>::is_always_lock_free);

    std::array<Node, kNodes> nodes_;
    std::array<std::atomic<uint64_t>, kNodes / 64> occupied_{};
    alignas(64) std::atomic<uint64_t> head_{1};
    alignas(64) std::atomic<uint64_t> tail_{1};

    static uint16_t Index(uint64_t link) { return uint16_t(link & kIndexMask); }
    static uint64_t Updated(uint64_t previous, uint16_t index) {
        return ((previous & ~kIndexMask) + (kIndexMask + 1)) | index;
    }
    Node& At(uint16_t index) { return nodes_[index - 1]; }

    uint16_t Acquire() {
        for (size_t i = 0; i < occupied_.size(); ++i) {
            auto bits = occupied_[i].load();
            while (~bits) {
                const unsigned bit = std::countr_zero(~bits);
                if (occupied_[i].compare_exchange_weak(bits, bits | (uint64_t{1} << bit)))
                    return uint16_t(i * 64 + bit + 1);
            }
        }
        return 0;
    }

    void Release(uint16_t index) {
        --index;
        occupied_[index / 64].fetch_and(~(uint64_t{1} << (index % 64)));
    }

public:
    RequestQueue() { occupied_[0].store(1); }

    bool HasRoom() const {
        for (const auto& word : occupied_)
            if (~word.load(std::memory_order_relaxed)) return true;
        return false;
    }

    bool Push(Request* request) {
        const auto index = Acquire();
        if (!index) return false;
        auto& node = At(index);
        node.request.store(request, std::memory_order_relaxed);
        node.next.store(Updated(node.next.load(), 0));

        for (;;) {
            auto tail = tail_.load();
            auto& last = At(Index(tail));
            auto next = last.next.load();
            if (tail_.load() != tail) continue;
            if (Index(next)) {
                tail_.compare_exchange_weak(tail, Updated(tail, Index(next)));
                continue;
            }
            if (!last.next.compare_exchange_weak(next, Updated(next, index))) continue;
            tail_.compare_exchange_strong(tail, Updated(tail, index));
            return true;
        }
    }

    std::unique_ptr<Request> Pop() {
        for (;;) {
            auto head = head_.load();
            auto tail = tail_.load();
            const auto next = Index(At(Index(head)).next.load());
            if (head_.load() != head) continue;
            if (Index(head) == Index(tail)) {
                if (!next) return {};
                tail_.compare_exchange_weak(tail, Updated(tail, next));
                continue;
            }
            if (!next) continue;
            auto* request = At(next).request.load(std::memory_order_relaxed);
            if (!head_.compare_exchange_weak(head, Updated(head, next))) continue;
            Release(Index(head));
            return std::unique_ptr<Request>(request);
        }
    }
};

constexpr size_t kSlabBytes = 64 * 1024;
constexpr uint64_t kClosed = uint64_t{1} << 63;
constexpr uint64_t kFlushing = uint64_t{1} << 63;

}  // namespace

struct NativeJitPool::State {
    struct Entry {
        std::shared_ptr<const NativeJitCode> code;
        std::vector<std::shared_ptr<NativeJitTicket>> waiters;
        bool complete = false;
        NativeJitReadyCode reusable{};
    };
    struct Shard {
        std::mutex mutex;
        std::unordered_map<std::string, Entry> entries;
    };
    using ReadyIndex = std::array<std::atomic<const NativeJitReadyCode*>, size_t{1} << 18>;

    RequestQueue queue;
    std::array<Shard, 32> cache;
    std::once_flag ready_init;
    std::unique_ptr<ReadyIndex> ready_storage;
    std::atomic<ReadyIndex*> ready{nullptr};
    std::vector<std::unique_ptr<NativeJitCodeWriter>> writers;
    std::vector<std::thread> workers;
    std::atomic<uint64_t> submitters{0};
    std::atomic<uint64_t> wake{0};
    // Both guests and compilers hold a lease on the current generation.
    std::atomic<uint64_t> activities{0};
    std::atomic<uint64_t> generation{1};
    std::atomic<bool> stopping{false};
    std::once_flag stop_once;
    const size_t slab_limit;
    // Allocation is serialized once per 64 KiB, never per emitted block.
    std::mutex allocation;
    std::vector<std::unique_ptr<ExecutableArena::Region>> slabs;
    std::vector<uint32_t> free_slabs;
    std::unique_ptr<std::atomic<uint8_t>[]> referenced;
    std::vector<uint64_t> last_retired;
    uint32_t clock = 0;
    const size_t recipe_limit;
    std::atomic<size_t> recipes{0};

    explicit State(size_t code_budget)
        : slab_limit(code_budget / kSlabBytes),
          slabs(slab_limit + 1),
          referenced(std::make_unique<std::atomic<uint8_t>[]>(slab_limit + 1)),
          last_retired(slab_limit + 1),
          recipe_limit(code_budget / 256) {
        for (size_t i = slab_limit; i; --i) free_slabs.push_back(static_cast<uint32_t>(i));
    }

    void Touch(uint32_t id) const {
        if (id && !referenced[id].load(std::memory_order_relaxed)) referenced[id].store(1, std::memory_order_relaxed);
    }

    uint32_t Allocate() {
        std::lock_guard lock(allocation);
        if (!free_slabs.empty()) {
            auto arena = ExecutableArena::Shared();
            if (auto slab = arena ? arena->Reserve(kSlabBytes) : nullptr) {
                const auto id = free_slabs.back();
                free_slabs.pop_back();
                slabs[id] = std::move(slab);
                return id;
            }
        }
        if (free_slabs.size() != slab_limit) RequestFlush();
        return 0;
    }

    // Only called with the generation gate closed and no active leases.
    // Each published plan owns one contiguous allocation, so all entry
    // points of a region survive or are retired together.
    void Reclaim() {
        const auto live = slab_limit - free_slabs.size();
        size_t remaining = (live + 3) / 4;
        while (remaining) {
            clock = clock % slab_limit + 1;
            if (!slabs[clock] || referenced[clock].exchange(0, std::memory_order_relaxed)) continue;
            last_retired[clock] = generation.load(std::memory_order_relaxed);
            slabs[clock].reset();
            free_slabs.push_back(clock);
            --remaining;
        }
        ClearReadyCode();
        size_t retained = 0;
        for (auto& shard : cache) {
            std::erase_if(shard.entries, [&](const auto& pair) {
                const auto& code = pair.second.code;
                return !code || !code->slab || !slabs[code->slab];
            });
            retained += shard.entries.size();
            for (const auto& [key, entry] : shard.entries)
                if (entry.reusable.hint) PublishReadyCode(entry.reusable);
        }
        recipes.store(retained, std::memory_order_relaxed);
    }

    void WakeAll() {
        wake.fetch_add(1, std::memory_order_release);
        wake.notify_all();
    }

    bool TryEnter(uint64_t& active) {
        do {
            if (active & kFlushing) return false;
        } while (!activities.compare_exchange_weak(active, active + 1, std::memory_order_acq_rel));
        return true;
    }

    void Leave() {
        if (activities.fetch_sub(1, std::memory_order_acq_rel) == (kFlushing | 1)) WakeAll();
    }

    void RequestFlush() {
        if (!(activities.fetch_or(kFlushing, std::memory_order_acq_rel) & kFlushing)) WakeAll();
    }

    // Probe adjacent slots to retain several recipes that hash to one bucket.
    // Entries are immutable once published and are reclaimed at the flush barrier.
    static constexpr size_t ready_probes = 4;

    const NativeJitReadyCode* FindReadyCode(uint64_t hint) const {
        const auto* index = ready.load(std::memory_order_acquire);
        if (!index) return nullptr;
        for (size_t i = 0; i < ready_probes; ++i) {
            const auto* entry = (*index)[(hint + i) % index->size()].load(std::memory_order_acquire);
            if (!entry) return nullptr;
            if (entry->hint == hint) {
                Touch(entry->code->slab);
                return entry;
            }
        }
        return nullptr;
    }

    void PublishReadyCode(const NativeJitReadyCode& entry) {
        auto* index = ready.load(std::memory_order_acquire);
        if (!index) {
            std::call_once(ready_init, [&] {
                ready_storage.reset(new (std::nothrow) ReadyIndex{});
                ready.store(ready_storage.get(), std::memory_order_release);
            });
            index = ready.load(std::memory_order_acquire);
            if (!index) return;
        }
        for (size_t i = 0; i < ready_probes; ++i) {
            auto& slot = (*index)[(entry.hint + i) % index->size()];
            const NativeJitReadyCode* empty = nullptr;
            if (!slot.load(std::memory_order_relaxed) &&
                slot.compare_exchange_strong(empty, &entry, std::memory_order_release, std::memory_order_relaxed))
                return;
        }
        (*index)[entry.hint % index->size()].store(&entry, std::memory_order_release);
    }

    void ClearReadyCode() {
        if (auto* index = ready.load(std::memory_order_relaxed))
            for (auto& entry : *index) entry.store(nullptr, std::memory_order_relaxed);
    }
};

struct NativeJitCodeWriter::Storage {
    NativeJitPool::State& pool;
    uint32_t current = 0;
    size_t used = 0;
};

NativeJitCodeWriter::NativeJitCodeWriter(NativeJitPool& pool) : storage_(new Storage{*pool.state_, {}, 0}) {}
NativeJitCodeWriter::~NativeJitCodeWriter() = default;

uint8_t* NativeJitCodeWriter::Install(std::span<const uint8_t> code) {
    if (code.empty() || code.size() > kSlabBytes) return nullptr;
    auto& writer = *storage_;
    if (writer.pool.activities.load(std::memory_order_relaxed) & kFlushing) return nullptr;
    if (!writer.current || writer.used + code.size() > kSlabBytes) {
        writer.current = writer.pool.Allocate();
        if (!writer.current) return nullptr;
        writer.used = 0;
    }
    auto& slab = writer.pool.slabs[writer.current];
    auto* executable = slab->Data() + writer.used;
    auto* writable = slab->WritableData() + writer.used;
    {
        const ScopedJitWrite write;
        std::memcpy(writable, code.data(), code.size());
    }
    FlushJitInstructions(writable, executable, code.size());
    writer.used += (code.size() + 15) & ~size_t{15};
    return executable;
}

void NativeJitTicket::Complete(Status status, std::shared_ptr<const NativeJitCode> code) {
    code_ = std::move(code);
    status_.store(status, std::memory_order_release);
    mailbox_->ready.store(true, std::memory_order_release);
}

std::shared_ptr<NativeJitPool> NativeJitPool::Create(unsigned workers, size_t code_budget) noexcept {
    if (!workers) return {};
    try {
        return std::shared_ptr<NativeJitPool>(new NativeJitPool(workers, code_budget));
    } catch (...) {
        return {};
    }
}

NativeJitPool::NativeJitPool(unsigned workers, size_t code_budget) : state_(std::make_unique<State>(code_budget)) {
    for (unsigned i = 0; i < workers; ++i) state_->writers.emplace_back(new NativeJitCodeWriter(*this));
    try {
        for (unsigned i = 0; i < workers; ++i) state_->workers.emplace_back([this, i] { RunWorker(i); });
    } catch (...) {
        Stop();
        throw;
    }
}

NativeJitPool::~NativeJitPool() { Stop(); }

bool NativeJitPool::CanSubmit() const {
    return !FlushRequested() && !(state_->submitters.load(std::memory_order_relaxed) & kClosed) &&
           state_->queue.HasRoom();
}

const NativeJitReadyCode* NativeJitPool::FindReadyCode(uint64_t hint) const { return state_->FindReadyCode(hint); }

std::shared_ptr<const NativeJitTicket> NativeJitPool::Submit(Prepare prepare,
                                                             std::shared_ptr<NativeJitMailbox> mailbox) {
    auto& state = *state_;
    if (!CanSubmit()) return {};
    auto ticket = std::make_shared<NativeJitTicket>();
    ticket->mailbox_ = std::move(mailbox);
    auto request = std::make_unique<Request>(Request{std::move(prepare), ticket});
    auto active = state.submitters.load();
    do {
        if (active & kClosed) return {};
    } while (!state.submitters.compare_exchange_weak(active, active + 1));

    auto activities = state.activities.load(std::memory_order_acquire);
    bool accepted = false;
    if (state.TryEnter(activities)) {
        auto* pending = request.release();
        accepted = state.queue.Push(pending);
        if (!accepted)
            delete pending;
        else {
            state.wake.fetch_add(1, std::memory_order_release);
            state.wake.notify_one();
        }
        state.Leave();
    }
    if (state.submitters.fetch_sub(1) & kClosed) state.submitters.notify_all();
    return accepted ? ticket : nullptr;
}

void NativeJitPool::Stop() {
    auto& state = *state_;
    std::call_once(state.stop_once, [&] {
        state.submitters.fetch_or(kClosed);
        for (auto active = state.submitters.load(); active != kClosed; active = state.submitters.load())
            state.submitters.wait(active);
        state.stopping.store(true, std::memory_order_release);
        state.WakeAll();
        for (auto& worker : state.workers) worker.join();
        state.activities.fetch_and(~kFlushing, std::memory_order_release);
        state.activities.notify_all();
    });
}

void NativeJitPool::RunWorker(unsigned index) {
    auto& state = *state_;
    using Status = NativeJitTicket::Status;
    const auto process = [&](std::unique_ptr<Request> request) {
        NativeJitPlan plan;
        try {
            plan = request->prepare();
        } catch (...) {
            request->ticket->Complete(Status::Unavailable);
            return;
        }
        if (!plan.compile) {
            request->ticket->Complete(Status::Unavailable);
            return;
        }
        auto& shard = state.cache[std::hash<std::string>{}(plan.key) % state.cache.size()];
        State::Entry* entry;
        {
            std::lock_guard lock(shard.mutex);
            if (const auto found = shard.entries.find(plan.key); found != shard.entries.end()) {
                auto& existing = found->second;
                if (existing.code) state.Touch(existing.code->slab);
                if (existing.complete)
                    request->ticket->Complete(existing.code ? Status::Ready : Status::Unavailable, existing.code);
                else
                    existing.waiters.push_back(std::move(request->ticket));
                return;
            }
            if (state.recipes.fetch_add(1, std::memory_order_relaxed) >= state.recipe_limit) {
                state.recipes.fetch_sub(1, std::memory_order_relaxed);
                if (state.recipe_limit) state.RequestFlush();
                request->ticket->Complete(Status::Unavailable);
                return;
            }
            const auto position = shard.entries.try_emplace(std::move(plan.key)).first;
            entry = &position->second;
            if (plan.reuse_hint) entry->reusable = {plan.reuse_hint, position->first, nullptr};
            entry->waiters.push_back(std::move(request->ticket));
        }

        std::shared_ptr<const NativeJitCode> code;
        try {
            auto result = plan.compile(*state.writers[index]);
            if (!result.entries.empty()) {
                const auto id = state.writers[index]->storage_->current;
                result.slab = 0;
                if (id) {
                    const auto base = reinterpret_cast<uintptr_t>(state.slabs[id]->Data());
                    if (std::ranges::all_of(result.entries, [base](auto pc) { return pc - base < kSlabBytes; }))
                        result.slab = id;
                }
                code = std::make_shared<const NativeJitCode>(std::move(result));
            }
        } catch (...) {
            // A failed emitter or allocation leaves the interpreter in place.
        }
        std::vector<std::shared_ptr<NativeJitTicket>> waiters;
        {
            std::lock_guard lock(shard.mutex);
            entry->code = code;
            entry->complete = true;
            if (code && entry->reusable.hint) {
                entry->reusable.code = code.get();
                state.PublishReadyCode(entry->reusable);
            }
            waiters.swap(entry->waiters);
        }
        for (const auto& waiter : waiters) waiter->Complete(code ? Status::Ready : Status::Unavailable, code);
    };

    for (;;) {
        const auto wake = state.wake.load(std::memory_order_acquire);
        if (state.stopping.load(std::memory_order_acquire)) {
            while (auto request = state.queue.Pop()) request->ticket->Complete(Status::Canceled);
            return;
        }

        auto active = state.activities.load(std::memory_order_acquire);
        if (state.TryEnter(active)) {
            auto request = state.queue.Pop();
            const bool worked = bool(request);
            if (request) process(std::move(request));
            state.Leave();
            if (worked) continue;
        } else if (index == 0 && active == kFlushing) {
            // All generated code users and publishers have left the old
            // generation. No worker may install code until the gate reopens.
            while (auto request = state.queue.Pop()) request->ticket->Complete(Status::Canceled);
            state.Reclaim();
            for (auto& writer : state.writers) {
                auto& slot = writer->storage_->current;
                if (slot && !state.slabs[slot]) slot = 0;
            }
            state.generation.fetch_add(1, std::memory_order_relaxed);
            state.activities.store(0, std::memory_order_release);
            state.activities.notify_all();
            state.WakeAll();
            continue;
        }
        state.wake.wait(wake, std::memory_order_acquire);
    }
}

std::atomic<uint8_t>* NativeJitPool::ReferenceBits() const { return state_->referenced.get(); }

bool NativeJitPool::SlabSurvived(uint32_t slab, uint64_t previous_generation) const {
    // IDs and even executable addresses can be reused. The generation at
    // which the previous occupant was retired is the authoritative test.
    return slab && slab <= state_->slab_limit && state_->last_retired[slab] < previous_generation;
}

bool NativeJitPool::FlushRequested() const {
    return (state_->activities.load(std::memory_order_relaxed) & kFlushing) != 0;
}

uint64_t NativeJitPool::Generation() const { return state_->generation.load(std::memory_order_relaxed); }

void NativeJitPool::EnterGuest() {
    auto active = state_->activities.load(std::memory_order_acquire);
    while (!state_->TryEnter(active)) {
        state_->activities.wait(active, std::memory_order_acquire);
        active = state_->activities.load(std::memory_order_acquire);
    }
}

void NativeJitPool::LeaveGuest() { state_->Leave(); }

NativeJitExecution::NativeJitExecution(std::shared_ptr<NativeJitPool> pool) : pool_(std::move(pool)) {
    if (pool_) pool_->EnterGuest();
}

NativeJitExecution::~NativeJitExecution() {
    if (pool_) pool_->LeaveGuest();
}

}  // namespace fiberish
