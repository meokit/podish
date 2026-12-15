#pragma once

#include "mem/tlb_api.h"

#include <cstddef>
#include <cstdio>
#include <cstdlib>

// Integration callers only: libfibercpu itself has no accessor dependency.
extern "C" const FkTlbApiV1* fk_tlb_api_v1(size_t size);

// Standalone tests and tools must install the linked Rust TLB table before
// creating any engine or MMU. Checks stay active under NDEBUG, and repeated
// calls still validate the table and installation state.
inline void FkTlbBootstrap() {
    const FkTlbApiV1* table = fk_tlb_api_v1(sizeof(FkTlbApiV1));
    if (table == nullptr) {
        std::fprintf(stderr, "tlb bootstrap failed: fk_tlb_api_v1(sizeof=%zu) returned null\n", sizeof(FkTlbApiV1));
        std::abort();
    }
    if (X86_SetTlbApiV1(table) != 1 || X86_TlbApiInstalled() != 1) {
        std::fprintf(stderr, "tlb bootstrap failed: Rust TLB API installation rejected\n");
        std::abort();
    }
}
