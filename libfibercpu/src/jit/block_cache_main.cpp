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
    std::map<std::string, uint64_t> weights;
    std::set<PageRecipe> pages;
};

bool ReadProfile(std::istream& in, Profiles& profiles, std::string& error) {
    std::string line;
    const auto header = std::string(kProfileVersion) + " " + std::string(kOpIdFingerprint);
    if (!std::getline(in, line) || line != header) {
        error = "incompatible block cache profile or instruction catalog. Collect a new profile with this build";
        return false;
    }
    size_t line_number = 1;
    const auto invalid_row = [&] {
        error = "invalid block cache profile record on line " + std::to_string(line_number);
        return false;
    };
    const auto read_key = [](std::istream& row, std::string& key) {
        std::string hex;
        Plan plan;
        return (row >> hex) && ReadHex(hex, key) && DecodeKey(key, plan);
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
            while (row >> std::ws && !row.eof()) {
                uint32_t offset;
                std::string key;
                if (!(row >> offset) || offset > mem::PAGE_MASK || (!page.empty() && offset <= page.back().first) ||
                    page.size() == BasicBlock::MaxRegionMembers || !read_key(row, key))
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
    using WeightedKey = std::pair<std::string_view, uint64_t>;
    std::vector<WeightedKey> ranked(profiles.weights.begin(), profiles.weights.end());
    std::ranges::sort(ranked,
                      [](auto a, auto b) { return a.second != b.second ? a.second > b.second : a.first < b.first; });
    if (limit && ranked.size() > limit) ranked.resize(limit);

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
    if (!WriteCacheFile(argv[2], [&](std::ostream& out) { count = EmitSource(out, profiles, limit); }, error)) {
        std::cerr << argv[2] << ": " << error << '\n';
        return 1;
    }
    std::cout << "Generated " << count << " C++ block handlers\n";
    return 0;
}
