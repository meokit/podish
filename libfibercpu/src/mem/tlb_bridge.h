#pragma once

#include <cstdint>
#include <span>
#include "mem/tlb_api.h"

// Per-instance bridge from C++ callers to the installed Rust TLB log table.
//
// The constructor creates exactly one Rust log from the table installed by
// X86_SetTlbApiV1. If no table is installed or `create` returns null, the
// instance stays invalid forever and every operation returns false without
// touching outputs. Live operations delegate directly to the installed table
// and succeed only when it returns 1. The wrapper adds no locking or
// allocations for live accesses and copies no pages through a fixed temporary,
// though the Rust backend may lock internally; it never advances a cursor on
// its own. The owner must finish all calls on the instance before destroying
// it.
namespace fiberish {

class RuntimeTlbLog final {
public:
    RuntimeTlbLog() noexcept;
    ~RuntimeTlbLog() noexcept;

    RuntimeTlbLog(const RuntimeTlbLog&) = delete;
    RuntimeTlbLog& operator=(const RuntimeTlbLog&) = delete;
    RuntimeTlbLog(RuntimeTlbLog&&) = delete;
    RuntimeTlbLog& operator=(RuntimeTlbLog&&) = delete;

    bool valid() const noexcept;
    bool cursor(FkTlbCursorV1& out) const noexcept;
    bool publish_pages(std::span<const uint32_t> pages) const noexcept;
    bool publish_all() const noexcept;
    bool read_since(const FkTlbCursorV1& from, std::span<uint32_t> pages, FkTlbReadV1& out) const noexcept;

private:
    const FkTlbApiV1* table_ = nullptr;
    void* handle_ = nullptr;
};

}  // namespace fiberish
