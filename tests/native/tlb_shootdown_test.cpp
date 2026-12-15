#ifndef FIBERCPU_GUEST_I386
#define FIBERCPU_GUEST_I386 1
#endif
#ifndef FIBERCPU_GUEST_AARCH64
#define FIBERCPU_GUEST_AARCH64 1
#endif

#include "bindings.h"
#include "mem/tlb_api.h"

#include <array>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>

// Native dual-ISA acceptance test for routing a shared MmuCore data TLB
// through the installed Rust invalidation log. Every wrapped table call
// forwards to the real Rust implementation; wrappers only observe and, once,
// inject a sibling publication between a writer's sync and its own publish.
//
// Integration callers only: libfibercpu itself has no accessor dependency.
extern "C" const FkTlbApiV1* fk_tlb_api_v1(size_t size);

namespace {

constexpr size_t kPage = 4096;
constexpr uint32_t kPages = FkTlbChangePagesV1;
constexpr uint32_t kFlushAll = FkTlbChangeFlushAllV1;

[[noreturn]] void FailCheck(const char* what, const char* expression, int line) {
    std::fprintf(stderr, "tlb shootdown test failed at line %d [%s]: %s\n", line, what, expression);
    std::abort();
}

void CheckEqual(uint64_t got, uint64_t expected, const char* what, const char* expression, int line) {
    if (got == expected)
        return;
    std::fprintf(stderr, "tlb shootdown test failed at line %d [%s]: %s (got 0x%llx, expected 0x%llx)\n", line, what,
                 expression, static_cast<unsigned long long>(got), static_cast<unsigned long long>(expected));
    std::abort();
}

#define CHECK(what, ...) ((__VA_ARGS__) ? (void)0 : FailCheck(what, #__VA_ARGS__, __LINE__))
#define CHECK_EQ(what, got, expected)                                                                                  \
    CheckEqual(static_cast<uint64_t>(got), static_cast<uint64_t>(expected), what, #got " == " #expected, __LINE__)

const FkTlbApiV1* g_real = nullptr;

struct PublishRecord {
    const void* handle = nullptr;
    size_t count = 0;
    std::array<uint32_t, 4> head{};
    int32_t status = 0;
    bool injected_before = false;
    uint64_t injected_sequence = 0;
    uint64_t serial = 0;
};

struct ReadRecord {
    const void* handle = nullptr;
    FkTlbCursorV1 from{};
    FkTlbReadV1 result{};
    size_t capacity = 0;
    int32_t status = 0;
    uint32_t first = 0;
    uint32_t last = 0;
    std::array<uint32_t, 2> head{};
    uint64_t serial = 0;
};

struct Instrument {
    size_t created = 0;
    size_t destroyed = 0;
    size_t publishes = 0;
    size_t flushes = 0;
    size_t reads = 0;
    PublishRecord last_publish{};
    ReadRecord last_read{};
    ReadRecord last_pages_read{};
    ReadRecord last_flush_read{};
    ReadRecord last_sentinel_read{};
    size_t sentinel_reads = 0;
    bool inject_armed = false;
    const void* inject_handle = nullptr;
    uint32_t inject_token = 0;
    uint64_t injection_generation = 0;
    uint64_t injection_count = 0;
    uint64_t injected_sequence = 0;
    uint32_t last_injected_token = 0;
    bool injection_failed = false;
};

Instrument g;

// Single-threaded test instrumentation: no allocation, locks or throwing.
static void* WrapCreate() {
    void* handle = g_real->create();
    if (handle != nullptr)
        ++g.created;
    return handle;
}

static void WrapDestroy(void* handle) {
    g_real->destroy(handle);
    if (handle != nullptr)
        ++g.destroyed;
}

static int32_t WrapCursor(const void* handle, FkTlbCursorV1* out) {
    return g_real->cursor(handle, out);
}

static int32_t WrapPublishAll(const void* handle) {
    const int32_t result = g_real->publish_all(handle);
    ++g.flushes;
    return result;
}

static int32_t WrapPublishPages(const void* handle, const uint32_t* pages, size_t count) {
    const bool inject = g.inject_armed && handle == g.inject_handle && count > 0;
    uint64_t injected_sequence = 0;
    bool injected = false;
    if (inject) {
        g.inject_armed = false;
        const uint32_t token = g.inject_token;
        if (g_real->publish_pages(handle, &token, 1) == 1) {
            injected = true;
            FkTlbCursorV1 cursor{};
            if (g_real->cursor(handle, &cursor) == 1)
                injected_sequence = cursor.sequence;
        }
        if (injected) {
            ++g.injection_generation;
            ++g.injection_count;
            g.last_injected_token = token;
            g.injected_sequence = injected_sequence;
            if (injected_sequence == 0)
                g.injection_failed = true;
        } else {
            g.injection_failed = true;
        }
    }

    const int32_t result = g_real->publish_pages(handle, pages, count);
    PublishRecord record{};
    record.handle = handle;
    record.count = count;
    record.status = result;
    record.injected_before = injected;
    record.injected_sequence = injected_sequence;
    record.serial = ++g.publishes;
    if (pages != nullptr) {
        const size_t copied = count < record.head.size() ? count : record.head.size();
        for (size_t i = 0; i < copied; ++i)
            record.head[i] = pages[i];
    }
    g.last_publish = record;
    return result;
}

static int32_t WrapReadSince(const void* handle, const FkTlbCursorV1* from, uint32_t* pages, size_t capacity,
                             FkTlbReadV1* out) {
    const int32_t result = g_real->read_since(handle, from, pages, capacity, out);
    ReadRecord record{};
    record.handle = handle;
    record.capacity = capacity;
    record.status = result;
    record.serial = ++g.reads;
    if (from != nullptr)
        record.from = *from;
    if (result == 1 && out != nullptr) {
        record.result = *out;
        if (pages != nullptr && out->change == kPages && out->count > 0 && out->count <= capacity) {
            const uint32_t count = out->count;
            record.first = pages[0];
            record.last = pages[count - 1];
            record.head[0] = pages[0];
            record.head[1] = count > 1 ? pages[1] : 0;
            bool saw_injected = false;
            if (g.injection_generation != 0) {
                for (uint32_t i = 0; i < count; ++i) {
                    if (pages[i] == g.last_injected_token) {
                        saw_injected = true;
                        break;
                    }
                }
            }
            if (saw_injected) {
                ++g.sentinel_reads;
                g.last_sentinel_read = record;
            }
            g.last_pages_read = record;
        } else if (out->change == kFlushAll) {
            g.last_flush_read = record;
        }
    }
    g.last_read = record;
    return result;
}

struct Mark {
    size_t publishes = 0;
    size_t flushes = 0;
    size_t reads = 0;
    size_t sentinel_reads = 0;
    uint64_t injections = 0;
};

Mark Now() {
    return {g.publishes, g.flushes, g.reads, g.sentinel_reads, g.injection_count};
}

void WriteBacking(std::array<uint8_t, kPage>& page, uint64_t value, bool i386) {
    if (i386) {
        const uint32_t narrow = static_cast<uint32_t>(value);
        std::memcpy(page.data(), &narrow, sizeof(narrow));
    } else {
        std::memcpy(page.data(), &value, sizeof(value));
    }
}

uint64_t ReadBacking(const std::array<uint8_t, kPage>& page, bool i386) {
    if (i386) {
        uint32_t narrow = 0;
        std::memcpy(&narrow, page.data(), sizeof(narrow));
        return narrow;
    }
    uint64_t value = 0;
    std::memcpy(&value, page.data(), sizeof(value));
    return value;
}

struct Fixture {
    bool i386;
    uint64_t code_address;
    uint64_t data1_address;
    uint64_t data2_address;
    alignas(kPage) std::array<uint8_t, kPage> code{};
    alignas(kPage) std::array<uint8_t, kPage> data1{};
    alignas(kPage) std::array<uint8_t, kPage> data2{};
    alignas(kPage) std::array<uint8_t, kPage> data3{};
    EmuState* root = nullptr;
    EmuState* sibling = nullptr;
    const void* live = nullptr;
    uint64_t v1;
    uint64_t v2;
    uint64_t v3;
    uint64_t w1;
    uint64_t w2;

    Fixture(bool is_i386, uint64_t code, uint64_t data1_addr, uint64_t data2_addr, uint64_t value1, uint64_t value2,
            uint64_t value3, uint64_t write1, uint64_t write2)
        : i386(is_i386)
        , code_address(code)
        , data1_address(data1_addr)
        , data2_address(data2_addr)
        , v1(value1)
        , v2(value2)
        , v3(value3)
        , w1(write1)
        , w2(write2) {}

    uint64_t Low(uint64_t value) const {
        return i386 ? (value & 0xFFFFFFFFull) : value;
    }
    uint64_t Sentinel() const {
        return i386 ? 0xDEADBEEFull : 0xDEADBEEFCAFEBABEull;
    }
    uint32_t Tag(uint64_t address) const {
        return i386 ? static_cast<uint32_t>(address & ~(static_cast<uint64_t>(kPage) - 1))
                    : static_cast<uint32_t>(address >> 12);
    }
    uint32_t SentinelToken() const {
        return i386 ? 0x5A5A5000u : 0x05A5A5A5u;
    }
    uint64_t FaultAddress(EmuState* state) const {
        return i386 ? X86_GetFaultAddress(state) : AArch64_GetFaultAddress(state);
    }

    bool Map(EmuState* state, uint64_t address, void* host, uint8_t perms) const {
        return i386 ? X86_MemMapHostPage(state, static_cast<uint32_t>(address), host, perms) == 1
                    : AArch64_MemMapHostPage(state, address, host, perms) == 1;
    }
    void Protect(EmuState* state, uint64_t address, uint8_t perms) const {
        if (i386)
            X86_MemProtect(state, static_cast<uint32_t>(address), static_cast<uint32_t>(kPage), perms);
        else
            AArch64_MemProtect(state, address, kPage, perms);
    }
    void Unmap(EmuState* state, uint64_t address) const {
        if (i386)
            X86_MemUnmap(state, static_cast<uint32_t>(address), static_cast<uint32_t>(kPage));
        else
            AArch64_MemUnmap(state, address, kPage);
    }

    bool RunLoad(EmuState* state, uint64_t address, uint64_t* value, int32_t* fault) const {
        if (i386) {
            X86_RegWrite(state, 0, static_cast<uint32_t>(Sentinel()));
            X86_RegWrite(state, 7, static_cast<uint32_t>(address));
            X86_SetEIP(state, static_cast<uint32_t>(code_address));
            const bool ran = X86_Run(state, static_cast<uint32_t>(code_address) + 2, 1) != 0;
            *value = X86_RegRead(state, 0);
            *fault = X86_GetFaultVector(state);
            return ran;
        }
        AArch64_RegWrite(state, 1, Sentinel());
        AArch64_RegWrite(state, 2, address);
        AArch64_RegWrite(state, 32, code_address);
        const bool ran = AArch64_Run(state, 0, 1, 0) != 0;
        *value = AArch64_RegRead(state, 1);
        *fault = X86_GetFaultVector(state);
        return ran;
    }

    bool RunStore(EmuState* state, uint64_t address, uint64_t value, int32_t* fault) const {
        if (i386) {
            X86_RegWrite(state, 0, static_cast<uint32_t>(value));
            X86_RegWrite(state, 7, static_cast<uint32_t>(address));
            X86_SetEIP(state, static_cast<uint32_t>(code_address) + 4);
            const bool ran = X86_Run(state, static_cast<uint32_t>(code_address) + 6, 1) != 0;
            *fault = X86_GetFaultVector(state);
            return ran;
        }
        AArch64_RegWrite(state, 1, value);
        AArch64_RegWrite(state, 2, address);
        AArch64_RegWrite(state, 32, code_address + 4);
        const bool ran = AArch64_Run(state, 0, 1, 0) != 0;
        *fault = X86_GetFaultVector(state);
        return ran;
    }

    void CheckLoad(EmuState* state, const char* what, uint64_t address, bool faulted, uint64_t expected) const {
        uint64_t value = 0;
        int32_t fault = -1;
        CHECK(what, RunLoad(state, address, &value, &fault));
        if (!faulted) {
            CHECK(what, fault == -1);
            CHECK_EQ(what, value, Low(expected));
            return;
        }
        CHECK_EQ(what, fault, 14);
        CHECK_EQ(what, value, Low(Sentinel()));
        CHECK_EQ(what, FaultAddress(state), address);
    }

    void CheckStore(EmuState* state, const char* what, uint64_t address, bool faulted, uint64_t value) const {
        int32_t fault = -1;
        CHECK(what, RunStore(state, address, Low(value), &fault));
        if (!faulted) {
            CHECK(what, fault == -1);
            return;
        }
        CHECK_EQ(what, fault, 14);
        CHECK_EQ(what, FaultAddress(state), address);
    }

    template <class Operation>
    void ExpectSinglePublish(uint32_t token, const char* what, Operation&& operation) const {
        FkTlbCursorV1 before{};
        CHECK(what, g_real->cursor(live, &before) == 1);
        const Mark start = Now();
        operation();
        CHECK_EQ(what, g.publishes, start.publishes + 1);
        CHECK_EQ(what, g.flushes, start.flushes);
        const PublishRecord& record = g.last_publish;
        CHECK(what, record.serial == g.publishes && record.handle == live && record.status == 1 && record.count == 1 &&
                        record.head[0] == token);
        FkTlbCursorV1 after{};
        CHECK(what, g_real->cursor(live, &after) == 1);
        CHECK(what, after.identity == before.identity && after.sequence == before.sequence + 1);
        uint32_t pages[2] = {0xA5A5A5A5u, 0xA5A5A5A5u};
        FkTlbReadV1 read{};
        CHECK(what, g_real->read_since(live, &before, pages, 2, &read) == 1);
        CHECK(what, read.change == kPages && read.count == 1 && read.through.identity == before.identity &&
                        read.through.sequence == before.sequence + 1 && pages[0] == token);
    }

    void Setup() {
        if (i386) {
            code[0] = 0x8b;
            code[1] = 0x07; // mov eax, [edi]
            code[4] = 0x89;
            code[5] = 0x07; // mov [edi], eax
        } else {
            std::memcpy(code.data() + 0, "\x41\x00\x40\xf9", 4); // ldr x1, [x2]
            std::memcpy(code.data() + 4, "\x41\x00\x00\xf9", 4); // str x1, [x2]
        }
        WriteBacking(data1, v1, i386);
        WriteBacking(data2, v2, i386);
        WriteBacking(data3, v3, i386);
        if (i386) {
            CHECK_EQ("i386 page tags", Tag(data1_address), static_cast<uint32_t>(data1_address));
            CHECK("i386 aligned byte tag", (Tag(data1_address) & (kPage - 1)) == 0);
        } else {
            CHECK_EQ("aarch64 page number tag", Tag(data1_address), static_cast<uint32_t>(data1_address >> 12));
            CHECK("aarch64 tag is not byte address",
                  Tag(data1_address) != static_cast<uint32_t>(data1_address) &&
                      Tag(data1_address) != static_cast<uint32_t>(data1_address & ~(static_cast<uint64_t>(kPage) - 1)));
        }

        root = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
        CHECK("create root", root != nullptr);
        if (!i386)
            AArch64_Reset(root);

        auto map_one = [&](uint64_t address, void* host, uint8_t perms, const char* what) {
            const Mark start = Now();
            CHECK(what, Map(root, address, host, perms));
            CHECK_EQ(what, g.publishes, start.publishes + 1);
            CHECK_EQ(what, g.flushes, start.flushes);
            const PublishRecord& record = g.last_publish;
            CHECK(what, record.serial == g.publishes && record.handle != nullptr && record.status == 1 &&
                            record.count == 1 && record.head[0] == Tag(address));
            if (live == nullptr)
                live = record.handle;
            else
                CHECK("shared log handle", record.handle == live);
        };
        map_one(code_address, code.data(), 5, "initial map code");
        map_one(data1_address, data1.data(), 3, "initial map data1");
        map_one(data2_address, data2.data(), 3, "initial map data2");
        const Mark after_maps = Now();

        sibling = X86_Clone(root, 1);
        CHECK("clone sibling", sibling != nullptr);
        CHECK_EQ("clone publishes", g.publishes, after_maps.publishes);
        CHECK_EQ("clone flushes", g.flushes, after_maps.flushes);
    }

    void TestPermissionDowngrades() {
        const uint32_t tag = Tag(data1_address);
        CheckLoad(sibling, "warm data1 read", data1_address, false, v1);
        CheckLoad(sibling, "warm data2 read", data2_address, false, v2);
        CheckStore(sibling, "warm data1 write", data1_address, false, w1);
        CHECK_EQ("data1 written", ReadBacking(data1, i386), Low(w1));
        CheckLoad(sibling, "read data1 after store", data1_address, false, w1);

        ExpectSinglePublish(tag, "protect data1 read-only", [&] { Protect(root, data1_address, 1); });
        CheckStore(sibling, "store fault read-only", data1_address, true, w2);
        CHECK_EQ("read-only backing intact", ReadBacking(data1, i386), Low(w1));
        CheckLoad(sibling, "read allowed read-only", data1_address, false, w1);

        ExpectSinglePublish(tag, "restore data1 read-write", [&] { Protect(root, data1_address, 3); });
        CheckStore(sibling, "store ok read-write", data1_address, false, w1);
        CheckLoad(sibling, "read ok read-write", data1_address, false, w1);

        ExpectSinglePublish(tag, "protect data1 none", [&] { Protect(root, data1_address, 0); });
        CheckLoad(sibling, "load fault none", data1_address, true, 0);
        CheckStore(sibling, "store fault none", data1_address, true, w2);
        CHECK_EQ("none backing intact", ReadBacking(data1, i386), Low(w1));

        ExpectSinglePublish(tag, "restore data1 after none", [&] { Protect(root, data1_address, 3); });
        CheckLoad(sibling, "read after none restore", data1_address, false, w1);
    }

    void TestRemapAndUnmap() {
        const uint32_t tag = Tag(data1_address);
        CheckLoad(sibling, "warm before remap", data1_address, false, w1);
        ExpectSinglePublish(tag, "remap data1",
                            [&] { CHECK("remap data1 ok", Map(root, data1_address, data3.data(), 3)); });
        CheckLoad(sibling, "load remapped backing", data1_address, false, v3);
        CheckStore(sibling, "store remapped backing", data1_address, false, w2);
        CHECK_EQ("data3 updated", ReadBacking(data3, i386), Low(w2));
        CHECK_EQ("old data1 intact", ReadBacking(data1, i386), Low(w1));
        CheckLoad(sibling, "load remapped stored value", data1_address, false, w2);

        ExpectSinglePublish(tag, "unmap data1", [&] { Unmap(root, data1_address); });
        CheckLoad(sibling, "load fault unmapped", data1_address, true, 0);
        CheckStore(sibling, "store fault unmapped", data1_address, true, w1);
        CHECK_EQ("unmapped data3 intact", ReadBacking(data3, i386), Low(w2));

        WriteBacking(data3, v3, i386);
        ExpectSinglePublish(tag, "remap data1 after unmap",
                            [&] { CHECK("map data1 back", Map(root, data1_address, data1.data(), 3)); });
        CheckLoad(sibling, "load restored data1", data1_address, false, w1);
    }

    void TestInsertedSiblingPublish() {
        const uint32_t tag1 = Tag(data1_address);
        const uint32_t tag2 = Tag(data2_address);
        const uint32_t sentinel = SentinelToken();
        CHECK("sentinel distinct", sentinel != tag1 && sentinel != tag2);
        CheckLoad(root, "warm writer data2", data2_address, false, v2);

        const Mark start = Now();
        FkTlbCursorV1 before{};
        CHECK("writer cursor", g_real->cursor(live, &before) == 1);
        g.inject_armed = true;
        g.inject_handle = live;
        g.inject_token = sentinel;
        Protect(root, data1_address, 1);
        CHECK_EQ("one injection", g.injection_count, start.injections + 1);
        CHECK("injection succeeded", !g.injection_failed && g.injected_sequence == before.sequence + 1);
        CHECK_EQ("one mapping publish", g.publishes, start.publishes + 1);
        CHECK_EQ("no flush during mapping", g.flushes, start.flushes);
        const PublishRecord& publish = g.last_publish;
        CHECK("mapping publish payload", publish.serial == g.publishes && publish.handle == live &&
                                             publish.status == 1 && publish.count == 1 && publish.head[0] == tag1 &&
                                             publish.injected_before &&
                                             publish.injected_sequence == before.sequence + 1);
        FkTlbCursorV1 after{};
        CHECK("cursor after injection", g_real->cursor(live, &after) == 1);
        CHECK("injection precedes own publish",
              after.identity == before.identity && after.sequence == before.sequence + 2);

        // No sibling engine runs here: the same writer must consume the inserted
        // sentinel and its own publication via read_since from its pre-sync cursor.
        CheckLoad(root, "writer consumes sentinel", data2_address, false, v2);
        CHECK("sentinel read observed", g.sentinel_reads > start.sentinel_reads);
        const ReadRecord& read = g.last_sentinel_read;
        CHECK("sentinel read identity", read.serial > start.reads && read.handle == live && read.status == 1 &&
                                            read.from.identity == before.identity &&
                                            read.from.sequence == before.sequence);
        CHECK("sentinel read result", read.result.change == kPages && read.result.count == 2 &&
                                          read.result.through.identity == before.identity &&
                                          read.result.through.sequence == before.sequence + 2);
        CHECK_EQ("sentinel first token", read.head[0], sentinel);
        CHECK_EQ("own publish second token", read.head[1], tag1);
    }

    void TestConsumerBoundaries() {
        CheckLoad(sibling, "catch sibling up", data2_address, false, v2);
        FkTlbCursorV1 base{};
        CHECK("base cursor", g_real->cursor(live, &base) == 1);
        std::array<uint32_t, 1024> tags{};
        for (size_t i = 0; i < tags.size(); ++i)
            tags[i] = i386 ? (0x40000000u + static_cast<uint32_t>(i) * 0x1000u) : (0x40000u + static_cast<uint32_t>(i));

        // Exactly 1024 pages of lag remain page-wise.
        Mark start = Now();
        CHECK("publish 1024", g_real->publish_pages(live, tags.data(), tags.size()) == 1);
        FkTlbCursorV1 after_1024{};
        CHECK("1024 cursor", g_real->cursor(live, &after_1024) == 1);
        CHECK("1024 sequence", after_1024.identity == base.identity && after_1024.sequence == base.sequence + 1024);
        CheckLoad(sibling, "consume 1024", data2_address, false, v2);
        const ReadRecord& r1024 = g.last_pages_read;
        CHECK("1024 read", r1024.serial > start.reads && r1024.handle == live && r1024.status == 1 &&
                               r1024.from.identity == base.identity && r1024.from.sequence == base.sequence &&
                               r1024.capacity >= 1024 && r1024.result.change == kPages && r1024.result.count == 1024 &&
                               r1024.result.through.identity == base.identity &&
                               r1024.result.through.sequence == base.sequence + 1024 && r1024.first == tags[0] &&
                               r1024.last == tags[1023]);

        // 1025 pages of lag force FlushAll even with sufficient output capacity.
        start = Now();
        CHECK("publish 1024 again", g_real->publish_pages(live, tags.data(), tags.size()) == 1);
        const uint32_t extra = i386 ? 0x41001000u : 0x00041000u;
        CHECK("publish extra page", g_real->publish_pages(live, &extra, 1) == 1);
        FkTlbCursorV1 after_1025{};
        CHECK("1025 cursor",
              g_real->cursor(live, &after_1025) == 1 && after_1025.sequence == after_1024.sequence + 1025);
        CheckLoad(sibling, "consume 1025", data2_address, false, v2);
        const ReadRecord& r1025 = g.last_flush_read;
        CHECK("1025 flush", r1025.serial > start.reads && r1025.handle == live && r1025.status == 1 &&
                                r1025.from.identity == after_1024.identity &&
                                r1025.from.sequence == after_1024.sequence && r1025.result.change == kFlushAll &&
                                r1025.result.count == 0 && r1025.result.through.identity == after_1025.identity &&
                                r1025.result.through.sequence == after_1025.sequence);

        // A page followed by an explicit flush forces FlushAll at small lag.
        start = Now();
        const uint32_t first = i386 ? 0x42002000u : 0x00042000u;
        CHECK("publish first", g_real->publish_pages(live, &first, 1) == 1);
        CHECK("publish all", g_real->publish_all(live) == 1);
        FkTlbCursorV1 after_crossed{};
        CHECK("crossed cursor",
              g_real->cursor(live, &after_crossed) == 1 && after_crossed.sequence == after_1025.sequence + 2);
        CheckLoad(sibling, "consume crossed flush", data2_address, false, v2);
        const ReadRecord& crossed = g.last_flush_read;
        CHECK("crossed flush", crossed.serial > start.reads && crossed.handle == live && crossed.status == 1 &&
                                   crossed.from.identity == after_1025.identity &&
                                   crossed.from.sequence == after_1025.sequence && crossed.result.change == kFlushAll &&
                                   crossed.result.count == 0 &&
                                   crossed.result.through.identity == after_crossed.identity &&
                                   crossed.result.through.sequence == after_crossed.sequence);

        // After FlushAll the consumer recovers page-wise from through.
        start = Now();
        const uint32_t recovered = i386 ? 0x43003000u : 0x00043000u;
        CHECK("publish recovered", g_real->publish_pages(live, &recovered, 1) == 1);
        CheckLoad(sibling, "consume recovery", data2_address, false, v2);
        const ReadRecord& recovery = g.last_pages_read;
        CHECK("recovery", recovery.serial > start.reads && recovery.handle == live && recovery.status == 1 &&
                              recovery.from.identity == after_crossed.identity &&
                              recovery.from.sequence == after_crossed.sequence && recovery.result.change == kPages &&
                              recovery.result.count == 1 && recovery.first == recovered &&
                              recovery.result.through.sequence == after_crossed.sequence + 1);
    }

    void TestReattach() {
        const uint32_t tag2 = Tag(data2_address);
        CheckLoad(sibling, "warm shared before detach", data2_address, false, v2);

        X86_MmuHandle* held = X86_EngineGetMmu(root);
        CHECK("hold shared mmu", held != nullptr);
        X86_MmuHandle* detached = X86_EngineDetachMmu(sibling);
        CHECK("detach sibling mmu", detached != nullptr);

        // Sibling now runs on a fresh empty core; map code and the same VA to
        // data3, then warm it so the later shared-core load cannot reuse a stale
        // translation.
        CHECK("map temp core code", Map(sibling, code_address, code.data(), 5));
        CHECK("map temp core same VA", Map(sibling, data2_address, data3.data(), 3));
        CheckLoad(sibling, "warm different core same VA", data2_address, false, v3);

        CHECK_EQ("reattach shared core", X86_EngineAttachMmu(sibling, detached), 1);
        X86_MmuRelease(detached);
        X86_MmuRelease(held);

        // Shared core still maps data2 to data2's backing, not the temp data3.
        CheckLoad(sibling, "load shared mapping after reattach", data2_address, false, v2);
        ExpectSinglePublish(tag2, "remap data2 after reattach",
                            [&] { CHECK("remap data2 ok", Map(root, data2_address, data1.data(), 3)); });
        const Mark start = Now();
        CheckLoad(sibling, "load remapped data2 after reattach", data2_address, false, w1);
        CHECK("sibling read uses shared log",
              g.last_read.serial > start.reads && g.last_read.handle == live && g.last_read.status == 1);
    }

    void Run() {
        Setup();
        TestPermissionDowngrades();
        TestRemapAndUnmap();
        TestInsertedSiblingPublish();
        TestConsumerBoundaries();
        TestReattach();
        CHECK_EQ("destroy sibling", X86_Destroy(sibling), 1);
        CHECK_EQ("destroy root", X86_Destroy(root), 1);
        sibling = nullptr;
        root = nullptr;
        CHECK_EQ("handle balance", g.created, g.destroyed);
        CHECK("handle created", g.created > 0);
    }
};

} // namespace

int main() {
    CHECK_EQ("uninstalled", X86_TlbApiInstalled(), 0);
    const size_t table_size = sizeof(FkTlbApiV1);
    const FkTlbApiV1* real = fk_tlb_api_v1(table_size);
    CHECK("real TLB table", real != nullptr);
    CHECK_EQ("table version", real->version, FkTlbApiVersionV1);
    CHECK_EQ("table size", real->size, table_size);
    CHECK("table size rejection", fk_tlb_api_v1(table_size - 1) == nullptr && fk_tlb_api_v1(table_size + 1) == nullptr);
    CHECK("table callbacks", real->create != nullptr && real->destroy != nullptr && real->cursor != nullptr &&
                                 real->publish_pages != nullptr && real->publish_all != nullptr &&
                                 real->read_since != nullptr);
    g_real = real;

    static FkTlbApiV1 table;
    table = *real;
    table.create = &WrapCreate;
    table.destroy = &WrapDestroy;
    table.cursor = &WrapCursor;
    table.publish_pages = &WrapPublishPages;
    table.publish_all = &WrapPublishAll;
    table.read_since = &WrapReadSince;
    CHECK_EQ("install table", X86_SetTlbApiV1(&table), 1);
    CHECK_EQ("installed", X86_TlbApiInstalled(), 1);
    CHECK_EQ("idempotent install", X86_SetTlbApiV1(&table), 1);

#if FIBERCPU_GUEST_I386
    {
        g = Instrument{};
        Fixture fixture(true, 0xF0000000ull, 0xE0000000ull, 0xD0000000ull, 0x11223344ull, 0x55667788ull, 0x99AABBCCull,
                        0xA1B2C3D4ull, 0x0F1E2D3Cull);
        fixture.Run();
    }
#endif
#if FIBERCPU_GUEST_AARCH64
    {
        g = Instrument{};
        constexpr uint64_t Top = 1ull << 39;
        Fixture fixture(false, 0x2000000000ull, Top - kPage, Top - 2 * kPage, 0x1111222233334444ull,
                        0x5555666677778888ull, 0x9999AAAABBBBCCCCull, 0xA1A2A3A4A5A6A7A8ull, 0x0F1E2D3C4B5A6978ull);
        fixture.Run();
    }
#endif
    return 0;
}
