#include <Windows.h>
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>

namespace {
constexpr uint32_t kReadPoint = 7;
constexpr uint32_t kWritePoint = 8;
constexpr uint32_t kFinalize = 9;
constexpr uint32_t kReadRows = 10;
constexpr uint32_t kGetDimensions = 11;
constexpr int kTerrain = 2;
constexpr int kPond = 3;
constexpr int kMaxWords = 600;
constexpr int kMaxTileCoordinate = 127;

constexpr size_t kLotWidth = 0x174;
constexpr size_t kLotDepth = 0x178;
constexpr size_t kLotOriginY = 0x194;
constexpr size_t kLotFloorElevation = 0x290;
constexpr size_t kLotTerrain = 0x294;
constexpr size_t kWaterElevation = 0xc8;
constexpr size_t kPondVertexFlags = 0xcc;
constexpr size_t kPondFaceFlags = 0xe4;

constexpr uintptr_t kSetWaterRva = 0x6f03c0;
constexpr uintptr_t kMarkWaterFaceRva = 0x6ec5e0;
constexpr uintptr_t kPublishWaterRva = 0x6eee60;
constexpr uintptr_t kRebuildPondsRva = 0x6f24c0;
constexpr uintptr_t kPrepareGroundRva = 0x8b0860;
constexpr uintptr_t kSetGroundRva = 0x6b2b80;
constexpr uintptr_t kFinalizeGroundRva = 0x6b7320;
constexpr uintptr_t kGroundEditFlagsRva = 0xd621d4;

using SetHeight = void(__thiscall*)(uint8_t*, int, int, float);
using MarkWaterFace = void(__thiscall*)(uint8_t*, const int8_t*);
using Refresh = void(__thiscall*)(uint8_t*);
using PrepareGround = bool(__cdecl*)(uint8_t*, const int8_t*, float, uint32_t, int, void*, void*);
using SetGround = bool(__thiscall*)(uint8_t*, float, int, int, bool, bool);

template <typename T>
T Read(const uint8_t* address) {
    T value;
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
    if (!Signature(image, kSetWaterRva, {0x83, 0xec, 0x08, 0x53, 0x8b, 0x5c, 0x24, 0x10}) ||
        !Signature(image, kMarkWaterFaceRva, {0x8b, 0x54, 0x24, 0x04, 0x0f, 0xbe, 0x02, 0x56}) ||
        !Signature(image, kPublishWaterRva, {0x83, 0xec, 0x0c, 0x53, 0x56, 0x8b, 0xd9}) ||
        !Signature(image, kRebuildPondsRva, {0x83, 0xec, 0x4c, 0x57, 0x8b, 0xf9}) ||
        !Signature(image, kPrepareGroundRva, {0x55, 0x8b, 0xec, 0x83, 0xe4, 0xf0, 0x83, 0xec, 0x14, 0x53}) ||
        !Signature(image, kSetGroundRva, {0x55, 0x8b, 0xec, 0x83, 0xe4, 0xf0, 0x8b, 0x45, 0x0c}) ||
        !Signature(image, kFinalizeGroundRva, {0x56, 0x57, 0x8b, 0xf1, 0xe8, 0x37, 0xfa, 0xff, 0xff})) return nullptr;
    return image;
}

struct Terrain {
    uint8_t* data;
    int width;
    int depth;
    uint8_t* ground;
    int groundStride;
    uint8_t* water;
    uint8_t* pondFlags;
    uint8_t* pondFaceFlags;
};

uint8_t* Layer(uint8_t* terrain, size_t offset, int width, int depth, size_t bytes) {
    const auto layer = Read<const uint8_t*>(terrain + offset);
    if (!layer || Read<int>(layer + 4) != width || Read<int>(layer + 8) != depth) return nullptr;
    const auto begin = Read<uint8_t*>(layer + 0xc);
    const auto end = Read<uintptr_t>(layer + 0x10);
    const auto start = reinterpret_cast<uintptr_t>(begin);
    return begin && end >= start && end - start >= bytes ? begin : nullptr;
}

bool ReadPondLayers(Terrain& grid) {
    const auto vertexCount = static_cast<size_t>(grid.width + 1) * (grid.depth + 1);
    grid.water = Layer(grid.data, kWaterElevation, grid.width + 1, grid.depth + 1,
        vertexCount * sizeof(float));
    grid.pondFlags = Layer(grid.data, kPondVertexFlags, grid.width + 1, grid.depth + 1,
        (vertexCount + 7) / 8);
    grid.pondFaceFlags = Layer(grid.data, kPondFaceFlags, grid.width, grid.depth * 4,
        static_cast<size_t>(grid.width) * grid.depth * 4);
    return grid.water && grid.pondFlags && grid.pondFaceFlags;
}

bool ReadTerrain(uint8_t* lot, int kind, Terrain& grid) {
    grid.data = Read<uint8_t*>(lot + kLotTerrain);
    if (!grid.data || Read<uint8_t*>(grid.data + 4) != lot) return false;
    grid.width = Read<int>(lot + kLotWidth);
    grid.depth = Read<int>(lot + kLotDepth);
    if (grid.width <= 0 || grid.width > kMaxTileCoordinate || grid.depth <= 0 ||
        grid.depth > kMaxTileCoordinate || grid.width != Read<int>(grid.data + 0xc) ||
        grid.depth != Read<int>(grid.data + 0x10)) return false;
    if (kind == kPond) return ReadPondLayers(grid);

    // The water setter compares its separate water sample against this ground grid.
    const auto land = Read<const uint8_t*>(lot + kLotFloorElevation);
    const auto layer = land ? Read<const uint8_t*>(land + 0x24) : nullptr;
    if (!layer || land != Read<const uint8_t*>(grid.data + 8)) return false;
    const int firstLevel = Read<int>(land + 0x10);
    const int lastLevel = Read<int>(land + 0x14);
    const int rowsPerLevel = Read<int>(layer + 4);
    grid.groundStride = Read<int>(layer + 8);
    const auto samples = Read<uint8_t*>(layer + 0x10);
    if (!samples || firstLevel > 0 || firstLevel < -32 || lastLevel < 0 ||
        rowsPerLevel <= grid.width || rowsPerLevel > 256 ||
        grid.groundStride <= grid.depth || grid.groundStride > 256) return false;
    const size_t row = static_cast<size_t>(-firstLevel) * rowsPerLevel;
    grid.ground = samples + row * grid.groundStride * sizeof(float);
    return true;
}

size_t WaterIndex(const Terrain& grid, int x, int z) {
    return static_cast<size_t>(x) * (grid.depth + 1) + z;
}

void ReadVertex(const Terrain& grid, int kind, int x, int z, uint32_t* words) {
    if (kind == kTerrain) {
        const size_t index = static_cast<size_t>(x) * grid.groundStride + z;
        words[0] = Read<uint32_t>(grid.ground + index * sizeof(float));
    } else {
        const size_t index = WaterIndex(grid, x, z);
        words[0] = Read<uint32_t>(grid.water + index * sizeof(float));
        words[1] = (grid.pondFlags[index / 8] >> (index % 8)) & 1u;
    }
}

int ReadRows(const Terrain& grid, int kind, const uint8_t* coords, uint32_t* words) {
    const int startZ = coords[1];
    const int wordsPerVertex = kind == kPond ? 2 : 1;
    const int wordsPerRow = (grid.width + 1) * wordsPerVertex;
    const int rows = std::min({int(coords[2]), grid.depth + 1 - startZ, kMaxWords / wordsPerRow});
    int offset = 0;
    for (int z = startZ; z < startZ + rows; ++z) {
        for (int x = 0; x <= grid.width; ++x) {
            ReadVertex(grid, kind, x, z, words + offset);
            offset += wordsPerVertex;
        }
    }
    return offset;
}

void MarkWaterVertex(const uint8_t* image, const Terrain& grid, int x, int z) {
    const auto mark = Native<MarkWaterFace>(image, kMarkWaterFaceRva);
    for (int tileX = std::max(0, x - 1); tileX <= std::min(x, grid.width - 1); ++tileX) {
        for (int tileZ = std::max(0, z - 1); tileZ <= std::min(z, grid.depth - 1); ++tileZ) {
            for (int8_t triangle = 0; triangle < 4; ++triangle) {
                const int8_t face[] = {static_cast<int8_t>(tileX), static_cast<int8_t>(tileZ), triangle};
                mark(grid.data, face);
            }
        }
    }
}

int WritePondVertex(const uint8_t* image, const Terrain& grid, int x, int z, const uint32_t* words) {
    const float water = Read<float>(reinterpret_cast<const uint8_t*>(words));
    if (!std::isfinite(water) || std::abs(water) > 4096.0f || words[1] > 1) return 0;
    uint32_t before[2]{};
    ReadVertex(grid, kPond, x, z, before);
    if (before[0] == words[0] && before[1] == words[1]) return 1;
    Native<SetHeight>(image, kSetWaterRva)(grid.data, x, z, water);
    const size_t index = WaterIndex(grid, x, z);
    const auto mask = static_cast<uint8_t>(1u << (index % 8));
    auto& value = grid.pondFlags[index / 8];
    if (words[1] != 0) value |= mask;
    else value &= static_cast<uint8_t>(~mask);
    MarkWaterVertex(image, grid, x, z);
    return 1;
}

int WriteGroundVertex(const uint8_t* image, uint8_t* lot, Terrain& grid, int x, int z,
    const uint32_t* words) {
    const float relativeY = Read<float>(reinterpret_cast<const uint8_t*>(words));
    if (!std::isfinite(relativeY) || std::abs(relativeY) > 4096.0f) return 0;
    uint32_t current{};
    ReadVertex(grid, kTerrain, x, z, &current);
    if (current == words[0]) return 1;

    // The stock lot height setter leaves the four perimeter edges fixed.
    if (x == 0 || z == 0 || x == grid.width || z == grid.depth) return 0;
    const float absoluteY = relativeY + Read<float>(lot + kLotOriginY);
    if (!std::isfinite(absoluteY)) return 0;
    const int8_t position[] = {static_cast<int8_t>(x), static_cast<int8_t>(z), 0};
    const auto flags = Read<uint32_t>(image + kGroundEditFlagsRva);
    if (!Native<PrepareGround>(image, kPrepareGroundRva)(lot, position, relativeY, flags, 0, nullptr, nullptr))
        return 0;
    if (!Native<SetGround>(image, kSetGroundRva)(lot, absoluteY, x, z, false, true)) return 0;
    // The setter round-trips through world-space Y. Preserve the authoritative
    // local sample after the engine has run its position and dirty checks.
    const size_t groundIndex = static_cast<size_t>(x) * grid.groundStride + z;
    std::memcpy(grid.ground + groundIndex * sizeof(float), words, sizeof(float));
    if (ReadPondLayers(grid)) {
        // Dry coordinates follow terrain. Leave wet coordinates to the pond snapshot.
        const size_t index = WaterIndex(grid, x, z);
        if ((grid.pondFlags[index / 8] & (1u << (index % 8))) == 0) {
            Native<SetHeight>(image, kSetWaterRva)(grid.data, x, z, relativeY - 1.0f);
        }
        MarkWaterVertex(image, grid, x, z);
    }
    return 1;
}

int Dispatch(uint32_t command, uint8_t* lot, int kind, const uint8_t* coords, uint32_t* words) {
    const auto image = SupportedImage();
    if (!image || !lot || (kind != kTerrain && kind != kPond)) return 0;
    Terrain grid{};
    if (!ReadTerrain(lot, kind, grid)) return 0;
    if (command == kFinalize) {
        if (kind == kPond) {
            Native<Refresh>(image, kPublishWaterRva)(grid.data);
            Native<Refresh>(image, kRebuildPondsRva)(grid.data);
        } else {
            Native<Refresh>(image, kFinalizeGroundRva)(lot);
            if (ReadPondLayers(grid)) Native<Refresh>(image, kRebuildPondsRva)(grid.data);
        }
        return 1;
    }
    if (!words) return 0;
    if (command == kGetDimensions) {
        words[0] = grid.width + 1;
        words[1] = grid.depth + 1;
        return 1;
    }
    if (!coords) return 0;
    if (command == kReadRows) return ReadRows(grid, kind, coords, words);
    const int x = coords[0];
    const int z = coords[1];
    if (x > grid.width || z > grid.depth || coords[2] != 0 || coords[3] != 0) return 0;
    if (command == kReadPoint) {
        ReadVertex(grid, kind, x, z, words);
        return 1;
    }
    if (command == kWritePoint) {
        if (kind == kPond) return WritePondVertex(image, grid, x, z, words);
        return WriteGroundVertex(image, lot, grid, x, z, words);
    }
    return 0;
}
}

int DispatchBuildTerrain(uint32_t command, void* nativeLot, int kind, const uint8_t* coords, uint32_t* words) {
    __try {
        return Dispatch(command, static_cast<uint8_t*>(nativeLot), kind, coords, words);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}
