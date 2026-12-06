#include <Windows.h>
#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>

bool RefreshBuildWallRouting(uint8_t* lot, int32_t level);
bool HasBuildBasementRouting(uint8_t* lot, int level);

namespace {
constexpr uint32_t kSnapshot = 65;
constexpr uint32_t kApply = 66;
constexpr uint32_t kSnapshotRailings = 67;
constexpr uint32_t kApplyRailing = 68;
constexpr uint32_t kRefreshAuthorRouting = 70;
constexpr uint32_t kRecipeWords = 23;
constexpr uint32_t kSnapshotRecordWords = kRecipeWords + 1;
constexpr uint32_t kPageSize = (600 - 2) / kSnapshotRecordWords;
constexpr uint32_t kSnapshotLimit = 256;
constexpr uint32_t kRailingLimit = 1024;
constexpr uint32_t kRailingSnapshotWords = 21;
constexpr uint32_t kRailingPageSize = (600 - 2) / kRailingSnapshotWords;
constexpr uint32_t kRailingsPerStair = 64;
constexpr uintptr_t kLookupRva = 0x719880;
constexpr uintptr_t kInsertRva = 0x7242d0;
constexpr uintptr_t kDeleteRva = 0x71e2b0;
constexpr uintptr_t kCatalogRva = 0xded034;
constexpr uintptr_t kFindProductRva = 0x88e870;
constexpr uintptr_t kFinalizeLotRva = 0x6b22b0;
constexpr uintptr_t kHashCoordinatesRva = 0x6fe0d0;
constexpr uintptr_t kRegisterStairProxiesRva = 0x7229a0;
constexpr uintptr_t kObjectRegistryRva = 0x538b50;
constexpr uintptr_t kFindObjectRva = 0x539560;
constexpr uintptr_t kLookupRailingRva = 0x719d40;
constexpr uintptr_t kInsertRailingRva = 0x71e990;
constexpr uintptr_t kDeleteRailingRva = 0x71e4d0;
constexpr uintptr_t kHashRailingRva = 0x716400;
constexpr uintptr_t kFindRailingProductRva = 0x88e8d0;
constexpr uintptr_t kGetRoutingSystemRva = 0x436200;
constexpr uintptr_t kHasPlannerLotRva = 0x228a90;
constexpr uintptr_t kEndPlannerLotEditRva = 0x231af0;
constexpr uintptr_t kReconnectLotRva = 0x23d860;
constexpr uintptr_t kCountObjectPortalsRva = 0x22f810;

struct StairPoint {
    float x;
    float z;
    int32_t level;
};

struct StairRecipe {
    uint32_t product[4];
    uint32_t finishes[12];
    uint32_t direction;
    StairPoint top;
    StairPoint bottom;
};
static_assert(sizeof(StairRecipe) == kRecipeWords * sizeof(uint32_t));

struct RailingRecipe {
    uint32_t product[4];
    StairPoint anchor;
    uint32_t alignment;
    uint32_t finishes[12];
};
static_assert(sizeof(RailingRecipe) == 80);
static_assert(offsetof(RailingRecipe, finishes) == 0x20);

using Lookup = bool(__thiscall*)(uint8_t*, uint32_t, const StairRecipe**);
using Insert = bool(__thiscall*)(uint8_t*, uint32_t, const uint32_t*, const uint32_t*,
    const StairPoint*, const StairPoint*, uint32_t);
using Remove = bool(__thiscall*)(uint8_t*, uint32_t);
using FindProduct = const void*(__thiscall*)(void*, const uint32_t*, bool);
using FinalizeLot = void(__thiscall*)(uint8_t*, bool, bool);
using HashCoordinates = uint32_t(__cdecl*)(uint32_t, uint32_t);
using RegisterStairProxies = void(__thiscall*)(uint8_t*);
using GetObjectRegistry = void*(__cdecl*)();
using FindObject = const void*(__thiscall*)(void*, uint32_t, uint32_t);
using LookupRailing = bool(__thiscall*)(uint8_t*, uint32_t, RailingRecipe*);
using InsertRailing = uint32_t(__thiscall*)(uint8_t*, uint32_t, const uint32_t*, uint32_t*, const StairPoint*);
using RemoveRailing = bool(__thiscall*)(uint8_t*, uint32_t, uint32_t);
using HashRailing = uint32_t(__cdecl*)(const StairPoint*, const StairPoint*, uint32_t);
using GetRoutingSystem = uint8_t*(__cdecl*)();
using PlannerHasLot = bool(__thiscall*)(void*, uint32_t, uint32_t);
using EndPlannerLotEdit = bool(__thiscall*)(void*, uint32_t, uint32_t);
using ReconnectLot = void(__thiscall*)(void*, uint32_t, uint32_t);
using CountObjectPortals = uint32_t(__thiscall*)(void*, uint8_t*, uint32_t, uint32_t);

template <typename T>
T Read(const uint8_t* address) {
    T value;
    std::memcpy(&value, address, sizeof(value));
    return value;
}

template <typename T>
T At(const uint8_t* image, uintptr_t rva) {
    return reinterpret_cast<T>(const_cast<uint8_t*>(image + rva));
}

template <size_t N>
bool Signature(const uint8_t* image, uintptr_t rva, const uint8_t (&bytes)[N]) {
    return std::memcmp(image + rva, bytes, N) == 0;
}

const uint8_t* SupportedImage() {
    const auto image = reinterpret_cast<const uint8_t*>(GetModuleHandleW(nullptr));
    if (!image) return nullptr;
    const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(image);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0 || dos->e_lfanew > 4096) return nullptr;
    const auto nt = reinterpret_cast<const IMAGE_NT_HEADERS32*>(image + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->FileHeader.Machine != IMAGE_FILE_MACHINE_I386 ||
        nt->FileHeader.TimeDateStamp != 0x52dec247 || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR32_MAGIC ||
        nt->OptionalHeader.SizeOfImage != 0xe5a000 || nt->OptionalHeader.CheckSum != 0xddcb9f) return nullptr;
    if (!Signature(image, kLookupRva, {0x83,0xec,0x08,0x56,0x8d,0x71,0x1c}) ||
        !Signature(image, kInsertRva, {0x81,0xec,0x94,0x00,0x00,0x00}) ||
        !Signature(image, kDeleteRva, {0x83,0xec,0x0c,0x53,0x55,0x56,0x57}) ||
        !Signature(image, kHashCoordinatesRva, {0x56,0x8b,0x4c,0x24,0x08,0x8b,0xc1}) ||
        !Signature(image, kRegisterStairProxiesRva, {0x83,0xec,0x10,0x53,0x8b,0x59,0x20}) ||
        image[kObjectRegistryRva] != 0xa1 || image[kObjectRegistryRva + 5] != 0xc3 ||
        !Signature(image, kFindObjectRva, {0x83,0xec,0x08,0x56,0x8b,0xf1}) ||
        !Signature(image, kFindProductRva, {0x8b,0x44,0x24,0x04,0x83,0xec,0x08,0x56}) ||
        !Signature(image, kFinalizeLotRva, {0x8a,0x44,0x24,0x04,0x84,0xc0,0x56,0x8b,0xf1})) return nullptr;
    return image;
}

bool ValidPoint(const uint8_t* lot, const StairPoint& point) {
    return std::isfinite(point.x) && std::isfinite(point.z) &&
        point.x >= 0 && point.x <= Read<int32_t>(lot + 0x174) &&
        point.z >= 0 && point.z <= Read<int32_t>(lot + 0x178) &&
        point.level >= -7 && point.level <= 5 &&
        point.level >= Read<int32_t>(lot + 0x17c) && point.level <= Read<int32_t>(lot + 0x180);
}

bool IsStraight(const uint8_t* lot, const StairRecipe& recipe) {
    if (!(recipe.product[0] || recipe.product[1]) || !recipe.product[2] ||
        recipe.direction > 6 || recipe.direction % 2 || !ValidPoint(lot, recipe.top) ||
        !ValidPoint(lot, recipe.bottom) || recipe.top.level < recipe.bottom.level ||
        recipe.top.level - recipe.bottom.level > 1) return false;
    // The stock recipe stores opposite footprint corners, not a center line.
    const float dx = recipe.bottom.x - recipe.top.x;
    const float dz = recipe.bottom.z - recipe.top.z;
    switch (recipe.direction) {
    case 0: return dz < 0;
    case 2: return dx < 0;
    case 4: return dz > 0;
    case 6: return dx > 0;
    default: return false;
    }
}

int Snapshot(const uint8_t* image, const uint8_t* lot, uint8_t* manager,
    const uint8_t* coords, uint32_t* words) {
    const uint32_t offset = Read<uint16_t>(coords);
    const auto table = Read<const uint8_t* const*>(manager + 0x20);
    const uint32_t bucketCount = Read<uint32_t>(manager + 0x24);
    if (!table || !bucketCount || bucketCount > 16384 || offset > kSnapshotLimit) return 0;
    const auto sentinel = table[bucketCount];
    uint32_t traversed = 0, found = 0, copied = 0;
    for (uint32_t bucket = 0; bucket < bucketCount; ++bucket) {
        for (auto node = table[bucket]; node && node != sentinel; node = Read<const uint8_t*>(node + 0x80)) {
            const uint32_t group = Read<uint32_t>(node);
            if (++traversed > kSnapshotLimit || group % bucketCount != bucket) return 0;
            const StairRecipe* recipe = nullptr;
            if (!group || !At<Lookup>(image, kLookupRva)(manager, group, &recipe) ||
                reinterpret_cast<const uint8_t*>(recipe) != node + 8) return 0;
            if (!IsStraight(lot, *recipe) || found++ < offset) continue;
            if (copied == kPageSize) {
                words[0] = copied;
                words[1] = offset + copied;
                return 2 + copied * kSnapshotRecordWords;
            }
            auto record = words + 2 + copied++ * kSnapshotRecordWords;
            record[0] = group;
            std::memcpy(record + 1, recipe, sizeof(*recipe));
        }
    }
    words[0] = copied;
    words[1] = 0;
    return 2 + copied * kSnapshotRecordWords;
}

bool HasStairProxy(const uint8_t* image, const StairRecipe* recipe) {
    const auto guid = Read<uint64_t>(reinterpret_cast<const uint8_t*>(recipe) + 0x70);
    const auto registry = At<GetObjectRegistry>(image, kObjectRegistryRva)();
    return guid && registry && At<FindObject>(image, kFindObjectRva)(registry,
        static_cast<uint32_t>(guid), static_cast<uint32_t>(guid >> 32));
}

int RefreshAuthorRouting(const uint8_t* image, uint8_t* lot, uint8_t* manager, uint32_t group) {
    if (!group || image[kGetRoutingSystemRva] != 0xa1 || image[kGetRoutingSystemRva + 5] != 0xc3 ||
        !Signature(image, kHasPlannerLotRva, {0x83,0xec,0x08,0x53,0x8b,0x5c,0x24,0x14}) ||
        !Signature(image, kEndPlannerLotEditRva, {0x8b,0x44,0x24,0x08,0x56,0x8b,0xf1}) ||
        !Signature(image, kReconnectLotRva, {0x8b,0x44,0x24,0x08,0x8b,0x54,0x24,0x04}) ||
        !Signature(image, kCountObjectPortalsRva, {0x83,0xec,0x08,0x56,0x8b,0x74,0x24,0x10})) return 0;
    const StairRecipe* stair = nullptr;
    if (!At<Lookup>(image, kLookupRva)(manager, group, &stair)) return 2;
    if (!IsStraight(lot, *stair)) return 0;
    const auto routing = At<GetRoutingSystem>(image, kGetRoutingSystemRva)();
    if (!routing || !routing[0x974]) return 0;
    const auto planner = Read<void*>(routing + 0x95c);
    const auto lotLow = Read<uint32_t>(lot + 0x48), lotHigh = Read<uint32_t>(lot + 0x4c);
    if (!planner || !At<PlannerHasLot>(image, kHasPlannerLotRva)(planner, lotLow, lotHigh)) return 0;
    const int32_t bottom = stair->bottom.level, top = stair->top.level;
    if (bottom < 0 && !HasBuildBasementRouting(lot, bottom)) return 0;

    if (!HasStairProxy(image, stair)) At<RegisterStairProxies>(image, kRegisterStairProxiesRva)(manager);
    if (!HasStairProxy(image, stair)) return 0;
    const auto guid = Read<uint64_t>(reinterpret_cast<const uint8_t*>(stair) + 0x70);
    if (!At<CountObjectPortals>(image, kCountObjectPortalsRva)(planner, lot,
        static_cast<uint32_t>(guid), static_cast<uint32_t>(guid >> 32))) return 0;
    if (!RefreshBuildWallRouting(lot, bottom) || (top != bottom && !RefreshBuildWallRouting(lot, top))) return 0;

    // Stock editor exit clears this planner's per-lot latch before reconnecting it.
    // The editor and routing system stay in their current global modes.
    At<EndPlannerLotEdit>(image, kEndPlannerLotEditRva)(planner, lotLow, lotHigh);
    At<ReconnectLot>(image, kReconnectLotRva)(planner, lotLow, lotHigh);
    return 1;
}

bool RailingFunctions(const uint8_t* image) {
    return Signature(image, kLookupRailingRva, {0x83,0xec,0x08,0x56,0x8d,0x71,0x3c}) &&
        Signature(image, kInsertRailingRva, {0x81,0xec,0xc4,0,0,0,0x53}) &&
        Signature(image, kDeleteRailingRva, {0x83,0xec,0x14,0x53,0x55,0x56,0x57}) &&
        Signature(image, kHashRailingRva, {0x8b,0x44,0x24,0x0c,0x85,0xc0,0x56}) &&
        Signature(image, kFindRailingProductRva, {0x8b,0x44,0x24,0x04,0x83,0xec,0x08,0x56});
}

bool RailingIds(const StairRecipe* recipe, const uint32_t*& begin, uint32_t& count) {
    const auto record = reinterpret_cast<const uint8_t*>(recipe);
    const auto first = Read<uintptr_t>(record + 0x5c);
    const auto end = Read<uintptr_t>(record + 0x60);
    if ((first == 0 && end != 0) || end < first || (end - first) % sizeof(uint32_t) ||
        end - first > kRailingsPerStair * sizeof(uint32_t)) return false;
    begin = reinterpret_cast<const uint32_t*>(first);
    count = static_cast<uint32_t>((end - first) / sizeof(uint32_t));
    return true;
}

bool HasRailing(const uint32_t* ids, uint32_t count, uint32_t railing) {
    for (uint32_t index = 0; index < count; ++index)
        if (ids[index] == railing) return true;
    return false;
}

bool ClearStairRailings(const uint8_t* image, uint8_t* manager, uint32_t group, const StairRecipe* stair) {
    const uint32_t* ids = nullptr;
    uint32_t count = 0;
    if (!RailingIds(stair, ids, count)) return false;
    if (!count) return true;
    if (!RailingFunctions(image)) return false;
    uint32_t previous[kRailingsPerStair];
    std::memcpy(previous, ids, count * sizeof(uint32_t));
    for (uint32_t index = 0; index < count; ++index)
        At<RemoveRailing>(image, kDeleteRailingRva)(manager, group, previous[index]);
    return RailingIds(stair, ids, count) && count == 0;
}

bool ValidRailing(const uint8_t* image, const uint8_t* lot, const StairRecipe& stair,
    uint32_t key, const RailingRecipe& rail) {
    if (!(rail.product[0] || rail.product[1]) || !rail.product[2] || !ValidPoint(lot, rail.anchor) ||
        rail.anchor.level < stair.bottom.level || rail.anchor.level > stair.top.level ||
        rail.anchor.x < (std::min)(stair.top.x, stair.bottom.x) - 1 ||
        rail.anchor.x > (std::max)(stair.top.x, stair.bottom.x) + 1 ||
        rail.anchor.z < (std::min)(stair.top.z, stair.bottom.z) - 1 ||
        rail.anchor.z > (std::max)(stair.top.z, stair.bottom.z) + 1) return false;
    return At<HashRailing>(image, kHashRailingRva)(&rail.anchor, &stair.bottom, stair.direction) == key;
}

int SnapshotRailings(const uint8_t* image, const uint8_t* lot, uint8_t* manager,
    const uint8_t* coords, uint32_t* words) {
    const uint32_t offset = Read<uint16_t>(coords);
    const auto table = Read<const uint8_t* const*>(manager + 0x20);
    const uint32_t buckets = Read<uint32_t>(manager + 0x24);
    if (!RailingFunctions(image) || !table || !buckets || buckets > 16384 || offset > kRailingLimit) return 0;
    const auto sentinel = table[buckets];
    const auto lookup = At<LookupRailing>(image, kLookupRailingRva);
    uint32_t traversed = 0, found = 0, copied = 0;
    for (uint32_t bucket = 0; bucket < buckets; ++bucket) {
        for (auto node = table[bucket]; node && node != sentinel; node = Read<const uint8_t*>(node + 0x80)) {
            const uint32_t parent = Read<uint32_t>(node);
            if (++traversed > kSnapshotLimit || parent % buckets != bucket) return 0;
            const auto stair = reinterpret_cast<const StairRecipe*>(node + 8);
            if (!parent || !IsStraight(lot, *stair)) continue;
            const uint32_t* children = nullptr;
            uint32_t count = 0;
            if (!RailingIds(stair, children, count)) return 0;
            for (uint32_t child = 0; child < count; ++child) {
                const uint32_t railing = children[child];
                RailingRecipe recipe{};
                if (!railing || !lookup(manager, railing, &recipe) ||
                    !ValidRailing(image, lot, *stair, railing, recipe)) continue;
                if (++found > kRailingLimit) return 0;
                if (found <= offset) continue;
                if (copied == kRailingPageSize) {
                    words[0] = copied;
                    words[1] = offset + copied;
                    return 2 + copied * kRailingSnapshotWords;
                }
                auto record = words + 2 + copied++ * kRailingSnapshotWords;
                record[0] = parent;
                record[1] = railing;
                std::memcpy(record + 2, &recipe, 7 * sizeof(uint32_t));
                std::memcpy(record + 9, recipe.finishes, sizeof(recipe.finishes));
            }
        }
    }
    words[0] = copied;
    words[1] = 0;
    return 2 + copied * kRailingSnapshotWords;
}

int ApplyRailing(const uint8_t* image, uint8_t* lot, uint8_t* manager, const uint32_t* words) {
    const uint32_t parent = words[0], railing = words[1];
    if (!parent || !railing || words[2] > 1 || !RailingFunctions(image)) return 0;
    const StairRecipe* stair = nullptr;
    if (!At<Lookup>(image, kLookupRva)(manager, parent, &stair)) return words[2] == 0 ? 1 : 0;
    const uint32_t* ids = nullptr;
    uint32_t count = 0;
    if (!IsStraight(lot, *stair) || !RailingIds(stair, ids, count)) return 0;
    const bool present = HasRailing(ids, count, railing);
    if (!words[2]) {
        if (!present) return 1;
        At<RemoveRailing>(image, kDeleteRailingRva)(manager, parent, railing);
        if (!RailingIds(stair, ids, count) || HasRailing(ids, count, railing)) return 0;
        At<FinalizeLot>(image, kFinalizeLotRva)(lot, true, stair->top.level >= 0);
        return 1;
    }

    RailingRecipe expected{};
    std::memcpy(&expected, words + 3, 7 * sizeof(uint32_t));
    std::memcpy(expected.finishes, words + 10, sizeof(expected.finishes));
    if (!ValidRailing(image, lot, *stair, railing, expected)) return 0;
    const auto lookup = At<LookupRailing>(image, kLookupRailingRva);
    if (!present) {
        const auto catalog = Read<void*>(image + kCatalogRva);
        if (!catalog || !At<FindProduct>(image, kFindRailingProductRva)(catalog, expected.product, false)) return 0;
        auto write = expected;
        if (At<InsertRailing>(image, kInsertRailingRva)(manager, parent, write.product, write.finishes,
            &write.anchor) != railing || !RailingIds(stair, ids, count) || !HasRailing(ids, count, railing)) return 0;
        At<FinalizeLot>(image, kFinalizeLotRva)(lot, true, stair->top.level >= 0);
    }
    RailingRecipe actual{};
    return lookup(manager, railing, &actual) &&
        std::memcmp(&actual, &expected, 7 * sizeof(uint32_t)) == 0 &&
        std::memcmp(actual.finishes, expected.finishes, sizeof(expected.finishes)) == 0 ? 1 : 0;
}

int Apply(const uint8_t* image, uint8_t* lot, uint8_t* manager, const uint32_t* words) {
    const uint32_t group = words[0];
    if (!group || words[1] > 1) return 0;
    const auto lookup = At<Lookup>(image, kLookupRva);
    const StairRecipe* existing = nullptr;
    const bool present = lookup(manager, group, &existing);
    if (!words[1]) {
        if (!present) return 1;
        if (!IsStraight(lot, *existing)) return 0;
        const bool aboveGround = existing->top.level >= 0;
        if (!ClearStairRailings(image, manager, group, existing)) return 0;
        if (!At<Remove>(image, kDeleteRva)(manager, group) || lookup(manager, group, &existing)) return 0;
        At<FinalizeLot>(image, kFinalizeLotRva)(lot, true, aboveGround);
        At<RegisterStairProxies>(image, kRegisterStairProxiesRva)(manager);
        return 1;
    }
    StairRecipe recipe;
    std::memcpy(&recipe, words + 2, sizeof(recipe));
    if (!IsStraight(lot, recipe)) return 0;
    const auto hash = At<HashCoordinates>(image, kHashCoordinatesRva);
    const auto top = hash(hash(words[19], words[20]), words[21]);
    const auto bottom = hash(hash(words[22], words[23]), words[24]);
    if (hash(top, bottom) != group) return 0;
    if (present) {
        if (std::memcmp(existing, &recipe, sizeof(recipe)) != 0) return 0;
        if (HasStairProxy(image, existing)) return 1;
        At<RegisterStairProxies>(image, kRegisterStairProxiesRva)(manager);
        return HasStairProxy(image, existing) ? 1 : -2;
    }
    const auto catalog = Read<void*>(image + kCatalogRva);
    if (!catalog || !At<FindProduct>(image, kFindProductRva)(catalog, recipe.product, false)) return 0;
    if (!At<Insert>(image, kInsertRva)(manager, group, recipe.product, recipe.finishes,
        &recipe.top, &recipe.bottom, recipe.direction)) return 0;
    if (!lookup(manager, group, &existing) || std::memcmp(existing, &recipe, sizeof(recipe))) return 0;
    At<FinalizeLot>(image, kFinalizeLotRva)(lot, true, recipe.top.level >= 0);
    // Stock Undo/Redo creates each missing Stair proxy and attaches its routing slots here.
    At<RegisterStairProxies>(image, kRegisterStairProxiesRva)(manager);
    return HasStairProxy(image, existing) ? 1 : -2;
}
}

int DispatchBuildStairs(uint32_t command, uint8_t* lot, const uint8_t* coords, uint32_t* words) {
    __try {
        const auto image = SupportedImage();
        if (!image || !lot) return 0;
        const auto manager = Read<uint8_t*>(lot + 0x2b4);
        if (!manager || Read<uint8_t*>(manager + 0x18) != lot) return 0;
        if (command == kSnapshot) return Snapshot(image, lot, manager, coords, words);
        if (command == kApply) return Apply(image, lot, manager, words);
        if (command == kSnapshotRailings) return SnapshotRailings(image, lot, manager, coords, words);
        if (command == kApplyRailing) return ApplyRailing(image, lot, manager, words);
        if (command == kRefreshAuthorRouting) return RefreshAuthorRouting(image, lot, manager, words[0]);
        return 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}
