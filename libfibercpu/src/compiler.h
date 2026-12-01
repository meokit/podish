#pragma once

#if defined(_MSC_VER)
#define FIBERCPU_FORCE_INLINE __forceinline
#define FIBERCPU_COLD_NOINLINE __declspec(noinline)
#elif defined(__GNUC__) || defined(__clang__)
#define FIBERCPU_FORCE_INLINE inline __attribute__((always_inline))
#define FIBERCPU_COLD_NOINLINE __attribute__((cold, noinline))
#else
#define FIBERCPU_FORCE_INLINE inline
#define FIBERCPU_COLD_NOINLINE
#endif

#define FORCE_INLINE FIBERCPU_FORCE_INLINE
#define A64_FORCE_INLINE FIBERCPU_FORCE_INLINE

#if defined(__clang__)
#if __has_feature(address_sanitizer)
#define FIBERCPU_ASAN 1
#endif
#endif
#if defined(__SANITIZE_ADDRESS__) && !defined(FIBERCPU_ASAN)
#define FIBERCPU_ASAN 1
#endif

// AddressSanitizer can keep shadow-address temporaries in registers across
// threaded calls. Use the standard ABI for instrumented handlers.
#if defined(FIBERCPU_ASAN)
#define FIBERCPU_HANDLER_ABI
#elif defined(__clang__) && (defined(__x86_64__) || defined(_M_X64) || defined(__aarch64__) || defined(_M_ARM64))
// The unqualified C++ attribute probe can miss preserve_none on Apple Clang.
#if __has_attribute(preserve_none)
#define FIBERCPU_HANDLER_ABI __attribute__((preserve_none))
#else
#define FIBERCPU_HANDLER_ABI
#endif
#elif __has_cpp_attribute(preserve_none)
#define FIBERCPU_HANDLER_ABI __attribute__((preserve_none))
#else
#define FIBERCPU_HANDLER_ABI
#endif

#define ATTR_PRESERVE_NONE FIBERCPU_HANDLER_ABI

#if defined(FIBERCPU_ASAN) && !defined(FIBERCPU_AARCH64_STANDARD_THREAD_ABI)
#define FIBERCPU_AARCH64_STANDARD_THREAD_ABI 1
#endif

#if FIBERCPU_AARCH64_JIT_X64 && defined(_WIN32)
#define FIBERCPU_AARCH64_HANDLER_ABI __attribute__((sysv_abi))
#elif defined(FIBERCPU_AARCH64_STANDARD_THREAD_ABI) || FIBERCPU_AARCH64_JIT_X64
#define FIBERCPU_AARCH64_HANDLER_ABI
#else
#define FIBERCPU_AARCH64_HANDLER_ABI FIBERCPU_HANDLER_ABI
#endif
