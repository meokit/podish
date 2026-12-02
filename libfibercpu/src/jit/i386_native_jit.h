#pragma once

#include <cstdint>

namespace fiberish {

struct BasicBlock;
struct EmuState;

uint16_t I386NativeJitHotThreshold(const EmuState& state);
void CompileHotI386NativeBlock(EmuState& state, BasicBlock& block);
void PublishI386NativeBlocks(EmuState& state);

}  // namespace fiberish
