#pragma once

#include <atomic>
#include <chrono>
#include <filesystem>
#include <fstream>
#include <string>

namespace fiberish::block_recipe {

template <class Write>
bool WriteCacheFile(const std::filesystem::path& path, Write write, std::string& error) {
    static std::atomic<uint64_t> sequence{0};
    const auto timestamp = std::chrono::steady_clock::now().time_since_epoch().count();
    std::filesystem::path directory;
    std::error_code ec;
    do {
        directory = path;
        directory += ".tmp." + std::to_string(timestamp) + "." +
                     std::to_string(sequence.fetch_add(1, std::memory_order_relaxed));
    } while (!std::filesystem::create_directory(directory, ec) && !ec);
    if (ec) {
        error = ec.message();
        return false;
    }

    const auto file = directory / "output";
    std::ofstream out(file, std::ios::binary);
    if (out) write(out);
    out.close();
    if (out) std::filesystem::rename(file, path, ec);
    const bool complete = out && !ec;
    if (!complete) error = ec ? ec.message() : "could not write file";
    std::filesystem::remove(file, ec);
    std::filesystem::remove(directory, ec);
    return complete;
}

}  // namespace fiberish::block_recipe
