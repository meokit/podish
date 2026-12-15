#include "browser_host_control.h"
#include "bindings.h"

#include <algorithm>
#include <chrono>
#if FIBERCPU_AARCH64_WASM_JIT
#include "jit/arm_direct_jit.h"
#endif
#if defined(__EMSCRIPTEN_PTHREADS__)
#include <emscripten/atomic.h>
#endif

namespace {
alignas(64) uint32_t words[fiberish::BrowserControlWordCount]{};

uint32_t Load(unsigned index) { return __atomic_load_n(&words[index], __ATOMIC_SEQ_CST); }

uint32_t Take(uint32_t mask) {
    auto flags = Load(fiberish::BrowserIrqFlags);
    for (;;) {
        const auto matched = flags & mask;
        if (!matched) return 0;
        if (__atomic_compare_exchange_n(&words[fiberish::BrowserIrqFlags], &flags, flags & ~matched, true,
                                        __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST))
            return matched;
    }
}
}  // namespace

namespace fiberish {
uint32_t BrowserInterruptSequence() { return Load(BrowserIrqSequence); }
bool BrowserJitDriverReady() { return Load(BrowserJitDriverActive) != 0; }
uint32_t BrowserJitReceived() { return Load(BrowserJitReceivedSequence); }
bool BrowserJitNeedsReceipt() {
    return static_cast<int32_t>(Load(BrowserJitReadySequence) - Load(BrowserJitReceivedSequence)) > 0;
}
}  // namespace fiberish

uintptr_t X86_BrowserSharedControlAddress() { return reinterpret_cast<uintptr_t>(words); }
uint32_t X86_BrowserIrqTake(uint32_t mask) { return Take(mask); }

// Read-only probe for managed mode-3 renewal. Workers may be active: it only
// performs atomic loads, never clears or consumes an IRQ, and never invokes
// PollWasmJit/ArmWasmJitPoll/ReapWasmAsync or host interrupt callbacks. Each
// call performs a fresh load so an IRQ arriving between slices is observed at
// the next renewal boundary. The caller supplies the currently actionable
// runnable-path interrupt mask; bits gated on live waiter/tunnel state remain
// excluded until their managed owner exists.
int X86_BrowserRenewalPending(uint32_t runnable_mask) {
    // A flag may arrive after this load and before the caller renews; the next
    // per-slice check observes it. Leaving the flag untouched preserves the
    // scheduler's normal runnable PollPendingInterrupts consumption.
    if (Load(fiberish::BrowserIrqFlags) & runnable_mask) return 1;
#if FIBERCPU_AARCH64_WASM_JIT
    if (fiberish::BrowserJitDriverReady()) {
        // Driver active: pure shared-sequence reads, no JS boundary.
        if (fiberish::BrowserJitNeedsReceipt()) return 1;
    } else if (fiberish::ArmWasmJitNeedsEventLoop()) {
        // Standalone qualification path without the independent driver; this
        // is the existing read-only async-capacity query (no Poll/Reap).
        return 1;
    }
#endif
    return 0;
}

void X86_BrowserIrqSignal(uint32_t bits) {
    if (!bits) return;
    __atomic_fetch_or(&words[fiberish::BrowserIrqFlags], bits, __ATOMIC_SEQ_CST);
    __atomic_fetch_add(&words[fiberish::BrowserIrqSequence], 1, __ATOMIC_SEQ_CST);
#if defined(__EMSCRIPTEN_PTHREADS__)
    // Direct Wasm memory.atomic.notify, not emscripten_futex_wake/JS.
    emscripten_atomic_notify(&words[fiberish::BrowserIrqSequence], UINT32_MAX);
#endif
}

uint32_t X86_BrowserIrqWait(uint32_t mask, int timeout_ms) {
#if defined(__EMSCRIPTEN_PTHREADS__)
    using Clock = std::chrono::steady_clock;
    // Recheck published flags even if a notification did not wake this worker.
    constexpr int64_t poll_ns = 100'000'000;
    const auto deadline =
        timeout_ms >= 0 ? Clock::now() + std::chrono::milliseconds(timeout_ms) : Clock::time_point::max();
    for (;;) {
        const auto seq = Load(fiberish::BrowserIrqSequence);
        if (auto matched = Take(mask)) return matched;
        int64_t ns = poll_ns;
        if (timeout_ms >= 0) {
            const auto remaining =
                std::chrono::duration_cast<std::chrono::nanoseconds>(deadline - Clock::now()).count();
            if (remaining <= 0) return Take(mask);
            ns = std::min<int64_t>(remaining, poll_ns);
        }
        // Capture seq before taking flags: an IRQ arriving between the
        // check and wait changes seq, so the wait returns not-equal.
        emscripten_atomic_wait_u32(&words[fiberish::BrowserIrqSequence], seq, ns);
    }
#else
    // Standalone private-memory Wasm conformance binaries have no host
    // IRQ driver. Never emit atomic.wait against unshared memory.
    (void)timeout_ms;
    return Take(mask);
#endif
}
