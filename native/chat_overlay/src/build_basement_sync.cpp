#include <Windows.h>
#include <MinHook.h>
#include <array>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <intrin.h>

namespace {
constexpr uintptr_t kSetMask = 0x6c5540;
constexpr uintptr_t kHasQuadrant = 0x6b83a0;
constexpr uintptr_t kPublish = 0x89d0f0;
constexpr uintptr_t kBeginGeometry = 0x7485e0;
constexpr uintptr_t kEndGeometry = 0x754b20;
constexpr uintptr_t kBeginTiles = 0x68c700;
constexpr uintptr_t kEndTiles = 0x6935f0;
constexpr uintptr_t kFinishLot = 0x6b22b0;
constexpr uintptr_t kSimThread = 0xdd8a8c;
constexpr uintptr_t kGetRoutingSystem = 0x436200;
constexpr uintptr_t kFindRoutingLevel = 0x22f8a0;
constexpr uintptr_t kWorldLots = 0xdecbc4;
constexpr uintptr_t kGetActiveLot = 0x85fb00;
constexpr uintptr_t kLotVisibilityCall = 0x6e1bdc;
constexpr uintptr_t kSetRenderedLot = 0x87d1c0;
constexpr uintptr_t kWorldRendererVtable = 0xc7a264;
constexpr uint32_t kRead = 59, kWrite = 60, kBegin = 61, kEnd = 62;

using SetMask = void(__thiscall*)(uint8_t*, const uint8_t*, bool);
using HasQuadrant = bool(__thiscall*)(uint8_t*, const uint8_t*, uint8_t);
using Publish = void(__cdecl*)(uint8_t*, bool);
using Refresh = void(__thiscall*)(uint8_t*);
using FinishLot = void(__thiscall*)(uint8_t*, bool, bool);
using GetRouting = uint8_t*(__cdecl*)();
using FindRoutingLevel = void*(__thiscall*)(uint8_t*, uint32_t, uint32_t, int, bool);
using GetActiveLot = uint64_t(__thiscall*)(const uint8_t*);
using SetRenderedLot = void(__thiscall*)(uint8_t*, uint32_t, uint32_t);
using Point = std::array<uint8_t, 4>;
struct Edit { uint64_t lot; Point point; uint32_t before; };
struct Batch { uint8_t* lot; uint8_t* geometry; uint8_t* floor; bool changed; };

uint8_t* g_image = nullptr;
SetMask g_set = nullptr;
std::atomic<bool> g_ready{false};
std::array<Edit, 32768> g_edits{};
size_t g_readIndex = 0, g_count = 0;
bool g_overflow = false;
thread_local Batch g_batch{};
GetActiveLot g_getActiveLot = nullptr;
std::atomic<const uint8_t*> g_viewManager{nullptr};
std::atomic<uint64_t> g_viewLot{0};
std::atomic<bool> g_viewBelowGround{false};
uintptr_t g_lotVisibilityReturn = 0;

template<typename T>
T Read(const uint8_t* address) {
    T result;
    std::memcpy(&result, address, sizeof(result));
    return result;
}

template<typename T> T At(uintptr_t address) { return reinterpret_cast<T>(g_image + address); }

uint8_t* WorldRenderer(const uint8_t* image, const uint8_t* world) {
    const auto renderer = Read<uint8_t*>(world + 0x16c);
    return renderer && Read<const uint8_t*>(renderer) == image + kWorldRendererVtable ? renderer : nullptr;
}

void SetRenderedView(const uint8_t* image, uint8_t* renderer, uint64_t lot) {
    reinterpret_cast<SetRenderedLot>(image + kSetRenderedLot)(
        renderer, static_cast<uint32_t>(lot), static_cast<uint32_t>(lot >> 32));
}

template<size_t N>
bool Signature(uintptr_t address, const uint8_t (&expected)[N]) {
    return std::memcmp(g_image + address, expected, N) == 0;
}

uint64_t __fastcall GetBasementViewLot(const uint8_t* manager, void*) {
    const uint64_t focused = g_viewLot.load(std::memory_order_acquire);
    // Only the stock lot-visibility pass may see the camera's replicated
    // basement as its view lot. Simulation and all other callers still see
    // the real active lot.
    if (focused && g_viewBelowGround.load(std::memory_order_acquire) &&
        reinterpret_cast<uintptr_t>(_ReturnAddress()) == g_lotVisibilityReturn &&
        manager == g_viewManager.load(std::memory_order_acquire) &&
        Read<uint64_t>(manager + 0x178) == focused)
        return focused;
    return g_getActiveLot(manager);
}

bool SimulationThread() {
    return g_ready.load(std::memory_order_acquire) && Read<DWORD>(g_image + kSimThread) == GetCurrentThreadId();
}

bool ValidPoint(const uint8_t* lot, const uint8_t* point) {
    const int level = static_cast<int8_t>(point[2]);
    return point[0] <= 127 && point[1] <= 127 && level >= -7 && level < 0 &&
        point[0] < Read<int>(lot + 0x174) && point[1] < Read<int>(lot + 0x178);
}

bool LevelAllocated(const uint8_t* lot, const uint8_t* point) {
    const int level = static_cast<int8_t>(point[2]);
    const auto layer = Read<const uint8_t*>(lot + 0x2a8);
    return layer && level >= Read<int>(lot + 0x17c) && -1 - level < Read<int>(layer + 0x0c);
}

uint32_t ReadMask(uint8_t* lot, const uint8_t* point) {
    if (!LevelAllocated(lot, point)) return 0;
    uint32_t mask = 0;
    for (uint8_t part = 0; part < 4; ++part)
        if (At<HasQuadrant>(kHasQuadrant)(lot, point, part)) mask |= 1u << part;
    return mask;
}

bool CaptureBefore(uint8_t* lot, const uint8_t* point, Edit& edit) {
    __try {
        if (!ValidPoint(lot, point)) return false;
        edit.lot = Read<uint64_t>(lot + 0x48);
        edit.point = {point[0], point[1], point[2], 0};
        edit.before = ReadMask(lot, edit.point.data());
        return edit.lot != 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void __fastcall HookMask(uint8_t* lot, void*, const uint8_t* point, bool add) {
    Edit edit{};
    const bool capture = SimulationThread() && lot && point && CaptureBefore(lot, point, edit);
    g_set(lot, point, add);
    if (!capture) return;
    const uint32_t affected = point[3] & 15u;
    if (edit.before == (add ? edit.before | affected : edit.before & ~affected)) return;
    if (g_count == g_edits.size()) {
        g_count = 0;
        g_overflow = true;
    }
    if (!g_overflow) {
        g_edits[(g_readIndex + g_count) % g_edits.size()] = edit;
        ++g_count;
    }
}

void CloseBatch(const Batch& batch) {
    __try {
        __try {
            At<Refresh>(kEndGeometry)(batch.geometry);
        } __finally {
            At<Refresh>(kEndTiles)(batch.floor);
        }
    } __finally {
        At<Publish>(kPublish)(batch.lot, false);
    }
    if (batch.changed) At<FinishLot>(kFinishLot)(batch.lot, true, true);
}

int Dispatch(uint32_t command, uint8_t* lot, const uint8_t* point, uint32_t* words) {
    if (!SimulationThread() || !lot) return 0;
    if (command == kEnd) {
        if (g_batch.lot != lot) return 0;
        const Batch batch = g_batch;
        g_batch = {};
        CloseBatch(batch);
        return 1;
    }
    if (command == kBegin) {
        if (g_batch.lot) return 0;
        Batch batch{lot, Read<uint8_t*>(lot + 0x298), Read<uint8_t*>(lot + 0x290), false};
        if (!batch.geometry || !batch.floor) return 0;
        At<Publish>(kPublish)(lot, true);
        bool startedGeometry = false;
        __try {
            At<Refresh>(kBeginGeometry)(batch.geometry);
            startedGeometry = true;
            At<Refresh>(kBeginTiles)(batch.floor);
        } __finally {
            if (AbnormalTermination()) {
                __try {
                    if (startedGeometry) At<Refresh>(kEndGeometry)(batch.geometry);
                } __finally {
                    At<Publish>(kPublish)(lot, false);
                }
            }
        }
        g_batch = batch;
        return 1;
    }
    if (!words || !point || point[3] != 0 || !ValidPoint(lot, point)) return 0;
    const uint32_t before = ReadMask(lot, point);
    if (command == kRead) {
        words[0] = before;
        return 1;
    }
    if (command != kWrite || g_batch.lot != lot || words[0] > 15) return 0;
    if (before == words[0]) return 1;
    if (!LevelAllocated(lot, point)) return 0;
    g_batch.changed = true;
    Point changed{point[0], point[1], point[2], static_cast<uint8_t>(before & ~words[0])};
    if (changed[3]) g_set(lot, changed.data(), false);
    changed[3] = static_cast<uint8_t>(words[0] & ~before);
    if (changed[3]) g_set(lot, changed.data(), true);
    return ReadMask(lot, point) == words[0] ? 1 : 0;
}
}

int StartBuildBasement() {
    if (g_ready.load(std::memory_order_acquire)) return 1;
    g_image = reinterpret_cast<uint8_t*>(GetModuleHandleW(nullptr));
    if (!g_image) return 0;
    const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(g_image);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0 || dos->e_lfanew > 4096) return 0;
    const auto nt = reinterpret_cast<const IMAGE_NT_HEADERS32*>(g_image + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->FileHeader.Machine != IMAGE_FILE_MACHINE_I386 ||
        nt->FileHeader.TimeDateStamp != 0x52dec247 || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR32_MAGIC ||
        nt->OptionalHeader.SizeOfImage != 0xe5a000 || nt->OptionalHeader.CheckSum != 0xddcb9f ||
        Read<DWORD>(g_image + kSimThread) != GetCurrentThreadId() ||
        !Signature(kSetMask, {0x51, 0x57, 0x8b, 0x7c, 0x24, 0x0c, 0x8a, 0x47, 0x02}) ||
        !Signature(kHasQuadrant, {0x53, 0x56, 0x8b, 0x74, 0x24, 0x0c, 0x8a, 0x5e, 0x02}) ||
        !Signature(kPublish, {0x53, 0x8b, 0x5c, 0x24, 0x08, 0x85, 0xdb}) ||
        !Signature(kBeginGeometry, {0x83, 0x81, 0x8c, 0x02, 0, 0, 1, 0xc3}) ||
        !Signature(kEndGeometry, {0x8b, 0x81, 0x8c, 0x02, 0, 0, 0x85, 0xc0}) ||
        !Signature(kBeginTiles, {0x83, 0x81, 0x78, 0x01, 0, 0, 1, 0xc3}) ||
        !Signature(kEndTiles, {0x8b, 0x81, 0x78, 0x01, 0, 0, 0x85, 0xc0}) ||
        !Signature(kFinishLot, {0x8a, 0x44, 0x24, 4, 0x84, 0xc0, 0x56, 0x8b, 0xf1})) return 0;
    void* target = g_image + kSetMask;
    if (MH_CreateHook(target, reinterpret_cast<void*>(&HookMask), reinterpret_cast<void**>(&g_set)) != MH_OK) return 0;
    if (MH_EnableHook(target) != MH_OK) {
        MH_RemoveHook(target);
        g_set = nullptr;
        return 0;
    }
    g_ready.store(true, std::memory_order_release);
    return 1;
}

int PollBuildBasement(uint32_t* words) {
    if (!SimulationThread() || !words) return 0;
    if (g_overflow) {
        g_overflow = false;
        return -1;
    }
    const size_t count = g_count < 128 ? g_count : 128;
    for (size_t i = 0; i < count; ++i) {
        const Edit& edit = g_edits[g_readIndex];
        words[4 * i] = static_cast<uint32_t>(edit.lot);
        words[4 * i + 1] = static_cast<uint32_t>(edit.lot >> 32);
        words[4 * i + 2] = Read<uint32_t>(edit.point.data());
        words[4 * i + 3] = edit.before;
        g_readIndex = (g_readIndex + 1) % g_edits.size();
    }
    g_count -= count;
    return static_cast<int>(count);
}

int DispatchBuildBasement(uint32_t command, uint8_t* lot, const uint8_t* point, uint32_t* words) {
    __try {
        return Dispatch(command, lot, point, words);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

bool HasBuildBasementRouting(uint8_t* lot, int level) {
    const auto image = reinterpret_cast<const uint8_t*>(GetModuleHandleW(nullptr));
    constexpr uint8_t getRoutingSignature[] = {0xa1, 0x28, 0x91, 0x1d, 0x01, 0xc3};
    constexpr uint8_t findLevelSignature[] = {0x8b, 0x44, 0x24, 0x08, 0x83, 0xec, 0x14, 0x53};
    if (!image || !lot || level >= 0 ||
        std::memcmp(image + kGetRoutingSystem, getRoutingSignature, sizeof(getRoutingSignature)) != 0 ||
        std::memcmp(image + kFindRoutingLevel, findLevelSignature, sizeof(findLevelSignature)) != 0 ||
        Read<DWORD>(image + kSimThread) != GetCurrentThreadId()) return false;
    const auto routing = reinterpret_cast<GetRouting>(image + kGetRoutingSystem)();
    const auto planner = routing && routing[0x974] ? Read<uint8_t*>(routing + 0x95c) : nullptr;
    return planner && reinterpret_cast<FindRoutingLevel>(image + kFindRoutingLevel)(planner, Read<uint32_t>(lot + 0x48),
        Read<uint32_t>(lot + 0x4c), level, false) != nullptr;
}

int ConfigureBuildBasementView(uint64_t lot, int level) {
    const auto image = reinterpret_cast<uint8_t*>(GetModuleHandleW(nullptr));
    if (!lot) {
        g_viewBelowGround.store(false, std::memory_order_release);
        const uint64_t previous = g_viewLot.exchange(0, std::memory_order_acq_rel);
        const auto previousWorld = g_viewManager.exchange(nullptr, std::memory_order_acq_rel);
        const auto world = image ? Read<const uint8_t*>(image + kWorldLots) : nullptr;
        if (previous && world && world == previousWorld) {
            const auto renderer = WorldRenderer(image, world);
            if (renderer && Read<uint64_t>(renderer + 0x48) == previous)
                SetRenderedView(image, renderer, Read<uint64_t>(world + 0x170));
        }
        return 1;
    }
    if (!image || level < -7 || level == 0 || level > 5 || Read<DWORD>(image + kSimThread) != GetCurrentThreadId())
        return 0;
    const auto manager = Read<const uint8_t*>(image + kWorldLots);
    if (!manager || Read<uint64_t>(manager + 0x178) != lot) return 0;
    const auto renderer = WorldRenderer(image, manager);
    if (!renderer) return 0;
    constexpr uint8_t setRenderedLot[] = {0x83, 0xec, 0x08, 0x53, 0x56, 0x57, 0x8b, 0xf1};
    if (std::memcmp(image + kSetRenderedLot, setRenderedLot, sizeof(setRenderedLot))) return -2;
    if (level < 0 && !g_getActiveLot) {
        constexpr uint8_t getter[] = {0x8b, 0x81, 0x70, 0x01, 0x00, 0x00, 0x8b, 0x91, 0x74, 0x01, 0x00, 0x00, 0xc3};
        constexpr uint8_t callsite[] = {0xe8, 0x1f, 0xdf, 0x17, 0x00, 0x8b, 0x4e, 0x18, 0x3b, 0x41, 0x48};
        if (std::memcmp(image + kGetActiveLot, getter, sizeof(getter)) ||
            std::memcmp(image + kLotVisibilityCall, callsite, sizeof(callsite))) return -2;
        void* target = image + kGetActiveLot;
        if (MH_CreateHook(target, reinterpret_cast<void*>(&GetBasementViewLot),
                          reinterpret_cast<void**>(&g_getActiveLot)) != MH_OK) return -2;
        g_lotVisibilityReturn = reinterpret_cast<uintptr_t>(image + kLotVisibilityCall + 5);
        if (MH_EnableHook(target) != MH_OK) {
            MH_RemoveHook(target);
            g_getActiveLot = nullptr;
            return -2;
        }
    }
    g_viewManager.store(manager, std::memory_order_release);
    g_viewLot.store(lot, std::memory_order_release);
    g_viewBelowGround.store(level < 0, std::memory_order_release);
    // Stock WorldRenderManager focus controls wall cutaway and the visibility
    // group of this lot independently of the simulation's actual ActiveLot.
    if (Read<uint64_t>(renderer + 0x48) != lot) SetRenderedView(image, renderer, lot);
    return 1;
}
