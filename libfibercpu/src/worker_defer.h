#pragma once

#include <cstdint>

namespace fiberish {

struct EmuState;

// True only while a versioned worker slice owns the state. All checks live at
// callback boundaries so non-worker execution and installed callbacks stay
// untouched.
bool WorkerDeferActive(const EmuState* state);
void WorkerAddConsumedWork(EmuState* state, uint64_t work);
bool WorkerDeferInterrupt(EmuState* state, uint8_t vector);
bool WorkerDeferFault(EmuState* state, uint32_t access, uint64_t address);
void WorkerDeferMemHook(EmuState* state);
void WorkerDeferLog(EmuState* state);
bool WorkerDeferGlobalLog();
EmuState* WorkerDeferSwapThreadState(EmuState* state);

}  // namespace fiberish
