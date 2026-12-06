#include <Windows.h>
#include <algorithm>
#include <cstdint>
#include <cstring>

namespace {
constexpr uint32_t kRead = 7;
constexpr uint32_t kApply = 8;
constexpr uint32_t kFinalize = 9;
constexpr uint32_t kDimensions = 11;
constexpr uint32_t kPaletteKey = 12;
constexpr uint32_t kReadPlane = 13;
constexpr uint32_t kApplyRun = 15;
constexpr uint32_t kReadRun = 16;
constexpr size_t kMaxPlaneBytes = 600 * sizeof(uint32_t);
constexpr size_t kMaxRun = 60;
constexpr size_t kPaintInfoBytes = 24;
constexpr size_t kKeyBytes = 16;
constexpr size_t kMaxPalette = 64;

constexpr uintptr_t kSetAlphaRva = 0x6f0560;
constexpr uintptr_t kRegisterPaintRva = 0x6f1970;
constexpr uintptr_t kUpdateSumRva = 0x6f1e70;
constexpr uintptr_t kPublishRva = 0x6eb870;
using SetAlpha = uint32_t(__thiscall*)(uint8_t*, uint32_t, uint32_t, uint32_t, uint32_t);
using RegisterPaint = uint32_t(__thiscall*)(uint8_t*, const uint32_t*, uint32_t*);
using UpdateSum = void(__thiscall*)(uint8_t*, uint32_t, uint32_t);
using Publish = void(__thiscall*)(uint8_t*);

template <typename T>
T Read(const uint8_t* address) {
    T value;
    std::memcpy(&value, address, sizeof(value));
    return value;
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
    if (!Signature(image, kSetAlphaRva, {0x53, 0x8b, 0x5c, 0x24, 0x10, 0x55, 0x8b, 0x6c, 0x24, 0x10}) ||
        !Signature(image, kRegisterPaintRva, {0x83, 0xec, 0x24, 0x8b, 0x44, 0x24, 0x28, 0x53}) ||
        !Signature(image, kUpdateSumRva, {0x83, 0xec, 0x08, 0x55, 0x57, 0x8b, 0xf9}) ||
        !Signature(image, kPublishRva, {0x56, 0x8b, 0xf1, 0xe8, 0xf8, 0x0b, 0x96, 0xff})) return nullptr;
    return image;
}

template <typename T>
T Native(const uint8_t* image, uintptr_t rva) {
    return reinterpret_cast<T>(const_cast<uint8_t*>(image + rva));
}

struct PaintGrid {
    uint8_t* terrain;
    const uint8_t* palette;
    const uint8_t* maps;
    size_t count;
    uint32_t width;
    uint32_t depth;
};

const uint8_t* PaintInfo(const PaintGrid& grid, size_t index) {
    return grid.palette + index * kPaintInfoBytes;
}

bool LoadPalette(PaintGrid& grid) {
    const auto palette = Read<uintptr_t>(grid.terrain + 0x30);
    const auto end = Read<uintptr_t>(grid.terrain + 0x34);
    const auto maps = Read<uintptr_t>(grid.terrain + 0x60);
    const auto mapsEnd = Read<uintptr_t>(grid.terrain + 0x64);
    if (end < palette || (end - palette) % kPaintInfoBytes || mapsEnd < maps ||
        (mapsEnd - maps) % sizeof(uintptr_t)) return false;
    grid.count = (end - palette) / kPaintInfoBytes;
    grid.palette = reinterpret_cast<const uint8_t*>(palette);
    grid.maps = reinterpret_cast<const uint8_t*>(maps);
    return grid.count <= kMaxPalette && (grid.count == 0 || (grid.palette && grid.maps)) &&
        grid.count <= (mapsEnd - maps) / sizeof(uintptr_t);
}

bool LoadGrid(uint8_t* lot, PaintGrid& grid) {
    grid.terrain = Read<uint8_t*>(lot + 0x294);
    if (!grid.terrain || Read<uint8_t*>(grid.terrain + 4) != lot) return false;
    const auto lotWidth = Read<uint32_t>(lot + 0x174);
    const auto lotDepth = Read<uint32_t>(lot + 0x178);
    if (!lotWidth || lotWidth > 127 || !lotDepth || lotDepth > 127) return false;
    grid.width = Read<uint32_t>(grid.terrain + 0x1c);
    grid.depth = Read<uint32_t>(grid.terrain + 0x20);
    return grid.width == lotWidth * 4 + 1 && grid.depth == lotDepth * 4 + 1 && LoadPalette(grid);
}

size_t FindPaint(const PaintGrid& grid, const uint32_t* key) {
    for (size_t index = 0; index < grid.count; ++index) {
        if (std::memcmp(PaintInfo(grid, index), key, kKeyBytes) == 0) return index;
    }
    return grid.count;
}

bool HasFreePaintSlot(const PaintGrid& grid) {
    if (grid.count < kMaxPalette && grid.count < Read<uint32_t>(grid.terrain + 0xe8)) return true;
    for (size_t index = 0; index < grid.count; ++index) {
        if (Read<int32_t>(PaintInfo(grid, index) + 0x10) == 0) return true;
    }
    return false;
}

struct AlphaMap {
    const uint8_t* sparse;
    const uint8_t* dense;
    const uint8_t* blocks;
    size_t denseBytes;
    uint32_t blockStride;
};

bool LoadMap(const PaintGrid& grid, size_t index, AlphaMap& layer) {
    const auto map = Read<const uint8_t*>(grid.maps + index * sizeof(uintptr_t));
    if (!map || Read<uint32_t>(map) != grid.width || Read<uint32_t>(map + 4) != grid.depth) return false;
    layer.blockStride = (grid.width + 3) / 4;
    const size_t blockCount = static_cast<size_t>(layer.blockStride) * ((grid.depth + 3) / 4);
    if (Read<uint32_t>(map + 8) != layer.blockStride || Read<uint32_t>(map + 0xc) != (grid.depth + 3) / 4)
        return false;
    layer.sparse = Read<const uint8_t*>(map + 0x10);
    layer.dense = Read<const uint8_t*>(map + 0x20);
    layer.blocks = Read<const uint8_t*>(map + 0x30);
    const auto sparseStart = reinterpret_cast<uintptr_t>(layer.sparse);
    const auto denseStart = reinterpret_cast<uintptr_t>(layer.dense);
    const auto blocksStart = reinterpret_cast<uintptr_t>(layer.blocks);
    const auto sparseEnd = Read<uintptr_t>(map + 0x14);
    const auto denseEnd = Read<uintptr_t>(map + 0x24);
    const auto blocksEnd = Read<uintptr_t>(map + 0x34);
    if (!layer.sparse || !layer.blocks || sparseEnd < sparseStart || sparseEnd - sparseStart < blockCount ||
        blocksEnd < blocksStart || blocksEnd - blocksStart < blockCount * 2 ||
        denseEnd < denseStart) return false;
    layer.denseBytes = denseEnd - denseStart;
    return true;
}

bool ReadAlpha(const AlphaMap& layer, uint32_t x, uint32_t z, uint8_t& alpha) {
    const size_t block = static_cast<size_t>(z / 4) * layer.blockStride + x / 4;
    const auto descriptor = Read<int16_t>(layer.blocks + block * 2);
    if (descriptor < 0) {
        alpha = layer.sparse[block];
        return true;
    }
    const size_t offset = static_cast<size_t>(descriptor) * 16 + (z % 4) * 4 + x % 4;
    if (!layer.dense || offset >= layer.denseBytes) return false;
    alpha = layer.dense[offset];
    return true;
}

int ReadPlane(const PaintGrid& grid, uint32_t offset, uint32_t* words) {
    const uint32_t index = words[0];
    const size_t size = static_cast<size_t>(grid.width) * grid.depth;
    if (index >= grid.count || offset >= size) return 0;
    AlphaMap layer{};
    if (!LoadMap(grid, index, layer)) return 0;
    const size_t count = std::min(kMaxPlaneBytes, size - offset);
    const size_t wordCount = (count + 3) / 4;
    std::memset(words, 0, wordCount * sizeof(uint32_t));
    const auto bytes = reinterpret_cast<uint8_t*>(words);
    for (size_t i = 0; i < count; ++i) {
        const auto position = static_cast<uint32_t>(offset + i);
        if (!ReadAlpha(layer, position % grid.width, position / grid.width, bytes[i])) return 0;
    }
    return static_cast<int>(wordCount);
}

int ReadPixels(const PaintGrid& grid, size_t index, uint32_t x, uint32_t z, size_t count, uint8_t* pixels) {
    if (index == grid.count) {
        std::memset(pixels, 0, count);
        return 1;
    }
    AlphaMap layer{};
    if (!LoadMap(grid, index, layer)) return 0;
    for (size_t i = 0; i < count; ++i) {
        if (!ReadAlpha(layer, x + static_cast<uint32_t>(i), z, pixels[i])) return 0;
    }
    return 1;
}

int ApplyPixels(const uint8_t* image, PaintGrid& grid, const uint32_t* key, uint32_t x, uint32_t z,
    size_t count, const uint8_t* pixels) {
    if (!(key[0] || key[1] || key[2] || key[3])) return 0;
    size_t index = FindPaint(grid, key);
    if (index == grid.count) {
        if (std::none_of(pixels, pixels + count, [](uint8_t alpha) { return alpha != 0; })) return 1;
        // The stock registrar may evict an occupied layer. Only use it with free capacity or an empty layer.
        if (!HasFreePaintSlot(grid)) return 0;
        uint32_t undo[6]{};
        index = Native<RegisterPaint>(image, kRegisterPaintRva)(grid.terrain, key, undo);
        if (!LoadPalette(grid) || index >= grid.count ||
            std::memcmp(PaintInfo(grid, index), key, kKeyBytes) != 0) return 0;
    }
    uint8_t current[kMaxRun]{};
    if (!ReadPixels(grid, index, x, z, count, current)) return 0;
    const auto setAlpha = Native<SetAlpha>(image, kSetAlphaRva);
    const auto updateSum = Native<UpdateSum>(image, kUpdateSumRva);
    for (size_t i = 0; i < count; ++i) {
        if (current[i] != pixels[i]) {
            const auto column = x + static_cast<uint32_t>(i);
            setAlpha(grid.terrain, static_cast<uint32_t>(index), column, z, pixels[i]);
            updateSum(grid.terrain, column, z);
        }
    }
    return 1;
}

int Dispatch(uint32_t command, uint8_t* lot, const uint8_t* coords, uint32_t* words) {
    const auto image = SupportedImage();
    if (!image || !lot) return 0;
    PaintGrid grid{};
    if (!LoadGrid(lot, grid)) return 0;
    if (command == kFinalize) {
        Native<Publish>(image, kPublishRva)(grid.terrain);
        return 1;
    }
    if (!words) return 0;
    if (command == kDimensions) {
        words[0] = grid.width;
        words[1] = grid.depth;
        words[2] = static_cast<uint32_t>(grid.count);
        return 1;
    }
    if (!coords) return 0;
    if (command == kPaletteKey) {
        const auto index = Read<uint32_t>(coords);
        if (index >= grid.count) return 0;
        std::memcpy(words, PaintInfo(grid, index), kKeyBytes);
        return 1;
    }
    if (command == kReadPlane) return ReadPlane(grid, Read<uint32_t>(coords), words);
    const uint32_t x = Read<uint16_t>(coords);
    const uint32_t z = Read<uint16_t>(coords + 2);
    const size_t count = command == kApplyRun || command == kReadRun ? words[4] : 1;
    if (x >= grid.width || z >= grid.depth || !count || count > kMaxRun || count > grid.width - x)
        return 0;
    if (command == kApplyRun)
        return ApplyPixels(image, grid, words, x, z, count, reinterpret_cast<const uint8_t*>(words + 5));
    if (command == kReadRun) {
        auto pixels = reinterpret_cast<uint8_t*>(words + 5);
        std::memset(pixels, 0, kMaxRun);
        return ReadPixels(grid, FindPaint(grid, words), x, z, count, pixels);
    }
    if (command == kApply && words[4] <= 255) {
        const auto pixel = static_cast<uint8_t>(words[4]);
        return ApplyPixels(image, grid, words, x, z, 1, &pixel);
    }
    if (command == kRead) {
        uint8_t pixel = 0;
        if (!ReadPixels(grid, FindPaint(grid, words), x, z, 1, &pixel)) return 0;
        words[4] = pixel;
        return 1;
    }
    return 0;
}
}

int DispatchBuildTerrainPaint(uint32_t command, void* nativeLot, const uint8_t* coords, uint32_t* words) {
    __try {
        return Dispatch(command, static_cast<uint8_t*>(nativeLot), coords, words);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}
