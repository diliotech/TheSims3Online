#include <Windows.h>
#include <MinHook.h>
#include <array>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <intrin.h>
#include <iterator>

// Stable names for the managed bridge on x86.
#pragma comment(linker, "/EXPORT:TS3BuildWallsStart=_TS3BuildWallsStart")
#pragma comment(linker, "/EXPORT:TS3BuildWallsPoll=_TS3BuildWallsPoll")
#pragma comment(linker, "/EXPORT:TS3BuildWallsApply=_TS3BuildWallsApply")
#pragma comment(linker, "/EXPORT:TS3BuildWallsExists=_TS3BuildWallsExists")

bool EnsureBuildLotLevel(uint8_t* lot, int level);
void RefreshBuildPoolAfterWalls(uint8_t* lot);

namespace {
constexpr uintptr_t kDispatchRva = 0x85c500;
constexpr uintptr_t kRemoveRva = 0x85c5a0;
constexpr uintptr_t kRemoveSpecialRva = 0x74c4b0;
constexpr uintptr_t kRemoveWallRva = 0x85c4a0;
constexpr uintptr_t kFindLotRva = 0x862d40;
constexpr uintptr_t kFindEdgeRva = 0x842c40;
constexpr uintptr_t kBeginRoomUpdateRva = 0x7485e0;
constexpr uintptr_t kEndRoomUpdateRva = 0x754b20;
constexpr uintptr_t kBeginLotTileUpdateRva = 0x68c700;
constexpr uintptr_t kEndLotTileUpdateRva = 0x6935f0;
constexpr uintptr_t kWallFinishRva = 0x6b22b0;
constexpr uintptr_t kInitMaterialsRva = 0x6fd650;
constexpr uintptr_t kInitFinishRva = 0x6fd430;
constexpr uintptr_t kResourceExistsRva = 0x88fac0;
constexpr uintptr_t kLotManagerRva = 0xdecbc4;
constexpr uintptr_t kResourceManagerRva = 0xded034;
constexpr uintptr_t kSimulationThreadRva = 0xdd8a8c;

constexpr size_t kLotIdOffset = 0x48;
constexpr size_t kLotGeometryOffset = 0x298;
constexpr size_t kLotTileManagerOffset = 0x290;
constexpr size_t kGeometryLotOffset = 0x0c;
constexpr size_t kWallGraphOffset = 0x64;
constexpr size_t kSegmentSize = 6;
constexpr size_t kDescriptorSize = 16;

enum Operation : int32_t {
    Dispatch = 1,
    Remove = 2,
    RemoveSpecial = 3,
    RemoveWall = 4
};

struct WallEdit {
    uint64_t lotId;
    uint8_t segment[kSegmentSize];
    uint8_t descriptor[kDescriptorSize];
    Operation operation;
};

using WallDispatch = uint32_t(__cdecl*)(uint8_t*, const uint8_t*, const uint8_t*, void*, void*);
using WallRemove = uint32_t(__cdecl*)(uint8_t*, const uint8_t*);
using WallRemoveSpecial = bool(__thiscall*)(uint8_t*, const uint8_t*);
using FindLot = uint8_t*(__thiscall*)(void*, uint32_t, uint32_t, void*);
using FindEdge = const void*(__thiscall*)(void*, const uint8_t*);
using ResourceExists = void*(__thiscall*)(void*, const uint8_t*, int);
using InitMaterials = void(__thiscall*)(void*);
using RoomUpdate = void(__thiscall*)(uint8_t*);
using FinishWallEdit = void(__thiscall*)(uint8_t*, bool, bool);

uint8_t* g_image = nullptr;
std::atomic<bool> g_started{false};
SRWLOCK g_startLock = SRWLOCK_INIT;
SRWLOCK g_queueLock = SRWLOCK_INIT;
std::array<WallEdit, 4096> g_edits{};
size_t g_head = 0;
size_t g_count = 0;
bool g_overflow = false;
thread_local bool g_applying = false;
thread_local unsigned g_dispatchDepth = 0;
struct WallRoomBatch {
    uint8_t* lot;
    uint8_t* geometry;
    uint8_t* tiles;
    bool changed;
    bool refreshAboveBasement;
};
thread_local WallRoomBatch g_wallRoomBatch{};

WallDispatch g_dispatch = nullptr;
WallRemove g_remove = nullptr;
WallRemoveSpecial g_removeSpecial = nullptr;
WallRemove g_removeWall = nullptr;

template <typename Function>
Function Address(uintptr_t rva) {
    return reinterpret_cast<Function>(g_image + rva);
}

template <typename Value>
Value Read(const uint8_t* address) {
    Value value;
    std::memcpy(&value, address, sizeof(value));
    return value;
}

bool ValidSegment(const uint8_t* segment) {
    const auto x = static_cast<int8_t>(segment[0]);
    const auto z = static_cast<int8_t>(segment[1]);
    const auto endX = static_cast<int8_t>(segment[3]);
    const auto endZ = static_cast<int8_t>(segment[4]);
    return x >= 0 && z >= 0 && endX >= 0 && endZ >= 0 &&
        segment[2] == segment[5] && (x != endX || z != endZ);
}

bool ReadEdit(WallEdit& edit, const uint8_t* lot, const uint8_t* segment,
    const uint8_t* descriptor, Operation operation) {
    if (!g_started.load(std::memory_order_acquire) || g_applying || g_dispatchDepth ||
        !lot || !segment) return false;
    __try {
        edit.lotId = Read<uint64_t>(lot + kLotIdOffset);
        edit.operation = operation;
        std::memcpy(edit.segment, segment, kSegmentSize);
        if (descriptor) std::memcpy(edit.descriptor, descriptor, kDescriptorSize);
        return edit.lotId != 0 && ValidSegment(edit.segment);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void Publish(const WallEdit& edit) {
    AcquireSRWLockExclusive(&g_queueLock);
    if (g_count == g_edits.size()) {
        g_overflow = true;
        g_count = 0;
    }
    if (!g_overflow) {
        g_edits[(g_head + g_count) % g_edits.size()] = edit;
        ++g_count;
    }
    ReleaseSRWLockExclusive(&g_queueLock);
}

uint32_t __cdecl HookDispatch(uint8_t* lot, const uint8_t* descriptor, const uint8_t* segment,
    void* materials, void* finish) {
    const auto caller = reinterpret_cast<uintptr_t>(_ReturnAddress()) - reinterpret_cast<uintptr_t>(g_image);
    WallEdit edit{};
    const bool capture = (caller == 0x92dd6c || caller == 0x92c7fc) &&
        descriptor && ReadEdit(edit, lot, segment, descriptor, Dispatch);
    ++g_dispatchDepth;
    const auto result = g_dispatch(lot, descriptor, segment, materials, finish);
    --g_dispatchDepth;
    if (capture) Publish(edit);
    return result;
}

uint32_t __cdecl HookRemove(uint8_t* lot, const uint8_t* segment) {
    const auto caller = reinterpret_cast<uintptr_t>(_ReturnAddress()) - reinterpret_cast<uintptr_t>(g_image);
    WallEdit edit{};
    const bool capture = (caller == 0x92c7da || caller == 0x92e6b6) &&
        ReadEdit(edit, lot, segment, nullptr, Remove);
    ++g_dispatchDepth;
    const auto result = g_remove(lot, segment);
    --g_dispatchDepth;
    if (capture) Publish(edit);
    return result;
}

uint8_t* LotFromGeometry(uint8_t* geometry) {
    __try {
        const auto lot = geometry ? Read<uint8_t*>(geometry + kGeometryLotOffset) : nullptr;
        return lot && Read<uint8_t*>(lot + kLotGeometryOffset) == geometry ? lot : nullptr;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return nullptr;
    }
}

bool __fastcall HookRemoveSpecial(uint8_t* geometry, void*, const uint8_t* segment) {
    const auto caller = reinterpret_cast<uintptr_t>(_ReturnAddress()) - reinterpret_cast<uintptr_t>(g_image);
    WallEdit edit{};
    const bool capture = (caller == 0x92c7ca || caller == 0x92e88e) &&
        ReadEdit(edit, LotFromGeometry(geometry), segment, nullptr, RemoveSpecial);
    const bool changed = g_removeSpecial(geometry, segment);
    if (capture && changed) Publish(edit);
    return changed;
}

uint32_t __cdecl HookRemoveWall(uint8_t* lot, const uint8_t* segment) {
    const auto caller = reinterpret_cast<uintptr_t>(_ReturnAddress()) - reinterpret_cast<uintptr_t>(g_image);
    WallEdit edit{};
    const bool capture = (caller == 0x92c8be || caller == 0x92e11e) &&
        ReadEdit(edit, lot, segment, nullptr, RemoveWall);
    ++g_dispatchDepth;
    const auto result = g_removeWall(lot, segment);
    --g_dispatchDepth;
    if (capture) Publish(edit);
    return result;
}

template <size_t N>
bool Signature(uintptr_t rva, const uint8_t (&bytes)[N]) {
    return std::memcmp(g_image + rva, bytes, N) == 0;
}

bool ValidGameImage() {
    g_image = reinterpret_cast<uint8_t*>(GetModuleHandleW(nullptr));
    if (!g_image) return false;
    const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(g_image);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0 || dos->e_lfanew > 4096) return false;
    const auto nt = reinterpret_cast<const IMAGE_NT_HEADERS32*>(g_image + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->FileHeader.Machine != IMAGE_FILE_MACHINE_I386 ||
        nt->FileHeader.TimeDateStamp != 0x52dec247 || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR32_MAGIC ||
        nt->OptionalHeader.SizeOfImage != 0xe5a000 || nt->OptionalHeader.CheckSum != 0xddcb9f) return false;
    return Signature(kDispatchRva, {0x8b, 0x44, 0x24, 0x04, 0x57, 0x8b, 0xb8, 0x98, 0x02, 0x00, 0x00}) &&
        Signature(kRemoveRva, {0x8b, 0x44, 0x24, 0x04, 0x8b, 0x88, 0x98, 0x02, 0x00, 0x00}) &&
        Signature(kRemoveSpecialRva, {0x83, 0xec, 0x48, 0x53, 0x55, 0x8b, 0x6c, 0x24, 0x54}) &&
        Signature(kRemoveWallRva, {0x8b, 0x44, 0x24, 0x04, 0x53, 0x8b, 0x5c, 0x24, 0x0c}) &&
        Signature(kFindLotRva, {0x8b, 0x44, 0x24, 0x0c, 0x8b, 0x54, 0x24, 0x08}) &&
        Signature(kFindEdgeRva, {0x83, 0xec, 0x18, 0x8b, 0x44, 0x24, 0x1c, 0x0f, 0xbe, 0x50, 0x01}) &&
        Signature(kBeginRoomUpdateRva, {0x83, 0x81, 0x8c, 0x02, 0x00, 0x00, 0x01, 0xc3}) &&
        Signature(kEndRoomUpdateRva, {0x8b, 0x81, 0x8c, 0x02, 0x00, 0x00, 0x85, 0xc0, 0x7e, 0x10}) &&
        Signature(kBeginLotTileUpdateRva, {0x83, 0x81, 0x78, 0x01}) &&
        Signature(kEndLotTileUpdateRva, {0x8b, 0x81, 0x78, 0x01}) &&
        Signature(kWallFinishRva, {0x8a, 0x44, 0x24, 0x04, 0x84, 0xc0, 0x56, 0x8b, 0xf1}) &&
        Signature(kInitMaterialsRva, {0x56, 0x8b, 0xf1, 0xe8, 0xd8, 0xfd, 0xff, 0xff}) &&
        Signature(kInitFinishRva, {0x8b, 0xc1, 0x8b, 0x0d}) &&
        Signature(kResourceExistsRva, {0x83, 0xec, 0x08, 0x53, 0x8b, 0x5c, 0x24, 0x10}) &&
        Read<uintptr_t>(g_image + 0x385a62) == reinterpret_cast<uintptr_t>(g_image + kLotManagerRva);
}

bool StartHooks() {
    if (!ValidGameImage()) return false;
    // D3D9Hook owns process-wide MinHook initialization.
    struct Hook {
        uintptr_t rva;
        void* detour;
        void** original;
    };
    const Hook hooks[] = {
        {kDispatchRva, reinterpret_cast<void*>(&HookDispatch), reinterpret_cast<void**>(&g_dispatch)},
        {kRemoveRva, reinterpret_cast<void*>(&HookRemove), reinterpret_cast<void**>(&g_remove)},
        {kRemoveSpecialRva, reinterpret_cast<void*>(&HookRemoveSpecial), reinterpret_cast<void**>(&g_removeSpecial)},
        {kRemoveWallRva, reinterpret_cast<void*>(&HookRemoveWall), reinterpret_cast<void**>(&g_removeWall)}
    };
    size_t created = 0;
    for (const Hook& hook : hooks) {
        if (MH_CreateHook(g_image + hook.rva, hook.detour, hook.original) != MH_OK) break;
        ++created;
    }
    if (created == std::size(hooks)) {
        size_t enabled = 0;
        for (const Hook& hook : hooks) {
            if (MH_EnableHook(g_image + hook.rva) != MH_OK) break;
            ++enabled;
        }
        if (enabled == created) return true;
        while (enabled > 0) MH_DisableHook(g_image + hooks[--enabled].rva);
    }
    while (created > 0) MH_RemoveHook(g_image + hooks[--created].rva);
    return false;
}

bool SegmentWithinLot(const uint8_t* lot, const uint8_t* segment) {
    const int width = Read<int>(lot + 0x174);
    const int depth = Read<int>(lot + 0x178);
    return segment[0] <= width && segment[3] <= width &&
        segment[1] <= depth && segment[4] <= depth;
}

uint8_t* FindBuildLot(uint64_t lotId) {
    const auto manager = Read<void*>(g_image + kLotManagerRva);
    return manager ? Address<FindLot>(kFindLotRva)(manager, static_cast<uint32_t>(lotId),
        static_cast<uint32_t>(lotId >> 32), nullptr) : nullptr;
}

uint8_t* ResolveLot(uint64_t lotId, const uint8_t* segment) {
    if (!ValidSegment(segment)) return nullptr;
    const auto lot = FindBuildLot(lotId);
    return lot && SegmentWithinLot(lot, segment) ? lot : nullptr;
}

bool LotHasLevel(const uint8_t* lot, int level) {
    return level >= Read<int>(lot + 0x17c) && level <= Read<int>(lot + 0x180);
}

bool OnSimulationThread() {
    return g_started.load(std::memory_order_acquire) &&
        Read<DWORD>(g_image + kSimulationThreadRva) == GetCurrentThreadId();
}

void BeginRoomBatch(WallRoomBatch& batch) {
    Address<RoomUpdate>(kBeginRoomUpdateRva)(batch.geometry);
    if (batch.tiles) {
        __try {
            Address<RoomUpdate>(kBeginLotTileUpdateRva)(batch.tiles);
        } __finally {
            if (AbnormalTermination()) Address<RoomUpdate>(kEndRoomUpdateRva)(batch.geometry);
        }
    }
}

void FinishRoomBatch(const WallRoomBatch& batch) {
    __try {
        Address<RoomUpdate>(kEndRoomUpdateRva)(batch.geometry);
    } __finally {
        if (batch.tiles) Address<RoomUpdate>(kEndLotTileUpdateRva)(batch.tiles);
    }
    if (batch.changed) {
        Address<FinishWallEdit>(kWallFinishRva)(batch.lot, true, batch.refreshAboveBasement);
        RefreshBuildPoolAfterWalls(batch.lot);
    }
}

int StartWallRoomBatch(uint64_t lotId) {
    if (!OnSimulationThread() || g_wallRoomBatch.lot || g_applying) return 0;
    const auto lot = FindBuildLot(lotId);
    if (!lot) return 0;
    WallRoomBatch batch{lot, Read<uint8_t*>(lot + kLotGeometryOffset), Read<uint8_t*>(lot + kLotTileManagerOffset), false, false};
    if (!batch.geometry) return 0;
    __try {
        BeginRoomBatch(batch);
        g_wallRoomBatch = batch;
        return 1;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

int EndWallRoomBatch(uint64_t lotId) {
    if (!OnSimulationThread() || !g_wallRoomBatch.lot || g_applying ||
        Read<uint64_t>(g_wallRoomBatch.lot + kLotIdOffset) != lotId) return 0;
    const WallRoomBatch batch = g_wallRoomBatch;
    g_wallRoomBatch = {};
    int result = 0;
    g_applying = true;
    __try {
        FinishRoomBatch(batch);
        result = 1;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
    g_applying = false;
    return result;
}

int Apply(uint64_t lotId, const uint8_t* segment, const uint8_t* descriptor, int32_t operation) {
    auto lot = ResolveLot(lotId, segment);
    const int level = static_cast<int8_t>(segment[2]);
    if (!lot || !LotHasLevel(lot, level)) return 0;
    auto geometry = Read<uint8_t*>(lot + kLotGeometryOffset);
    if (!geometry) return 0;
    auto tiles = Read<uint8_t*>(lot + kLotTileManagerOffset);
    const bool batched = g_wallRoomBatch.lot != nullptr;
    if (batched && g_wallRoomBatch.lot != lot) return 0;

    if (operation < Dispatch || operation > RemoveWall) return 0;
    alignas(16) uint8_t materials[128]{};
    alignas(16) uint8_t finish[64]{};
    if (operation == Dispatch) {
        const auto resources = Read<void*>(g_image + kResourceManagerRva);
        if (!descriptor || !resources || !Address<ResourceExists>(kResourceExistsRva)(resources, descriptor, 1))
            return 0;
        Address<InitMaterials>(kInitMaterialsRva)(materials);
        Address<InitMaterials>(kInitFinishRva)(finish);
    }
    // Match native wall undo/redo: flush partitions before recalculating affected lot tiles.
    WallRoomBatch local{lot, geometry, tiles, false, false};
    auto& batch = batched ? g_wallRoomBatch : local;
    if (!batched) BeginRoomBatch(batch);
    batch.changed = true;
    batch.refreshAboveBasement |= level >= -1;
    __try {
        switch (operation) {
            case Dispatch: g_dispatch(lot, descriptor, segment, materials, finish); break;
            case Remove: g_remove(lot, segment); break;
            case RemoveSpecial: g_removeSpecial(geometry, segment); break;
            case RemoveWall: g_removeWall(lot, segment); break;
        }
    } __finally {
        if (!batched) FinishRoomBatch(batch);
    }
    return 1;
}
}

extern "C" int __cdecl TS3BuildWallsStart() {
    AcquireSRWLockExclusive(&g_startLock);
    if (!g_started.load(std::memory_order_acquire))
        g_started.store(StartHooks(), std::memory_order_release);
    const bool started = g_started.load(std::memory_order_acquire);
    ReleaseSRWLockExclusive(&g_startLock);
    return started ? 1 : 0;
}

extern "C" int __cdecl TS3BuildWallsPoll(uint64_t* lotId, uint8_t* segment, uint8_t* descriptor,
    int32_t* operation) {
    if (!lotId || !segment || !descriptor || !operation) return 0;
    AcquireSRWLockExclusive(&g_queueLock);
    if (g_overflow) {
        g_overflow = false;
        ReleaseSRWLockExclusive(&g_queueLock);
        return -1;
    }
    if (g_count == 0) {
        ReleaseSRWLockExclusive(&g_queueLock);
        return 0;
    }
    const WallEdit edit = g_edits[g_head];
    g_head = (g_head + 1) % g_edits.size();
    --g_count;
    ReleaseSRWLockExclusive(&g_queueLock);
    *lotId = edit.lotId;
    *operation = edit.operation;
    std::memcpy(segment, edit.segment, kSegmentSize);
    std::memcpy(descriptor, edit.descriptor, kDescriptorSize);
    return 1;
}

extern "C" int __cdecl TS3BuildWallsApply(uint64_t lotId, const uint8_t* segment,
    const uint8_t* descriptor, int32_t operation) {
    if (!OnSimulationThread() || g_applying || !lotId || !segment) return 0;
    int result = 0;
    g_applying = true;
    __try {
        result = Apply(lotId, segment, descriptor, operation);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        result = 0;
    }
    g_applying = false;
    return result;
}

extern "C" int __cdecl TS3BuildWallsExists(uint64_t lotId, const int8_t* coordinates) {
    if (!OnSimulationThread() || !lotId || !coordinates) return -1;
    __try {
        const auto segment = reinterpret_cast<const uint8_t*>(coordinates);
        const auto lot = ResolveLot(lotId, segment);
        if (!lot) return -1;
        if (!LotHasLevel(lot, static_cast<int8_t>(segment[2]))) return 0;
        const auto geometry = Read<const uint8_t*>(lot + kLotGeometryOffset);
        const auto graph = geometry ? Read<void*>(geometry + kWallGraphOffset) : nullptr;
        if (!graph) return -1;
        return Address<FindEdge>(kFindEdgeRva)(graph, segment) ? 1 : 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

int StartBuildFloor();
int PollBuildFloor(uint64_t* lot, uint8_t* coordinates, uint32_t* before);
int DispatchBuildFloor(uint32_t command, void* nativeLot, const uint8_t* coords, uint32_t* words);
int DispatchBuildTerrain(uint32_t command, void* nativeLot, int kind, const uint8_t* coords, uint32_t* words);
int DispatchBuildTerrainPaint(uint32_t command, void* nativeLot, const uint8_t* coords, uint32_t* words);
int StartBuildPoolCapture();
int PollBuildPoolCapture(uint64_t* lot);
int PollBuildStructureTile(uint64_t* lot, uint8_t* coordinates, uint32_t* words);
int StartBuildElevation();
int StartBuildBasement();
int PollBuildBasement(uint32_t* words);
int DispatchBuildBasement(uint32_t command, uint8_t* lot, const uint8_t* point, uint32_t* words);
int RefreshBuildFoundationAfterSlab(uint8_t* lot, const uint8_t* point);
bool HasBuildBasementRouting(uint8_t* lot, int level);
int ConfigureBuildBasementView(uint64_t lot, int level);
bool CanRefreshBuildPoolRouting(uint8_t* lot, const uint8_t* points, int level);
int PollBuildElevation(uint32_t* words);
int DispatchBuildElevation(uint32_t command, uint8_t* lot, const uint8_t* point, uint32_t* words);
int DispatchBuildStructureTile(uint32_t command, void* nativeLot, const uint8_t* coordinates, uint32_t* words);
int DispatchFloorRecipe(uint32_t command, const uint8_t* coords, uint32_t* words);
int CommitBuildWallOpening(uint64_t objectId, uint64_t lotId, int32_t kind);
int CommitBuildObjectPlacement(uint64_t objectId, uint64_t lotId, int32_t level, uint32_t* flags);
int DispatchBuildCatalogSelection(int32_t kind, uint32_t* words);
int DispatchBuildFireplace(uint32_t command, uint64_t lotId, int32_t kind, uint32_t* words);
bool RefreshBuildWallRouting(uint8_t* lot, int32_t level);
int StartBuildWallpaper();
int PollBuildWallpaper(uint64_t* lot, uint8_t* segment, uint32_t* before);
int DispatchBuildWallpaper(uint32_t command, void* nativeLot, const uint8_t* segment, uint32_t* words);
int DispatchBuildRoof(uint32_t command, void* nativeLot, const uint8_t* coords, uint32_t* words);
int DispatchBuildStairs(uint32_t command, uint8_t* lot, const uint8_t* coords, uint32_t* words);

void DispatchBuildWalls(volatile unsigned char* ring, uint32_t low, uint32_t high) {
    auto request = ring + 9400;
    auto state = reinterpret_cast<volatile LONG*>(request);
    if (*state != 0x314C4157 || Read<uint32_t>(const_cast<const uint8_t*>(request + 8)) != low ||
        Read<uint32_t>(const_cast<const uint8_t*>(request + 12)) != high) return;
    if (InterlockedCompareExchange(state, 0, 0x314C4157) != 0x314C4157) return;
    auto data = const_cast<uint8_t*>(request);
    auto kind = reinterpret_cast<int32_t*>(data + 20);
    auto lot = reinterpret_cast<uint64_t*>(data + 24);
    auto points = data + 32;
    auto descriptor = data + 40;
    int result = 0;
    const auto command = Read<uint32_t>(data + 4);
    switch (command) {
        case 1: result = TS3BuildWallsStart(); break;
        case 2: result = TS3BuildWallsPoll(lot, points, descriptor, kind); break;
        case 3: result = TS3BuildWallsApply(*lot, points, descriptor, *kind); break;
        case 4: result = TS3BuildWallsExists(*lot, reinterpret_cast<const int8_t*>(points)); break;
        case 35: if (*lot) result = StartWallRoomBatch(*lot); break;
        case 36: if (*lot) result = EndWallRoomBatch(*lot); break;
        case 37:
            if (OnSimulationThread() && *lot && !g_wallRoomBatch.lot) {
                __try {
                    const auto nativeLot = FindBuildLot(*lot);
                    if (nativeLot && EnsureBuildLotLevel(nativeLot, *kind)) result = 1;
                } __except (EXCEPTION_EXECUTE_HANDLER) {
                }
            }
            break;
        case 5: if (OnSimulationThread()) result = StartBuildFloor(); break;
        case 6: if (OnSimulationThread()) result = PollBuildFloor(lot, points, reinterpret_cast<uint32_t*>(descriptor)); break;
        case 17: if (OnSimulationThread()) result = StartBuildPoolCapture(); break;
        case 18: if (OnSimulationThread()) result = PollBuildPoolCapture(lot); break;
        case 39:
            if (OnSimulationThread()) {
                std::memset(descriptor, 0, 20 * sizeof(uint32_t));
                result = PollBuildStructureTile(lot, points, reinterpret_cast<uint32_t*>(descriptor));
            }
            break;
        case 40: case 41: case 42: case 43:
            if (OnSimulationThread() && *lot && *kind == 7) {
                const auto nativeLot = FindBuildLot(*lot);
                if (command == 40) std::memset(descriptor, 0, 20 * sizeof(uint32_t));
                if (nativeLot) result = DispatchBuildStructureTile(command, nativeLot, points,
                    reinterpret_cast<uint32_t*>(descriptor));
            }
            break;
        case 19: case 20: case 21: case 22: case 23:
            if (OnSimulationThread()) result = DispatchFloorRecipe(command, points, reinterpret_cast<uint32_t*>(descriptor));
            break;
        case 24:
            if (OnSimulationThread()) result = CommitBuildWallOpening(Read<uint64_t>(descriptor), *lot, *kind);
            break;
        case 44: case 45: case 46:
            if (OnSimulationThread()) result = DispatchBuildFireplace(command, *lot, *kind, reinterpret_cast<uint32_t*>(descriptor));
            break;
        case 47: if (OnSimulationThread()) result = StartBuildElevation(); break;
        case 48:
            if (OnSimulationThread()) result = PollBuildElevation(reinterpret_cast<uint32_t*>(descriptor));
            break;
        case 49: case 50: case 51: case 52:
            if (OnSimulationThread() && *lot && *kind == 8) {
                const auto nativeLot = FindBuildLot(*lot);
                if (nativeLot)
                    result = DispatchBuildElevation(command, nativeLot, points, reinterpret_cast<uint32_t*>(descriptor));
            }
            break;
        case 53: case 54: case 55: case 56:
            if (OnSimulationThread() && *lot && *kind == 9) {
                const auto nativeLot = FindBuildLot(*lot);
                if (nativeLot)
                    result = DispatchBuildElevation(command, nativeLot, points, reinterpret_cast<uint32_t*>(descriptor));
            }
            break;
        case 57: if (OnSimulationThread()) result = StartBuildBasement(); break;
        case 58:
            if (OnSimulationThread()) result = PollBuildBasement(reinterpret_cast<uint32_t*>(descriptor));
            break;
        case 59: case 60: case 61: case 62:
            if (OnSimulationThread() && *lot && *kind == 10) {
                const auto nativeLot = FindBuildLot(*lot);
                if (nativeLot)
                    result = DispatchBuildBasement(command, nativeLot, points, reinterpret_cast<uint32_t*>(descriptor));
            }
            break;
        case 63:
            if (OnSimulationThread() && *lot && *kind == 7) {
                __try {
                    const auto nativeLot = FindBuildLot(*lot);
                    if (nativeLot) result = RefreshBuildFoundationAfterSlab(nativeLot, points);
                } __except (EXCEPTION_EXECUTE_HANDLER) {
                    result = -1;
                }
            }
            break;
        case 64:
            if (OnSimulationThread()) result = CommitBuildObjectPlacement(Read<uint64_t>(descriptor), *lot, *kind,
                reinterpret_cast<uint32_t*>(descriptor));
            break;
        case 65: case 66: case 70:
            if (OnSimulationThread() && *lot && *kind == 11) {
                const auto nativeLot = FindBuildLot(*lot);
                if (nativeLot) result = DispatchBuildStairs(command, nativeLot, points,
                    reinterpret_cast<uint32_t*>(descriptor));
            }
            break;
        case 67: case 68:
            if (OnSimulationThread() && *lot && *kind == 12) {
                const auto nativeLot = FindBuildLot(*lot);
                if (nativeLot) result = DispatchBuildStairs(command, nativeLot, points,
                    reinterpret_cast<uint32_t*>(descriptor));
            }
            break;
        case 69:
            if (OnSimulationThread()) result = DispatchBuildCatalogSelection(*kind, reinterpret_cast<uint32_t*>(descriptor));
            break;
        case 25: if (OnSimulationThread()) result = StartBuildWallpaper(); break;
        case 71:
            if (OnSimulationThread()) result = ConfigureBuildBasementView(*lot, *kind);
            break;
        case 34:
            if (OnSimulationThread() && *lot) {
                __try {
                    const auto nativeLot = FindBuildLot(*lot);
                    if (nativeLot && LotHasLevel(nativeLot, *kind)) {
                        uint32_t mask = 0;
                        const bool poolRouting = *kind < 0 && Read<uint32_t>(descriptor) == 7;
                        if (*kind < 0) {
                            if (poolRouting) {
                                if (!CanRefreshBuildPoolRouting(nativeLot, points, *kind)) break;
                            } else if (static_cast<int8_t>(points[2]) != *kind ||
                                DispatchBuildBasement(59, nativeLot, points, &mask) != 1 || !mask) break;
                        }
                        if (RefreshBuildWallRouting(nativeLot, *kind) &&
                            (*kind >= 0 || HasBuildBasementRouting(nativeLot, *kind))) result = 1;
                        else if (poolRouting) result = -2;
                    }
                } __except (EXCEPTION_EXECUTE_HANDLER) {
                    result = -1;
                }
            }
            break;
        case 26:
            if (OnSimulationThread()) {
                std::memset(descriptor, 0, 20 * sizeof(uint32_t));
                result = PollBuildWallpaper(lot, points, reinterpret_cast<uint32_t*>(descriptor));
            }
            break;
        case 27: case 28: case 29: case 30: case 31: case 32: case 33: case 38:
        case 7: case 8: case 9: case 10: case 11: case 12: case 13: case 15: case 16:
            if (OnSimulationThread() && *lot) {
                if (command == 7 || command == 27) std::memset(descriptor, 0, 20 * sizeof(uint32_t));
                const auto manager = Read<void*>(g_image + kLotManagerRva);
                auto nativeLot = manager ? Address<FindLot>(kFindLotRva)(manager, static_cast<uint32_t>(*lot),
                    static_cast<uint32_t>(*lot >> 32), nullptr) : nullptr;
                if (nativeLot && *kind == 1 && (command == 7 || command == 8))
                    result = DispatchBuildFloor(command, nativeLot, points, reinterpret_cast<uint32_t*>(descriptor));
                if (nativeLot && (*kind == 2 || *kind == 3))
                    result = DispatchBuildTerrain(command, nativeLot, *kind, points, reinterpret_cast<uint32_t*>(descriptor));
                if (nativeLot && *kind == 4)
                    result = DispatchBuildTerrainPaint(command, nativeLot, points, reinterpret_cast<uint32_t*>(descriptor));
                if (nativeLot && *kind == 5 && (command == 27 || command == 28))
                    result = DispatchBuildWallpaper(command, nativeLot, points, reinterpret_cast<uint32_t*>(descriptor));
                if (nativeLot && *kind == 6 && command >= 29 && command <= 33)
                    result = DispatchBuildRoof(command, nativeLot, points, reinterpret_cast<uint32_t*>(descriptor));
                if (nativeLot && *kind == 1 && command == 38)
                    result = EnsureBuildLotLevel(nativeLot, static_cast<int8_t>(points[2])) ? 1 : 0;
            }
            break;
    }
    *reinterpret_cast<int32_t*>(data + 16) = result;
    InterlockedExchange(state, 2);
}
