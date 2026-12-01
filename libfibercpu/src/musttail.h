#pragma once

#include "compiler.h"

#if __has_cpp_attribute(clang::musttail)
#define ATTR_MUSTTAIL [[clang::musttail]]
#define FIBERCPU_HAS_MUSTTAIL 1
#elif __has_cpp_attribute(gnu::musttail)
#define ATTR_MUSTTAIL [[gnu::musttail]]
#define FIBERCPU_HAS_MUSTTAIL 1
#elif __has_cpp_attribute(msvc::musttail)
#define ATTR_MUSTTAIL [[msvc::musttail]]
#define FIBERCPU_HAS_MUSTTAIL 1
#else
#define ATTR_MUSTTAIL
#define FIBERCPU_HAS_MUSTTAIL 0
#endif
