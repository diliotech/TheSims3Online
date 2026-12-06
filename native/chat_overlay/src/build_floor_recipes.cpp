#include <Windows.h>
#include <algorithm>
#include <array>
#include <cstdint>
#include <cstring>
#include <cwchar>
#include <map>
#include <string>

namespace {
constexpr uint32_t kRecipeType = 0x044ae110;
constexpr uint32_t kPresetInterface = 0x05de1935;
constexpr uint32_t kResourceInterface = 0x02269ed1;
constexpr uint32_t kMaxUnits = 32768;
constexpr uintptr_t kResourceManagerRva = 0x0afd20;
constexpr uintptr_t kAllocateRva = 0x0e3f90;
constexpr uintptr_t kFreeRva = 0x0e3f70;
constexpr uintptr_t kRecipeConstructorRva = 0x1bf260;
constexpr uintptr_t kParseRecipeRva = 0x1bf800;
constexpr uintptr_t kFinalizeRecipeRva = 0x1be9b0;
constexpr uintptr_t kExtractRecipeRva = 0x1bf4c0;
constexpr uintptr_t kComposeRecipeRva = 0x6916c0;
constexpr uintptr_t kEmptyStringRva = 0xdc7e54;
constexpr size_t kFloorManagerOffset = 0x290;
constexpr size_t kRecipeKeyOffset = 12;
constexpr size_t kLocalMaterialOffset = 4;
constexpr size_t kLocalMaterialWords = 8;

using Key = std::array<uint32_t, 4>;
using Materials = std::array<uint32_t, kLocalMaterialWords>;
using GetManager = void*(__cdecl*)();
using Allocate = void*(__cdecl*)(uint32_t, const char*, int, int, const char*, int);
using Free = void(__cdecl*)(void*);
using Lookup = bool(__thiscall*)(void*, const uint32_t*, void**, int, int, int, int);
using Query = void*(__thiscall*)(void*, uint32_t);
using Ref = void(__thiscall*)(void*);
using Construct = void*(__thiscall*)(void*);
using Parse = void(__thiscall*)(void*, const wchar_t*);
using Finalize = void(__thiscall*)(void*);
using Register = bool(__thiscall*)(void*, void*, bool);
using Compose = bool(__thiscall*)(void*, const uint32_t*, uint32_t*);

struct NativeString {
    wchar_t* begin;
    wchar_t* end;
    wchar_t* capacity;
    const char* tag;
};

using Extract = void(__thiscall*)(void*, NativeString*);

struct RecipeTransfer {
    Key key{};
    uint32_t count = 0;
    uint32_t received = 0;
    std::array<wchar_t, kMaxUnits + 1> text{};
};

struct ComposedRecipe {
    Key key{};
    void* floorManager = nullptr;
    Materials materials{};
};

uint8_t* g_image = nullptr;
RecipeTransfer g_export;
RecipeTransfer g_import;
std::map<Key, std::wstring> g_registeredRecipes;
std::array<ComposedRecipe, 256> g_composed{};
size_t g_nextComposed = 0;

template<typename Fn>
Fn Address(uintptr_t rva) {
    return reinterpret_cast<Fn>(g_image + rva);
}

template<typename Fn>
Fn Virtual(void* instance, size_t offset) {
    return reinterpret_cast<Fn>((*static_cast<void***>(instance))[offset / sizeof(void*)]);
}

bool EnsureImage() {
    if (g_image) return true;
    auto image = reinterpret_cast<uint8_t*>(GetModuleHandleW(nullptr));
    if (!image) return false;
    const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(image);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0 || dos->e_lfanew > 4096)
        return false;
    const auto nt = reinterpret_cast<const IMAGE_NT_HEADERS32*>(image + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->FileHeader.Machine != IMAGE_FILE_MACHINE_I386 ||
        nt->FileHeader.TimeDateStamp != 0x52dec247 || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR32_MAGIC ||
        nt->OptionalHeader.SizeOfImage != 0xe5a000 || nt->OptionalHeader.CheckSum != 0xddcb9f)
        return false;
    constexpr uint8_t composeSignature[] = {0x83, 0xec, 0x40, 0x55, 0x57, 0x89, 0x4c, 0x24, 0x10};
    constexpr uint8_t parseSignature[] = {0x56, 0x57, 0x8b, 0x7c, 0x24, 0x0c};
    if (std::memcmp(image + kComposeRecipeRva, composeSignature, sizeof(composeSignature)) != 0 ||
        std::memcmp(image + kParseRecipeRva, parseSignature, sizeof(parseSignature)) != 0)
        return false;
    g_image = image;
    return true;
}

bool ValidKey(const Key& key) {
    return (key[0] || key[1]) && key[2] == kRecipeType;
}

void Release(void* resource) {
    if (resource) Virtual<Ref>(resource, 4)(resource);
}

void* FindRecipe(void* manager, const Key& key) {
    void* resource = nullptr;
    if (Virtual<Lookup>(manager, 0x0c)(manager, key.data(), &resource, 0, 0, 0, 0)) return resource;
    Release(resource);
    return nullptr;
}

bool HasMaterial(void* manager, const uint32_t* words) {
    if (!words[2]) return true;
    Key key{};
    std::memcpy(key.data(), words, sizeof(key));
    const auto material = FindRecipe(manager, key);
    Release(material);
    return material != nullptr;
}

bool IsPresetXml(const wchar_t* xml) {
    if (xml[0] == 0xfeff) ++xml;
    xml += std::wcsspn(xml, L" \t\r\n");
    return *xml == L'<' && std::wcsstr(xml, L"<preset") && !std::wcsstr(xml, L"<!");
}

uint32_t ExtractText(void* resource, wchar_t* out) {
    auto preset = Virtual<Query>(resource, 0x0c)(resource, kPresetInterface);
    if (!preset) return 0;
    auto empty = reinterpret_cast<wchar_t*>(g_image + kEmptyStringRva);
    NativeString xml{empty, empty, empty + 1, "Multiplayer/FloorRecipe"};
    Address<Extract>(kExtractRecipeRva)(preset, &xml);
    const auto begin = reinterpret_cast<uintptr_t>(xml.begin);
    const auto end = reinterpret_cast<uintptr_t>(xml.end);
    uint32_t count = 0;
    if (begin && end > begin && end - begin <= kMaxUnits * sizeof(wchar_t) &&
        (end - begin) % sizeof(wchar_t) == 0) {
        count = static_cast<uint32_t>((end - begin) / sizeof(wchar_t));
        if (xml.begin[count - 1] == L'\0') --count;
        std::memcpy(out, xml.begin, count * sizeof(wchar_t));
    }
    if (xml.begin && xml.begin != empty) Address<Free>(kFreeRva)(xml.begin);
    return count;
}

bool RegisterRecipe(void* manager, const RecipeTransfer& transfer) {
    const auto previous = g_registeredRecipes.find(transfer.key);
    const bool known = previous != g_registeredRecipes.end();
    if (known && (previous->second.size() != transfer.count ||
        std::memcmp(previous->second.data(), transfer.text.data(), transfer.count * sizeof(wchar_t)) != 0))
        return false;

    auto existing = FindRecipe(manager, transfer.key);
    if (existing) {
        if (known) {
            Release(existing);
            return true;
        }
        const uint32_t count = ExtractText(existing, g_export.text.data());
        Release(existing);
        g_export.count = 0;
        if (count != transfer.count ||
            std::memcmp(g_export.text.data(), transfer.text.data(), count * sizeof(wchar_t)) != 0)
            return false;
        g_registeredRecipes.try_emplace(transfer.key, transfer.text.data(), transfer.count);
        return true;
    }

    auto memory = Address<Allocate>(kAllocateRva)(0x60, "Multiplayer/FloorRecipe", 0, 0, nullptr, 0);
    if (!memory) return false;
    auto preset = Address<Construct>(kRecipeConstructorRva)(memory);
    Virtual<Ref>(preset, 0)(preset);
    Address<Parse>(kParseRecipeRva)(preset, transfer.text.data());
    if (!*reinterpret_cast<void**>(static_cast<uint8_t*>(preset) + 0x28)) {
        Release(preset);
        return false;
    }
    std::memcpy(static_cast<uint8_t*>(preset) + 8, transfer.key.data(), sizeof(transfer.key));
    Address<Finalize>(kFinalizeRecipeRva)(preset);
    auto interface = Virtual<Query>(preset, 0x0c)(preset, kResourceInterface);
    const bool added = interface && Virtual<Register>(manager, 0x5c)(manager, interface, true);
    Release(preset);
    if (!added) return false;

    auto verified = FindRecipe(manager, transfer.key);
    if (!verified) return false;
    Release(verified);
    if (!known) g_registeredRecipes.try_emplace(transfer.key, transfer.text.data(), transfer.count);
    return true;
}

int Dispatch(uint32_t command, const uint8_t* coords, uint32_t* words) {
    switch (command) {
    case 19: {
        g_export.count = 0;
        std::memcpy(g_export.key.data(), words, sizeof(g_export.key));
        if (!ValidKey(g_export.key)) return 0;
        const auto manager = Address<GetManager>(kResourceManagerRva)();
        if (!manager) return 0;
        auto resource = FindRecipe(manager, g_export.key);
        if (!resource) return 0;
        g_export.count = ExtractText(resource, g_export.text.data());
        Release(resource);
        return static_cast<int>(g_export.count);
    }
    case 20: {
        if (!coords) return 0;
        uint32_t offset = 0;
        std::memcpy(&offset, coords, sizeof(offset));
        if (offset >= g_export.count) return 0;
        const uint32_t count = (std::min)(g_export.count - offset, 1200U);
        std::memcpy(words, g_export.text.data() + offset, count * sizeof(wchar_t));
        return static_cast<int>(count);
    }
    case 21:
        g_import.count = g_import.received = 0;
        std::memcpy(g_import.key.data(), words, sizeof(g_import.key));
        if (!ValidKey(g_import.key) || !words[4] || words[4] > kMaxUnits) return 0;
        g_import.count = words[4];
        return 1;
    case 22: {
        const uint32_t count = words[1];
        if (words[0] != g_import.received || !count || count > 1196 ||
            count > g_import.count - g_import.received) return 0;
        const auto source = reinterpret_cast<const wchar_t*>(words + 2);
        for (uint32_t i = 0; i < count; ++i)
            if (!source[i]) return 0;
        std::memcpy(g_import.text.data() + g_import.received, source, count * sizeof(wchar_t));
        g_import.received += count;
        return 1;
    }
    case 23: {
        if (!g_import.count || g_import.count != g_import.received) return 0;
        g_import.text[g_import.count] = L'\0';
        auto manager = Address<GetManager>(kResourceManagerRva)();
        const bool registered = manager && IsPresetXml(g_import.text.data()) && RegisterRecipe(manager, g_import);
        g_import.count = g_import.received = 0;
        return registered ? 1 : 0;
    }
    default:
        return 0;
    }
}

bool Prepare(void* nativeLot, uint32_t* descriptor) {
    Key key{};
    std::memcpy(key.data(), descriptor + kRecipeKeyOffset, sizeof(key));
    if (!ValidKey(key)) return false;
    auto manager = *reinterpret_cast<void**>(static_cast<uint8_t*>(nativeLot) + kFloorManagerOffset);
    if (!manager) return false;
    const auto resources = Address<GetManager>(kResourceManagerRva)();
    if (!resources) return false;
    for (const ComposedRecipe& entry : g_composed) {
        if (entry.floorManager == manager && entry.key == key &&
            HasMaterial(resources, entry.materials.data()) && HasMaterial(resources, entry.materials.data() + 4)) {
            std::memcpy(descriptor + kLocalMaterialOffset, entry.materials.data(), sizeof(entry.materials));
            return true;
        }
    }
    uint32_t expanded[16]{};
    if (!Address<Compose>(kComposeRecipeRva)(manager, descriptor, expanded) ||
        std::memcmp(expanded, descriptor, sizeof(Key)) != 0 ||
        std::memcmp(expanded + kRecipeKeyOffset, key.data(), sizeof(key)) != 0)
        return false;

    auto& entry = g_composed[g_nextComposed];
    entry.key = key;
    entry.floorManager = manager;
    std::memcpy(entry.materials.data(), expanded + kLocalMaterialOffset, sizeof(entry.materials));
    g_nextComposed = (g_nextComposed + 1) % g_composed.size();
    std::memcpy(descriptor + kLocalMaterialOffset, entry.materials.data(), sizeof(entry.materials));
    return true;
}
}

int DispatchFloorRecipe(uint32_t command, const uint8_t* coords, uint32_t* words) {
    if (!words) return 0;
    __try {
        return EnsureImage() ? Dispatch(command, coords, words) : 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

bool PrepareFloorRecipe(void* nativeLot, uint32_t* descriptor) {
    if (!nativeLot || !descriptor) return false;
    __try {
        return EnsureImage() && Prepare(nativeLot, descriptor);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
