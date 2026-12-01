#!/usr/bin/env python3
"""Prepare a one-build factorial screen in an isolated cf4ee31e source tree."""

import argparse
from pathlib import Path


BASE = '''    IndirectBranchCache() { Clear(); }

    void Clear() { targets_.fill(&BasicBlock::Invalid); }
    const BasicBlock* Find(uint64_t pc) const { return targets_[Index(pc)]; }
    void Insert(uint64_t pc, const BasicBlock* block) { targets_[Index(pc)] = block; }

private:
    static constexpr size_t Capacity = 256;
    static constexpr size_t Index(uint64_t pc) { return (pc >> 2) & (Capacity - 1); }
    std::array<const BasicBlock*, Capacity> targets_;
'''

FACTORIAL = '''    IndirectBranchCache() { Clear(); }

    ~IndirectBranchCache() {
        if (!profile_path_ || !probes_) return;
        if (auto* output = std::fopen(profile_path_, "a")) {
            std::fprintf(output, "%zu,%u,%llu,%llu,%llu,%llu\\n", capacity_, fold_shift_,
                         (unsigned long long)probes_, (unsigned long long)hits_,
                         (unsigned long long)collisions_, (unsigned long long)installs_);
            std::fclose(output);
        }
    }

    void Clear() { std::fill_n(targets_.begin(), capacity_, &BasicBlock::Invalid); }

    const BasicBlock* Find(uint64_t pc) const {
        const auto* target = targets_[Index(pc)];
        if (profile_path_) {
            ++probes_;
            if (target->IsValid()) {
                if (target->start_pc() == pc)
                    ++hits_;
                else
                    ++collisions_;
            }
        }
        return target;
    }

    void Insert(uint64_t pc, const BasicBlock* block) {
        targets_[Index(pc)] = block;
        if (profile_path_) ++installs_;
    }

private:
    static std::string_view Layout() {
        const auto* value = std::getenv("FIBERCPU_ARM_INDIRECT_CACHE_LAYOUT");
        return value ? std::string_view(value) : std::string_view("direct256");
    }

    size_t Index(uint64_t pc) const { return ((pc >> 2) ^ (pc >> fold_shift_)) & (capacity_ - 1); }

    const size_t capacity_ = Layout().ends_with("1024") ? 1024 : 256;
    // Userspace is below 2^39. Shifting to bit 63 makes the xor neutral for direct layouts.
    const unsigned fold_shift_ = Layout().starts_with("hash") ? (capacity_ == 256 ? 10 : 12) : 63;
    const char* const profile_path_ = std::getenv("FIBERCPU_ARM_INDIRECT_CACHE_STATS");
    mutable uint64_t probes_ = 0;
    mutable uint64_t hits_ = 0;
    mutable uint64_t collisions_ = 0;
    uint64_t installs_ = 0;
    std::array<const BasicBlock*, 1024> targets_;
'''


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("variant", choices=("factorial", "direct256", "direct1024", "hash256", "hash1024"))
    args = parser.parse_args()
    path = args.source / "libfibercpu/src/aarch64/indirect_branch_cache.h"
    text = path.read_text()
    if text.count(BASE) != 1:
        raise RuntimeError(f"{path} must be the unchanged cache implementation before staging")
    if args.variant == "factorial":
        text = text.replace("#pragma once\n", "#pragma once\n\n#include <algorithm>\n#include <cstdio>\n"
                            "#include <cstdlib>\n#include <string_view>\n").replace(BASE, FACTORIAL)
    else:
        capacity = int(args.variant.removeprefix("direct").removeprefix("hash"))
        impl = BASE.replace("Capacity = 256", f"Capacity = {capacity}")
        if args.variant.startswith("hash"):
            shift = capacity.bit_length() + 1
            impl = impl.replace("(pc >> 2)", f"((pc >> 2) ^ (pc >> {shift}))")
        text = text.replace(BASE, impl)
    path.write_text(text)


if __name__ == "__main__":
    main()
