#pragma once

#include "aarch64/aarch64.h"

namespace fiberish::aarch64::detail {

enum class BuilderOperand { Word, Immediate, Mask, Width, Operation, Mode, Shift, Rd, Rn, Rm, Ra };

}  // namespace fiberish::aarch64::detail
