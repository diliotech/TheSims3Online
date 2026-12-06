#include <Windows.h>
#include <cmath>
#include <cstdint>
#include <cstring>

namespace {
constexpr uint32_t kBounds = 29;
constexpr uint32_t kRead = 30;
constexpr uint32_t kApply = 31;
constexpr uint32_t kVerify = 32;
constexpr uint32_t kFinalize = 33;
constexpr uint32_t kLastRoofLimit = 4096;
constexpr unsigned kStateWords = 11;
constexpr int kHighestBuildLevel = 5;
constexpr uintptr_t kLookupRoof = 0x7971f0;
constexpr uintptr_t kAddRoof = 0x79b4e0;
constexpr uintptr_t kRemoveRoof = 0x798ce0;
constexpr uintptr_t kFindProduct = 0x88edb0;
constexpr uintptr_t kBeginRoof = 0x804a80;
constexpr uintptr_t kEndRoof = 0x804b00;
constexpr uintptr_t kFinishLot = 0x6b22b0;
constexpr uintptr_t kRefreshGeometry = 0x7549b0;
constexpr uintptr_t kEnsureLotLevel = 0x8d2df0;

struct RoofPoint {
    float x;
    float z;
    int32_t level;
};
static_assert(sizeof(RoofPoint) == 12);

using LookupRoof = bool(__thiscall*)(uint8_t*, uint32_t, uint8_t**);
using ReleaseRoof = void*(__thiscall*)(uint8_t*, uint32_t);
using AddRoof = int(__thiscall*)(uint8_t*, const RoofPoint*, const RoofPoint*, const uint32_t*, float, int32_t, bool);
using RemoveRoof = bool(__thiscall*)(uint8_t*, uint32_t);
using FindProduct = const uint8_t*(__thiscall*)(void*, const uint32_t*, bool);
using BatchRoof = void(__cdecl*)(uint8_t*);
using FinishLot = void(__thiscall*)(uint8_t*, bool, bool);
using RefreshGeometry = void(__thiscall*)(uint8_t*);
using EnsureLotLevel = bool(__cdecl*)(uint8_t*, int);

template <typename Value>
Value Read(const uint8_t* address) {
    Value value;
    std::memcpy(&value, address, sizeof(value));
    return value;
}

template <typename Function>
Function Native(const uint8_t* image, uintptr_t rva) {
    return reinterpret_cast<Function>(const_cast<uint8_t*>(image + rva));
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
    if (!Signature(image, kLookupRoof, {0x83, 0xec, 0x08, 0x53, 0x55, 0x56, 0x57, 0x8b, 0xf9}) ||
        !Signature(image, kAddRoof, {0x8b, 0x44, 0x24, 0x0c, 0x56, 0x57, 0x6a, 0x01, 0x8b, 0xf1}) ||
        !Signature(image, kRemoveRoof, {0x83, 0xec, 0x08, 0x53, 0x55, 0x56, 0x8b, 0xf1, 0x57}) ||
        !Signature(image, kFindProduct, {0x8b, 0x44, 0x24, 0x04, 0x83, 0xec, 0x08, 0x56, 0x57}) ||
        !Signature(image, kBeginRoof, {0x57, 0xe8, 0xea, 0x79, 0x84, 0xff, 0x8b, 0xf8}) ||
        !Signature(image, kEndRoof, {0x57, 0xe8, 0x6a, 0x79, 0x84, 0xff, 0x8b, 0xf8}) ||
        !Signature(image, kRefreshGeometry, {0x83, 0xec, 0x14, 0x53, 0x55, 0x56, 0x8b, 0xf1}) ||
        !Signature(image, kEnsureLotLevel, {0x8b, 0x4c, 0x24, 0x04, 0x85, 0xc9, 0x75, 0x03, 0x32, 0xc0, 0xc3}) ||
        !Signature(image, kFinishLot, {0x8a, 0x44, 0x24, 0x04, 0x84, 0xc0, 0x56, 0x8b, 0xf1})) return nullptr;
    return image;
}

void Release(uint8_t* roof) {
    if (InterlockedDecrement(reinterpret_cast<volatile LONG*>(roof + 4)) != 0) return;
    InterlockedExchange(reinterpret_cast<volatile LONG*>(roof + 4), 1);
    const auto table = Read<const uint8_t*>(roof);
    Read<ReleaseRoof>(table)(roof, 1);
}

int ReadRecord(const uint8_t* image, uint8_t* manager, uint32_t id, uint32_t* words) {
    uint8_t* roof = nullptr;
    if (!Native<LookupRoof>(image, kLookupRoof)(manager, id, &roof) || !roof) return 0;
    int result = -1;
    __try {
        const auto product = Read<const uint8_t*>(roof + 0x28);
        if (product && Read<uint32_t>(roof + 0x0c) == id) {
            std::memcpy(words, roof + 0x10, 6 * sizeof(uint32_t));
            std::memcpy(words + 6, product + 8, 4 * sizeof(uint32_t));
            words[10] = Read<uint32_t>(roof + 0x3c);
            words[11] = 1;
            words[12] = id;
            result = 1;
        }
    } __finally {
        Release(roof);
    }
    return result;
}

bool ValidPoint(const uint8_t* lot, const RoofPoint& point) {
    return std::isfinite(point.x) && std::isfinite(point.z) &&
        point.x >= -4.0f && point.x <= static_cast<float>(Read<int>(lot + 0x174)) + 4.0f &&
        point.z >= -4.0f && point.z <= static_cast<float>(Read<int>(lot + 0x178)) + 4.0f &&
        point.level >= 0 && point.level <= kHighestBuildLevel;
}

bool ValidRecord(const uint8_t* lot, const uint32_t* words, RoofPoint& a, RoofPoint& b, float& pitch) {
    std::memcpy(&a, words, sizeof(a));
    std::memcpy(&b, words + 3, sizeof(b));
    std::memcpy(&pitch, words + 10, sizeof(pitch));
    return ValidPoint(lot, a) && ValidPoint(lot, b) && a.level == b.level &&
        (a.x != b.x || a.z != b.z) && (words[6] || words[7]) && words[8] &&
        std::isfinite(pitch) && pitch >= 0.0f && pitch <= 4.0f && words[11] <= 1;
}

int FindRecord(const uint8_t* image, uint8_t* manager, uint32_t maximum, const uint32_t* words,
    uint32_t& found) {
    uint32_t record[13]{};
    for (uint32_t id = 1; id <= maximum; ++id) {
        const int status = ReadRecord(image, manager, id, record);
        if (status < 0) return status;
        if (status && std::memcmp(record, words, kStateWords * sizeof(uint32_t)) == 0) {
            found = id;
            return 1;
        }
    }
    return 0;
}

int Dispatch(uint32_t command, uint8_t* lot, const uint8_t* coords, uint32_t* words) {
    const auto image = SupportedImage();
    if (!image || !lot || !words || Read<DWORD>(image + 0xdd8a8c) != GetCurrentThreadId()) return -1;
    const auto manager = Read<uint8_t*>(lot + 0x2ac);
    if (!manager || Read<uint8_t*>(manager + 8) != lot) return -1;
    if (command == kFinalize) {
        // Stock build tools refresh this geometry after committing changes on the lot.
        const auto geometry = Read<uint8_t*>(lot + 0x298);
        if (!geometry) return -1;
        Native<RefreshGeometry>(image, kRefreshGeometry)(geometry);
        Native<FinishLot>(image, kFinishLot)(lot, true, true);
        return 1;
    }
    const auto maximum = Read<uint32_t>(manager + 0x3c);
    if (maximum > kLastRoofLimit) return -1;
    if (command == kBounds) {
        words[0] = maximum;
        return 1;
    }
    if (command == kRead) {
        if (!coords) return -1;
        const auto start = Read<uint32_t>(coords);
        if (start == 0) return -1;
        std::memset(words, 0, 20 * sizeof(uint32_t));
        for (uint32_t id = start; id <= maximum; ++id) {
            const int status = ReadRecord(image, manager, id, words);
            if (status != 0) return status;
        }
        return 0;
    }
    if (command != kApply && command != kVerify) return -1;
    RoofPoint a{}, b{};
    float pitch = 0.f;
    if (!ValidRecord(lot, words, a, b, pitch)) return -1;
    uint32_t id = 0;
    const int present = FindRecord(image, manager, maximum, words, id);
    if (present < 0) return -1;
    const bool shouldExist = words[11] != 0;
    if (present == static_cast<int>(shouldExist)) return 1;
    if (command == kVerify) return 0;
    if (shouldExist) {
        const auto catalog = Read<void*>(image + 0xded034);
        if (!catalog || maximum >= kLastRoofLimit ||
            !Native<FindProduct>(image, kFindProduct)(catalog, words + 6, false)) return 0;
        // The stock build tools extend the lot's floor and room grids before adding roofs above them.
        if (a.level > Read<int>(lot + 0x180) &&
            (!Native<EnsureLotLevel>(image, kEnsureLotLevel)(lot, a.level) || a.level > Read<int>(lot + 0x180)))
            return 0;
    }

    bool changed = false;
    Native<BatchRoof>(image, kBeginRoof)(lot);
    __try {
        changed = shouldExist
            ? Native<AddRoof>(image, kAddRoof)(manager, &a, &b, words + 6, pitch, -1, true) >= 0
            : Native<RemoveRoof>(image, kRemoveRoof)(manager, id);
    } __finally {
        Native<BatchRoof>(image, kEndRoof)(lot);
    }
    return changed ? 1 : 0;
}
}

int DispatchBuildRoof(uint32_t command, void* nativeLot, const uint8_t* coords, uint32_t* words) {
    __try {
        return Dispatch(command, static_cast<uint8_t*>(nativeLot), coords, words);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

bool EnsureBuildLotLevel(uint8_t* lot, int level) {
    if (!lot || level < -7 || level > 5) return false;
    __try {
        const auto image = SupportedImage();
        if (!image || Read<DWORD>(image + 0xdd8a8c) != GetCurrentThreadId()) return false;
        if (level >= Read<int>(lot + 0x17c) && level <= Read<int>(lot + 0x180)) return true;
        return Native<EnsureLotLevel>(image, kEnsureLotLevel)(lot, level) &&
            level >= Read<int>(lot + 0x17c) && level <= Read<int>(lot + 0x180);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
