#pragma once
#include <algorithm>
#include <array>
#include <bit>
#include <cstdlib>
#include <cstring>
#include <functional>
#include <limits>
#if FIBERCPU_AARCH64_SMP
#include "mem/arm_shared_memory.h"
#endif
#include "mem/types.h"

namespace fiberish::mem {

#ifdef ENABLE_TLB_STATS
struct TlbStats {
    uint64_t l1_read_hits = 0;
    uint64_t l1_write_hits = 0;
    uint64_t l2_read_hits = 0;
    uint64_t l2_write_hits = 0;
    uint64_t read_misses = 0;
    uint64_t write_misses = 0;
    uint64_t total_reads = 0;
    uint64_t total_writes = 0;

    void reset() { *this = {}; }
};

struct DispatchStats {
    uint64_t direct_links = 0;
    uint64_t resolved_links = 0;
    uint64_t cross_page_links = 0;
    uint64_t link_misses = 0;
    uint64_t block_lookup_hits = 0;
    uint64_t block_lookup_misses = 0;
    uint64_t block_allocations = 0;
    uint64_t block_allocated_bytes = 0;
    uint64_t memory_replays = 0;
};
#endif

using MicroTlbAbiWord = uint64_t;
inline constexpr uint32_t kInvalidMicroTlbTag = std::numeric_limits<uint32_t>::max();

#if FIBERCPU_I386_SMP
inline constexpr uint32_t I386SharedTlbBit = 1;
inline constexpr uint32_t I386TlbPageTag(uint32_t tag) {
    return tag == kInvalidMicroTlbTag ? tag : tag & ~I386SharedTlbBit;
}
#endif

// The sign bit makes a shared tag fail the direct signed VPN comparison,
// including when the guest address is outside the supported virtual range.
inline constexpr uint32_t ArmSharedAccessBit = 1u << 31;
#if FIBERCPU_AARCH64_SMP
inline constexpr uint32_t ArmSharedSlowBit = 1u << 30;
static_assert(ArmPageTag(ArmTaskSize - 1) < ArmSharedSlowBit);

inline constexpr bool ArmSharedAccess(uint32_t encoded) { return (encoded & ArmSharedAccessBit) != 0; }

inline constexpr uint32_t ArmTlbPageTag(uint32_t encoded) {
    return encoded == kInvalidMicroTlbTag ? encoded : encoded & ~(ArmSharedAccessBit | ArmSharedSlowBit);
}
#else
inline constexpr uint32_t ArmTlbPageTag(uint32_t tag) { return tag; }
#endif

inline constexpr MicroTlbAbiWord PackMicroTlbTags(uint32_t tag_r, uint32_t tag_w) {
    return static_cast<MicroTlbAbiWord>(tag_r) | (static_cast<MicroTlbAbiWord>(tag_w) << 32);
}

inline constexpr MicroTlbAbiWord InvalidMicroTlbAbiTags() {
    return PackMicroTlbTags(kInvalidMicroTlbTag, kInvalidMicroTlbTag);
}

// Keep the same representation in the MMU and the handler ABI so a hit
// can forward both tags without reconstructing the word.
struct alignas(16) MicroTLB {
    MicroTlbAbiWord tags = InvalidMicroTlbAbiTags();
    std::uintptr_t addend = 0;

    constexpr uint32_t ReadTag() const { return static_cast<uint32_t>(tags); }
    constexpr uint32_t WriteTag() const { return static_cast<uint32_t>(tags >> 32); }

    void invalidate() {
        tags = InvalidMicroTlbAbiTags();
        addend = 0;
    }
};

inline constexpr MicroTlbAbiWord EncodeMicroTlbTags(const MicroTLB& utlb) { return utlb.tags; }

inline constexpr MicroTlbAbiWord EncodeMicroTlbAddend(const MicroTLB& utlb) {
    return static_cast<MicroTlbAbiWord>(utlb.addend);
}

inline constexpr void EncodeMicroTlbAbi(const MicroTLB& utlb, MicroTlbAbiWord& tags, MicroTlbAbiWord& addend) {
    tags = EncodeMicroTlbTags(utlb);
    addend = EncodeMicroTlbAddend(utlb);
}

inline constexpr MicroTLB DecodeMicroTlbAbi(MicroTlbAbiWord tags, MicroTlbAbiWord addend) {
    return {tags, static_cast<std::uintptr_t>(addend)};
}

inline void InvalidateMicroTLB(MicroTLB* utlb) { utlb->invalidate(); }

struct alignas(16) TlbEntry {
    uint32_t tag = std::numeric_limits<uint32_t>::max();  // Mismatch by default (odd value for even aligned vars)
    Property perm = Property::None;
    std::uintptr_t addend = 0;
};

#ifndef FIBERCPU_DATA_TLB_ENTRIES
#define FIBERCPU_DATA_TLB_ENTRIES 1024
#endif

constexpr size_t TLB_ENTRIES = FIBERCPU_DATA_TLB_ENTRIES;
static_assert(std::has_single_bit(TLB_ENTRIES));
constexpr size_t TLB_INDEX_MASK = TLB_ENTRIES - 1;
constexpr size_t EXEC_TLB_ENTRIES = 256;

constexpr size_t ExecTlbIndex(GuestAddr address) { return (address >> PAGE_SHIFT) & (EXEC_TLB_ENTRIES - 1); }

#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
// Sparse physical backing for a direct-index cache of low guest addresses.
// Only the MMU installs translations and clears them on a shootdown.
struct ArmFlatTlb {
    static constexpr size_t PageCount = size_t{1} << (32 - PAGE_SHIFT);
    static constexpr size_t EntriesPerChunk = 4096 / sizeof(uintptr_t);
    uintptr_t* addends = nullptr;
    std::array<uint64_t, PageCount / EntriesPerChunk / 64> filled_chunks{};
    bool shared_native = false;

    ArmFlatTlb() = default;
    ArmFlatTlb(const ArmFlatTlb&) = delete;
    ArmFlatTlb& operator=(const ArmFlatTlb&) = delete;
    ~ArmFlatTlb() { std::free(addends); }

    void Enable() {
        if (!addends) addends = static_cast<uintptr_t*>(std::calloc(2 * PageCount, sizeof(uintptr_t)));
    }

    void Clear(uint32_t page) {
        if (!addends || page >= PageCount) return;
        addends[page] = 0;
        addends[PageCount + page] = 0;
    }

    void Clear() {
        for (size_t i = 0; i < filled_chunks.size(); ++i) {
            for (auto bits = filled_chunks[i]; bits; bits &= bits - 1) {
                const auto offset = (i * 64 + std::countr_zero(bits)) * EntriesPerChunk;
                std::fill_n(addends + offset, EntriesPerChunk, uintptr_t{0});
                std::fill_n(addends + PageCount + offset, EntriesPerChunk, uintptr_t{0});
            }
            filled_chunks[i] = 0;
        }
    }

    void Fill(uint32_t page, uintptr_t addend, bool read, bool write) {
        if (!addends || page >= PageCount) return;
        if (addend && (read || write)) {
            const auto chunk = page / EntriesPerChunk;
            filled_chunks[chunk / 64] |= uint64_t{1} << (chunk % 64);
        }
        addends[page] = read ? addend : 0;
        addends[PageCount + page] = write ? addend : 0;
    }
};
#endif

class SoftTlb {
public:
    // Split 3-way TLB
    std::array<MicroTLB, TLB_ENTRIES> read_tlb;
    std::array<MicroTLB, TLB_ENTRIES> write_tlb;
#if FIBERCPU_BROWSER_SMP
    const uint8_t* pair_pages = nullptr;
    uint64_t pair_generation = 0;
#if FIBERCPU_BROWSER_BOOT_PROFILE
    uint32_t* fused_pairs = nullptr;
#endif
#endif
    std::array<TlbEntry, EXEC_TLB_ENTRIES> exec_tlb;
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
    ArmFlatTlb* arm_flat = nullptr;
#endif

    SoftTlb() { flush(); }

    // Clear TLB
    void flush() {
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
        if (arm_flat) arm_flat->Clear();
#endif
        for (auto& entry : read_tlb) entry.invalidate();
        for (auto& entry : write_tlb) entry.invalidate();
        for (auto& entry : exec_tlb) {
            entry.tag = std::numeric_limits<uint32_t>::max();
            entry.addend = 0;
        }
    }

    // Invalidate a single page in all TLBs
    void flush_page(GuestAddr vaddr) {
        const size_t idx = (vaddr >> PAGE_SHIFT) & TLB_INDEX_MASK;
        const uint32_t tag = vaddr & ~PAGE_MASK;

#if FIBERCPU_I386_SMP
        if (I386TlbPageTag(read_tlb[idx].ReadTag()) == tag) read_tlb[idx].invalidate();
        if (I386TlbPageTag(write_tlb[idx].WriteTag()) == tag) write_tlb[idx].invalidate();
#else
        if (read_tlb[idx].ReadTag() == tag) read_tlb[idx].invalidate();
        if (write_tlb[idx].WriteTag() == tag) write_tlb[idx].invalidate();
#endif
        auto& exec_entry = exec_tlb[ExecTlbIndex(vaddr)];
        if (exec_entry.tag == tag) {
            exec_entry.tag = std::numeric_limits<uint32_t>::max();
        }
    }

    // Fill TLB (called from Slow Path)
    void fill(GuestAddr vaddr, HostAddr hptr, Property property
#if FIBERCPU_I386_SMP
              ,
              bool parallel = false
#endif
    ) {
        const uint32_t tag = vaddr & ~PAGE_MASK;  // Low bits 0
        const size_t idx = (vaddr >> PAGE_SHIFT) & TLB_INDEX_MASK;
        const std::uintptr_t addend = reinterpret_cast<std::uintptr_t>(hptr) - static_cast<std::uintptr_t>(tag);

        const bool readable = has_property(property, Property::Read);
        // Clean pages and pages that require write interception must go through the slow path.
        const bool writable = has_property(property, Property::Write) && has_property(property, Property::Dirty) &&
                              !has_property(property, Property::ForceWriteSlow);
        // L2 hits can forward this entry directly to the MicroTLB.
        auto data_tag = tag;
#if FIBERCPU_I386_SMP
        if (parallel) data_tag |= I386SharedTlbBit;
#endif
        const MicroTLB entry{
            PackMicroTlbTags(readable ? data_tag : kInvalidMicroTlbTag, writable ? data_tag : kInvalidMicroTlbTag),
            addend};
        if (readable) read_tlb[idx] = entry;
        if (writable) write_tlb[idx] = entry;

        if (has_property(property, Property::Exec)) {
            exec_tlb[ExecTlbIndex(vaddr)] = {tag, property, addend};
        }
    }

    // AArch64 packs the 27-bit VPN in each existing tag word.
    void flush_arm_page(uint32_t tag) {
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
        if (arm_flat) arm_flat->Clear(tag);
#endif
        const size_t index = tag & TLB_INDEX_MASK;
        if (ArmTlbPageTag(read_tlb[index].ReadTag()) == tag) read_tlb[index].invalidate();
        if (ArmTlbPageTag(write_tlb[index].WriteTag()) == tag) write_tlb[index].invalidate();
        auto& exec_entry = exec_tlb[tag & (EXEC_TLB_ENTRIES - 1)];
        if (exec_entry.tag == tag) exec_entry.tag = kInvalidMicroTlbTag;
    }

    void fill_arm(uint64_t address, HostAddr host_page, Property property, [[maybe_unused]] bool shared_memory = true) {
        const uint32_t tag = ArmPageTag(address);
        const size_t index = tag & TLB_INDEX_MASK;
        const auto addend =
            reinterpret_cast<uintptr_t>(host_page) - static_cast<uintptr_t>(address & ~uint64_t{PAGE_MASK});
        const bool readable = has_property(property, Property::Read);
        const bool writable = has_property(property, Property::Write | Property::Dirty) &&
                              !has_property(property, Property::ForceWriteSlow);
        auto data_tag = tag;
#if FIBERCPU_AARCH64_SMP
        if (shared_memory || !has_property(property, Property::StableBacking)) {
            data_tag |= ArmSharedAccessBit;
            // An AArch64 guest page starts at a multiple of 16. Record the
            // host eligibility once so the native handler only tests guest operand alignment.
            if (!ArmNativeMemory(host_page, 0)) data_tag |= ArmSharedSlowBit;
#if FIBERCPU_BROWSER_SMP
            // Host pages can start part way through a Wasm 4 KiB granule.
            if (browser_lane && browser_lane->pages->Has(host_page + PAGE_MASK)) data_tag |= ArmSharedSlowBit;
#endif
        }
#endif
        const MicroTLB entry{
            PackMicroTlbTags(readable ? data_tag : kInvalidMicroTlbTag, writable ? data_tag : kInvalidMicroTlbTag),
            addend};
        if (readable) read_tlb[index] = entry;
        if (writable) write_tlb[index] = entry;
#if FIBERCPU_AARCH64_JIT && !FIBERCPU_AARCH64_WASM_JIT
        if (arm_flat) {
            const bool aligned_host = (reinterpret_cast<uintptr_t>(host_page) & 15) == 0;
            const bool usable = aligned_host && (data_tag == tag ||
                                                 (arm_flat->shared_native && data_tag == (tag | ArmSharedAccessBit)));
            arm_flat->Fill(tag, addend, readable && usable, writable && usable);
        }
#endif
        if (has_property(property, Property::Exec)) {
            exec_tlb[tag & (EXEC_TLB_ENTRIES - 1)] = {tag, property, addend};
        }
    }
};
}  // namespace fiberish::mem
