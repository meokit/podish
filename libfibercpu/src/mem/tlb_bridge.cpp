#include "mem/tlb_bridge.h"

#include <atomic>
#include <cstdint>
#include <cstring>
#include <mutex>

namespace {

// Installation is cold and synchronized: the mutex guards the single copy into
// image storage, and the atomic pointer publishes that immutable copy. Once
// published, the storage is only read. There is no uninstall.
std::mutex& InstallMutex() {
    static std::mutex mutex;
    return mutex;
}

FkTlbApiV1 gInstalledTable{};
std::atomic<const FkTlbApiV1*> gPublishedTable{nullptr};

bool SameTable(const FkTlbApiV1& a, const FkTlbApiV1& b) noexcept {
    return a.version == b.version && a.size == b.size && a.create == b.create && a.destroy == b.destroy &&
           a.cursor == b.cursor && a.publish_pages == b.publish_pages && a.publish_all == b.publish_all &&
           a.read_since == b.read_since;
}

bool ValidCallbacks(const FkTlbApiV1& table) noexcept {
    return table.create != nullptr && table.destroy != nullptr && table.cursor != nullptr &&
           table.publish_pages != nullptr && table.publish_all != nullptr && table.read_since != nullptr;
}

const FkTlbApiV1* LoadInstalledTable() noexcept { return gPublishedTable.load(std::memory_order_acquire); }

}  // namespace

extern "C" int32_t X86_SetTlbApiV1(const FkTlbApiV1* api) {
    if (api == nullptr || reinterpret_cast<uintptr_t>(api) % alignof(FkTlbApiV1) != 0) return 0;

    // Read only the leading version/size header until it matches, so an
    // aligned pointer to an incompatible header alone is never dereferenced as
    // a full table.
    uint32_t header[2]{};
    std::memcpy(header, api, sizeof(header));
    if (header[0] != FkTlbApiVersionV1 || header[1] != static_cast<uint32_t>(sizeof(FkTlbApiV1))) return 0;

    std::lock_guard<std::mutex> guard(InstallMutex());
    if (!ValidCallbacks(*api)) return 0;
    const FkTlbApiV1* installed = LoadInstalledTable();
    if (installed != nullptr) return SameTable(*installed, *api) ? 1 : 0;

    gInstalledTable = *api;
    gPublishedTable.store(&gInstalledTable, std::memory_order_release);
    return 1;
}

extern "C" int32_t X86_TlbApiInstalled(void) { return LoadInstalledTable() != nullptr ? 1 : 0; }

namespace fiberish {

RuntimeTlbLog::RuntimeTlbLog() noexcept {
    const FkTlbApiV1* table = LoadInstalledTable();
    if (table == nullptr) return;
    void* handle = table->create();
    if (handle == nullptr) return;
    table_ = table;
    handle_ = handle;
}

RuntimeTlbLog::~RuntimeTlbLog() noexcept {
    if (handle_ != nullptr) table_->destroy(handle_);
}

bool RuntimeTlbLog::valid() const noexcept { return handle_ != nullptr; }

bool RuntimeTlbLog::cursor(FkTlbCursorV1& out) const noexcept {
    if (!valid()) return false;
    FkTlbCursorV1 result{};
    if (table_->cursor(handle_, &result) != 1) return false;
    out = result;
    return true;
}

bool RuntimeTlbLog::publish_pages(std::span<const uint32_t> pages) const noexcept {
    if (!valid()) return false;
    return table_->publish_pages(handle_, pages.data(), pages.size()) == 1;
}

bool RuntimeTlbLog::publish_all() const noexcept {
    if (!valid()) return false;
    return table_->publish_all(handle_) == 1;
}

bool RuntimeTlbLog::read_since(const FkTlbCursorV1& from, std::span<uint32_t> pages, FkTlbReadV1& out) const noexcept {
    if (!valid()) return false;
    FkTlbReadV1 result{};
    if (table_->read_since(handle_, &from, pages.data(), pages.size(), &result) != 1) return false;
    out = result;
    return true;
}

}  // namespace fiberish
