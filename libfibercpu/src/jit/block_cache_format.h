#pragma once

#include "jit/block_recipe.h"

#include <ostream>
#include <string>
#include <string_view>
#include <vector>

namespace fiberish::block_recipe {

inline constexpr std::string_view kProfileVersion = "FIBCPP01";
inline constexpr unsigned kGeneratedSourceVersion = 1;
inline constexpr size_t kStepBytes = 28;

using PageRecipe = std::vector<std::pair<uint32_t, std::string>>;

inline std::string EncodeKey(BlockKeyView key) {
    std::string bytes;
    bytes.reserve(3 + kStepBytes * key.operations.size());
    bytes.push_back(static_cast<char>(static_cast<uint8_t>(key.exit) | (key.uncompiled_ops << 2)));
    bytes.push_back(static_cast<char>(key.Flags()));
    bytes.push_back(static_cast<char>(key.operations.size()));
    const auto append = [&](auto value) {
        for (unsigned shift = 0; shift < sizeof(value) * 8; shift += 8)
            bytes.push_back(static_cast<char>(value >> shift));
    };
    for (size_t i = 0; i < key.operations.size(); ++i) {
        const auto& operation = key.operations[i];
        const auto& shape = key.operands[i];
        append(static_cast<uint16_t>(operation.id));
        append(operation.shape.modrm);
        append(operation.shape.slots);
        append(shape.encoding);
        append(shape.ea_desc);
        append(shape.displacement);
        append(shape.immediate);
        append(key.eips[i].next_offset);
        append(key.eips[i].branch_width);
    }
    return bytes;
}

inline bool DecodeKey(std::string_view bytes, Plan& plan) {
    if (bytes.size() < 3) return false;
    const auto header = uint8_t(bytes[0]);
    const auto flags = uint8_t(bytes[1]);
    const auto count = size_t(uint8_t(bytes[2]));
    const auto exit = header & 3;
    const auto suffix = header >> 2;
    if ((flags != kExactRecipe && flags != (kExactRecipe | kParallelMemoryRecipe)) ||
        exit > uint8_t(BlockExit::Branch) || (suffix && exit != uint8_t(BlockExit::Dispatch)) || !count ||
        count + suffix > kMaxOps || bytes.size() != 3 + count * kStepBytes)
        return false;
    plan.exit = BlockExit(exit);
    plan.uncompiled_ops = suffix;
    plan.parallel_memory = flags & kParallelMemoryRecipe;
    bytes.remove_prefix(3);

    const auto read_u32 = [&] {
        uint32_t value = 0;
        for (unsigned j = 0; j < 4; ++j) value |= uint32_t(uint8_t(bytes[j])) << (j * 8);
        bytes.remove_prefix(4);
        return value;
    };
    for (size_t i = 0; i < count; ++i) {
        const auto id = uint16_t(uint8_t(bytes[0]) | (uint16_t(uint8_t(bytes[1])) << 8));
        const BoundOperandShape binding{uint8_t(bytes[2]), uint8_t(bytes[3])};
        if (id >= kOpIdCount || !binding.slots || binding.slots > 2 || (kHasBranchLinkSlot[id] && binding.slots != 2))
            return false;
        plan.operations[i] = {OpId{id}, binding};
        bytes.remove_prefix(4);
        auto& shape = plan.operands[i];
        auto& eip = plan.eips[i];
        shape = {read_u32(), read_u32(), read_u32(), read_u32()};
        eip = {read_u32(), read_u32()};
        if (eip.branch_width > uint32_t(RelativeBranchWidth::Dword) || binding != shape.Binding()) return false;
    }
    plan.covered = count;
    return true;
}

inline void WriteHex(std::ostream& out, std::string_view bytes) {
    constexpr std::string_view digits = "0123456789abcdef";
    for (const auto byte : bytes) {
        out.put(digits[uint8_t(byte) >> 4]);
        out.put(digits[uint8_t(byte) & 15]);
    }
}

inline bool ReadHex(std::string_view hex, std::string& bytes) {
    constexpr std::string_view digits = "0123456789abcdef";
    if (hex.size() % 2 || hex.size() > 2 * (3 + kStepBytes * kMaxOps)) return false;
    bytes.clear();
    for (size_t i = 0; i < hex.size(); i += 2) {
        const auto high = digits.find(hex[i]);
        const auto low = digits.find(hex[i + 1]);
        if (high == digits.npos || low == digits.npos) return false;
        bytes.push_back(static_cast<char>((high << 4) | low));
    }
    return true;
}

}  // namespace fiberish::block_recipe
