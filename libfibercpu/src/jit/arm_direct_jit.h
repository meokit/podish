#pragma once

#include "aarch64/aarch64.h"
#if FIBERCPU_AARCH64_HOT_PROFILE
#include <string>
#endif

namespace fiberish::aarch64::detail {
extern "C" FIBERCPU_AARCH64_HANDLER_ABI int64_t FiberArmJitLeave(A64_HANDLER_PARAMS);
#if FIBERCPU_AARCH64_WASM_JIT
FIBERCPU_AARCH64_HANDLER_ABI int64_t ArmWasmJitBranchIndirect(A64_HANDLER_PARAMS);
FIBERCPU_AARCH64_HANDLER_ABI int64_t ArmWasmJitBranchDirect(A64_HANDLER_PARAMS);
#endif
}  // namespace fiberish::aarch64::detail

namespace fiberish {
struct EmuState;
bool ArmDirectJitEnabled(const EmuState& state);
bool ArmDirectRegionEnabled(const EmuState& state);
bool ArmDirectSharedEnabled();
void InitializeArmDirectBlock(EmuState& state, aarch64::detail::BasicBlock& block);
void ObserveArmDirectHotBlock(EmuState& state, aarch64::detail::BasicBlock& block);
#if !FIBERCPU_AARCH64_WASM_JIT
void PublishArmDirectBlocks(EmuState& state);
#endif
#if FIBERCPU_AARCH64_WASM_JIT
void ArmWasmJitPoll();
bool ArmWasmJitNeedsEventLoop();
void ArmWasmJitOnBlockInvalidate(aarch64::detail::BasicBlock& block);
#if FIBERCPU_AARCH64_HOT_PROFILE
std::string ArmWasmGlobalProfile();
#endif
#endif
}  // namespace fiberish
