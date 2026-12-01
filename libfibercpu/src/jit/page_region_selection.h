#pragma once

#include <algorithm>
#include <span>
#include <type_traits>
#include <vector>

#include "mem/page_region.h"

namespace fiberish {

inline constexpr size_t kMaxRegionInstructions = 192;

// Candidates are sorted by guest address and exclude blocks covered by installed regions.
template <typename Candidate, typename Block, typename HasEdge, typename AddInstructions,
          typename Priority = std::nullptr_t>
auto SelectPageRegion(std::span<const Candidate> available, const Block& root, HasEdge has_edge,
                      AddInstructions add_instructions, Priority priority = nullptr) {
    constexpr auto max_members = mem::PageRegion<Block>::MaxMembers;
    std::vector<const Candidate*> selected;
    const auto entry = std::ranges::find(available, &root, &Candidate::block);
    if (entry == available.end()) return selected;

    selected.reserve(max_members);
    std::vector<const Candidate*> frontier{&*entry};
    std::vector<bool> discovered(available.size());
    discovered[entry - available.begin()] = true;
    decltype(add_instructions(*entry, {})) instructions{};
    while (!frontier.empty() && selected.size() < max_members) {
        auto next = frontier.begin();
        if constexpr (!std::is_same_v<Priority, std::nullptr_t>) next = std::ranges::min_element(frontier, priority);
        const auto* source = *next;
        frontier.erase(next);
        auto extended = add_instructions(*source, instructions);
        if (extended.count() > kMaxRegionInstructions) continue;
        selected.push_back(source);
        instructions = extended;
        if (selected.size() == max_members) break;
        for (size_t i = 0; i < available.size(); ++i) {
            const auto& candidate = available[i];
            if (discovered[i] || (!has_edge(*source, candidate) && !has_edge(candidate, *source))) continue;
            discovered[i] = true;
            frontier.push_back(&candidate);
        }
    }
    if (selected.size() < 2) selected.clear();
    std::ranges::sort(selected);
    return selected;
}

}  // namespace fiberish
