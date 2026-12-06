#include <Windows.h>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <MinHook.h>

bool RefreshBuildWallRouting(uint8_t* lot, int32_t level);

namespace {
constexpr uintptr_t kObjectRegistryRva = 0x538b50;
constexpr uintptr_t kFindObjectRva = 0x539560;
constexpr uintptr_t kFindComponentRva = 0x535770;
constexpr uintptr_t kGetObjectServicesRva = 0x28ec50;
constexpr uintptr_t kGetObjectVisibilityRva = 0x1826b0;
constexpr uintptr_t kFindCatalogProductRva = 0x88ec50;
constexpr uintptr_t kReadLocalPositionRva = 0x889590;
constexpr uintptr_t kReadYawRva = 0x8899d0;
constexpr uintptr_t kCutoutSegmentRva = 0x703100;
constexpr uintptr_t kContainsWallRva = 0x749430;
constexpr uintptr_t kHasOverlappingOpeningRva = 0x7094e0;
constexpr uintptr_t kSetCutoutsRva = 0x8899f0;
constexpr uintptr_t kSetGroundModeRva = 0x889650;
constexpr uintptr_t kReindexLotObjectRva = 0x6ce0a0;
constexpr uintptr_t kSetLocalPlacementRva = 0x88a0e0;
constexpr uintptr_t kObjectUsesExteriorDisplayRva = 0x7088c0;
constexpr uintptr_t kPlacementDisplayRva = 0x6b56d0;
constexpr uintptr_t kPlacementDisplayContextRva = 0x2e8330;
constexpr uintptr_t kDispatchObjectEventRva = 0x536c90;
constexpr uintptr_t kUserToolGenericRva = 0x8ebce0;
constexpr uintptr_t kHeldObjectRva = 0x387570;
constexpr uintptr_t kGetRoutingSystemRva = 0x436200;
constexpr uintptr_t kUpdateLotFloorsInPlannerRva = 0x4336f0;
constexpr uintptr_t kUpdateLotWallsInPlannerRva = 0x430940;
constexpr uintptr_t kHasPlannerLotRva = 0x228a90;
constexpr uintptr_t kUpdatePlannerConnectivityRva = 0x23d860;
constexpr uintptr_t kRegisterFireplaceRva = 0x678720;
constexpr uintptr_t kUnregisterFireplaceRva = 0x677cc0;
constexpr uintptr_t kResourceManagerRva = 0xded034;
constexpr uintptr_t kTransformTypeRva = 0xdecf08;
constexpr uintptr_t kSimulatorThreadRva = 0xdd8a8c;
constexpr uint32_t kLotService = 0x90566b0e;

constexpr size_t kMaxCutouts = 64;
constexpr size_t kNativeCutoutSize = 0x28;
constexpr size_t kObjectId = 8;
constexpr size_t kObjectProduct = 0x18;
constexpr size_t kLotId = 0x48;
constexpr size_t kLotPartitionManager = 0x298;
constexpr size_t kTransformFlags = 0x2c;
constexpr size_t kFireplaceManager = 0x2cc;
constexpr int kMaxFireplaceParts = 24;
constexpr uint32_t kCutoutsActive = 2;
constexpr uint32_t kGroundMode = 0x40;

struct LocalPosition {
    float x;
    float z;
    int32_t level;
};
static_assert(sizeof(LocalPosition) == 12);

struct Segment {
    int8_t x1;
    int8_t z1;
    int8_t level1;
    int8_t x2;
    int8_t z2;
    int8_t level2;
};
static_assert(sizeof(Segment) == 6);

using GetRegistry = void*(__cdecl*)();
using FindObject = uint8_t*(__thiscall*)(void*, uint32_t, uint32_t);
using FindComponent = uint8_t*(__thiscall*)(uint8_t*, uint32_t);
using GetServices = uint8_t*(__thiscall*)(uint8_t*);
using GetVisibility = const uint8_t*(__cdecl*)(const uint8_t*);
using GetLot = uint8_t*(__thiscall*)(uint8_t*, uint32_t);
using FindProduct = const uint8_t*(__thiscall*)(void*, const uint8_t*);
using ReadLocalPosition = void(__thiscall*)(uint8_t*, float*, float*, int32_t*);
using ReadYaw = float(__thiscall*)(uint8_t*);
using CutoutSegment = bool(__cdecl*)(Segment*, const uint8_t*, const LocalPosition*, float, uint32_t);
using ContainsWall = bool(__thiscall*)(uint8_t*, const Segment*);
using HasOverlap = bool(__cdecl*)(uint8_t*, const Segment*, uint32_t, uint32_t);
using SetComponentFlag = void(__thiscall*)(uint8_t*, bool);
using ReindexObject = void(__thiscall*)(uint8_t*, uint8_t*);
using SetLocalPlacement = void(__thiscall*)(uint8_t*, uint8_t*, float, float, int32_t, float, float);
using ObjectUsesExteriorDisplay = bool(__cdecl*)(uint8_t*);
using PlacementDisplay = uint64_t(__thiscall*)(uint8_t*, int32_t, bool);
using PlacementDisplayContext = uint32_t(__cdecl*)();
struct PlacementDisplayEvent { uint32_t low, high, context; };
using DispatchObjectEvent = bool(__cdecl*)(uint32_t, uint8_t*, const PlacementDisplayEvent*);
using GetRoutingSystem = uint8_t*(__cdecl*)();
using UpdatePlannerLevel = void(__thiscall*)(uint8_t*, int32_t, uint8_t*, bool, bool);
using HasPlannerLot = bool(__thiscall*)(uint8_t*, uint32_t, uint32_t);
using UpdatePlannerLot = void(__thiscall*)(uint8_t*, uint32_t, uint32_t);
struct FireplaceIds {
    uint64_t* begin;
    uint64_t* end;
    uint64_t* capacity;
    const char* allocationName;
};
using RegisterFireplace = uint32_t(__thiscall*)(uint8_t*, const LocalPosition*, const FireplaceIds*);
using UnregisterFireplace = void(__thiscall*)(uint8_t*, uint32_t);

template <typename Value>
Value Read(const uint8_t* address) {
    Value value;
    std::memcpy(&value, address, sizeof(value));
    return value;
}

template <size_t N>
bool Signature(const uint8_t* image, uintptr_t rva, const uint8_t (&bytes)[N]) {
    return std::memcmp(image + rva, bytes, N) == 0;
}

template <typename Function>
Function Native(const uint8_t* image, uintptr_t rva) {
    return reinterpret_cast<Function>(const_cast<uint8_t*>(image + rva));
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
    if (!Signature(image, kObjectRegistryRva, {0xa1}) ||
        !Signature(image, kFindObjectRva, {0x83, 0xec, 0x08, 0x56, 0x8b, 0xf1}) ||
        !Signature(image, kFindComponentRva, {0x8b, 0x51, 0x2c, 0x8b, 0x44, 0x24, 0x04, 0x85, 0xd0}) ||
        !Signature(image, kGetObjectServicesRva, {0x8b, 0x41, 0x30, 0xc3}) ||
        !Signature(image, kGetObjectVisibilityRva, {0x8b, 0x4c, 0x24, 0x04, 0x85, 0xc9}) ||
        !Signature(image, kFindCatalogProductRva, {0x83, 0xec, 0x18, 0x53, 0x56, 0x57, 0x8b, 0x7c, 0x24, 0x28}) ||
        !Signature(image, kReadLocalPositionRva, {0xd9, 0x41, 0x10, 0x8b, 0x44, 0x24, 0x04}) ||
        !Signature(image, kReadYawRva, {0x56, 0x8b, 0xf1, 0xf6, 0x46, 0x2c, 0x10}) ||
        !Signature(image, kCutoutSegmentRva, {0x8b, 0x4c, 0x24, 0x08, 0x83, 0xec, 0x4c}) ||
        !Signature(image, kContainsWallRva, {0x8b, 0x44, 0x24, 0x04, 0x8b, 0x49, 0x64}) ||
        !Signature(image, kHasOverlappingOpeningRva, {0x81, 0xec, 0x90, 0x00, 0x00, 0x00}) ||
        !Signature(image, kSetCutoutsRva, {0x8a, 0x44, 0x24, 0x04, 0x56, 0x8b, 0xf1, 0x8b, 0x4e, 0x2c}) ||
        !Signature(image, kSetGroundModeRva, {0x8b, 0x41, 0x2c, 0x8b, 0xd0, 0xc1, 0xea, 0x06}) ||
        !Signature(image, kReindexLotObjectRva, {0x56, 0x57, 0x8b, 0x7c, 0x24, 0x0c, 0x57, 0x8b, 0xf1}) ||
        !Signature(image, kGetRoutingSystemRva, {0xa1, 0x28, 0x91, 0x1d, 0x01, 0xc3}) ||
        !Signature(image, kUpdateLotFloorsInPlannerRva, {0x55, 0x8b, 0xec, 0x83, 0xe4, 0xf0, 0x81, 0xec, 0x94, 0x00}) ||
        !Signature(image, kUpdateLotWallsInPlannerRva, {0x83, 0xec, 0x2c, 0x53, 0x55, 0x56, 0x57, 0x8b, 0xf9}) ||
        !Signature(image, kHasPlannerLotRva, {0x83, 0xec, 0x08, 0x53, 0x8b, 0x5c, 0x24, 0x14}) ||
        !Signature(image, kUpdatePlannerConnectivityRva, {0x8b, 0x44, 0x24, 0x08, 0x8b, 0x54, 0x24, 0x04})) return nullptr;
    return image;
}

using UserToolGeneric = void(__cdecl*)(uint32_t, uint64_t, uint32_t, uint32_t, uint32_t);
using ReadHeldObject = uint64_t(__cdecl*)();
struct CatalogSelection { uint64_t object, instance; uint32_t group, type, preset; };
constexpr size_t kCatalogSelectionCount = 8;
SRWLOCK g_catalogLock = SRWLOCK_INIT;
CatalogSelection g_catalogSelections[kCatalogSelectionCount]{};
size_t g_catalogNext = 0;
UserToolGeneric g_userToolGeneric = nullptr;
ReadHeldObject g_readHeldObject = nullptr;

void __cdecl ObserveCatalogSelection(uint32_t command, uint64_t instance, uint32_t group,
        uint32_t type, uint32_t preset) {
    g_userToolGeneric(command, instance, group, type, preset);
    // Stock BuildBuyModel.SelectBuyPreset sends command 51 for object variants.
    if (command != 51 || type != 0x319e4f1d || !instance) return;
    const auto object = g_readHeldObject();
    if (!object) return;
    AcquireSRWLockExclusive(&g_catalogLock);
    g_catalogSelections[g_catalogNext] = {object, instance, group, type, preset};
    g_catalogNext = (g_catalogNext + 1) % kCatalogSelectionCount;
    ReleaseSRWLockExclusive(&g_catalogLock);
}

int CatalogSelectionRequest(int32_t kind, uint32_t* words) {
    if (kind == 0) {
        if (!g_userToolGeneric) {
            const auto image = SupportedImage();
            if (!image || !Signature(image, kUserToolGenericRva, {0x55, 0x8b, 0xec, 0x83, 0xe4, 0xf0, 0x81, 0xec}) ||
                !Signature(image, kHeldObjectRva, {0xe8, 0xfb, 0x6e, 0x57, 0x00, 0x8b, 0xc8})) return 0;
            auto target = const_cast<uint8_t*>(image + kUserToolGenericRva);
            g_readHeldObject = Native<ReadHeldObject>(image, kHeldObjectRva);
            if (MH_CreateHook(target, reinterpret_cast<void*>(&ObserveCatalogSelection),
                    reinterpret_cast<void**>(&g_userToolGeneric)) != MH_OK) return 0;
            if (MH_EnableHook(target) != MH_OK) {
                MH_RemoveHook(target);
                g_userToolGeneric = nullptr;
                return 0;
            }
        }
        AcquireSRWLockExclusive(&g_catalogLock);
        std::memset(g_catalogSelections, 0, sizeof(g_catalogSelections));
        g_catalogNext = 0;
        ReleaseSRWLockExclusive(&g_catalogLock);
        return 1;
    }
    if (!words || kind != 1 || !g_userToolGeneric) return 0;
    const uint64_t object = words[0] | (static_cast<uint64_t>(words[1]) << 32);
    const uint64_t instance = words[2] | (static_cast<uint64_t>(words[3]) << 32);
    int found = 0;
    AcquireSRWLockShared(&g_catalogLock);
    for (size_t i = 0; i < kCatalogSelectionCount; ++i) {
        const auto& selection = g_catalogSelections[(g_catalogNext + kCatalogSelectionCount - 1 - i) % kCatalogSelectionCount];
        if (selection.object != object || selection.instance != instance || selection.type != words[4] || selection.group != words[5]) continue;
        words[0] = selection.preset;
        found = 1;
        break;
    }
    ReleaseSRWLockShared(&g_catalogLock);
    return found;
}

uint8_t* ResolveObjectLot(const uint8_t* image, uint8_t* object) {
    const auto services = Native<GetServices>(image, kGetObjectServicesRva)(object);
    const auto table = services ? Read<const uint8_t*>(services) : nullptr;
    const auto getLot = table ? Read<GetLot>(table + 0xc) : nullptr;
    return getLot ? getLot(services, kLotService) : nullptr;
}

int CommitObjectPlacement(uint64_t objectId, uint64_t lotId, int32_t level, uint32_t* flags) {
    const auto image = SupportedImage();
    if (!image || !objectId || !lotId || !flags || level < -7 || level > 5 ||
        !Signature(image, kSetLocalPlacementRva, {0xf3, 0x0f, 0x10, 0x44, 0x24, 0x08, 0x55, 0x56}) ||
        !Signature(image, kObjectUsesExteriorDisplayRva, {0x8b, 0x0d, 0x34, 0xd0, 0x1e, 0x01, 0x56}) ||
        !Signature(image, kPlacementDisplayRva, {0x8b, 0x89, 0x64, 0x03, 0x00, 0x00, 0x85, 0xc9}) ||
        !Signature(image, kPlacementDisplayContextRva, {0xa1, 0x60, 0x18, 0x1d, 0x01, 0xc3}) ||
        !Signature(image, kDispatchObjectEventRva, {0x8b, 0x44, 0x24, 0x04, 0x53, 0x56})) return 0;
    const auto registry = Native<GetRegistry>(image, kObjectRegistryRva)();
    if (!registry) return 0;
    auto object = Native<FindObject>(image, kFindObjectRva)(registry, static_cast<uint32_t>(objectId),
        static_cast<uint32_t>(objectId >> 32));
    if (!object) return 0;
    auto lot = ResolveObjectLot(image, object);
    if (!lot || Read<uint64_t>(lot + kLotId) != lotId || !Read<uint32_t>(lot + 0x364)) return 0;
    const auto type = Read<uint32_t>(image + kTransformTypeRva);
    auto transform = type ? Native<FindComponent>(image, kFindComponentRva)(object, type) : nullptr;
    if (!transform || Read<int32_t>(transform + 0x18) != level) return 0;
    const auto context = Native<PlacementDisplayContext>(image, kPlacementDisplayContextRva)();
    const bool exterior = Native<ObjectUsesExteriorDisplay>(image, kObjectUsesExteriorDisplayRva)(object) &&
        !(Read<int32_t>(lot + 0x408) == 1 && Read<int32_t>(lot + 0x40c) == 0x50);
    const auto display = Native<PlacementDisplay>(image, kPlacementDisplayRva)(lot, level, exterior);
    if (!context || !display) return 0;

    // Native hand placement stores the lot-relative transform, reindexes it, then publishes event 0x0b.
    Native<SetLocalPlacement>(image, kSetLocalPlacementRva)(transform, lot, Read<float>(transform + 0x10),
        Read<float>(transform + 0x14), level, Read<float>(transform + 0x24), Read<float>(transform + 0x28));
    Native<ReindexObject>(image, kReindexLotObjectRva)(lot, object);
    Native<SetComponentFlag>(image, kSetCutoutsRva)(transform, true);
    const PlacementDisplayEvent event{static_cast<uint32_t>(display), static_cast<uint32_t>(display >> 32), context};
    const auto result = Native<DispatchObjectEvent>(image, kDispatchObjectEventRva)(0x0b, object, &event);
    const auto visibility = Native<GetVisibility>(image, kGetObjectVisibilityRva)(object);
    flags[0] = visibility ? Read<uint32_t>(visibility + 8) : 0;
    flags[1] = Read<uint32_t>(transform + kTransformFlags);
    return result;
}

bool ValidSegment(const uint8_t* lot, const Segment& segment) {
    const int width = Read<int>(lot + 0x174);
    const int depth = Read<int>(lot + 0x178);
    return segment.level1 == segment.level2 &&
        segment.level1 >= Read<int>(lot + 0x17c) && segment.level1 <= Read<int>(lot + 0x180) &&
        segment.x1 >= 0 && segment.x1 <= width && segment.x2 >= 0 && segment.x2 <= width &&
        segment.z1 >= 0 && segment.z1 <= depth && segment.z2 >= 0 && segment.z2 <= depth &&
        (segment.x1 != segment.x2 || segment.z1 != segment.z2);
}

bool ValidateWallSupport(const uint8_t* image, uint8_t* lot, const uint8_t* product, uint8_t* transform,
    uint32_t lowId, uint32_t highId) {
    auto partition = Read<uint8_t*>(lot + kLotPartitionManager);
    if (!partition || !Read<void*>(partition + 0x64)) return false;
    const auto first = Read<uintptr_t>(product + 0xd4);
    const auto end = Read<uintptr_t>(product + 0xd8);
    if (!first || end <= first || (end - first) % kNativeCutoutSize ||
        !Read<uint32_t>(product + 0xe4)) return false;
    const size_t count = (end - first) / kNativeCutoutSize;
    if (count > kMaxCutouts) return false;
    LocalPosition position{};
    Native<ReadLocalPosition>(image, kReadLocalPositionRva)(transform, &position.x, &position.z, &position.level);
    if (!std::isfinite(position.x) || !std::isfinite(position.z) ||
        position.x < 0 || position.x > Read<int>(lot + 0x174) ||
        position.z < 0 || position.z > Read<int>(lot + 0x178) ||
        position.level < Read<int>(lot + 0x17c) || position.level > Read<int>(lot + 0x180)) return false;
    const auto yaw = Native<ReadYaw>(image, kReadYawRva)(transform);
    if (!std::isfinite(yaw)) return false;
    for (size_t index = 0; index < count; ++index) {
        Segment segment{};
        if (!Native<CutoutSegment>(image, kCutoutSegmentRva)(&segment, product, &position, yaw,
                static_cast<uint32_t>(index)) ||
            !ValidSegment(lot, segment) ||
            !Native<ContainsWall>(image, kContainsWallRva)(partition, &segment) ||
            Native<HasOverlap>(image, kHasOverlappingOpeningRva)(lot, &segment, lowId, highId)) return false;
    }
    return true;
}

int Commit(uint64_t objectId, uint64_t lotId, int32_t kind) {
    const auto image = SupportedImage();
    if (!image || Read<DWORD>(image + kSimulatorThreadRva) != GetCurrentThreadId() ||
        !objectId || !lotId || (kind != 0 && kind != 1))
        return 0;
    const auto registry = Native<GetRegistry>(image, kObjectRegistryRva)();
    const auto resourceManager = Read<void*>(image + kResourceManagerRva);
    if (!registry || !resourceManager) return 0;
    const auto low = static_cast<uint32_t>(objectId);
    const auto high = static_cast<uint32_t>(objectId >> 32);
    auto object = Native<FindObject>(image, kFindObjectRva)(registry, low, high);
    if (!object || Read<uint64_t>(object + kObjectId) != objectId) return 0;
    auto lot = ResolveObjectLot(image, object);
    if (!lot || Read<uint64_t>(lot + kLotId) != lotId) return 0;
    const auto visible = Native<GetVisibility>(image, kGetObjectVisibilityRva)(object);
    if (kind == 0 && visible && !(visible[8] & 1)) return 0;
    const auto product = Native<FindProduct>(image, kFindCatalogProductRva)(resourceManager, object + kObjectProduct);
    auto transform = Native<FindComponent>(image, kFindComponentRva)(object, Read<uint32_t>(image + kTransformTypeRva));
    if (!product || !transform || Read<uint8_t*>(transform + 4) != object) return 0;
    const auto setCutouts = Native<SetComponentFlag>(image, kSetCutoutsRva);
    LocalPosition position{};
    Native<ReadLocalPosition>(image, kReadLocalPositionRva)(transform, &position.x, &position.z, &position.level);
    if (kind == 1) {
        setCutouts(transform, false);
        RefreshBuildWallRouting(lot, position.level);
        return 1;
    }
    if (!ValidateWallSupport(image, lot, product, transform, low, high)) return 0;

    // The native hand tool indexes the object in the lot before activating its cutouts.
    Native<ReindexObject>(image, kReindexLotObjectRva)(lot, object);
    const uint32_t flags = Read<uint32_t>(transform + kTransformFlags);
    if ((flags & kGroundMode) && (Read<uint32_t>(product + 0xa4) & 0x4000) && (product[0x9b] & 1))
        Native<SetComponentFlag>(image, kSetGroundModeRva)(transform, false);

    // Moving the transform can remove the former cutout while leaving the active bit set.
    if (flags & kCutoutsActive) setCutouts(transform, false);
    setCutouts(transform, true);
    if (!(Read<uint32_t>(transform + kTransformFlags) & kCutoutsActive)) return 0;

    return RefreshBuildWallRouting(lot, position.level) ? 1 : 0;
}

uint8_t* FindFireplaceRecord(uint8_t* manager, uint64_t id) {
    const auto buckets = Read<uint8_t**>(manager + 8);
    const uint32_t count = Read<uint32_t>(manager + 0xc);
    if (!buckets || count == 0 || count > 4096) return nullptr;
    uint32_t visited = 0;
    for (uint32_t i = 0; i < count; ++i) {
        for (auto record = buckets[i]; record; record = Read<uint8_t*>(record + 0x14)) {
            if (++visited > 512) return nullptr;
            const uintptr_t begin = Read<uintptr_t>(record + 4);
            const uintptr_t end = Read<uintptr_t>(record + 8);
            if (!begin || begin >= end || (end - begin) % sizeof(uint64_t) ||
                (end - begin) / sizeof(uint64_t) > kMaxFireplaceParts) continue;
            for (auto part = begin; part < end; part += sizeof(uint64_t)) {
                if (Read<uint64_t>(reinterpret_cast<const uint8_t*>(part)) == id) return record;
            }
        }
    }
    return nullptr;
}

int FireplaceRequest(uint32_t command, uint64_t lotId, int32_t count, uint32_t* words) {
    const auto image = SupportedImage();
    if (!image || !lotId || !words || Read<DWORD>(image + kSimulatorThreadRva) != GetCurrentThreadId() ||
        !Signature(image, kRegisterFireplaceRva, {0x51, 0x56, 0x8b, 0x74, 0x24, 0x0c, 0xf3, 0x0f, 0x10, 0x06}) ||
        !Signature(image, kUnregisterFireplaceRva, {0x83, 0xec, 0x08, 0x56, 0x8d, 0x71, 0x04})) return -1;
    const uint64_t rootId = Read<uint64_t>(reinterpret_cast<uint8_t*>(words));
    const auto registry = Native<GetRegistry>(image, kObjectRegistryRva)();
    if (!rootId || !registry) return -1;
    const auto find = Native<FindObject>(image, kFindObjectRva);
    const auto root = find(registry, static_cast<uint32_t>(rootId), static_cast<uint32_t>(rootId >> 32));
    const auto lot = root ? ResolveObjectLot(image, root) : nullptr;
    if (!lot || Read<uint64_t>(lot + kLotId) != lotId) return -1;
    const auto manager = Read<uint8_t*>(lot + kFireplaceManager);
    if (!manager) return -1;
    auto record = FindFireplaceRecord(manager, rootId);
    if (command == 46) {
        if (record) Native<UnregisterFireplace>(image, kUnregisterFireplaceRva)(manager, Read<uint32_t>(record));
        return 1;
    }
    if (command == 44) {
        if (!record) return 0;
        const auto begin = Read<const uint8_t*>(record + 4);
        const auto end = Read<const uint8_t*>(record + 8);
        const auto partCount = (end - begin) / sizeof(uint64_t);
        for (size_t i = 0; i < partCount; ++i) {
            const uint64_t id = Read<uint64_t>(begin + i * sizeof(uint64_t));
            const auto part = find(registry, static_cast<uint32_t>(id), static_cast<uint32_t>(id >> 32));
            if (!part || ResolveObjectLot(image, part) != lot) return -1;
            std::memcpy(words + 6 * i, &id, sizeof(id));
            std::memcpy(words + 6 * i + 2, part + kObjectProduct, 16);
        }
        return static_cast<int>(partCount);
    }
    if (command != 45 || record || count < 1 || count > kMaxFireplaceParts) return -1;
    uint64_t parts[kMaxFireplaceParts];
    int roots = 0;
    for (int i = 0; i < count; ++i) {
        const auto id = Read<uint64_t>(reinterpret_cast<const uint8_t*>(words + 2 + 2 * i));
        if (!id) return -1;
        if (id == rootId) ++roots;
        const auto part = find(registry, static_cast<uint32_t>(id), static_cast<uint32_t>(id >> 32));
        if (!part || ResolveObjectLot(image, part) != lot) return -1;
        for (int j = 0; j < i; ++j) if (parts[j] == id) return -1;
        parts[i] = id;
    }
    if (roots != 1) return -1;
    const auto transform = Native<FindComponent>(image, kFindComponentRva)(root, Read<uint32_t>(image + kTransformTypeRva));
    if (!transform || Read<uint8_t*>(transform + 4) != root) return -1;
    LocalPosition position{};
    Native<ReadLocalPosition>(image, kReadLocalPositionRva)(transform, &position.x, &position.z, &position.level);
    const FireplaceIds ids{parts, parts + count, parts + count, "TS3MP/Fireplace/Parts"};
    const uint32_t key = Native<RegisterFireplace>(image, kRegisterFireplaceRva)(manager, &position, &ids);
    record = FindFireplaceRecord(manager, rootId);
    return record && Read<uint32_t>(record) == key ? 1 : -1;
}
}

bool RefreshBuildWallRouting(uint8_t* lot, int32_t level) {
    const auto image = SupportedImage();
    if (!image || !lot || Read<DWORD>(image + kSimulatorThreadRva) != GetCurrentThreadId() ||
        level < Read<int32_t>(lot + 0x17c) || level > Read<int32_t>(lot + 0x180)) return false;
    const auto routing = Native<GetRoutingSystem>(image, kGetRoutingSystemRva)();
    if (!routing || !routing[0x974]) return false;
    const auto planner = Read<uint8_t*>(routing + 0x95c);
    const uint32_t lotLow = Read<uint32_t>(lot + kLotId);
    const uint32_t lotHigh = Read<uint32_t>(lot + kLotId + 4);
    if (!planner || !Native<HasPlannerLot>(image, kHasPlannerLotRva)(planner, lotLow, lotHigh)) return false;
    // Use the editor's per-level refresh without changing the routing edit state.
    Native<UpdatePlannerLevel>(image, kUpdateLotFloorsInPlannerRva)(routing, level, lot, true, true);
    Native<UpdatePlannerLevel>(image, kUpdateLotWallsInPlannerRva)(routing, level, lot, true, true);
    Native<UpdatePlannerLot>(image, kUpdatePlannerConnectivityRva)(planner, lotLow, lotHigh);
    return true;
}

int CommitBuildWallOpening(uint64_t objectId, uint64_t lotId, int32_t kind) {
    __try {
        return Commit(objectId, lotId, kind);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

int CommitBuildObjectPlacement(uint64_t objectId, uint64_t lotId, int32_t level, uint32_t* flags) {
    __try {
        return CommitObjectPlacement(objectId, lotId, level, flags);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

int DispatchBuildCatalogSelection(int32_t kind, uint32_t* words) {
    __try { return CatalogSelectionRequest(kind, words); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return 0; }
}


int DispatchBuildFireplace(uint32_t command, uint64_t lotId, int32_t kind, uint32_t* words) {
    __try {
        return FireplaceRequest(command, lotId, kind, words);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}
