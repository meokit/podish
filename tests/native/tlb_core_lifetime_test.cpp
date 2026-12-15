#include "bindings.h"
#include "mem/tlb_api.h"

#include <array>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstdlib>

// Integration callers only: libfibercpu itself has no accessor dependency.
extern "C" const FkTlbApiV1* fk_tlb_api_v1(size_t size);

namespace {

static_assert(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS == 1);

constexpr size_t kMaxTracked = 64;
constexpr uint32_t kMapped = 0x0010'0000;
constexpr uint32_t kForkOnly = 0x0011'0000;
#if FIBERCPU_GUEST_AARCH64
constexpr uint64_t kArmMapped = 0x1'0040'0000ULL;
constexpr uint64_t kArmForkOnly = 0x1'0041'0000ULL;
#endif

[[noreturn]] void Fail(const char* what, int line) {
    std::fprintf(stderr, "tlb core lifetime test failed at line %d: %s\n", line, what);
    std::abort();
}
#define FK_REQUIRE(...) ((__VA_ARGS__) ? static_cast<void>(0) : Fail(#__VA_ARGS__, __LINE__))

struct LiveSet {
    std::array<const void*, kMaxTracked> handles{};
    size_t count = 0;
    bool operator==(const LiveSet&) const = default;
};

LiveSet g_live;
uint64_t g_callbacks = 0;
uint64_t g_create_calls = 0;
uint64_t g_create_succeeded = 0;
uint64_t g_create_failed = 0;
uint64_t g_destroy_succeeded = 0;
bool g_inject_create_failure = false;
uint64_t g_allowed_creates = 0;
const FkTlbApiV1* g_real = nullptr;

bool IsLiveHandle(const void* handle) {
    for (size_t i = 0; i < g_live.count; ++i)
        if (g_live.handles[i] == handle)
            return true;
    return false;
}

LiveSet LiveNow() {
    return g_live;
}

// Live handles stay in registration order; a single allocation appends exactly one entry.
const void* OnlyNewLive(const LiveSet& before, const LiveSet& after) {
    if (after.count != before.count + 1)
        return nullptr;
    for (size_t i = 0; i < before.count; ++i)
        if (before.handles[i] != after.handles[i])
            return nullptr;
    return after.handles[before.count];
}

void* InstrumentedCreate() {
    ++g_callbacks;
    ++g_create_calls;
    if (g_inject_create_failure) {
        if (g_allowed_creates > 0) {
            --g_allowed_creates;
        } else {
            ++g_create_failed;
            return nullptr;
        }
    }
    void* handle = g_real->create();
    if (handle == nullptr) {
        ++g_create_failed;
        return nullptr;
    }
    FK_REQUIRE(g_live.count < kMaxTracked && !IsLiveHandle(handle));
    g_live.handles[g_live.count++] = handle;
    ++g_create_succeeded;
    return handle;
}

void InstrumentedDestroy(void* handle) {
    ++g_callbacks;
    FK_REQUIRE(handle != nullptr);
    size_t index = 0;
    while (index < g_live.count && g_live.handles[index] != handle)
        ++index;
    FK_REQUIRE(index < g_live.count);
    for (; index + 1 < g_live.count; ++index)
        g_live.handles[index] = g_live.handles[index + 1];
    g_live.handles[--g_live.count] = nullptr;
    ++g_destroy_succeeded;
    g_real->destroy(handle);
}

#define FK_WRAP_INT(field, name, params, args)                                                                         \
    int32_t name params {                                                                                              \
        ++g_callbacks;                                                                                                 \
        FK_REQUIRE(IsLiveHandle(handle));                                                                              \
        return g_real->field args;                                                                                     \
    }
FK_WRAP_INT(cursor, InstrumentedCursor, (const void* handle, FkTlbCursorV1* out), (handle, out))
FK_WRAP_INT(publish_pages, InstrumentedPublishPages, (const void* handle, const uint32_t* pages, size_t count),
            (handle, pages, count))
FK_WRAP_INT(publish_all, InstrumentedPublishAll, (const void* handle), (handle))
FK_WRAP_INT(read_since, InstrumentedReadSince,
            (const void* handle, const FkTlbCursorV1* from, uint32_t* pages, size_t capacity, FkTlbReadV1* out),
            (handle, from, pages, capacity, out))
#undef FK_WRAP_INT

FkTlbApiV1 MakeInstrumentedTable() {
    FkTlbApiV1 table{};
    table.version = FkTlbApiVersionV1;
    table.size = static_cast<uint32_t>(sizeof(FkTlbApiV1));
    table.create = &InstrumentedCreate;
    table.destroy = &InstrumentedDestroy;
    table.cursor = &InstrumentedCursor;
    table.publish_pages = &InstrumentedPublishPages;
    table.publish_all = &InstrumentedPublishAll;
    table.read_since = &InstrumentedReadSince;
    return table;
}

void RequireNoLiveLogs() {
    FK_REQUIRE(g_live.count == 0);
    FK_REQUIRE(g_create_succeeded == g_destroy_succeeded);
}

template <typename Fn>
auto WithCreateFailure(uint64_t allowed_successes, Fn&& fn) {
    FK_REQUIRE(!g_inject_create_failure);
    g_inject_create_failure = true;
    g_allowed_creates = allowed_successes;
    const uint64_t failed_before = g_create_failed;
    auto result = fn();
    g_inject_create_failure = false;
    g_allowed_creates = 0;
    FK_REQUIRE(g_create_failed > failed_before);
    return result;
}

uintptr_t EngineIdentity(EmuState* state) {
    const LiveSet before = LiveNow();
    X86_MmuHandle* handle = X86_EngineGetMmu(state);
    FK_REQUIRE(handle != nullptr);
    const uintptr_t identity = X86_MmuGetIdentity(handle);
    X86_MmuRelease(handle);
    FK_REQUIRE(LiveNow() == before && identity != 0);
    return identity;
}

EmuState* CreateEngineChecked(const LiveSet& before, const void*& log) {
    EmuState* engine = X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS);
    FK_REQUIRE(engine != nullptr);
    log = OnlyNewLive(before, LiveNow());
    FK_REQUIRE(log != nullptr && IsLiveHandle(log));
    return engine;
}

void TestLifecycle() {
    alignas(4096) std::array<uint8_t, 4096> first_page{};
    first_page[0] = 0x5A;
    alignas(4096) std::array<uint8_t, 4096> second_page{};
    second_page[0] = 0xA5;

    // Standalone empty core retain/release: the log drops only after the last handle.
    {
        const LiveSet before = LiveNow();
        X86_MmuHandle* empty = X86_MmuCreateEmpty();
        FK_REQUIRE(empty != nullptr);
        const void* log = OnlyNewLive(before, LiveNow());
        FK_REQUIRE(log != nullptr && IsLiveHandle(log));
        X86_MmuHandle* retained = X86_MmuRetain(empty);
        FK_REQUIRE(retained != nullptr && X86_MmuGetIdentity(retained) == X86_MmuGetIdentity(empty));
        X86_MmuRelease(empty);
        FK_REQUIRE(IsLiveHandle(log));
        X86_MmuRelease(retained);
        FK_REQUIRE(!IsLiveHandle(log));
        RequireNoLiveLogs();
    }

    const LiveSet before_engine = LiveNow();
    const void* log_a = nullptr;
    EmuState* engine = CreateEngineChecked(before_engine, log_a);
    const uintptr_t id_a = EngineIdentity(engine);
    FK_REQUIRE(X86_MemMapHostPage(engine, kMapped, first_page.data(), 3) == 1);
    FK_REQUIRE(X86_ResolvePtrForRead(engine, kMapped) == first_page.data());

    // External retained handles share the engine's core and log.
    const LiveSet before_handles = LiveNow();
    X86_MmuHandle* handle_a = X86_EngineGetMmu(engine);
    FK_REQUIRE(handle_a != nullptr && X86_MmuGetIdentity(handle_a) == id_a);
    FK_REQUIRE(LiveNow() == before_handles);
    X86_MmuHandle* handle_b = X86_MmuRetain(handle_a);
    FK_REQUIRE(handle_b != nullptr && X86_MmuGetIdentity(handle_b) == id_a);
    FK_REQUIRE(LiveNow() == before_handles);
    X86_MmuRelease(handle_a);
    FK_REQUIRE(LiveNow() == before_handles && IsLiveHandle(log_a));
    FK_REQUIRE(X86_MmuGetIdentity(handle_b) == id_a);

    // Shared clone reuses the parent core/log; transient default cores are not measured.
    const LiveSet before_shared = LiveNow();
    EmuState* shared = X86_Clone(engine, 1);
    FK_REQUIRE(shared != nullptr);
    FK_REQUIRE(LiveNow() == before_shared);
    FK_REQUIRE(EngineIdentity(shared) == id_a);
    FK_REQUIRE(X86_ResolvePtrForRead(shared, kMapped) == first_page.data());

    // Fork creates a distinct core with copied mappings and its own log.
    const LiveSet before_fork = LiveNow();
    EmuState* forked = X86_Clone(engine, 0);
    FK_REQUIRE(forked != nullptr);
    const void* log_b = OnlyNewLive(before_fork, LiveNow());
    FK_REQUIRE(log_b != nullptr && IsLiveHandle(log_b));
    const uintptr_t id_b = EngineIdentity(forked);
    FK_REQUIRE(id_b != id_a);
    FK_REQUIRE(X86_ResolvePtrForRead(forked, kMapped) == first_page.data());
    FK_REQUIRE(X86_ResolvePtrForRead(engine, kForkOnly) == nullptr);
    FK_REQUIRE(X86_MemMapHostPage(forked, kForkOnly, second_page.data(), 3) == 1);
    FK_REQUIRE(X86_ResolvePtrForRead(forked, kForkOnly) == second_page.data());
    FK_REQUIRE(X86_ResolvePtrForRead(engine, kForkOnly) == nullptr);
    FK_REQUIRE(X86_ResolvePtrForRead(shared, kForkOnly) == nullptr);

    // Attach a fresh engine to A, replacing its distinct default core and dropping C's log.
    const LiveSet before_other = LiveNow();
    const void* log_c = nullptr;
    EmuState* other = CreateEngineChecked(before_other, log_c);
    const uintptr_t id_c = EngineIdentity(other);
    FK_REQUIRE(id_c != id_a && id_c != id_b);
    FK_REQUIRE(X86_ResolvePtrForRead(other, kMapped) == nullptr);
    FK_REQUIRE(X86_EngineAttachMmu(other, handle_b) == 1);
    FK_REQUIRE(!IsLiveHandle(log_c) && IsLiveHandle(log_a) && IsLiveHandle(log_b));
    FK_REQUIRE(LiveNow() == before_other);
    FK_REQUIRE(EngineIdentity(other) == id_a);
    FK_REQUIRE(X86_ResolvePtrForRead(other, kMapped) == first_page.data());

    // Detach transfers A to a handle and gives the engine a distinct empty core.
    const LiveSet before_detach = LiveNow();
    X86_MmuHandle* detached = X86_EngineDetachMmu(other);
    FK_REQUIRE(detached != nullptr);
    const void* log_d = OnlyNewLive(before_detach, LiveNow());
    FK_REQUIRE(log_d != nullptr && IsLiveHandle(log_d) && X86_MmuGetIdentity(detached) == id_a);
    const uintptr_t id_d = EngineIdentity(other);
    FK_REQUIRE(id_d != id_a && id_d != id_b && id_d != id_c);
    FK_REQUIRE(X86_ResolvePtrForRead(other, kMapped) == nullptr);

    // Attaching A back drops D's log; the handle still retains A.
    FK_REQUIRE(X86_EngineAttachMmu(other, detached) == 1);
    FK_REQUIRE(!IsLiveHandle(log_d) && LiveNow() == before_detach);
    FK_REQUIRE(EngineIdentity(other) == id_a);
    FK_REQUIRE(X86_ResolvePtrForRead(other, kMapped) == first_page.data());
    X86_MmuRelease(detached);
    FK_REQUIRE(LiveNow() == before_detach && IsLiveHandle(log_a) && IsLiveHandle(log_b));

    // Last reference drops each core's log exactly once.
    X86_MmuRelease(handle_b);
    FK_REQUIRE(IsLiveHandle(log_a));
    FK_REQUIRE(X86_Destroy(shared) == 1);
    FK_REQUIRE(IsLiveHandle(log_a));
    FK_REQUIRE(X86_Destroy(other) == 1);
    FK_REQUIRE(IsLiveHandle(log_a));
    FK_REQUIRE(X86_Destroy(engine) == 1);
    FK_REQUIRE(!IsLiveHandle(log_a) && IsLiveHandle(log_b) && g_live.count == 1);
    FK_REQUIRE(X86_Destroy(forked) == 1);
    FK_REQUIRE(!IsLiveHandle(log_b));
    RequireNoLiveLogs();

    // An external handle keeps the core log alive after its engine is destroyed.
    {
        const LiveSet before = LiveNow();
        const void* log_owner = nullptr;
        EmuState* owner = CreateEngineChecked(before, log_owner);
        const uintptr_t id_owner = EngineIdentity(owner);
        X86_MmuHandle* keep = X86_EngineGetMmu(owner);
        FK_REQUIRE(keep != nullptr && X86_MmuGetIdentity(keep) == id_owner);
        FK_REQUIRE(X86_Destroy(owner) == 1 && IsLiveHandle(log_owner));
        FK_REQUIRE(X86_MmuGetIdentity(keep) == id_owner);
        X86_MmuRelease(keep);
        FK_REQUIRE(!IsLiveHandle(log_owner));
        RequireNoLiveLogs();
    }
}

template <typename MapFn, typename ResolveFn>
void TestForkFailureAndRetry(EmuState* parent, uint64_t mapped, uint64_t fork_only, void* mapped_page,
                             void* fork_only_page, MapFn map, ResolveFn resolve) {
    const uintptr_t parent_id = EngineIdentity(parent);
    FK_REQUIRE(map(parent, mapped, mapped_page));
    FK_REQUIRE(resolve(parent, mapped) == mapped_page);
    FK_REQUIRE(resolve(parent, fork_only) == nullptr);
    const LiveSet parent_only = LiveNow();

    const uint64_t calls_before = g_create_calls;
    EmuState* probe = X86_Clone(parent, 0);
    FK_REQUIRE(probe != nullptr);
    const uint64_t fork_creates = g_create_calls - calls_before;
    FK_REQUIRE(fork_creates >= 1);
    FK_REQUIRE(EngineIdentity(probe) != parent_id);
    FK_REQUIRE(resolve(probe, mapped) == mapped_page);
    FK_REQUIRE(map(probe, fork_only, fork_only_page));
    FK_REQUIRE(resolve(probe, fork_only) == fork_only_page);
    FK_REQUIRE(resolve(parent, fork_only) == nullptr);
    FK_REQUIRE(X86_Destroy(probe) == 1);
    FK_REQUIRE(LiveNow() == parent_only);

    // Cover every measured create point: transient default core and cloned core/log.
    for (uint64_t allowed = 0; allowed < fork_creates; ++allowed) {
        EmuState* failed = WithCreateFailure(allowed, [&] { return X86_Clone(parent, 0); });
        FK_REQUIRE(failed == nullptr);
        FK_REQUIRE(LiveNow() == parent_only);
        FK_REQUIRE(EngineIdentity(parent) == parent_id);
        FK_REQUIRE(resolve(parent, mapped) == mapped_page);
        FK_REQUIRE(resolve(parent, fork_only) == nullptr);
    }

    EmuState* child = X86_Clone(parent, 0);
    FK_REQUIRE(child != nullptr);
    const void* log_child = OnlyNewLive(parent_only, LiveNow());
    FK_REQUIRE(log_child != nullptr && IsLiveHandle(log_child));
    FK_REQUIRE(EngineIdentity(child) != parent_id);
    FK_REQUIRE(resolve(child, mapped) == mapped_page);
    FK_REQUIRE(map(child, fork_only, fork_only_page));
    FK_REQUIRE(resolve(child, fork_only) == fork_only_page);
    FK_REQUIRE(resolve(parent, fork_only) == nullptr);
    FK_REQUIRE(X86_Destroy(child) == 1);
    FK_REQUIRE(!IsLiveHandle(log_child) && LiveNow() == parent_only);
}

void TestCreateFailures(X86_RunContext* run) {
    alignas(4096) std::array<uint8_t, 4096> page{};
    page[0] = 0x3C;
    alignas(4096) std::array<uint8_t, 4096> fork_page{};
    fork_page[0] = 0xC3;
    alignas(4096) std::array<uint8_t, 4096> other_page{};
    other_page[0] = 0x33;

    const auto test_engine_init = [&](auto create) {
        const LiveSet before = LiveNow();
        FK_REQUIRE(WithCreateFailure(0, [&] { return create(); }) == nullptr);
        FK_REQUIRE(LiveNow() == before);
        EmuState* engine = create();
        FK_REQUIRE(engine != nullptr);
        const void* log = OnlyNewLive(before, LiveNow());
        FK_REQUIRE(log != nullptr && IsLiveHandle(log) && EngineIdentity(engine) != 0);
        FK_REQUIRE(X86_Destroy(engine) == 1 && !IsLiveHandle(log));
        RequireNoLiveLogs();
    };
    test_engine_init([&] { return X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS); });
    test_engine_init([] { return X86_Create(); });
    test_engine_init([&] { return X86_CreateForRun(run); });

    // Empty handle creation failure leaves no live log and can be retried.
    {
        const LiveSet before = LiveNow();
        X86_MmuHandle* failed = WithCreateFailure(0, [] { return X86_MmuCreateEmpty(); });
        FK_REQUIRE(failed == nullptr && LiveNow() == before);
        X86_MmuHandle* empty = X86_MmuCreateEmpty();
        FK_REQUIRE(empty != nullptr);
        const void* log = OnlyNewLive(before, LiveNow());
        FK_REQUIRE(log != nullptr && X86_MmuGetIdentity(empty) != 0);
        X86_MmuRelease(empty);
        FK_REQUIRE(!IsLiveHandle(log));
        RequireNoLiveLogs();
    }

    const auto test_fork_parent = [&](auto reset, auto map, auto resolve, uint64_t mapped, uint64_t fork_only) {
        const LiveSet base = LiveNow();
        const void* log_parent = nullptr;
        EmuState* parent = CreateEngineChecked(base, log_parent);
        reset(parent);
        TestForkFailureAndRetry(parent, mapped, fork_only, page.data(), fork_page.data(), map, resolve);
        FK_REQUIRE(IsLiveHandle(log_parent));
        FK_REQUIRE(X86_Destroy(parent) == 1 && !IsLiveHandle(log_parent));
        RequireNoLiveLogs();
    };
    const auto x86_map = [](EmuState* s, uint64_t a, void* b) {
        return X86_MemMapHostPage(s, static_cast<uint32_t>(a), b, 3) == 1;
    };
    const auto x86_resolve = [](EmuState* s, uint64_t a) { return X86_ResolvePtrForRead(s, static_cast<uint32_t>(a)); };
    test_fork_parent([](EmuState*) {}, x86_map, x86_resolve, kMapped, kForkOnly);
#if FIBERCPU_GUEST_AARCH64
    const auto arm_map = [](EmuState* s, uint64_t a, void* b) { return AArch64_MemMapHostPage(s, a, b, 3) == 1; };
    const auto arm_resolve = [](EmuState* s, uint64_t a) { return AArch64_ResolvePtrForRead(s, a); };
    test_fork_parent([](EmuState* s) { AArch64_Reset(s); }, arm_map, arm_resolve, kArmMapped, kArmForkOnly);
#endif

    // Failed detach preserves the previous core identity and mappings and permits retry.
    {
        const LiveSet base = LiveNow();
        const void* log_engine = nullptr;
        EmuState* engine = CreateEngineChecked(base, log_engine);
        const uintptr_t id_engine = EngineIdentity(engine);
        FK_REQUIRE(X86_MemMapHostPage(engine, kMapped, other_page.data(), 3) == 1);
        const LiveSet before_detach = LiveNow();

        X86_MmuHandle* failed = WithCreateFailure(0, [&] { return X86_EngineDetachMmu(engine); });
        FK_REQUIRE(failed == nullptr && LiveNow() == before_detach && IsLiveHandle(log_engine));
        FK_REQUIRE(EngineIdentity(engine) == id_engine);
        FK_REQUIRE(X86_ResolvePtrForRead(engine, kMapped) == other_page.data());

        X86_MmuHandle* detached = X86_EngineDetachMmu(engine);
        FK_REQUIRE(detached != nullptr);
        const void* log_new = OnlyNewLive(before_detach, LiveNow());
        FK_REQUIRE(log_new != nullptr && IsLiveHandle(log_new) && IsLiveHandle(log_engine));
        FK_REQUIRE(X86_MmuGetIdentity(detached) == id_engine);
        const uintptr_t id_new = EngineIdentity(engine);
        FK_REQUIRE(id_new != 0 && id_new != id_engine);
        FK_REQUIRE(X86_ResolvePtrForRead(engine, kMapped) == nullptr);

        X86_MmuRelease(detached);
        FK_REQUIRE(!IsLiveHandle(log_engine) && IsLiveHandle(log_new) && g_live.count == 1);
        FK_REQUIRE(X86_Destroy(engine) == 1 && !IsLiveHandle(log_new));
        RequireNoLiveLogs();
    }
}

} // namespace

int main() {
    g_real = fk_tlb_api_v1(sizeof(FkTlbApiV1));
    FK_REQUIRE(g_real != nullptr);
    FK_REQUIRE(g_real->version == FkTlbApiVersionV1);
    FK_REQUIRE(g_real->size == sizeof(FkTlbApiV1));

    char error[256]{};
    X86_RunContext* run = X86_CreateRun(nullptr, 0, error, sizeof(error));
    FK_REQUIRE(run != nullptr);

    FK_REQUIRE(X86_TlbApiInstalled() == 0);
    FK_REQUIRE(X86_MmuCreateEmpty() == nullptr);
    FK_REQUIRE(X86_CreateWithOptions(X86_CREATE_NO_FATAL_SIGNAL_HANDLERS) == nullptr);
    FK_REQUIRE(X86_CreateForRun(run) == nullptr);
    FK_REQUIRE(X86_Create() == nullptr);
    FK_REQUIRE(g_live.count == 0 && g_callbacks == 0 && g_create_calls == 0);

    FkTlbApiV1 table = MakeInstrumentedTable();
    FK_REQUIRE(X86_SetTlbApiV1(&table) == 1);
    FK_REQUIRE(X86_TlbApiInstalled() == 1 && g_callbacks == 0 && g_create_calls == 0);

    TestLifecycle();
    TestCreateFailures(run);

    FK_REQUIRE(g_create_failed > 0);
    RequireNoLiveLogs();
    X86_DestroyRun(run);
    FK_REQUIRE(X86_TlbApiInstalled() == 1);
    return 0;
}
