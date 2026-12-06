#include <Windows.h>
#include <MinHook.h>
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <intrin.h>

namespace {
constexpr uintptr_t kSetElevationRva = 0x694ab0;
constexpr uintptr_t kBeginObjectUpdateRva = 0x68c710;
constexpr uintptr_t kEndObjectUpdateRva = 0x690820;
constexpr uintptr_t kFinishLotRva = 0x6b22b0;
constexpr uintptr_t kSimulationThreadRva = 0xdd8a8c;
constexpr uintptr_t kElevationApplyReturnRva = 0x922014;
constexpr uintptr_t kElevationUndoReturnRva = 0x921346;
constexpr int kMaximumLevel = 5;
constexpr int kMinimumLevel = -7;
constexpr uint32_t kRead = 49, kWrite = 50, kFinish = 51, kBegin = 52;
constexpr uint32_t kDepthRead = 53, kDepthWrite = 54, kDepthBegin = 55, kDepthFinish = 56;
using Point = std::array<uint8_t, 4>;
using SetElevation = void(__thiscall*)(uint8_t*, float, const uint8_t*, bool);
using FloorUpdate = void(__thiscall*)(uint8_t*);
using FinishLot = void(__thiscall*)(uint8_t*, bool, bool);

struct Edit {
    uint64_t lot;
    Point point;
    uint32_t before;
};

struct Batch {
    uint8_t* lot;
    uint8_t* floor;
    bool changed;
    bool depth;
};

uint8_t* g_image = nullptr;
SetElevation g_set = nullptr;
std::atomic<bool> g_started{false};
SRWLOCK g_lock = SRWLOCK_INIT;
std::array<Edit, 32768> g_edits{};
size_t g_head = 0, g_count = 0;
bool g_overflow = false;
thread_local Batch g_batch{};

template<typename T>
T Read(const uint8_t* source) {
    T value;
    std::memcpy(&value, source, sizeof(value));
    return value;
}

template<typename Function>
Function At(uintptr_t rva) {
    return reinterpret_cast<Function>(g_image + rva);
}

template<size_t N>
bool Signature(uintptr_t rva, const uint8_t (&expected)[N]) {
    return std::memcmp(g_image + rva, expected, N) == 0;
}

bool SimThread() {
    return g_started.load(std::memory_order_acquire) &&
        Read<DWORD>(g_image + kSimulationThreadRva) == GetCurrentThreadId();
}

bool ReadVertex(const uint8_t* lot, const uint8_t* floor, const uint8_t* point, uint32_t& words) {
    const int x = point[0], z = point[1], level = static_cast<int8_t>(point[2]);
    const int firstLevel = Read<int>(floor + 0x10);
    if (x > 127 || z > 127 || level < kMinimumLevel || level > kMaximumLevel ||
        x > Read<int>(lot + 0x174) || z > Read<int>(lot + 0x178) ||
        firstLevel < kMinimumLevel || level < firstLevel || level > Read<int>(floor + 0x14)) return false;
    const auto grid = Read<const uint8_t*>(floor + 0x24);
    if (!grid) return false;
    const int width = Read<int>(grid + 4), depth = Read<int>(grid + 8);
    if (width <= x || depth <= z || width > 256 || depth > 256) return false;
    const auto values = Read<const uint8_t*>(grid + 0x10);
    if (!values) return false;
    const size_t offset = (static_cast<size_t>(level - firstLevel) * width + x) * depth + z;
    words = Read<uint32_t>(values + offset * sizeof(float));
    // Stock SetElevation uses a numeric comparison, including the two zero encodings.
    if (words == 0x80000000) words = 0;
    return true;
}

bool ReadBefore(uint8_t* floor, const uint8_t* point, Edit& edit) {
    __try {
        const auto lot = Read<uint8_t*>(floor + 4);
        if (!lot || !ReadVertex(lot, floor, point, edit.before)) return false;
        edit.lot = Read<uint64_t>(lot + 0x48);
        edit.point = {point[0], point[1], point[2], 0};
        return edit.lot != 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void __fastcall HookSet(uint8_t* floor, void*, float value, const uint8_t* point, bool water) {
    Edit edit{};
    const auto caller = reinterpret_cast<uintptr_t>(_ReturnAddress()) - reinterpret_cast<uintptr_t>(g_image);
    // Keep lower-level edits from the stock undoable elevation path. Routine
    // terrain updates use other callers of this same grid setter.
    const bool capture = SimThread() && floor && point &&
        (static_cast<int8_t>(point[2]) > 0 || caller == kElevationApplyReturnRva || caller == kElevationUndoReturnRva) &&
        ReadBefore(floor, point, edit);
    g_set(floor, value, point, water);
    if (!capture || edit.before == Read<uint32_t>(reinterpret_cast<const uint8_t*>(&value))) return;
    AcquireSRWLockExclusive(&g_lock);
    if (g_count == g_edits.size()) {
        g_count = 0;
        g_overflow = true;
    }
    if (!g_overflow) {
        g_edits[(g_head + g_count) % g_edits.size()] = edit;
        ++g_count;
    }
    ReleaseSRWLockExclusive(&g_lock);
}

int Dispatch(uint32_t command, uint8_t* lot, const uint8_t* point, uint32_t* words) {
    if (!SimThread() || !lot) return 0;
    const bool depth = command >= kDepthRead && command <= kDepthFinish;
    if (command == kFinish || command == kDepthFinish) {
        if (g_batch.lot != lot || g_batch.depth != depth) return 0;
        const Batch batch = g_batch;
        g_batch = {};
        __try {
            At<FloorUpdate>(kEndObjectUpdateRva)(batch.floor);
        } __except (EXCEPTION_EXECUTE_HANDLER) {
            return -2;
        }
        // The stock elevation edit flushes object movement and marks the lot
        // dirty. The routing planner consumes the normal lot notification.
        __try {
            if (batch.changed) At<FinishLot>(kFinishLotRva)(lot, true, true);
        } __except (EXCEPTION_EXECUTE_HANDLER) {
            return -3;
        }
        return 1;
    }
    const auto floor = Read<uint8_t*>(lot + 0x290);
    if (!floor || Read<uint8_t*>(floor + 4) != lot) return 0;
    if (command == kBegin || command == kDepthBegin) {
        if (g_batch.lot) return 0;
        At<FloorUpdate>(kBeginObjectUpdateRva)(floor);
        g_batch = {lot, floor, false, depth};
        return 1;
    }
    if (!point || !words || point[3] != 0) return 0;
    const int level = static_cast<int8_t>(point[2]);
    if (depth != (level <= 0)) return 0;
    uint32_t before = 0;
    if (!ReadVertex(lot, floor, point, before)) return 0;
    if (command == kRead || command == kDepthRead) {
        words[0] = before;
        return 1;
    }
    if ((command != kWrite && command != kDepthWrite) ||
        g_batch.lot != lot || g_batch.floor != floor || g_batch.depth != depth) return 0;
    const float value = Read<float>(reinterpret_cast<const uint8_t*>(words));
    if (!std::isfinite(value) || std::abs(value) > 4096.0f) return 0;
    if (before == words[0]) return 1;
    g_batch.changed = true;
    // Ground vertices in the stock water-floor tool also update the terrain edge.
    g_set(floor, value, point, depth);
    uint32_t after = 0;
    return ReadVertex(lot, floor, point, after) && after == words[0] ? 1 : 0;
}
}

int StartBuildElevation() {
    if (g_started.load(std::memory_order_acquire)) return 1;
    g_image = reinterpret_cast<uint8_t*>(GetModuleHandleW(nullptr));
    if (!g_image) return 0;
    const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(g_image);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0 || dos->e_lfanew > 4096) return 0;
    const auto nt = reinterpret_cast<const IMAGE_NT_HEADERS32*>(g_image + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->FileHeader.Machine != IMAGE_FILE_MACHINE_I386 ||
        nt->FileHeader.TimeDateStamp != 0x52dec247 || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR32_MAGIC ||
        nt->OptionalHeader.SizeOfImage != 0xe5a000 || nt->OptionalHeader.CheckSum != 0xddcb9f ||
        Read<DWORD>(g_image + kSimulationThreadRva) != GetCurrentThreadId() ||
        !Signature(kSetElevationRva, {0x53, 0x55, 0x56, 0x57, 0x8b, 0x7c, 0x24, 0x18, 0x0f, 0xbe, 0x2f}) ||
        !Signature(kBeginObjectUpdateRva, {0x83, 0x81, 0x2c, 0x01, 0, 0, 1, 0xc3}) ||
        !Signature(kEndObjectUpdateRva, {0x8b, 0x81, 0x2c, 0x01, 0, 0, 0x85, 0xc0}) ||
        !Signature(kFinishLotRva, {0x8a, 0x44, 0x24, 4, 0x84, 0xc0, 0x56, 0x8b, 0xf1})) return 0;
    void* target = g_image + kSetElevationRva;
    if (MH_CreateHook(target, reinterpret_cast<void*>(&HookSet), reinterpret_cast<void**>(&g_set)) != MH_OK) return 0;
    if (MH_EnableHook(target) != MH_OK) {
        MH_RemoveHook(target);
        g_set = nullptr;
        return 0;
    }
    g_started.store(true, std::memory_order_release);
    return 1;
}

int PollBuildElevation(uint32_t* words) {
    if (!SimThread() || !words) return 0;
    AcquireSRWLockExclusive(&g_lock);
    if (g_overflow || !g_count) {
        const int result = g_overflow ? -1 : 0;
        g_overflow = false;
        ReleaseSRWLockExclusive(&g_lock);
        return result;
    }
    const size_t count = g_count < 128 ? g_count : 128;
    for (size_t i = 0; i < count; ++i) {
        const Edit& edit = g_edits[g_head];
        words[i * 4] = static_cast<uint32_t>(edit.lot);
        words[i * 4 + 1] = static_cast<uint32_t>(edit.lot >> 32);
        words[i * 4 + 2] = Read<uint32_t>(edit.point.data());
        words[i * 4 + 3] = edit.before;
        g_head = (g_head + 1) % g_edits.size();
    }
    g_count -= count;
    ReleaseSRWLockExclusive(&g_lock);
    return static_cast<int>(count);
}

int DispatchBuildElevation(uint32_t command, uint8_t* lot, const uint8_t* point, uint32_t* words) {
    __try {
        return Dispatch(command, lot, point, words);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}
