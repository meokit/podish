#pragma once

#include "../common.h"

// The LLVM backend lowers markers in the baked kernel's IR before its
// optimization pipeline. Keep Builder continuations that contain those
// markers in the kernel even when Clang compiles the bitcode with -O1.
#ifdef FIBERCPU_LLVM_BLOCK_TEMPLATE
#define FIBERCPU_BUILDER_INLINE __attribute__((always_inline))
#else
#define FIBERCPU_BUILDER_INLINE
#endif
