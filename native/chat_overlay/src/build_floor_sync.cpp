#include <Windows.h>
#include <MinHook.h>
#include <array>
#include <atomic>
#include <cstdint>
#include <cstring>

bool PrepareFloorRecipe(void* nativeLot, uint32_t* descriptor);

namespace {
constexpr uintptr_t kMutateRva = 0x9228f0;
constexpr uintptr_t kGetPatternRva = 0x6914a0;
constexpr uintptr_t kGetRotationRva = 0x68e340;
constexpr uintptr_t kBeginFloorUpdateRva = 0x68c700;
constexpr uintptr_t kFinishFloorUpdateRva = 0x6935f0;
constexpr uintptr_t kInvalidateLotRva = 0x6b22b0;
constexpr uintptr_t kSimulationThreadRva = 0xdd8a8c;
constexpr size_t kLotIdOffset = 0x48;
constexpr size_t kFloorManagerOffset = 0x290;
constexpr size_t kLotGeometryOffset = 0x298;
constexpr size_t kUndoLotOffset = 0x50;
constexpr size_t kUndoPreviewOffset = 0x55;
constexpr size_t kPatternWords = 16;
constexpr size_t kPayloadWords = 20;
constexpr uint32_t kFloorRecipeType = 0x044ae110;

using Tile = std::array<uint8_t, 4>;
using Payload = std::array<uint32_t, kPayloadWords>;
using GetPattern = void(__thiscall*)(void*, const uint8_t*, uint32_t*);
using GetRotation = uint8_t(__thiscall*)(void*, const uint8_t*);
using Mutate = void(__thiscall*)(void*, const uint8_t*, const uint32_t*, uint32_t);
using FloorUpdate = void(__thiscall*)(void*);
using InvalidateLot = void(__thiscall*)(void*, bool, bool);

struct Edit {
    uint64_t lotId;
    Tile coordinates;
    Payload before;
};

uint8_t* g_image = nullptr;
Mutate g_mutate = nullptr;
std::atomic<bool> g_started{false};
SRWLOCK g_startLock = SRWLOCK_INIT;
SRWLOCK g_queueLock = SRWLOCK_INIT;
std::array<Edit, 16384> g_queue{};
size_t g_head = 0;
size_t g_count = 0;
bool g_overflow = false;
thread_local bool g_applying = false;

template<typename Value>
Value Read(const uint8_t* address) {
    Value value;
    std::memcpy(&value, address, sizeof(value));
    return value;
}

template<typename Function>
Function At(uintptr_t rva) {
    return reinterpret_cast<Function>(g_image + rva);
}

bool OnSimulationThread() {
    return g_started.load(std::memory_order_acquire) &&
        Read<DWORD>(g_image + kSimulationThreadRva) == GetCurrentThreadId();
}

bool InsideLot(const uint8_t* lot, const uint8_t* tile) {
    const int x = static_cast<int8_t>(tile[0]);
    const int z = static_cast<int8_t>(tile[1]);
    const int level = static_cast<int8_t>(tile[2]);
    return x >= 0 && z >= 0 &&
        x < Read<int32_t>(lot + 0x174) && z < Read<int32_t>(lot + 0x178) &&
        level >= Read<int32_t>(lot + 0x17c) && level <= Read<int32_t>(lot + 0x180);
}

Tile ToNativeTile(const uint8_t* coordinates) {
    const uint8_t part = coordinates[3];
    return {coordinates[0], coordinates[1], coordinates[2],
        static_cast<uint8_t>((1U << (part & 3U)) | ((part & 4U) ? 0x10 : 0))};
}

Payload ReadFloor(void* manager, const Tile& tile) {
    Payload result{};
    At<GetPattern>(kGetPatternRva)(manager, tile.data(), result.data());
    result[kPatternWords] = At<GetRotation>(kGetRotationRva)(manager, tile.data()) & 3U;
    return result;
}

void Publish(const Edit& edit) {
    AcquireSRWLockExclusive(&g_queueLock);
    if (g_count == g_queue.size()) {
        g_overflow = true;
        g_count = 0;
    }
    if (!g_overflow) {
        g_queue[(g_head + g_count) % g_queue.size()] = edit;
        ++g_count;
    }
    ReleaseSRWLockExclusive(&g_queueLock);
}

bool ReadBefore(uint8_t* undo, const uint8_t* tile, Edit* edits) {
    __try {
        if (undo[kUndoPreviewOffset]) return false;
        const auto lot = Read<uint8_t*>(undo + kUndoLotOffset);
        if (!lot || !InsideLot(lot, tile)) return false;
        const auto manager = Read<void*>(lot + kFloorManagerOffset);
        const auto lotId = Read<uint64_t>(lot + kLotIdOffset);
        if (!manager || !lotId) return false;
        const uint8_t layer = tile[3] & 0x10 ? 4 : 0;
        for (uint8_t part = 0; part < 4; ++part) {
            if ((tile[3] & (1U << part)) == 0) continue;
            Edit& edit = edits[part];
            edit.lotId = lotId;
            edit.coordinates = {tile[0], tile[1], tile[2], static_cast<uint8_t>(layer + part)};
            edit.before = ReadFloor(manager, ToNativeTile(edit.coordinates.data()));
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void PublishChanges(uint8_t* undo, const Edit* edits) {
    __try {
        const auto lot = Read<uint8_t*>(undo + kUndoLotOffset);
        const auto manager = Read<void*>(lot + kFloorManagerOffset);
        for (size_t part = 0; part < 4; ++part) {
            const Edit& edit = edits[part];
            if (edit.lotId && ReadFloor(manager, ToNativeTile(edit.coordinates.data())) != edit.before)
                Publish(edit);
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return;
    }
}

void __fastcall HookMutate(uint8_t* undo, void*, const uint8_t* tile,
    const uint32_t* pattern, uint32_t rotation) {
    // The game uses this method for initial changes, undo, redo, and previews.
    // ReadBefore filters the preview path before accessing lot state.
    Edit edits[4]{};
    const bool capture = !g_applying && g_started.load(std::memory_order_acquire) && undo && tile &&
        ReadBefore(undo, tile, edits);
    g_mutate(undo, tile, pattern, rotation);
    if (capture) PublishChanges(undo, edits);
}

bool StartHooks() {
    g_image = reinterpret_cast<uint8_t*>(GetModuleHandleW(nullptr));
    if (!g_image) return false;
    const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(g_image);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0 || dos->e_lfanew > 4096)
        return false;
    const auto nt = reinterpret_cast<const IMAGE_NT_HEADERS32*>(g_image + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->FileHeader.Machine != IMAGE_FILE_MACHINE_I386 ||
        nt->FileHeader.TimeDateStamp != 0x52dec247 || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR32_MAGIC ||
        nt->OptionalHeader.SizeOfImage != 0xe5a000 || nt->OptionalHeader.CheckSum != 0xddcb9f)
        return false;
    constexpr uint8_t mutateSignature[] = {0x83, 0xec, 0x1c, 0x53, 0x55, 0x56, 0x57, 0x8b, 0xf9};
    constexpr uint8_t patternSignature[] = {0x8b, 0x44, 0x24, 0x08, 0x56, 0x8b, 0xf1};
    constexpr uint8_t rotationSignature[] = {0x8b, 0x44, 0x24, 0x04, 0x0f, 0xbe, 0x50, 0x02};
    constexpr uint8_t beginUpdateSignature[] = {0x83, 0x81, 0x78, 0x01, 0x00, 0x00, 0x01, 0xc3};
    constexpr uint8_t finishUpdateSignature[] = {0x8b, 0x81, 0x78, 0x01, 0x00, 0x00, 0x85, 0xc0};
    constexpr uint8_t invalidateLotSignature[] = {0x8a, 0x44, 0x24, 0x04, 0x84, 0xc0, 0x56, 0x8b, 0xf1};
    if (std::memcmp(g_image + kMutateRva, mutateSignature, sizeof(mutateSignature)) != 0 ||
        std::memcmp(g_image + kGetPatternRva, patternSignature, sizeof(patternSignature)) != 0 ||
        std::memcmp(g_image + kGetRotationRva, rotationSignature, sizeof(rotationSignature)) != 0 ||
        std::memcmp(g_image + kBeginFloorUpdateRva, beginUpdateSignature, sizeof(beginUpdateSignature)) != 0 ||
        std::memcmp(g_image + kFinishFloorUpdateRva, finishUpdateSignature, sizeof(finishUpdateSignature)) != 0 ||
        std::memcmp(g_image + kInvalidateLotRva, invalidateLotSignature, sizeof(invalidateLotSignature)) != 0)
        return false;
    void* target = g_image + kMutateRva;
    if (MH_CreateHook(target, reinterpret_cast<void*>(&HookMutate), reinterpret_cast<void**>(&g_mutate)) != MH_OK)
        return false;
    if (MH_EnableHook(target) == MH_OK) return true;
    MH_RemoveHook(target);
    g_mutate = nullptr;
    return false;
}

void CommitFloor(uint8_t* lot, void* manager, const Tile& tile, const Payload& pattern) {
    // The committed branch of the native floor operation reads only these two
    // fields. Its normal tool-level commit brackets the writes and marks the lot
    // dirty before releasing the floor manager to rebuild pending tiles.
    alignas(16) uint8_t context[0x78]{};
    std::memcpy(context + kUndoLotOffset, &lot, sizeof(lot));
    At<FloorUpdate>(kBeginFloorUpdateRva)(manager);
    __try {
        g_mutate(context, tile.data(), pattern.data(), pattern[kPatternWords]);
        At<InvalidateLot>(kInvalidateLotRva)(lot, true, static_cast<int8_t>(tile[2]) > -2);
    } __finally {
        At<FloorUpdate>(kFinishFloorUpdateRva)(manager);
    }
}

int Dispatch(uint32_t command, uint8_t* lot, const uint8_t* coordinates, uint32_t* words) {
    if (coordinates[3] > 7 || !InsideLot(lot, coordinates)) return 0;
    const auto manager = Read<void*>(lot + kFloorManagerOffset);
    if (!manager) return 0;
    const Tile tile = ToNativeTile(coordinates);
    if (command == 7) {
        const Payload current = ReadFloor(manager, tile);
        std::memcpy(words, current.data(), sizeof(current));
        return 1;
    }
    if (command != 8 || words[16] > 3 || words[17] || words[18] || words[19] ||
        !Read<void*>(lot + kLotGeometryOffset)) return 0;
    alignas(16) Payload requested{};
    std::memcpy(requested.data(), words, sizeof(requested));
    if (requested[14] == kFloorRecipeType) {
        bool canonical = true;
        for (size_t word = 4; word < 12; ++word) canonical &= requested[word] == 0;
        if (canonical && !PrepareFloorRecipe(lot, requested.data())) return 0;
    }
    if (ReadFloor(manager, tile) == requested) return 1;

    CommitFloor(lot, manager, tile, requested);
    return ReadFloor(manager, tile) == requested ? 1 : 0;
}
}

int StartBuildFloor() {
    AcquireSRWLockExclusive(&g_startLock);
    if (!g_started.load(std::memory_order_acquire))
        g_started.store(StartHooks(), std::memory_order_release);
    const bool started = g_started.load(std::memory_order_acquire);
    ReleaseSRWLockExclusive(&g_startLock);
    return started ? 1 : 0;
}

int PollBuildFloor(uint64_t* lot, uint8_t* coords, uint32_t* before) {
    if (!lot || !coords || !before) return 0;
    AcquireSRWLockExclusive(&g_queueLock);
    if (g_overflow) {
        g_overflow = false;
        ReleaseSRWLockExclusive(&g_queueLock);
        return -1;
    }
    if (!g_count) {
        ReleaseSRWLockExclusive(&g_queueLock);
        return 0;
    }
    const Edit edit = g_queue[g_head];
    g_head = (g_head + 1) % g_queue.size();
    --g_count;
    ReleaseSRWLockExclusive(&g_queueLock);
    *lot = edit.lotId;
    std::memcpy(coords, edit.coordinates.data(), sizeof(edit.coordinates));
    std::memcpy(before, edit.before.data(), sizeof(edit.before));
    return 1;
}

int DispatchBuildFloor(uint32_t command, void* nativeLot, const uint8_t* coords, uint32_t* words) {
    if (!OnSimulationThread() || g_applying || !nativeLot || !coords || !words) return 0;
    int result = 0;
    g_applying = true;
    __try {
        result = Dispatch(command, static_cast<uint8_t*>(nativeLot), coords, words);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        result = 0;
    }
    g_applying = false;
    return result;
}
