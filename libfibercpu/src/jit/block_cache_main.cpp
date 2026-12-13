#include "jit/arm_block_cache_format.h"
#include "jit/arm_linked_block_key.h"
#include "jit/block_cache_format.h"
#include "jit/block_cache_output.h"

#include <charconv>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <map>
#include <set>
#include <sstream>

namespace fiberish::block_recipe {
namespace {

struct Profiles {
    bool arm = false;
    std::map<std::string, uint64_t> weights;
    std::set<PageRecipe> pages;
};

bool ReadProfile(std::istream& in, Profiles& profiles, std::string& error) {
    std::string line;
    const auto header = std::string(kProfileVersion) + " " + std::string(kOpIdFingerprint);
    namespace arm = aarch64::detail::block_recipe;
    if (!std::getline(in, line) || (line != header && line != arm::kProfileVersion)) {
        error = "incompatible block cache profile or instruction catalog. Collect a new profile with this build";
        return false;
    }
    profiles.arm = line == arm::kProfileVersion;
    size_t line_number = 1;
    const auto invalid_row = [&] {
        error = "invalid block cache profile record on line " + std::to_string(line_number);
        return false;
    };
    const auto read_key = [&](std::istream& row, std::string& key) {
        std::string hex;
        if (!(row >> hex) || !ReadHex(hex, key)) return false;
        if (profiles.arm) {
            arm::Plan plan;
            return arm::DecodeKey(key, plan);
        }
        Plan plan;
        return DecodeKey(key, plan);
    };
    while (std::getline(in, line)) {
        ++line_number;
        std::istringstream row(line);
        std::string kind;
        row >> kind;
        if (kind == "block") {
            uint64_t weight;
            std::string key;
            std::string extra;
            if (!(row >> weight) || !weight || !read_key(row, key) || (row >> extra) ||
                !profiles.weights.try_emplace(std::move(key), weight).second)
                return invalid_row();
        } else if (kind == "page") {
            PageRecipe page;
            const auto max_members =
                profiles.arm ? aarch64::detail::BasicBlock::MaxRegionMembers : BasicBlock::MaxRegionMembers;
            while (row >> std::ws && !row.eof()) {
                uint32_t offset;
                std::string key;
                if (!(row >> offset) || offset > mem::PAGE_MASK || (!page.empty() && offset <= page.back().first) ||
                    page.size() == max_members || !read_key(row, key))
                    return invalid_row();
                if (profiles.arm && (offset % 4 || offset + uint8_t(key.front()) * 4 > mem::PAGE_SIZE))
                    return invalid_row();
                page.emplace_back(offset, std::move(key));
            }
            if (page.size() < 2) return invalid_row();
            profiles.pages.insert(std::move(page));
        } else {
            return invalid_row();
        }
    }
    if (in.bad()) {
        error = "could not read block cache profile";
        return false;
    }
    return true;
}

using WeightedKey = std::pair<std::string_view, uint64_t>;

std::vector<WeightedKey> RankRecipes(const Profiles& profiles, size_t limit) {
    std::vector<WeightedKey> ranked(profiles.weights.begin(), profiles.weights.end());
    std::ranges::sort(ranked,
                      [](auto a, auto b) { return a.second != b.second ? a.second > b.second : a.first < b.first; });
    if (limit && ranked.size() > limit) ranked.resize(limit);
    return ranked;
}

void EmitHandler(std::ostream& out, size_t index, BlockKeyView key) {
    out << "ATTR_PRESERVE_NONE int64_t CachedBlock" << index << R"((EmuState* RESTRICT state, DecodedOp* RESTRICT op,
                                 int64_t instr_limit, mem::MicroTlbAbiWord utlb_tags,
                                 mem::MicroTlbAbiWord utlb_addend, uint32_t branch,
                                 uint64_t flags_cache FIBERCPU_PIN_PARAMS) {
    FIBERCPU_PIN_ASSUME;
    auto utlb = mem::DecodeMicroTlbAbi(utlb_tags, utlb_addend);
)";
    for (size_t i = 0; i < key.operations.size(); ++i) {
        const auto& shape = key.operands[i];
        out << "    FIBERCPU_CACHED_STEP(" << unsigned(key.operations[i].id) << ", " << shape.encoding << "u, "
            << shape.ea_desc << "u, " << shape.displacement << "u, " << shape.immediate << "u, "
            << key.eips[i].branch_width << ");\n";
    }
    out << "    mem::EncodeMicroTlbAbi(utlb, utlb_tags, utlb_addend);\n    ATTR_MUSTTAIL return ";
    switch (key.exit) {
        case BlockExit::Fallthrough:
            out << "OpExitBlockImpl<false>";
            break;
        case BlockExit::Branch:
            out << "OpExitBlockImpl<true>";
            break;
        case BlockExit::Dispatch:
            out << "op->handler";
            break;
    }
    out << "(state, op, instr_limit, utlb_tags, utlb_addend, branch, flags_cache FIBERCPU_PIN_RELOAD);\n}\n\n";
}

void EmitKey(std::ostream& out, size_t index, BlockKeyView key) {
    out << "constexpr BoundOperation operations" << index << "[] = {\n";
    for (const auto& op : key.operations)
        out << "    {OpId{" << unsigned(op.id) << "}, {" << unsigned(op.shape.modrm) << ", " << unsigned(op.shape.slots)
            << "}},\n";
    out << "};\nconstexpr DecodedOperandShape operands" << index << "[] = {\n";
    for (const auto& op : key.operands)
        out << "    {" << op.encoding << "u, " << op.ea_desc << "u, " << op.displacement << "u, " << op.immediate
            << "u},\n";
    out << "};\nconstexpr StepEip eips" << index << "[] = {\n";
    for (const auto& eip : key.eips) out << "    {" << eip.next_offset << "u, " << eip.branch_width << "u},\n";
    out << "};\n";
}

size_t EmitSource(std::ostream& out, const Profiles& profiles, size_t limit) {
    const auto ranked = RankRecipes(profiles, limit);

    struct Recipe {
        std::string_view encoded;
        Plan plan{};
    };
    std::vector<Recipe> recipes;
    recipes.reserve(ranked.size());
    for (const auto& [encoded, weight] : ranked) {
        auto& recipe = recipes.emplace_back();
        recipe.encoded = encoded;
        DecodeKey(encoded, recipe.plan);  // Validated by ReadProfile.
    }
    std::ranges::sort(recipes, [](const auto& a, const auto& b) { return a.plan.Key() < b.plan.Key(); });

    out << "// Generated by fibercpu_block_cache.\nusing namespace block_recipe;\n"
        << "static_assert(kGeneratedSourceVersion == " << kGeneratedSourceVersion << ");\n"
        << "static_assert(kOpIdFingerprint == \"" << kOpIdFingerprint << "\");\n\n";
    std::map<std::string_view, size_t> indices;
    for (size_t i = 0; i < recipes.size(); ++i) {
        const auto key = recipes[i].plan.Key();
        indices.emplace(recipes[i].encoded, i);
        EmitHandler(out, i, key);
        EmitKey(out, i, key);
    }
    out << "\nconstexpr std::array<BlockKeyView, " << recipes.size() << "> linked_cache_keys{{\n";
    for (size_t i = 0; i < recipes.size(); ++i) {
        const auto key = recipes[i].plan.Key();
        out << "    {BlockExit{" << unsigned(key.exit) << "}, operations" << i << ", operands" << i << ", eips" << i
            << ", " << unsigned(key.uncompiled_ops) << ", " << (key.parallel_memory ? "true" : "false") << "},\n";
    }
    out << "}};\nconstexpr std::array<LinkedBlockEntry, " << recipes.size() << "> linked_cache_entries{{\n";
    for (size_t i = 0; i < recipes.size(); ++i)
        out << "    {linked_cache_keys[" << i << "], CachedBlock" << i << "},\n";
    out << "}};\n";

    size_t page_count = 0;
    for (const auto& page : profiles.pages) {
        // A size-limited cache can omit cold members of a page.
        std::vector<std::pair<uint32_t, size_t>> members;
        for (const auto& [offset, key] : page) {
            if (const auto found = indices.find(key); found != indices.end())
                members.emplace_back(offset, found->second);
        }
        if (members.size() < 2) continue;
        out << "constexpr LinkedPageMember page" << page_count++ << "[] = {\n";
        for (const auto& [offset, index] : members)
            out << "    {&linked_cache_keys[" << index << "], CachedBlock" << index << ", " << offset << "},\n";
        out << "};\n";
    }
    out << "constexpr std::array<LinkedPageRegion, " << page_count << "> linked_page_regions{{\n";
    for (size_t i = 0; i < page_count; ++i) out << "    {page" << i << "},\n";
    out << "}};\n";
    return recipes.size();
}

namespace arm {

using namespace aarch64;
namespace recipe = detail::block_recipe;

struct Recipe {
    recipe::Plan plan;
    uint64_t weight = 0;
    // One likely direct successor for each branch, plus the fallthrough.
    std::array<std::optional<size_t>, BlockMax + 1> links{};
};

std::optional<unsigned> IntraBlockTarget(const recipe::Plan& plan, unsigned ordinal,
                                         const aarch64::DecodedInstruction& op) {
    if (!detail::HasBranchTarget(op.kind)) return std::nullopt;
    const auto target = int64_t(ordinal) + int64_t(op.immediate) / 4;
    if (target >= 0 && target < plan.covered && plan.slots[target] != recipe::kNoSlot) return unsigned(target);
    return std::nullopt;
}

void EmitHandler(std::ostream& out, size_t index, const Recipe& entry) {
    const auto& plan = entry.plan;
    std::array<bool, BlockMax> labels{};
    for (unsigned i = 0; i < plan.covered; ++i)
        if (const auto target = IntraBlockTarget(plan, i, detail::DecodeFields(plan.words[i]))) labels[*target] = true;

    out << "FIBERCPU_AARCH64_HANDLER_ABI int64_t CachedBlock" << index << "(A64_HANDLER_PARAMS) {\n"
        << "    const auto* const first = current;\n";
    for (unsigned i = 0; i < plan.covered; ++i) {
        if (plan.slots[i] == recipe::kNoSlot || (plan.words[i] == detail::NopWord && !labels[i])) continue;
        if (labels[i]) out << "step" << i << ":\n";
        if (plan.words[i] == detail::NopWord) continue;
        const auto op = detail::DecodeFields(plan.words[i]);
        const auto branch = detail::BranchPolicy(op.kind);
        out << "    {\n        current = first->Advance(" << unsigned(plan.slots[i]) << ");\n"
            << "        FIBERCPU_CACHED_STEP(" << plan.words[i] << "u);\n";
        if (branch != detail::DispatchBranch::None) {
            const bool conditional = branch == detail::DispatchBranch::DirectConditional;
            if (conditional) out << "        if (step.reason == Stop::Branch) {\n";
            const auto local_target = IntraBlockTarget(plan, i, op);
            if (local_target && *local_target > i) {
                out << "        instr_limit += " << *local_target - i - 1 << ";\n"
                    << "        goto step" << *local_target << ";\n";
                if (conditional) out << "        }\n";
                out << "    }\n";
                continue;
            }
            out << "        instr_limit += " << plan.count - i - 1 << ";\n";
            if (local_target) {
                const auto length = plan.count - *local_target;
                out << "        if (instr_limit >= " << length - 1 << ") {\n"
                    << "            instr_limit -= " << length << ";\n"
                    << "            goto step" << *local_target << ";\n"
                    << "        }\n";
            }
            out << "        const auto& branch = GetExtraOperands(*current);\n";
            if (branch == detail::DispatchBranch::Indirect) {
                out << "        A64_RESOLVE_BRANCH_TARGET_INLINE(step.address == branch.primary + 4 ? "
                    << "current->NextOp<true>()->FallthroughLink() : branch.secondary, step.address, true);\n";
            } else if (const auto target = entry.links[i]) {
                out << "        FIBERCPU_CACHED_LINK(CachedBlock" << *target
                    << ", branch.secondary, branch.primary);\n";
            } else {
                out << "        A64_RESOLVE_BRANCH_TARGET_INLINE(branch.secondary, branch.primary, false);\n";
            }
            if (conditional) out << "        }\n";
        }
        out << "    }\n";
    }
    if (plan.covered < plan.count) {
        out << "    A64_DISPATCH_NEXT(first->Advance(" << (plan.slots[plan.covered] & ~recipe::kReplay) << "));\n";
    } else if (plan.has_sentinel) {
        out << "    current = first->Advance(" << unsigned(plan.sentinel) << ");\n";
        if (const auto target = entry.links[plan.count])
            out << "    FIBERCPU_CACHED_LINK(CachedBlock" << *target
                << ", current->FallthroughLink(), state.last_block->end_pc());\n";
        else
            out << "    ATTR_MUSTTAIL return OpExitBlock(A64_HANDLER_ARGS);\n";
    }
    out << "}\n\n";
}

size_t EmitSource(std::ostream& out, const Profiles& profiles, size_t limit) {
    auto ranked = RankRecipes(profiles, limit);
    std::ranges::sort(ranked, {}, &WeightedKey::first);
    std::vector<Recipe> recipes;
    std::map<std::string_view, size_t> indices;
    std::set<uint64_t> tags;
    using Lookup = std::pair<recipe::LinkedBlockKey, size_t>;
    std::vector<Lookup> lookup;
    lookup.reserve(ranked.size());
    for (const auto& [key, weight] : ranked) {
        indices.emplace(key, recipes.size());
        auto& entry = recipes.emplace_back();
        entry.weight = weight;
        recipe::DecodeKey(key, entry.plan);
        const auto tag = recipe::LinkedBlockTag(entry.plan.words[0], entry.plan.count);
        tags.insert(tag);
        lookup.emplace_back(recipe::MakeLinkedBlockKey(tag, key), recipes.size() - 1);
    }
    std::ranges::sort(lookup, {}, &Lookup::first);
    if (std::ranges::adjacent_find(lookup, {}, &Lookup::first) != lookup.end()) {
        std::cerr << "AArch64 linked block cache key collision\n";
        out.setstate(std::ios::failbit);
        return 0;
    }
    // Page records provide hints. At execution the live link still has to
    // validate and the destination must have the expected cached handler.
    for (const auto& page : profiles.pages) {
        for (const auto& [offset, key] : page) {
            const auto source = indices.find(key);
            if (source == indices.end()) continue;
            auto& entry = recipes[source->second];
            const auto record_link = [&](unsigned ordinal, int64_t address) {
                if (address < 0 || address > mem::PAGE_MASK) return;
                const auto candidate =
                    std::ranges::lower_bound(page, uint32_t(address), {}, &PageRecipe::value_type::first);
                if (candidate == page.end() || candidate->first != address) return;
                const auto target = indices.find(candidate->second);
                if (target == indices.end()) return;
                auto& link = entry.links[ordinal];
                if (!link || recipes[*link].weight < recipes[target->second].weight) link = target->second;
            };
            for (unsigned i = 0; i < entry.plan.covered; ++i) {
                const auto op = detail::DecodeFields(entry.plan.words[i]);
                if (detail::HasBranchTarget(op.kind) && !IntraBlockTarget(entry.plan, i, op))
                    record_link(i, offset + int64_t(i) * 4 + int64_t(op.immediate));
            }
            if (entry.plan.covered == entry.plan.count && entry.plan.has_sentinel)
                record_link(entry.plan.count, offset + entry.plan.count * 4);
        }
    }
    out << "// Generated by fibercpu_block_cache for AArch64.\n"
        << "static_assert(block_recipe::kGeneratedSourceVersion == " << recipe::kGeneratedSourceVersion << ");\n";
    for (size_t i = 0; i < recipes.size(); ++i)
        out << "FIBERCPU_AARCH64_HANDLER_ABI int64_t CachedBlock" << i << "(A64_HANDLER_PARAMS);\n";
    for (size_t i = 0; i < recipes.size(); ++i) EmitHandler(out, i, recipes[i]);
    out << "constexpr std::array<uint64_t, " << tags.size() << "> linked_cache_tags{\n";
    for (const auto tag : tags) out << "    " << tag << "ull,\n";
    out << "};\nconstexpr std::array<block_recipe::LinkedBlockKey, " << lookup.size() << "> linked_cache_keys{{\n";
    for (const auto& entry : lookup) {
        const auto& [tag, high, low] = entry.first;
        out << "    {" << tag << "ull, " << high << "ull, " << low << "ull},\n";
    }
    out << "}};\nconstexpr std::array<HandlerFunc, " << lookup.size() << "> linked_cache_entries{\n";
    for (const auto& entry : lookup) out << "    CachedBlock" << entry.second << ",\n";
    out << "};\n";
    return recipes.size();
}

}  // namespace arm

}  // namespace
}  // namespace fiberish::block_recipe

int main(int argc, char** argv) {
    using namespace fiberish::block_recipe;
    size_t limit = 0;
    if (argc == 5 && std::string_view(argv[3]) == "--top") {
        const auto end = argv[4] + std::char_traits<char>::length(argv[4]);
        const auto parsed = std::from_chars(argv[4], end, limit);
        if (parsed.ec != std::errc{} || parsed.ptr != end || !limit) argc = 0;
    } else if (argc != 3) {
        argc = 0;
    }
    if (!argc) {
        std::cerr << "usage: fibercpu_block_cache PROFILE SOURCE.inc [--top N]\n";
        return 2;
    }

    Profiles profiles;
    std::string error;
    std::ifstream in(argv[1], std::ios::binary);
    if (!in || !ReadProfile(in, profiles, error)) {
        std::cerr << argv[1] << ": " << (!in.is_open() ? "cannot open file" : error) << '\n';
        return 1;
    }
    in.close();

    size_t count = 0;
    if (!WriteCacheFile(
            argv[2],
            [&](std::ostream& out) {
                count = profiles.arm ? arm::EmitSource(out, profiles, limit) : EmitSource(out, profiles, limit);
            },
            error)) {
        std::cerr << argv[2] << ": " << error << '\n';
        return 1;
    }
    std::cout << "Generated " << count << " C++ block handlers\n";
    return 0;
}
