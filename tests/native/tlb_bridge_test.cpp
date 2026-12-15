#include "mem/tlb_api.h"
#include "mem/tlb_bridge.h"

#include <array>
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <span>
#include <thread>
#include <type_traits>

// Integration callers only: libfibercpu itself has no accessor dependency.
extern "C" const FkTlbApiV1* fk_tlb_api_v1(size_t size);

namespace {

[[noreturn]] void Fail(const char* what, int line) {
    std::fprintf(stderr, "tlb bridge test failed at line %d: %s\n", line, what);
    std::abort();
}
#define FK_REQUIRE(...) ((__VA_ARGS__) ? (void)0 : Fail(#__VA_ARGS__, __LINE__))
static_assert(!std::is_copy_constructible_v<fiberish::RuntimeTlbLog> &&
              !std::is_copy_assignable_v<fiberish::RuntimeTlbLog> &&
              !std::is_move_constructible_v<fiberish::RuntimeTlbLog> &&
              !std::is_move_assignable_v<fiberish::RuntimeTlbLog>);

const FkTlbApiV1* g_real = nullptr;
std::atomic<bool> g_fail_next_create{false};

struct Counts {
    std::atomic<uint64_t> create{0}, destroy{0}, cursor{0}, publish_pages{0}, publish_all{0}, read_since{0};
};

#define FK_FORWARD(name, params, args)                                                                                 \
    static auto name params {                                                                                          \
        c.name.fetch_add(1, std::memory_order_relaxed);                                                                \
        return g_real->name args;                                                                                      \
    }

template <int G>
struct Group {
    static inline Counts c;
    static void* create() {
        c.create.fetch_add(1, std::memory_order_relaxed);
        return g_fail_next_create.exchange(false, std::memory_order_relaxed) ? nullptr : g_real->create();
    }
    FK_FORWARD(destroy, (void* h), (h))
    FK_FORWARD(cursor, (const void* h, FkTlbCursorV1* out), (h, out))
    FK_FORWARD(publish_pages, (const void* h, const uint32_t* p, size_t n), (h, p, n))
    FK_FORWARD(publish_all, (const void* h), (h))
    FK_FORWARD(read_since, (const void* h, const FkTlbCursorV1* from, uint32_t* p, size_t n, FkTlbReadV1* out),
               (h, from, p, n, out))
};

template <int G>
FkTlbApiV1 MakeTable() {
    return FkTlbApiV1{FkTlbApiVersionV1,      static_cast<uint32_t>(sizeof(FkTlbApiV1)),
                      &Group<G>::create,      &Group<G>::destroy,
                      &Group<G>::cursor,      &Group<G>::publish_pages,
                      &Group<G>::publish_all, &Group<G>::read_since};
}

std::array<uint64_t, 12> Snapshot() {
    std::array<uint64_t, 12> out{};
    const Counts* groups[2] = {&Group<0>::c, &Group<1>::c};
    for (int g = 0; g < 2; ++g) {
        out[g * 6 + 0] = groups[g]->create.load(std::memory_order_relaxed);
        out[g * 6 + 1] = groups[g]->destroy.load(std::memory_order_relaxed);
        out[g * 6 + 2] = groups[g]->cursor.load(std::memory_order_relaxed);
        out[g * 6 + 3] = groups[g]->publish_pages.load(std::memory_order_relaxed);
        out[g * 6 + 4] = groups[g]->publish_all.load(std::memory_order_relaxed);
        out[g * 6 + 5] = groups[g]->read_since.load(std::memory_order_relaxed);
    }
    return out;
}
constexpr uint32_t kSentinel = 0xA5A5A5A5u;

void ExpectRead(const fiberish::RuntimeTlbLog& log, const FkTlbCursorV1& from, const FkTlbCursorV1& through,
                uint32_t change, const uint32_t* tokens = nullptr, size_t count = 0) {
    std::array<uint32_t, 8> pages;
    pages.fill(kSentinel);
    FkTlbReadV1 read{};
    FK_REQUIRE(log.read_since(from, std::span<uint32_t>(pages), read));
    FK_REQUIRE(read.through.identity == through.identity && read.through.sequence == through.sequence);
    FK_REQUIRE(read.change == change && read.count == (change == FkTlbChangePagesV1 ? count : 0));
    const size_t written = change == FkTlbChangePagesV1 ? count : 0;
    for (size_t i = 0; i < pages.size(); ++i)
        FK_REQUIRE(pages[i] == (i < written ? tokens[i] : kSentinel));
}
} // namespace

int main() {
    g_real = fk_tlb_api_v1(sizeof(FkTlbApiV1));
    FK_REQUIRE(g_real != nullptr && X86_TlbApiInstalled() == 0);
    fiberish::RuntimeTlbLog early;
    FK_REQUIRE(!early.valid());
    auto expect_invalid = [](const fiberish::RuntimeTlbLog& log) {
        const auto before = Snapshot();
        FkTlbCursorV1 cur{0x1111u, 0x2222u};
        FkTlbReadV1 out{{0x3333u, 0x4444u}, 77u, 88u};
        const FkTlbReadV1 expected_out = out;
        uint32_t pages[4] = {0xA1u, 0xA2u, 0xA3u, 0xA4u};
        const uint32_t expected_pages[4] = {0xA1u, 0xA2u, 0xA3u, 0xA4u};
        const uint32_t input[2] = {0x55u, 0x66u};
        FK_REQUIRE(!log.valid() && !log.cursor(cur));
        FK_REQUIRE(!log.publish_pages(std::span<const uint32_t>(input, 2)) && !log.publish_all());
        FK_REQUIRE(!log.read_since(cur, std::span<uint32_t>(pages), out));
        FK_REQUIRE(cur.identity == 0x1111u && cur.sequence == 0x2222u &&
                   std::memcmp(&out, &expected_out, sizeof(out)) == 0 &&
                   std::memcmp(pages, expected_pages, sizeof(pages)) == 0 && Snapshot() == before);
    };
    expect_invalid(early);
    auto require_rejected = [](const FkTlbApiV1* candidate, int32_t installed) {
        const auto before = Snapshot();
        FK_REQUIRE(X86_SetTlbApiV1(candidate) == 0 && X86_TlbApiInstalled() == installed && Snapshot() == before);
    };
    auto check_invalid_tables = [&](int32_t installed) {
        require_rejected(nullptr, installed);
        alignas(FkTlbApiV1) unsigned char raw[sizeof(FkTlbApiV1) + alignof(FkTlbApiV1)]{};
        const FkTlbApiV1 good = MakeTable<1>();
        std::memcpy(raw, &good, sizeof(good));
        require_rejected(reinterpret_cast<const FkTlbApiV1*>(raw + 1), installed);
        alignas(FkTlbApiV1) uint32_t short_header[2] = {FkTlbApiVersionV1, 8};
        require_rejected(reinterpret_cast<const FkTlbApiV1*>(short_header), installed);
        alignas(FkTlbApiV1)
            uint32_t short_wrong_version[2] = {FkTlbApiVersionV1 + 1, static_cast<uint32_t>(sizeof(FkTlbApiV1))};
        require_rejected(reinterpret_cast<const FkTlbApiV1*>(short_wrong_version), installed);
        std::array<FkTlbApiV1, 8> invalid{};
        invalid.fill(good);
        invalid[0].version = FkTlbApiVersionV1 + 1;
        invalid[1].size = static_cast<uint32_t>(sizeof(FkTlbApiV1) - 1);
        invalid[2].create = nullptr;
        invalid[3].destroy = nullptr;
        invalid[4].cursor = nullptr;
        invalid[5].publish_pages = nullptr;
        invalid[6].publish_all = nullptr;
        invalid[7].read_since = nullptr;
        for (const FkTlbApiV1& table : invalid)
            require_rejected(&table, installed);
    };
    check_invalid_tables(0);

    std::array<FkTlbApiV1, 2> tables = {MakeTable<0>(), MakeTable<1>()};
    int32_t installed[2] = {0, 0};
    std::mutex start_mutex;
    std::jthread threads[2];
    {
        std::unique_lock<std::mutex> start_lock(start_mutex);
        threads[0] = std::jthread([&] {
            {
                std::lock_guard<std::mutex> gate(start_mutex);
            }
            installed[0] = X86_SetTlbApiV1(&tables[0]);
        });
        threads[1] = std::jthread([&] {
            {
                std::lock_guard<std::mutex> gate(start_mutex);
            }
            installed[1] = X86_SetTlbApiV1(&tables[1]);
        });
    }
    for (std::jthread& thread : threads)
        thread.join();
    FK_REQUIRE((installed[0] == 0 || installed[0] == 1) && (installed[1] == 0 || installed[1] == 1));
    FK_REQUIRE(installed[0] + installed[1] == 1 && X86_TlbApiInstalled() == 1);
    FK_REQUIRE(Snapshot() == std::array<uint64_t, 12>{});
    // Overwrite the caller tables after all installing threads joined.
    tables = {};
    const int winner = installed[0] == 1 ? 0 : 1;
    const size_t winner_base = static_cast<size_t>(winner) * 6;
    expect_invalid(early);
    const FkTlbApiV1 identical_table = winner == 0 ? MakeTable<0>() : MakeTable<1>();
    const FkTlbApiV1 replacement_table = winner == 0 ? MakeTable<1>() : MakeTable<0>();
    auto before = Snapshot();
    FK_REQUIRE(X86_SetTlbApiV1(&identical_table) == 1 && Snapshot() == before);
    require_rejected(&replacement_table, 1);
    check_invalid_tables(1);
    g_fail_next_create.store(true, std::memory_order_relaxed);
    before = Snapshot();
    {
        fiberish::RuntimeTlbLog failed;
        expect_invalid(failed);
    }
    auto after = Snapshot();
    FK_REQUIRE(!g_fail_next_create.load(std::memory_order_relaxed));
    for (size_t i = 0; i < 12; ++i)
        FK_REQUIRE(after[i] - before[i] == (i == winner_base ? 1u : 0u));
    before = Snapshot();
    {
        fiberish::RuntimeTlbLog a;
        fiberish::RuntimeTlbLog b;
        FK_REQUIRE(a.valid() && b.valid());
        FkTlbCursorV1 ca{};
        FkTlbCursorV1 cb{};
        FK_REQUIRE(a.cursor(ca) && b.cursor(cb));
        FK_REQUIRE(ca.sequence == 0 && cb.sequence == 0 && ca.identity != 0 && cb.identity != 0);
        FK_REQUIRE(ca.identity != cb.identity);
        const uint32_t tokens_a[3] = {0x11110001u, 0x22220002u, 0x11110001u};
        FK_REQUIRE(a.publish_pages(std::span<const uint32_t>(tokens_a, 3)));
        FkTlbCursorV1 a_after{};
        FK_REQUIRE(a.cursor(a_after));
        FK_REQUIRE(a_after.identity == ca.identity && a_after.sequence == ca.sequence + 3);
        FK_REQUIRE(b.cursor(cb) && cb.sequence == 0);
        ExpectRead(a, ca, a_after, FkTlbChangePagesV1, tokens_a, 3);
        ExpectRead(a, ca, a_after, FkTlbChangePagesV1, tokens_a, 3);
        ExpectRead(a, a_after, a_after, FkTlbChangeUnchangedV1);
        const uint32_t tokens_b[1] = {0x33330003u};
        FK_REQUIRE(b.publish_pages(std::span<const uint32_t>(tokens_b, 1)));
        FkTlbCursorV1 b_after{};
        FK_REQUIRE(b.cursor(b_after));
        FK_REQUIRE(b_after.identity == cb.identity && b_after.sequence == 1);
        ExpectRead(b, cb, b_after, FkTlbChangePagesV1, tokens_b, 1);
        ExpectRead(a, cb, a_after, FkTlbChangeFlushAllV1);
        FK_REQUIRE(a.publish_all());
        FkTlbCursorV1 a_flushed{};
        FK_REQUIRE(a.cursor(a_flushed));
        FK_REQUIRE(a_flushed.identity == ca.identity && a_flushed.sequence == a_after.sequence + 1);
        ExpectRead(a, a_after, a_flushed, FkTlbChangeFlushAllV1);
        const uint32_t cross_tokens[2] = {0x44440004u, 0x55550005u};
        std::thread publisher([&] { FK_REQUIRE(a.publish_pages(std::span<const uint32_t>(cross_tokens, 2))); });
        publisher.join();
        FkTlbCursorV1 a_cross{};
        FK_REQUIRE(a.cursor(a_cross) && a_cross.sequence == a_flushed.sequence + 2);
        ExpectRead(a, a_flushed, a_cross, FkTlbChangePagesV1, cross_tokens, 2);
    }
    after = Snapshot();
    FK_REQUIRE(after[winner_base] - before[winner_base] == 2 && after[winner_base + 1] - before[winner_base + 1] == 2);
    for (size_t i = 0; i < 6; ++i)
        FK_REQUIRE(after[(1 - winner) * 6 + i] == before[(1 - winner) * 6 + i]);
    require_rejected(&replacement_table, 1);
    FK_REQUIRE(X86_SetTlbApiV1(&identical_table) == 1);
    return 0;
}
