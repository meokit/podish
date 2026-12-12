#pragma once

#include "aarch64/baked.h"

#include <algorithm>
#include <span>
#include <string_view>

namespace fiberish::aarch64::detail::block_recipe {

inline constexpr std::string_view kProfileVersion = "FIBCPP-AARCH64-01";
inline constexpr unsigned kGeneratedSourceVersion = 2;
inline constexpr size_t kStepBytes = 5;
inline constexpr uint8_t kNoSlot = 255;
inline constexpr uint8_t kReplay = 128;

using BlockKeyView = std::string_view;

struct Plan {
    std::array<uint32_t, BlockMax> words{};
    std::array<uint8_t, BlockMax> slots{};
    uint8_t count = 0, covered = 0, sentinel = 0;
    bool has_sentinel = false;
};

inline bool DecodeKey(BlockKeyView key, Plan& plan) {
    if (key.size() < 2) return false;
    plan.count = uint8_t(key[0]);
    plan.has_sentinel = uint8_t(key[1]) == 1;
    if (uint8_t(key[1]) > 1 || !plan.count || plan.count > BlockMax || key.size() != 2 + kStepBytes * plan.count)
        return false;
    unsigned next = 0;
    plan.covered = plan.count;
    for (unsigned i = 0; i < plan.count; ++i) {
        uint32_t word = 0;
        for (unsigned j = 0; j < 4; ++j) word |= uint32_t(uint8_t(key[2 + kStepBytes * i + j])) << (j * 8);
        plan.words[i] = word;
        const auto layout = uint8_t(key[2 + kStepBytes * i + 4]);
        plan.slots[i] = layout;
        if (layout == kNoSlot) {
            if (i == 0 || word != NopWord) return false;
            continue;
        }
        const auto op = DecodeFields(word);
        if ((layout & ~kReplay) != next || (op.kind == Kind::BranchImmediate && i + 1 != plan.count)) return false;
        next += 1 + HasExtraOperandSlot(op);
        if ((layout & kReplay) || (!CanBake(word) && word != NopWord))
            plan.covered = std::min<unsigned>(i, plan.covered);
    }
    plan.sentinel = next;
    return plan.covered &&
           plan.has_sentinel == (DecodeFields(plan.words[plan.count - 1]).kind != Kind::BranchImmediate);
}

inline bool EncodeKey(const BasicBlock& block, std::array<char, 2 + kStepBytes * BlockMax>& key) {
    key[0] = block.inst_count();
    key[1] = block.HasSentinel();
    auto* slot = block.FirstOp();
    unsigned next = 0;
    for (unsigned i = 0; i < block.inst_count(); ++i) {
        const auto word = block.Word(i);
        const auto op = DecodeFields(word);
        const auto offset = 2 + kStepBytes * i;
        for (unsigned j = 0; j < 4; ++j) key[offset + j] = char(word >> (j * 8));
        if (slot == block.Sentinel() || slot->GuestIndex() != i) {
            if (i == 0 || word != NopWord) return false;
            key[offset + 4] = char(kNoSlot);
            continue;
        }
        if (slot->Has(HasDataSlot) != HasExtraOperandSlot(op) ||
            (HasBranchTarget(op.kind) && !slot->Has(HasBranchLink)))
            return false;
        if (i == 0 && (!slot->Has(RetainsPage) || (!CanBake(word) && word != NopWord))) return false;
        key[offset + 4] = char(next | (slot->Has(RetainsPage) ? 0 : kReplay));
        next += 1 + slot->Has(HasDataSlot);
        slot = slot->NextOp();
    }
    return slot == block.Sentinel();
}

}  // namespace fiberish::aarch64::detail::block_recipe
