#pragma once

#include <cstdint>

namespace fiberish {
// Native static storage in the shared CoreCLR linear memory. The matching JS
// descriptor uses byte offsets, not managed object addresses.
enum BrowserControlWord : unsigned {
    BrowserIrqSequence = 0,
    BrowserIrqFlags = 1,
    BrowserJitReadySequence = 2,
    BrowserJitReceivedSequence = 3,
    BrowserJitDriverActive = 4,
    BrowserControlWordCount = 5,
};
constexpr uint32_t BrowserIrqJitReady = 1u << 14;

uint32_t BrowserInterruptSequence();
bool BrowserJitDriverReady();
bool BrowserJitNeedsReceipt();
uint32_t BrowserJitReceived();
}  // namespace fiberish
