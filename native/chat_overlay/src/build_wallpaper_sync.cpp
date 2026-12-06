#include <Windows.h>
#include <MinHook.h>
#include <array>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <intrin.h>

namespace {
constexpr uintptr_t kGetRva = 0x74bce0;
constexpr uintptr_t kSetRva = 0x74eec0;
constexpr uintptr_t kWallpaperCommitReturnRva = 0x937d3f;
constexpr uintptr_t kWallpaperRestoreReturnRva = 0x937ef0;
constexpr uintptr_t kComposeRva = 0x3938a0;
constexpr uintptr_t kFindEdgeRva = 0x842c40;
constexpr uintptr_t kInvalidateLotRva = 0x6b22b0;
constexpr uintptr_t kResourceManagerRva = 0x0afd20;
constexpr size_t kLotIdOffset = 0x48;
constexpr size_t kLotGeometryOffset = 0x298;
constexpr size_t kGeometryLotOffset = 0x0c;
constexpr size_t kWallGraphOffset = 0x64;
constexpr uint32_t kRecipeType = 0x044ae110;

using Segment = std::array<uint8_t, 6>;
using Pattern = std::array<uint32_t, 16>;
using GetMaterial = void(__thiscall*)(void*, const uint8_t*, uint32_t*);
using SetMaterial = bool(__thiscall*)(void*, const uint32_t*, const uint8_t*);
using Compose = bool(__cdecl*)(uint32_t*);
using FindEdge = const void*(__thiscall*)(void*, const uint8_t*);
using InvalidateLot = void(__thiscall*)(void*, bool, bool);
using GetManager = void*(__cdecl*)();
using Lookup = bool(__thiscall*)(void*, const uint32_t*, void**, int, int, int, int);
using Release = void(__thiscall*)(void*);

struct Edit {
    uint64_t lotId;
    Segment segment;
    Pattern before;
};

struct Material {
    void* geometry;
    std::array<uint32_t, 4> key;
    std::array<uint32_t, 8> comps;
};

uint8_t* g_image = nullptr;
SetMaterial g_set = nullptr;
std::atomic<bool> g_started{false};
SRWLOCK g_queueLock = SRWLOCK_INIT;
std::array<Edit, 8192> g_queue{};
size_t g_head = 0;
size_t g_count = 0;
bool g_overflow = false;
std::array<Material, 128> g_materials{};
size_t g_nextMaterial = 0;

template<typename Fn>
Fn At(uintptr_t rva) {
    return reinterpret_cast<Fn>(g_image + rva);
}

template<typename T>
T Read(const uint8_t* source) {
    T value;
    std::memcpy(&value, source, sizeof(value));
    return value;
}

bool InsideLot(const uint8_t* lot, const uint8_t* segment) {
    const int level = static_cast<int8_t>(segment[2]);
    const int width = Read<int32_t>(lot + 0x174);
    const int depth = Read<int32_t>(lot + 0x178);
    return segment[0] <= 127 && segment[1] <= 127 && segment[3] <= 127 && segment[4] <= 127 &&
        segment[0] <= width && segment[3] <= width && segment[1] <= depth && segment[4] <= depth &&
        level >= Read<int32_t>(lot + 0x17c) && level <= Read<int32_t>(lot + 0x180) &&
        segment[2] == segment[5] && (segment[0] != segment[3] || segment[1] != segment[4]);
}

Pattern ReadPattern(void* geometry, const uint8_t* segment) {
    Pattern pattern{};
    At<GetMaterial>(kGetRva)(geometry, segment, pattern.data());
    return pattern;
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

bool ReadBefore(Edit& edit, uint8_t* geometry, const uint8_t* segment) {
    __try {
        const auto lot = Read<const uint8_t*>(geometry + kGeometryLotOffset);
        if (!lot || !InsideLot(lot, segment)) return false;
        edit.lotId = Read<uint64_t>(lot + kLotIdOffset);
        if (!edit.lotId) return false;
        std::memcpy(edit.segment.data(), segment, edit.segment.size());
        edit.before = ReadPattern(geometry, segment);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void PublishAfter(const Edit& edit, void* geometry) {
    __try {
        if (ReadPattern(geometry, edit.segment.data()) != edit.before) Publish(edit);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return;
    }
}

bool __fastcall HookSet(uint8_t* geometry, void*, const uint32_t* pattern, const uint8_t* segment) {
    const auto caller = reinterpret_cast<uintptr_t>(_ReturnAddress()) - reinterpret_cast<uintptr_t>(g_image);
    Edit edit{};
    // Initial commit writes from the staged list; undo and redo restore from
    // another call site. The preview path only sends a rendering message.
    const bool capture = (caller == kWallpaperCommitReturnRva || caller == kWallpaperRestoreReturnRva) &&
        geometry && segment &&
        g_started.load(std::memory_order_acquire) && ReadBefore(edit, geometry, segment);
    const bool result = g_set(geometry, pattern, segment);
    if (result && capture) PublishAfter(edit, geometry);
    return result;
}

bool Setup() {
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
    constexpr uint8_t getBytes[] = {0x83, 0xec, 0x08, 0x53, 0x56, 0x8b, 0x74, 0x24, 0x14};
    constexpr uint8_t setBytes[] = {0x83, 0xec, 0x28, 0x53, 0x0c, 0xff, 0x55, 0x57};
    constexpr uint8_t composeBytes[] = {0x83, 0xec, 0x14, 0x55, 0x56, 0xe8};
    if (std::memcmp(g_image + kGetRva, getBytes, sizeof(getBytes)) != 0 ||
        std::memcmp(g_image + kSetRva, setBytes, sizeof(setBytes)) != 0 ||
        std::memcmp(g_image + kComposeRva, composeBytes, sizeof(composeBytes)) != 0)
        return false;
    void* target = g_image + kSetRva;
    if (MH_CreateHook(target, reinterpret_cast<void*>(&HookSet), reinterpret_cast<void**>(&g_set)) != MH_OK)
        return false;
    if (MH_EnableHook(target) == MH_OK) return true;
    MH_RemoveHook(target);
    g_set = nullptr;
    return false;
}

bool Prepare(void* geometry, Pattern& pattern) {
    if (pattern[14] != kRecipeType) return true;
    for (size_t word = 4; word < 12; ++word)
        if (pattern[word]) return true;
    std::array<uint32_t, 4> key{};
    std::memcpy(key.data(), pattern.data() + 12, sizeof(key));
    const auto resources = At<GetManager>(kResourceManagerRva)();
    if (!resources) return false;
    const auto hasMaterial = [resources](const uint32_t* material) {
        if (!material[2]) return true;
        void* resource = nullptr;
        const auto lookup = reinterpret_cast<Lookup>((*static_cast<void***>(resources))[3]);
        const bool found = lookup(resources, material, &resource, 0, 0, 0, 0);
        if (resource) reinterpret_cast<Release>((*static_cast<void***>(resource))[1])(resource);
        return found;
    };
    for (const auto& entry : g_materials) {
        if (entry.geometry == geometry && entry.key == key &&
            hasMaterial(entry.comps.data()) && hasMaterial(entry.comps.data() + 4)) {
            std::memcpy(pattern.data() + 4, entry.comps.data(), sizeof(entry.comps));
            return true;
        }
    }
    if (!At<Compose>(kComposeRva)(pattern.data())) return false;
    auto& entry = g_materials[g_nextMaterial];
    entry.geometry = geometry;
    entry.key = key;
    std::memcpy(entry.comps.data(), pattern.data() + 4, sizeof(entry.comps));
    g_nextMaterial = (g_nextMaterial + 1) % g_materials.size();
    return true;
}

int Dispatch(uint32_t command, uint8_t* lot, const uint8_t* segment, uint32_t* words) {
    if (!InsideLot(lot, segment)) return 0;
    const auto geometry = Read<uint8_t*>(lot + kLotGeometryOffset);
    if (!geometry) return 0;
    auto graph = Read<void*>(geometry + kWallGraphOffset);
    if (!graph || !At<FindEdge>(kFindEdgeRva)(graph, segment)) return -1;
    const Pattern current = ReadPattern(geometry, segment);
    if (command == 27) {
        std::memcpy(words, current.data(), sizeof(current));
        return 1;
    }
    if (command != 28) return 0;
    Pattern requested{};
    std::memcpy(requested.data(), words, sizeof(requested));
    if (!Prepare(geometry, requested)) return 0;
    if (current == requested) return 1;
    if (!g_set(geometry, requested.data(), segment)) return 0;
    At<InvalidateLot>(kInvalidateLotRva)(lot, true, static_cast<int8_t>(segment[2]) > -2);
    return ReadPattern(geometry, segment) == requested ? 1 : 0;
}
}

int StartBuildWallpaper() {
    if (!g_started.load(std::memory_order_acquire))
        g_started.store(Setup(), std::memory_order_release);
    return g_started.load(std::memory_order_acquire) ? 1 : 0;
}

int PollBuildWallpaper(uint64_t* lotId, uint8_t* segment, uint32_t* before) {
    if (!lotId || !segment || !before) return 0;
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
    const auto edit = g_queue[g_head];
    g_head = (g_head + 1) % g_queue.size();
    --g_count;
    ReleaseSRWLockExclusive(&g_queueLock);
    *lotId = edit.lotId;
    std::memcpy(segment, edit.segment.data(), edit.segment.size());
    std::memcpy(before, edit.before.data(), sizeof(edit.before));
    return 1;
}

int DispatchBuildWallpaper(uint32_t command, void* nativeLot, const uint8_t* segment, uint32_t* words) {
    if (!g_started.load(std::memory_order_acquire) || !nativeLot || !segment || !words) return 0;
    __try {
        return Dispatch(command, static_cast<uint8_t*>(nativeLot), segment, words);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}
