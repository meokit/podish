#pragma once

#include "mem/tlb_api.h"

#include <array>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <limits>

// Integration callers only: libfibercpu itself has no accessor dependency.
extern "C" const FkTlbApiV1* fk_tlb_api_v1(size_t size);

namespace fk_tlb_api_test_detail {

inline void Require(bool ok, const char* what, int line) {
    if (ok)
        return;
    std::fprintf(stderr, "tlb api test failed at line %d: %s\n", line, what);
    std::abort();
}

inline bool SameCursor(const FkTlbCursorV1& a, const FkTlbCursorV1& b) {
    return a.identity == b.identity && a.sequence == b.sequence;
}

} // namespace fk_tlb_api_test_detail

// Shared Native/Browser conformance test for the V1 TLB invalidation table.
// Zero-initialize buffers; checks stay active under NDEBUG.
inline void FkTlbApiV1Test() {
    using fk_tlb_api_test_detail::Require;
    using fk_tlb_api_test_detail::SameCursor;
#define FK_TLB_REQUIRE(expr) Require(static_cast<bool>(expr), #expr, __LINE__)

    constexpr uint32_t kSentinel = 0xA5A5A5A5u;
    FK_TLB_REQUIRE(sizeof(FkTlbCursorV1) == 16);
    FK_TLB_REQUIRE(sizeof(FkTlbReadV1) == 24);
    FK_TLB_REQUIRE(sizeof(FkTlbApiV1) == 8 + 6 * sizeof(void*));

    const size_t exact_size = sizeof(FkTlbApiV1);
    const FkTlbApiV1* api = fk_tlb_api_v1(exact_size);
    FK_TLB_REQUIRE(api != nullptr);
    FK_TLB_REQUIRE(fk_tlb_api_v1(0) == nullptr);
    FK_TLB_REQUIRE(fk_tlb_api_v1(exact_size - 1) == nullptr);
    FK_TLB_REQUIRE(fk_tlb_api_v1(exact_size + 1) == nullptr);
    FK_TLB_REQUIRE(fk_tlb_api_v1(std::numeric_limits<size_t>::max()) == nullptr);
    FK_TLB_REQUIRE(fk_tlb_api_v1(exact_size) == api);
    FK_TLB_REQUIRE(api->version == FkTlbApiVersionV1);
    FK_TLB_REQUIRE(api->size == exact_size);
    FK_TLB_REQUIRE(api->create != nullptr && api->destroy != nullptr && api->cursor != nullptr &&
                   api->publish_pages != nullptr && api->publish_all != nullptr && api->read_since != nullptr);

    api->destroy(nullptr);
    void* log = api->create();
    FK_TLB_REQUIRE(log != nullptr);
    auto cursor_of = [&](void* handle) {
        FkTlbCursorV1 result{};
        Require(api->cursor(handle, &result) == 1, "cursor", __LINE__);
        return result;
    };
    const FkTlbCursorV1 start = cursor_of(log);
    FK_TLB_REQUIRE(start.identity != 0 && start.sequence == 0);
    void* other = api->create();
    FK_TLB_REQUIRE(other != nullptr && other != log);
    const FkTlbCursorV1 foreign0 = cursor_of(other);
    FK_TLB_REQUIRE(foreign0.identity != start.identity && foreign0.sequence == 0);

    std::array<uint32_t, 1024> pages{};
    std::array<uint32_t, 1025> larger{};
    std::array<uint32_t, 1025> tokens{};
    auto read_ok = [&](void* handle, const FkTlbCursorV1& from, uint32_t* output, size_t capacity) {
        FkTlbReadV1 result{};
        result.through = {0x1111u, 0x2222u};
        result.change = 0xFFFFFFFFu;
        result.count = 0xFFFFFFFFu;
        Require(api->read_since(handle, &from, output, capacity, &result) == 1, "read_since success", __LINE__);
        return result;
    };
    auto untouched = [&](const auto& output, size_t begin) {
        for (size_t i = begin; i < output.size(); ++i)
            Require(output[i] == kSentinel, "output modified", __LINE__);
    };
    auto expect_flush = [&](void* handle, const FkTlbCursorV1& from, const FkTlbCursorV1& through, auto& output,
                            size_t capacity) {
        output.fill(kSentinel);
        const FkTlbReadV1 result = read_ok(handle, from, output.data(), capacity);
        Require(result.change == FkTlbChangeFlushAllV1 && result.count == 0, "FlushAll", __LINE__);
        Require(SameCursor(result.through, through), "FlushAll through", __LINE__);
        untouched(output, 0);
    };
    auto expect_unchanged = [&](void* handle, const FkTlbCursorV1& from, const FkTlbCursorV1& through, auto& output,
                                size_t capacity) {
        output.fill(kSentinel);
        const FkTlbReadV1 result = read_ok(handle, from, output.data(), capacity);
        Require(result.change == FkTlbChangeUnchangedV1 && result.count == 0, "Unchanged", __LINE__);
        Require(SameCursor(result.through, through), "Unchanged through", __LINE__);
        untouched(output, 0);
    };
    auto expect_pages = [&](void* handle, const FkTlbCursorV1& from, const uint32_t* expected, size_t count,
                            auto& output, size_t capacity) {
        Require(count > 0 && count <= capacity && capacity <= output.size(), "test prefix", __LINE__);
        output.fill(kSentinel);
        const FkTlbReadV1 result = read_ok(handle, from, output.data(), capacity);
        Require(result.change == FkTlbChangePagesV1 && result.count == count, "Pages", __LINE__);
        Require(result.through.identity == from.identity && result.through.sequence == from.sequence + count,
                "Pages through", __LINE__);
        for (size_t i = 0; i < count; ++i)
            Require(output[i] == expected[i], "Pages token", __LINE__);
        untouched(output, count);
        return result.through;
    };

    // Foreign and future cursors flush before any publication.
    expect_flush(log, foreign0, start, pages, pages.size());
    FkTlbCursorV1 future0 = start;
    future0.sequence += 1;
    expect_flush(log, future0, start, pages, pages.size());

    // Invalid arguments reject without writing or mutating the log.
    const size_t too_many = (std::numeric_limits<size_t>::max() >> 1) / sizeof(uint32_t) + 1;
    std::array<uint32_t, 8> rejected_pages{};
    rejected_pages.fill(kSentinel);
    alignas(8) std::array<uint8_t, 64> raw{};
    raw.fill(0x5Au);
    const auto raw_before = raw;
    FkTlbReadV1 rejected_read{};
    rejected_read.through = {0x1111u, 0x2222u};
    rejected_read.change = 0xEEEEEEEEu;
    rejected_read.count = 0xDDDDDDDDu;
    const auto* misaligned_pages = reinterpret_cast<const uint32_t*>(raw.data() + 1);
    auto* misaligned_out_pages = reinterpret_cast<uint32_t*>(raw.data() + 1);
    auto* misaligned_cursor_out = reinterpret_cast<FkTlbCursorV1*>(raw.data() + 1);
    const auto* misaligned_cursor_in = reinterpret_cast<const FkTlbCursorV1*>(raw.data() + 1);
    auto* misaligned_read_out = reinterpret_cast<FkTlbReadV1*>(raw.data() + 1);
    FK_TLB_REQUIRE(api->cursor(nullptr, &rejected_read.through) == 0);
    FK_TLB_REQUIRE(api->cursor(log, nullptr) == 0);
    FK_TLB_REQUIRE(api->cursor(log, misaligned_cursor_out) == 0);
    FK_TLB_REQUIRE(api->publish_pages(nullptr, rejected_pages.data(), 1) == 0);
    FK_TLB_REQUIRE(api->publish_pages(log, nullptr, 1) == 0);
    FK_TLB_REQUIRE(api->publish_pages(log, misaligned_pages, 1) == 0);
    FK_TLB_REQUIRE(api->publish_pages(log, rejected_pages.data(), too_many) == 0);
    FK_TLB_REQUIRE(api->publish_all(nullptr) == 0);
    FK_TLB_REQUIRE(api->read_since(nullptr, &start, rejected_pages.data(), 1, &rejected_read) == 0);
    FK_TLB_REQUIRE(api->read_since(log, nullptr, rejected_pages.data(), 1, &rejected_read) == 0);
    FK_TLB_REQUIRE(api->read_since(log, misaligned_cursor_in, rejected_pages.data(), 1, &rejected_read) == 0);
    FK_TLB_REQUIRE(api->read_since(log, &start, nullptr, 1, &rejected_read) == 0);
    FK_TLB_REQUIRE(api->read_since(log, &start, misaligned_out_pages, 1, &rejected_read) == 0);
    FK_TLB_REQUIRE(api->read_since(log, &start, rejected_pages.data(), too_many, &rejected_read) == 0);
    FK_TLB_REQUIRE(api->read_since(log, &start, rejected_pages.data(), 1, nullptr) == 0);
    FK_TLB_REQUIRE(api->read_since(log, &start, rejected_pages.data(), 1, misaligned_read_out) == 0);
    FK_TLB_REQUIRE(raw == raw_before);
    for (uint32_t token : rejected_pages)
        FK_TLB_REQUIRE(token == kSentinel);
    FK_TLB_REQUIRE(rejected_read.through.identity == 0x1111u);
    FK_TLB_REQUIRE(rejected_read.through.sequence == 0x2222u);
    FK_TLB_REQUIRE(rejected_read.change == 0xEEEEEEEEu && rejected_read.count == 0xDDDDDDDDu);
    FK_TLB_REQUIRE(SameCursor(cursor_of(log), start));
    expect_unchanged(log, start, start, pages, pages.size());

    // Empty publish (including null pages) is a no-op; zero capacity allows null pages.
    FK_TLB_REQUIRE(api->publish_pages(log, nullptr, 0) == 1);
    FK_TLB_REQUIRE(api->publish_pages(log, rejected_pages.data(), 0) == 1);
    expect_unchanged(log, start, start, pages, pages.size());
    FkTlbReadV1 no_pages{};
    no_pages.change = 0xFFFFFFFFu;
    no_pages.count = 0xFFFFFFFFu;
    FK_TLB_REQUIRE(api->read_since(log, &start, nullptr, 0, &no_pages) == 1);
    FK_TLB_REQUIRE(no_pages.change == FkTlbChangeUnchangedV1 && no_pages.count == 0);
    FK_TLB_REQUIRE(SameCursor(no_pages.through, start));

    // Sibling publications preserve order and duplicates; reads never advance the local cursor.
    const std::array<uint32_t, 4> first_batch{0x11u, 0x22u, 0x11u, 0u};
    const std::array<uint32_t, 2> second_batch{0x22u, 0x11u};
    const std::array<uint32_t, 6> merged{0x11u, 0x22u, 0x11u, 0u, 0x22u, 0x11u};
    FK_TLB_REQUIRE(api->publish_pages(log, first_batch.data(), first_batch.size()) == 1);
    FK_TLB_REQUIRE(api->publish_pages(log, second_batch.data(), second_batch.size()) == 1);
    const FkTlbCursorV1 after_siblings = expect_pages(log, start, merged.data(), merged.size(), pages, pages.size());
    const FkTlbCursorV1 repeated = expect_pages(log, start, merged.data(), merged.size(), pages, pages.size());
    FK_TLB_REQUIRE(SameCursor(repeated, after_siblings));
    expect_unchanged(log, after_siblings, after_siblings, pages, pages.size());
    FK_TLB_REQUIRE(SameCursor(cursor_of(log), after_siblings));

    // Larger output gets only the published prefix; short or absent output flushes.
    const std::array<uint32_t, 2> prefix{7u, 8u};
    FK_TLB_REQUIRE(api->publish_pages(log, prefix.data(), prefix.size()) == 1);
    const FkTlbCursorV1 after_prefix =
        expect_pages(log, after_siblings, prefix.data(), prefix.size(), pages, pages.size());
    expect_flush(log, after_siblings, after_prefix, pages, 1);
    no_pages.change = 0xFFFFFFFFu;
    no_pages.count = 0xFFFFFFFFu;
    FK_TLB_REQUIRE(api->read_since(log, &after_siblings, nullptr, 0, &no_pages) == 1);
    FK_TLB_REQUIRE(no_pages.change == FkTlbChangeFlushAllV1 && no_pages.count == 0);
    FK_TLB_REQUIRE(SameCursor(no_pages.through, after_prefix));
    FK_TLB_REQUIRE(api->read_since(log, &after_prefix, nullptr, 0, &no_pages) == 1);
    FK_TLB_REQUIRE(no_pages.change == FkTlbChangeUnchangedV1 && no_pages.count == 0);
    FK_TLB_REQUIRE(SameCursor(no_pages.through, after_prefix));

    // Exact 1024 lag at a nonzero cursor stays page-wise; 1025 requires FlushAll
    // even with sufficient output capacity.
    for (size_t i = 0; i < pages.size(); ++i)
        tokens[i] = 0x1000u + static_cast<uint32_t>(i);
    FK_TLB_REQUIRE(api->publish_pages(log, tokens.data(), pages.size()) == 1);
    const FkTlbCursorV1 after_1024 = expect_pages(log, after_prefix, tokens.data(), pages.size(), pages, pages.size());
    const uint32_t extra = 0x2222u;
    FK_TLB_REQUIRE(api->publish_pages(log, &extra, 1) == 1);
    const FkTlbCursorV1 after_extra = expect_pages(log, after_1024, &extra, 1, pages, pages.size());
    expect_flush(log, after_prefix, after_extra, pages, pages.size());
    expect_flush(log, after_prefix, after_extra, larger, larger.size());
    expect_unchanged(log, after_extra, after_extra, pages, pages.size());

    // More than 1024 valid pages publish a single full flush.
    for (size_t i = 0; i < larger.size(); ++i)
        tokens[i] = 0x3000u + static_cast<uint32_t>(i);
    FK_TLB_REQUIRE(api->publish_pages(log, tokens.data(), larger.size()) == 1);
    FkTlbCursorV1 expected_full_flush = after_extra;
    expected_full_flush.sequence += 1;
    expect_flush(log, after_extra, expected_full_flush, larger, larger.size());
    const FkTlbCursorV1 after_full_flush = expected_full_flush;
    expect_unchanged(log, after_full_flush, after_full_flush, pages, pages.size());

    // Explicit flush after unread pages yields FlushAll until consumed, then recovers.
    FK_TLB_REQUIRE(api->publish_pages(log, first_batch.data(), first_batch.size()) == 1);
    FK_TLB_REQUIRE(api->publish_all(log) == 1);
    FkTlbCursorV1 expected_crossed = after_full_flush;
    expected_crossed.sequence += first_batch.size() + 1;
    for (int attempt = 0; attempt < 2; ++attempt)
        expect_flush(log, after_full_flush, expected_crossed, pages, pages.size());
    const FkTlbCursorV1 after_crossed = expected_crossed;
    expect_unchanged(log, after_crossed, after_crossed, pages, pages.size());
    const uint32_t after_flush = 0x99u;
    FK_TLB_REQUIRE(api->publish_pages(log, &after_flush, 1) == 1);
    const FkTlbCursorV1 current = expect_pages(log, after_crossed, &after_flush, 1, pages, pages.size());

    // Separate handles never observe each other's publications.
    const std::array<uint32_t, 1> other_pages{0x77u};
    FK_TLB_REQUIRE(api->publish_pages(other, other_pages.data(), other_pages.size()) == 1);
    expect_pages(other, foreign0, other_pages.data(), other_pages.size(), pages, pages.size());
    expect_flush(log, foreign0, current, pages, pages.size());

    api->destroy(other);
    api->destroy(log);
#undef FK_TLB_REQUIRE
}
