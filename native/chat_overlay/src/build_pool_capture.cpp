#include <Windows.h>
#include <MinHook.h>
#include <array>
#include <atomic>
#include <cstdint>
#include <cstring>

bool EnsureBuildLotLevel(uint8_t* lot, int level);
bool RefreshBuildWallRouting(uint8_t* lot, int32_t level);

namespace {
constexpr uintptr_t kWriteTileRva = 0x6c53c0;
constexpr uintptr_t kPublishBoundaryRva = 0x91da50;
constexpr uintptr_t kReadTileRva = 0x6b7ed0;
constexpr uintptr_t kIsCatalogTypeRva = 0x6ffcc0;
constexpr uintptr_t kCatalogRva = 0xded034;
constexpr uintptr_t kFindProductRva = 0x88ec00;
constexpr uintptr_t kFindProductIdRva = 0x88bc40;
constexpr uintptr_t kBeginChangeRva = 0x755470;
constexpr uintptr_t kEndWaterChangeRva = 0x76e500;
constexpr uintptr_t kEndFoundationChangeRva = 0x7587e0;
constexpr uintptr_t kInvalidateLotRva = 0x6b22b0;
constexpr uintptr_t kGetFloorVisibleRva = 0x68e400;
constexpr uintptr_t kSetFloorVisibleRva = 0x698330;
constexpr uintptr_t kGetPoolRoomRva = 0x7487f0;
constexpr uintptr_t kFindPoolHelperRva = 0x76a500;
constexpr uintptr_t kPublishDeckChangeRva = 0x8a76b0;
constexpr uintptr_t kBeginDeckRoomsRva = 0x7485e0;
constexpr uintptr_t kEndDeckRoomsRva = 0x754b20;
constexpr uintptr_t kBeginDeckTilesRva = 0x68c700;
constexpr uintptr_t kEndDeckTilesRva = 0x6935f0;
constexpr size_t kPoolManagerOffset = 0x2bc;
constexpr size_t kFoundationManagerOffset = 0x2c0;
constexpr size_t kFloorManagerOffset = 0x290;
constexpr size_t kMaxBatch = 512;
constexpr int kDeck = 1;
constexpr int kFoundationBase = 2;
constexpr int kStandardPool = 3;
constexpr int kFoundation = 5;
constexpr int kFountain = 6;
constexpr int kInvalidCatalogId = -1;
constexpr int kPending = 1;
constexpr int kConfirmed = 2;

struct Tile {
    int8_t x;
    int8_t z;
    int8_t level;
    uint8_t parts;
};
static_assert(sizeof(Tile) == 4);

struct PoolEvent {
    uint64_t lot;
    int status;
};

using Descriptor = std::array<uint32_t, 5>;
struct TileEdit {
    uint64_t lot;
    Tile tile;
    Descriptor before;
};
struct StagedTile {
    Tile tile;
    int catalogId;
};
struct CatalogDescriptor {
    void* catalog = nullptr;
    int id = kInvalidCatalogId;
    Descriptor value{};
    bool rectangularWater = false;
};

using WriteTile = void(__thiscall*)(uint8_t*, int, const Tile*);
using PublishBoundary = void(__thiscall*)(uint8_t*, bool);
using PublishDeckChange = void(__cdecl*)(uint8_t*, bool);
using ReadTile = int(__thiscall*)(uint8_t*, const Tile*, bool);
using IsCatalogType = bool(__cdecl*)(int, int);
using FindProduct = const uint8_t*(__thiscall*)(void*, const uint32_t*);
using FindProductId = const uint8_t*(__thiscall*)(void*, int);
using ManagerChange = void(__thiscall*)(void*);
using InvalidateLot = void(__thiscall*)(void*, bool, bool);
using GetFloorVisible = bool(__thiscall*)(void*, const Tile*);
using SetFloorVisible = void(__thiscall*)(void*, bool, const Tile*);
using GetPoolRoom = uint16_t(__thiscall*)(void*, const Tile*, int, bool);
using FindPoolHelper = const uint8_t*(__thiscall*)(const uint8_t*, const uint32_t*);

uint8_t* g_image = nullptr;
WriteTile g_writeTile = nullptr;
PublishBoundary g_publishBoundary = nullptr;
ReadTile g_readTile = nullptr;
IsCatalogType g_isCatalogType = nullptr;
std::atomic<bool> g_ready{false};
SRWLOCK g_startLock = SRWLOCK_INIT;
SRWLOCK g_eventsLock = SRWLOCK_INIT;
std::array<PoolEvent, 256> g_events{};
std::array<uint64_t, 32> g_pendingLots{};
size_t g_eventHead = 0;
size_t g_eventCount = 0;
bool g_overflow = false;
std::array<TileEdit, 16384> g_tileEdits{};
size_t g_tileHead = 0;
size_t g_tileCount = 0;
bool g_tileOverflow = false;
std::array<StagedTile, kMaxBatch> g_staged{};
size_t g_stagedCount = 0;
uint8_t* g_stagedLot = nullptr;
thread_local std::array<CatalogDescriptor, 16> g_catalogDescriptors{};
thread_local size_t g_nextCatalogDescriptor = 0;

template <typename T>
T Read(const uint8_t* address) {
    T value;
    std::memcpy(&value, address, sizeof(value));
    return value;
}

template <typename T>
T At(uintptr_t rva) {
    return reinterpret_cast<T>(g_image + rva);
}

template <size_t N>
bool Signature(uintptr_t address, const uint8_t (&bytes)[N]) {
    return std::memcmp(g_image + address, bytes, N) == 0;
}

bool SupportedImage() {
    g_image = reinterpret_cast<uint8_t*>(GetModuleHandleW(nullptr));
    if (!g_image) return false;
    const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(g_image);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0 || dos->e_lfanew > 4096) return false;
    const auto nt = reinterpret_cast<const IMAGE_NT_HEADERS32*>(g_image + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->FileHeader.Machine != IMAGE_FILE_MACHINE_I386 ||
        nt->FileHeader.TimeDateStamp != 0x52dec247 || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR32_MAGIC ||
        nt->OptionalHeader.SizeOfImage != 0xe5a000 || nt->OptionalHeader.CheckSum != 0xddcb9f) return false;
    return Signature(kWriteTileRva, {0x83, 0xec, 0x18, 0x53, 0x56, 0x8b, 0x74, 0x24, 0x24, 0x8b, 0xd9}) &&
        Signature(kPublishBoundaryRva, {0x56, 0x8b, 0xf1, 0x83, 0x7e, 0x60, 0x00}) &&
        Signature(kReadTileRva, {0x56, 0x8b, 0x74, 0x24, 0x08, 0x8a, 0x46, 0x02}) &&
        Signature(kIsCatalogTypeRva, {0x8b, 0x44, 0x24, 0x04, 0x83, 0xf8, 0xff, 0x74, 0x22}) &&
        Signature(kFindProductRva, {0x8b, 0x44, 0x24, 0x04, 0x83, 0xec, 0x08}) &&
        Signature(kFindProductIdRva, {0x53, 0x56, 0x8b, 0xb1, 0xac, 0x00, 0x00, 0x00}) &&
        Signature(kBeginChangeRva, {0x83, 0x41, 0x1c, 0x01, 0xc3}) &&
        Signature(kEndWaterChangeRva, {0x8b, 0x41, 0x1c, 0x85, 0xc0, 0x7e, 0x16}) &&
        Signature(kEndFoundationChangeRva, {0x8b, 0x41, 0x1c, 0x85, 0xc0, 0x7e, 0x17}) &&
        Signature(kGetFloorVisibleRva, {0x8b, 0x54, 0x24, 0x04, 0x8b, 0x41, 0x28}) &&
        Signature(kSetFloorVisibleRva, {0x8b, 0x44, 0x24, 0x04, 0x53, 0x56});
}

void SetOverflow() {
    g_eventHead = 0;
    g_eventCount = 0;
    g_pendingLots.fill(0);
    g_overflow = true;
}

void PushEvent(uint64_t lot, int status) {
    if (g_eventCount == g_events.size()) {
        SetOverflow();
        return;
    }
    const size_t index = (g_eventHead + g_eventCount) % g_events.size();
    g_events[index] = {lot, status};
    ++g_eventCount;
}

void MarkPending(uint64_t lot) {
    AcquireSRWLockExclusive(&g_eventsLock);
    if (!g_overflow) {
        uint64_t* empty = nullptr;
        bool alreadyPending = false;
        for (auto& pending : g_pendingLots) {
            if (pending == lot) {
                alreadyPending = true;
                break;
            }
            if (!pending && !empty) empty = &pending;
        }
        if (!alreadyPending) {
            if (!empty) SetOverflow();
            else {
                *empty = lot;
                PushEvent(lot, kPending);
            }
        }
    }
    ReleaseSRWLockExclusive(&g_eventsLock);
}

void MarkConfirmed(uint64_t lot) {
    AcquireSRWLockExclusive(&g_eventsLock);
    for (auto& eventLot : g_pendingLots) {
        if (eventLot == lot) {
            eventLot = 0;
            PushEvent(lot, kConfirmed);
            break;
        }
    }
    ReleaseSRWLockExclusive(&g_eventsLock);
}

bool ReadSelectedParts(uint8_t* lot, const Tile& tile, int* values) {
    __try {
        if (tile.x < 0 || tile.x >= Read<int>(lot + 0x174) ||
            tile.z < 0 || tile.z >= Read<int>(lot + 0x178) ||
            tile.level < Read<int>(lot + 0x17c) || tile.level > Read<int>(lot + 0x180)) return false;
        auto part = tile;
        for (unsigned i = 0; i < 4; ++i) {
            part.parts = static_cast<uint8_t>(1u << i);
            if (part.parts & tile.parts) values[i] = g_readTile(lot, &part, false);
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool IsWaterStructure(int catalogId) {
    return catalogId != kInvalidCatalogId &&
        (g_isCatalogType(catalogId, kStandardPool) || g_isCatalogType(catalogId, kFountain));
}

bool WaterType(int type) {
    return type == kStandardPool || type == kFountain;
}

bool SupportedStructure(int type) {
    return WaterType(type) || type == kDeck || type == kFoundationBase || type == kFoundation;
}

CatalogDescriptor DescribeCatalogProduct(int id) {
    if (id == kInvalidCatalogId) return {};
    const auto catalog = Read<void*>(g_image + kCatalogRva);
    if (!catalog) return {};
    for (const auto& entry : g_catalogDescriptors)
        if (entry.catalog == catalog && entry.id == id) return entry;
    const auto product = At<FindProductId>(kFindProductIdRva)(catalog, id);
    if (!product || Read<int>(product + 8) != id) return {};
    const int type = Read<int>(product + 0x88);
    CatalogDescriptor descriptor{catalog, id};
    if (SupportedStructure(type)) {
        std::memcpy(descriptor.value.data(), product + 8, 4 * sizeof(uint32_t));
        descriptor.value[4] = static_cast<uint32_t>(type);
        descriptor.rectangularWater = WaterType(type) && Read<int>(product + 0xe8) == 0;
    }
    g_catalogDescriptors[g_nextCatalogDescriptor] = descriptor;
    g_nextCatalogDescriptor = (g_nextCatalogDescriptor + 1) % g_catalogDescriptors.size();
    return descriptor;
}

Descriptor DescribeStructure(int id) {
    return DescribeCatalogProduct(id).value;
}

void RecordChangedTile(uint64_t lot, Tile tile, int beforeId, int afterId) {
    if (beforeId == afterId) return;
    const Descriptor before = DescribeStructure(beforeId);
    const Descriptor after = DescribeStructure(afterId);
    if (before == after) return;
    // A foreign structure on either side cannot be represented as bare ground.
    if ((!before[4] && beforeId != kInvalidCatalogId) || (!after[4] && afterId != kInvalidCatalogId))
        return;
    AcquireSRWLockExclusive(&g_eventsLock);
    if (g_tileCount == g_tileEdits.size()) {
        g_tileOverflow = true;
        g_tileCount = 0;
        g_tileHead = 0;
    }
    if (!g_tileOverflow) {
        g_tileEdits[(g_tileHead + g_tileCount) % g_tileEdits.size()] = {lot, tile, before};
        ++g_tileCount;
    }
    ReleaseSRWLockExclusive(&g_eventsLock);
}

uint64_t ChangedStockPool(uint8_t* lot, const Tile& tile, const int* before) {
    __try {
        if (!Read<void*>(g_image + kCatalogRva)) return 0;
        int after[4]{};
        if (!ReadSelectedParts(lot, tile, after)) return 0;
        const auto lotId = Read<uint64_t>(lot + 0x48);
        bool water = false;
        for (unsigned i = 0; i < 4; ++i) {
            if ((tile.parts & (1u << i)) && before[i] != after[i] &&
                (IsWaterStructure(before[i]) || IsWaterStructure(after[i]))) water = true;
            if (lotId && (tile.parts & (1u << i))) {
                auto part = tile;
                part.parts = static_cast<uint8_t>(1u << i);
                RecordChangedTile(lotId, part, before[i], after[i]);
            }
        }
        return water ? lotId : 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

bool CaptureBefore(uint8_t* lot, const Tile* tile, Tile& copy, int* values) {
    if (!g_ready.load(std::memory_order_acquire) || !lot || !tile) return false;
    __try {
        copy = *tile;
        return (copy.parts & 0xf) && ReadSelectedParts(lot, copy, values);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void __fastcall HookWriteTile(uint8_t* lot, void*, int catalogId, const Tile* tile) {
    Tile copy{};
    int before[4]{};
    const bool sampled = CaptureBefore(lot, tile, copy, before);
    g_writeTile(lot, catalogId, tile);
    if (sampled) {
        const auto lotId = ChangedStockPool(lot, copy, before);
        if (lotId) MarkPending(lotId);
    }
}

uint64_t BoundaryLot(uint8_t* undoable) {
    if (!g_ready.load(std::memory_order_acquire) || !undoable) return 0;
    __try {
        const auto lot = Read<const uint8_t*>(undoable + 0x60);
        return lot ? Read<uint64_t>(lot + 0x48) : 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

void __fastcall HookBoundary(uint8_t* undoable, void*, bool invert) {
    const auto lot = BoundaryLot(undoable);
    g_publishBoundary(undoable, invert);
    if (lot) MarkConfirmed(lot);
}

bool InstallHooks() {
    if (!SupportedImage()) return false;
    g_readTile = reinterpret_cast<ReadTile>(g_image + kReadTileRva);
    g_isCatalogType = reinterpret_cast<IsCatalogType>(g_image + kIsCatalogTypeRva);
    auto write = g_image + kWriteTileRva;
    auto boundary = g_image + kPublishBoundaryRva;
    if (MH_CreateHook(write, reinterpret_cast<void*>(&HookWriteTile),
        reinterpret_cast<void**>(&g_writeTile)) != MH_OK)
        return false;
    if (MH_CreateHook(boundary, reinterpret_cast<void*>(&HookBoundary),
        reinterpret_cast<void**>(&g_publishBoundary)) != MH_OK) {
        MH_RemoveHook(write);
        return false;
    }
    if (MH_EnableHook(write) == MH_OK) {
        if (MH_EnableHook(boundary) == MH_OK) return true;
        MH_DisableHook(write);
    }
    MH_RemoveHook(boundary);
    MH_RemoveHook(write);
    return false;
}

struct WaterBounds {
    bool used = false;
    int8_t minX;
    int8_t minZ;
    int8_t maxX;
    int8_t maxZ;

    void Include(const Tile& tile) {
        if (!used) {
            minX = maxX = tile.x;
            minZ = maxZ = tile.z;
            used = true;
            return;
        }
        if (tile.x < minX) minX = tile.x;
        if (tile.z < minZ) minZ = tile.z;
        if (tile.x > maxX) maxX = tile.x;
        if (tile.z > maxZ) maxZ = tile.z;
    }

    void Include(const WaterBounds& bounds) {
        if (!bounds.used) return;
        Include(Tile{bounds.minX, bounds.minZ, 0, 0});
        Include(Tile{bounds.maxX, bounds.maxZ, 0, 0});
    }
};

struct WaterRoomRefresh {
    uint64_t lot = 0;
    std::array<WaterBounds, 13> add{};
    std::array<WaterBounds, 13> remove{};
};
std::array<WaterRoomRefresh, 32> g_waterRoomRefresh{};

void PublishWaterBounds(uint8_t* lot, const WaterBounds& bounds, int8_t level, bool present) {
    if (!bounds.used || bounds.maxX == 127 || bounds.maxZ == 127) return;
    // Native boundary notification reads only the lot, inclusive minimum,
    // exclusive maximum, and whether the edit adds or clears water.
    alignas(4) uint8_t context[0x6c]{};
    std::memcpy(context + 0x60, &lot, sizeof(lot));
    context[0x64] = static_cast<uint8_t>(bounds.minX);
    context[0x65] = static_cast<uint8_t>(bounds.minZ);
    context[0x66] = static_cast<uint8_t>(level);
    context[0x67] = static_cast<uint8_t>(bounds.maxX + 1);
    context[0x68] = static_cast<uint8_t>(bounds.maxZ + 1);
    context[0x69] = static_cast<uint8_t>(level);
    context[0x6a] = present;
    g_publishBoundary(context, false);
}

void ClearStage() {
    g_stagedLot = nullptr;
    g_stagedCount = 0;
}

bool InLot(uint8_t* lot, const Tile& tile) {
    return tile.x >= 0 && tile.x < Read<int>(lot + 0x174) &&
        tile.z >= 0 && tile.z < Read<int>(lot + 0x178) && tile.level >= -7 && tile.level <= 5;
}

bool HasLevel(uint8_t* lot, int level) {
    return level >= Read<int>(lot + 0x17c) && level <= Read<int>(lot + 0x180);
}

bool DeckType(int type) {
    return type == kDeck || type == kFoundationBase;
}

bool DeckRefreshSupported() {
    return Signature(kPublishDeckChangeRva, {0x53, 0x8b, 0x5c, 0x24, 0x08, 0x85, 0xdb}) &&
        Signature(kBeginDeckRoomsRva, {0x83, 0x81, 0x8c, 0x02, 0, 0, 1, 0xc3}) &&
        Signature(kEndDeckRoomsRva, {0x8b, 0x81, 0x8c, 0x02, 0, 0, 0x85, 0xc0}) &&
        Signature(kBeginDeckTilesRva, {0x83, 0x81, 0x78, 0x01, 0, 0, 1, 0xc3}) &&
        Signature(kEndDeckTilesRva, {0x8b, 0x81, 0x78, 0x01, 0, 0, 0x85, 0xc0}) &&
        Signature(kInvalidateLotRva, {0x8a, 0x44, 0x24, 4, 0x84, 0xc0, 0x56, 0x8b, 0xf1});
}

void OpenDeckUpdate(uint8_t* lot, void* rooms, void* floors) {
    At<PublishDeckChange>(kPublishDeckChangeRva)(lot, true);
    bool roomsStarted = false;
    __try {
        At<ManagerChange>(kBeginDeckRoomsRva)(rooms);
        roomsStarted = true;
        At<ManagerChange>(kBeginDeckTilesRva)(floors);
    } __finally {
        if (AbnormalTermination()) {
            __try {
                if (roomsStarted) At<ManagerChange>(kEndDeckRoomsRva)(rooms);
            } __finally {
                At<PublishDeckChange>(kPublishDeckChangeRva)(lot, false);
            }
        }
    }
}

void CloseDeckUpdate(uint8_t* lot, void* rooms, void* floors) {
    __try {
        __try {
            At<ManagerChange>(kEndDeckRoomsRva)(rooms);
        } __finally {
            At<ManagerChange>(kEndDeckTilesRva)(floors);
        }
    } __finally {
        At<PublishDeckChange>(kPublishDeckChangeRva)(lot, false);
    }
}

void QueueWaterRoomRefresh(uint8_t* lot, const std::array<WaterBounds, 256>& add,
                           const std::array<WaterBounds, 256>& remove) {
    const auto id = Read<uint64_t>(lot + 0x48);
    WaterRoomRefresh* entry = nullptr;
    for (auto& pending : g_waterRoomRefresh) {
        if (pending.lot == id) { entry = &pending; break; }
        if (!pending.lot && !entry) entry = &pending;
    }
    if (!entry) return;
    entry->lot = id;
    for (int level = -7; level <= 5; ++level) {
        entry->add[level + 7].Include(add[static_cast<uint8_t>(level)]);
        entry->remove[level + 7].Include(remove[static_cast<uint8_t>(level)]);
    }
}

bool ApplyStage(uint8_t* lot) {
    if (g_stagedCount == 0) return true;
    if (g_stagedLot != lot) return false;
    const auto water = Read<void*>(lot + kPoolManagerOffset);
    const auto foundation = Read<void*>(lot + kFoundationManagerOffset);
    const auto floors = Read<void*>(lot + kFloorManagerOffset);
    std::array<WaterBounds, 256> add{};
    std::array<WaterBounds, 256> remove{};
    std::array<uint8_t, kMaxBatch> surfaceVisibility{};
    bool hasWater = false, hasFoundation = false, hasDeck = false;
    const auto rooms = Read<void*>(lot + 0x298);
    for (size_t i = 0; i < g_stagedCount; ++i) {
        const auto& change = g_staged[i];
        if (!InLot(lot, change.tile)) return false;
        const int old = HasLevel(lot, change.tile.level) ? g_readTile(lot, &change.tile, false) : kInvalidCatalogId;
        const auto oldProduct = DescribeCatalogProduct(old);
        const auto newProduct = DescribeCatalogProduct(change.catalogId);
        const int before = static_cast<int>(oldProduct.value[4]);
        const int after = static_cast<int>(newProduct.value[4]);
        if ((old != kInvalidCatalogId && !before) || (change.catalogId != kInvalidCatalogId && !after))
            return false;
        const bool removesWater = WaterType(before) && !WaterType(after);
        const bool addsWater = WaterType(after) && !WaterType(before);
        hasWater |= WaterType(before) || WaterType(after);
        hasFoundation |= before == kFoundation || after == kFoundation;
        hasDeck |= old != change.catalogId && (DeckType(before) || DeckType(after));
        const auto level = static_cast<uint8_t>(change.tile.level);
        if (removesWater) remove[level].Include(change.tile);
        if (addsWater) add[level].Include(change.tile);
        // Rectangular stock tools hide the floor directly above water and
        // restore it when the water disappears. Curved tools use another path.
        if (newProduct.rectangularWater) surfaceVisibility[i] = 1;
        if (oldProduct.rectangularWater && !WaterType(after)) surfaceVisibility[i] = 2;
        if (surfaceVisibility[i] && (!floors || change.tile.level >= 5)) return false;
    }
    if ((hasWater && !water) || (hasFoundation && !foundation)) return false;
    if (hasDeck && (!rooms || !floors || !DeckRefreshSupported())) return false;
    for (size_t i = 0; i < g_stagedCount; ++i) {
        const auto& change = g_staged[i];
        if (change.catalogId != kInvalidCatalogId && !HasLevel(lot, change.tile.level) &&
            !EnsureBuildLotLevel(lot, change.tile.level)) return false;
        const int surface = change.tile.level + 1;
        if (surfaceVisibility[i] == 1 && !HasLevel(lot, surface) && !EnsureBuildLotLevel(lot, surface))
            return false;
    }
    if (hasDeck) OpenDeckUpdate(lot, rooms, floors);
    bool waterStarted = false, foundationStarted = false;
    __try {
        if (hasWater) {
            At<ManagerChange>(kBeginChangeRva)(water);
            waterStarted = true;
        }
        if (hasFoundation) {
            At<ManagerChange>(kBeginChangeRva)(foundation);
            foundationStarted = true;
        }
        for (size_t i = 0; i < g_stagedCount; ++i)
            g_writeTile(lot, g_staged[i].catalogId, &g_staged[i].tile);
        for (size_t i = 0; i < g_stagedCount; ++i) {
            if (!surfaceVisibility[i]) continue;
            auto tile = g_staged[i].tile;
            ++tile.level;
            if (!HasLevel(lot, tile.level)) continue;
            const bool visible = surfaceVisibility[i] == 2;
            if (At<GetFloorVisible>(kGetFloorVisibleRva)(floors, &tile) != visible)
                At<SetFloorVisible>(kSetFloorVisibleRva)(floors, visible, &tile);
        }
    } __finally {
        __try {
            __try {
                if (waterStarted) At<ManagerChange>(kEndWaterChangeRva)(water);
            } __finally {
                if (foundationStarted) At<ManagerChange>(kEndFoundationChangeRva)(foundation);
            }
        } __finally {
            if (hasDeck) CloseDeckUpdate(lot, rooms, floors);
        }
    }
    for (size_t level = 0; level < add.size(); ++level) {
        // The stock water writer uses the floor below the edited surface
        // (CA7C50). Its boundary notification uses the surface level (D1E190).
        const auto surfaceLevel = static_cast<int8_t>(static_cast<int8_t>(level) + 1);
        PublishWaterBounds(lot, remove[level], surfaceLevel, false);
        PublishWaterBounds(lot, add[level], surfaceLevel, true);
    }
    At<InvalidateLot>(kInvalidateLotRva)(lot, true, true);
    for (size_t i = 0; i < g_stagedCount; ++i)
        if (g_readTile(lot, &g_staged[i].tile, false) != g_staged[i].catalogId) return false;
    if (hasWater) QueueWaterRoomRefresh(lot, add, remove);
    return true;
}

int DispatchTiles(uint32_t command, uint8_t* lot, const uint8_t* coordinates, uint32_t* words) {
    if (command == 43) {
        ClearStage();
        return 1;
    }
    if (command == 42) return ApplyStage(lot) ? 1 : 0;
    if (!coordinates || !words || coordinates[3] > 3) return 0;
    const Tile tile{static_cast<int8_t>(coordinates[0]), static_cast<int8_t>(coordinates[1]),
        static_cast<int8_t>(coordinates[2]), static_cast<uint8_t>(1u << coordinates[3])};
    if (!InLot(lot, tile)) return 0;
    const int old = HasLevel(lot, tile.level) ? g_readTile(lot, &tile, false) : kInvalidCatalogId;
    const Descriptor previous = DescribeStructure(old);
    if (command == 40) {
        std::memcpy(words, previous.data(), sizeof(previous));
        return 1;
    }
    if (command != 41 || g_stagedCount == g_staged.size() ||
        (g_stagedLot && g_stagedLot != lot) || (old != kInvalidCatalogId && !previous[4])) return 0;
    int id = kInvalidCatalogId;
    if (words[4]) {
        const auto catalog = Read<void*>(g_image + kCatalogRva);
        const auto product = catalog ? At<FindProduct>(kFindProductRva)(catalog, words) : nullptr;
        if (!product || Read<uint32_t>(product + 0x88) != words[4] ||
            !SupportedStructure(static_cast<int>(words[4])) ||
            std::memcmp(product + 8, words, 4 * sizeof(uint32_t)) != 0)
            return 0;
        id = Read<int>(product + 8);
    } else if (words[0] || words[1] || words[2] || words[3]) {
        return 0;
    }
    if (old == id) return 1;
    g_stagedLot = lot;
    g_staged[g_stagedCount++] = {tile, id};
    return 1;
}
}

int StartBuildPoolCapture() {
    AcquireSRWLockExclusive(&g_startLock);
    if (!g_ready.load(std::memory_order_acquire))
        g_ready.store(InstallHooks(), std::memory_order_release);
    const bool ready = g_ready.load(std::memory_order_acquire);
    ReleaseSRWLockExclusive(&g_startLock);
    return ready ? 1 : 0;
}

int PollBuildPoolCapture(uint64_t* lot) {
    if (!lot) return 0;
    AcquireSRWLockExclusive(&g_eventsLock);
    if (g_overflow) {
        g_overflow = false;
        ReleaseSRWLockExclusive(&g_eventsLock);
        return -1;
    }
    if (!g_eventCount) {
        ReleaseSRWLockExclusive(&g_eventsLock);
        return 0;
    }
    const auto event = g_events[g_eventHead];
    g_eventHead = (g_eventHead + 1) % g_events.size();
    --g_eventCount;
    ReleaseSRWLockExclusive(&g_eventsLock);
    *lot = event.lot;
    return event.status;
}

int PollBuildStructureTile(uint64_t* lot, uint8_t* coordinates, uint32_t* words) {
    if (!lot || !coordinates || !words) return 0;
    AcquireSRWLockExclusive(&g_eventsLock);
    if (g_tileOverflow) {
        g_tileOverflow = false;
        ReleaseSRWLockExclusive(&g_eventsLock);
        return -1;
    }
    if (!g_tileCount) {
        ReleaseSRWLockExclusive(&g_eventsLock);
        return 0;
    }
    const auto edit = g_tileEdits[g_tileHead];
    g_tileHead = (g_tileHead + 1) % g_tileEdits.size();
    --g_tileCount;
    ReleaseSRWLockExclusive(&g_eventsLock);
    *lot = edit.lot;
    coordinates[0] = static_cast<uint8_t>(edit.tile.x);
    coordinates[1] = static_cast<uint8_t>(edit.tile.z);
    coordinates[2] = static_cast<uint8_t>(edit.tile.level);
    uint8_t part = 0;
    while ((edit.tile.parts & (1u << part)) == 0) ++part;
    coordinates[3] = part;
    std::memcpy(words, edit.before.data(), sizeof(edit.before));
    return 1;
}

int DispatchBuildStructureTile(uint32_t command, void* nativeLot, const uint8_t* coordinates, uint32_t* words) {
    if (!g_ready.load(std::memory_order_acquire) || !nativeLot) return 0;
    int result = 0;
    __try {
        result = DispatchTiles(command, static_cast<uint8_t*>(nativeLot), coordinates, words);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        result = 0;
    }
    if (command == 42) ClearStage();
    return result;
}

void RefreshBuildPoolAfterWalls(uint8_t* lot) {
    if (!lot || !g_ready.load(std::memory_order_acquire)) return;
    const auto id = Read<uint64_t>(lot + 0x48);
    auto water = Read<uint8_t*>(lot + kPoolManagerOffset);
    auto foundation = Read<uint8_t*>(lot + kFoundationManagerOffset);
    WaterRoomRefresh* marker = nullptr;
    for (auto& pending : g_waterRoomRefresh) {
        if (id && pending.lot == id) { marker = &pending; break; }
    }
    if (water && Read<int>(water + 0x1c) == 0 && (marker || water[4])) {
        At<ManagerChange>(kBeginChangeRva)(water);
        water[4] = 1;
        At<ManagerChange>(kEndWaterChangeRva)(water);
        if (marker) {
            // The renderer receives the stock wall-topology notification
            // before the water-region notification when editing locally.
            // Replay the region once that same topology has been rebuilt.
            for (int level = -7; level <= 5; ++level) {
                const auto surface = static_cast<int8_t>(level + 1);
                PublishWaterBounds(lot, marker->remove[level + 7], surface, false);
                PublishWaterBounds(lot, marker->add[level + 7], surface, true);
            }
            *marker = {};
        }
    }
    if (foundation && Read<int>(foundation + 0x1c) == 0 && foundation[4]) {
        At<ManagerChange>(kBeginChangeRva)(foundation);
        At<ManagerChange>(kEndFoundationChangeRva)(foundation);
    }
}

bool CanRefreshBuildPoolRouting(uint8_t* lot, const uint8_t* points, int level) {
    if (!lot || !points || !g_ready.load(std::memory_order_acquire) ||
        level >= 0 || level != static_cast<int8_t>(points[2]) ||
        !Signature(kGetPoolRoomRva, {0x8b, 0x44, 0x24, 0x08, 0x8b, 0x54, 0x24, 0x0c}) ||
        !Signature(kFindPoolHelperRva, {0x0f, 0xb6, 0x41, 0x10, 0x56, 0x8b, 0x71, 0x04}))
        return false;
    auto tile = Tile{static_cast<int8_t>(points[0]), static_cast<int8_t>(points[1]),
                     static_cast<int8_t>(level), 1};
    if (!InLot(lot, tile) || !HasLevel(lot, level)) return false;
    for (unsigned part = 0; part < 4; ++part) {
        tile.parts = static_cast<uint8_t>(1u << part);
        const int product = g_readTile(lot, &tile, false);
        if (product == kInvalidCatalogId || !g_isCatalogType(product, kStandardPool)) return false;
    }
    auto geometry = Read<void*>(lot + 0x298);
    auto pool = Read<uint8_t*>(lot + kPoolManagerOffset);
    if (!geometry || !pool || Read<int>(pool + 0x1c) != 0) return false;
    tile.parts = 0x0f;
    const uint32_t room = At<GetPoolRoom>(kGetPoolRoomRva)(geometry, &tile, 2, false);
    if (!room || room == 0xffff) return false;
    // This is the same room-to-PoolHelper lookup used by stock SwimHere.
    const auto helper = At<FindPoolHelper>(kFindPoolHelperRva)(pool + 8, &room);
    return helper && helper != Read<const uint8_t*>(pool + 0xc) && Read<uint64_t>(helper + 8) != 0;
}

int RefreshBuildFoundationAfterSlab(uint8_t* lot, const uint8_t* point) {
    if (!lot || !point || !g_ready.load(std::memory_order_acquire)) return 0;
    const int level = static_cast<int8_t>(point[2]);
    if (level < 1 || level > 5 || point[3] >= 4 || !DeckRefreshSupported()) return 0;
    __try {
        const Tile below{static_cast<int8_t>(point[0]), static_cast<int8_t>(point[1]),
                         static_cast<int8_t>(level - 1), static_cast<uint8_t>(1u << point[3])};
        if (!InLot(lot, below) || !HasLevel(lot, below.level) || !HasLevel(lot, level)) return 0;
        const int product = g_readTile(lot, &below, false);
        if (!g_isCatalogType(product, kDeck) && !g_isCatalogType(product, kFoundationBase)) return 0;
        const auto rooms = Read<void*>(lot + 0x298);
        const auto floors = Read<void*>(lot + kFloorManagerOffset);
        if (!rooms || !floors) return 0;
        // The top floor is now available. Repeat only the renderer notification
        // and stock lot refresh, without writing the existing foundation again.
        OpenDeckUpdate(lot, rooms, floors);
        CloseDeckUpdate(lot, rooms, floors);
        At<InvalidateLot>(kInvalidateLotRva)(lot, true, true);
        return RefreshBuildWallRouting(lot, level) ? 1 : 2;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}
