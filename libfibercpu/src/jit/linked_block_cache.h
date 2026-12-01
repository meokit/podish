#pragma once

#include <cstdint>

namespace fiberish {

struct EmuState;
struct BasicBlock;

bool LinkedBlockCacheEnabled();
bool LinkedPageRegionsEnabled();
bool TryLinkedBlockCache(EmuState& state, BasicBlock& block);
uint64_t LinkedBlockHitCount();
uint64_t LinkedPageRegionHitCount();

}  // namespace fiberish
