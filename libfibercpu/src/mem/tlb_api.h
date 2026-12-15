#pragma once

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
#include <type_traits>
#endif

// Flat C ABI for the Rust-owned TLB invalidation log (V1).
//
// The Rust library exports, for integration callers only:
//   extern "C" const FkTlbApiV1* fk_tlb_api_v1(size_t size);
// It returns the same immutable static table when `size` is exactly the
// native `sizeof(FkTlbApiV1)`, and null for every other size. libfibercpu
// does not reference that accessor.
//
// `create` returns a live opaque handle or null if identities are exhausted.
// A handle is destroyed exactly once by `destroy` after every callback on it
// has returned. Calls sharing a live handle are allowed. `destroy(nullptr)` is
// a no-op. All functions other than create/destroy return 1 on success and 0
// on an invalid argument or publication sequence exhaustion; a rejected call
// writes nothing and does not mutate the log.
//
// Every required pointer must be non-null and aligned for its type, output
// storage must be disjoint from other buffers, and page arrays must be
// initialized with byte lengths not exceeding `isize::MAX`. `pages` may be
// null iff `count` (publish_pages) or `capacity` (read_since) is zero. Only
// cursor and read_since return positions, and neither advances a local
// reader cursor.
//
// Change kinds: Unchanged = 0, Pages = 1, FlushAll = 2. `count` is nonzero
// only for Pages and is the number of leading output entries written.
// FlushAll covers a foreign or future cursor, a lag above the capacity, a
// crossed explicit flush, a >capacity publication, or output shorter than
// the lag; it leaves `pages` untouched. An empty publish is a no-op, and more
// than 1024 valid pages publish one explicit full flush.

typedef enum FkTlbChangeV1 {
    FkTlbChangeUnchangedV1 = 0,
    FkTlbChangePagesV1 = 1,
    FkTlbChangeFlushAllV1 = 2
} FkTlbChangeV1;

enum { FkTlbApiVersionV1 = 1, FkTlbCapacityV1 = 1024 };

typedef struct FkTlbCursorV1 {
    uint64_t identity;
    uint64_t sequence;
} FkTlbCursorV1;

typedef struct FkTlbReadV1 {
    FkTlbCursorV1 through;
    uint32_t change;
    uint32_t count;
} FkTlbReadV1;

typedef struct FkTlbApiV1 {
    uint32_t version;
    uint32_t size;
    void* (*create)(void);
    void (*destroy)(void*);
    int32_t (*cursor)(const void*, FkTlbCursorV1* out);
    int32_t (*publish_pages)(const void*, const uint32_t* pages, size_t count);
    int32_t (*publish_all)(const void*);
    int32_t (*read_since)(const void*, const FkTlbCursorV1* from, uint32_t* pages, size_t capacity, FkTlbReadV1* out);
} FkTlbApiV1;

// libfibercpu-private installation for the linked Rust table. The caller must
// pass an aligned pointer to a readable 8-byte header (version, size); null or
// misaligned pointers are rejected before any access. Only when version and
// size match is the full live, immutable, initialized table required and read.
// The table is then validated completely, copied into immutable image storage
// with one struct assignment, and published once. X86_SetTlbApiV1 returns 1
// for the first successful install or for reinstall of an identical table
// (including an equal table at another address), otherwise 0 without changing
// state: null, misaligned, wrong version or size, any null callback, or any
// replacement table even after all logs are gone. No callback runs during
// installation, and the callback code must stay live until teardown.
// X86_TlbApiInstalled returns 1 once installed and 0 before that. There is no
// uninstall.
#ifdef __cplusplus
extern "C" {
#endif
int32_t X86_SetTlbApiV1(const FkTlbApiV1* api);
int32_t X86_TlbApiInstalled(void);
#ifdef __cplusplus
}
#endif

#ifdef __cplusplus
static_assert(std::is_standard_layout_v<FkTlbCursorV1>);
static_assert(std::is_standard_layout_v<FkTlbReadV1>);
static_assert(std::is_standard_layout_v<FkTlbApiV1>);
static_assert(std::is_trivially_copyable_v<FkTlbCursorV1>);
static_assert(std::is_trivially_copyable_v<FkTlbReadV1>);
static_assert(std::is_trivially_copyable_v<FkTlbApiV1>);

static_assert(sizeof(FkTlbCursorV1) == 16);
static_assert(offsetof(FkTlbCursorV1, identity) == 0);
static_assert(offsetof(FkTlbCursorV1, sequence) == 8);

static_assert(sizeof(FkTlbReadV1) == 24);
static_assert(offsetof(FkTlbReadV1, through) == 0);
static_assert(offsetof(FkTlbReadV1, change) == 16);
static_assert(offsetof(FkTlbReadV1, count) == 20);

constexpr size_t kFkTlbApiPointerCountV1 = 6;
static_assert(sizeof(FkTlbApiV1) == 8 + kFkTlbApiPointerCountV1 * sizeof(void*));
static_assert(offsetof(FkTlbApiV1, version) == 0);
static_assert(offsetof(FkTlbApiV1, size) == 4);
static_assert(offsetof(FkTlbApiV1, create) == 8);
static_assert(offsetof(FkTlbApiV1, destroy) == 8 + sizeof(void*));
static_assert(offsetof(FkTlbApiV1, cursor) == 8 + 2 * sizeof(void*));
static_assert(offsetof(FkTlbApiV1, publish_pages) == 8 + 3 * sizeof(void*));
static_assert(offsetof(FkTlbApiV1, publish_all) == 8 + 4 * sizeof(void*));
static_assert(offsetof(FkTlbApiV1, read_since) == 8 + 5 * sizeof(void*));
#endif
