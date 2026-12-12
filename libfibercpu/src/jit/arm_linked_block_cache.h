#pragma once

#include <cstdint>

namespace fiberish {
struct EmuState;

namespace aarch64::detail {
struct BasicBlock;

bool LinkedBlockCacheEnabled();
bool TryLinkedBlockCache(EmuState& state, BasicBlock& block);
uint64_t LinkedBlockHitCount();
uint64_t LinkedPageRegionHitCount();
void LogLinkedBlockCacheProfile();
}  // namespace aarch64::detail
}  // namespace fiberish
