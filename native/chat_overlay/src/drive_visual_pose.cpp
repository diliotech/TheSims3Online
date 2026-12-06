#include "drive_visual_pose.h"
#include "logger.h"
#include "MinHook.h"
#include <wincrypt.h>
#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <string>

void DispatchBuildWalls(volatile unsigned char* ring, uint32_t low, uint32_t high);

namespace {
constexpr uint32_t kMagic = 0x31584647; // "GFX1" at shared ring offset 8800.
constexpr uintptr_t kGetterRva = 0x2fde10;
constexpr uintptr_t kLookupRva = 0x2fe3b0;
constexpr uintptr_t kMatrixRva = 0x2faf40;
constexpr uintptr_t kSceneUpdateRva = 0x2e8500;
constexpr uintptr_t kSceneCameraRva = 0x2e8400;
constexpr uintptr_t kSetCameraRva = 0x5634f0;
constexpr std::array<uint8_t, 32> kSteamSha256 = {
    0x10,0xb2,0x42,0x3e,0x23,0x68,0xe1,0x61,0x77,0x44,0x62,0xb0,0xef,0x19,0x60,0x23,
    0x1a,0xd0,0xaf,0x29,0x8d,0x56,0x4a,0x7b,0xb6,0xa6,0xe7,0x8c,0x5e,0x88,0x06,0x09
};
constexpr uint8_t kGetterBytes[] = {0xa1,0xf8,0x1c,0x1d,0x01,0xc3};
constexpr uint8_t kLookupBytes[] = {
    0x83,0xec,0x08,0x56,0x8b,0xf1,0x8d,0x44,0x24,0x10,0x50,0x8d,0x4c,0x24,0x08,0x51,
    0x8d,0x4e,0x04,0xe8
};
constexpr uint8_t kMatrixBytes[] = {
    0x55,0x8b,0xec,0x83,0xe4,0xf0,0x83,0xec,0x6c,0x56,0x8b,0xf1,0x8b,0x4e,0x38,0x85,
    0xc9,0x0f,0x84
};
constexpr uint8_t kSceneUpdateBytes[] = {0x51,0xe8,0xda,0x45,0x28,0x00,0x59,0xc3};
constexpr uint8_t kSceneCameraBytes[] = {0x8b,0x41,0x24,0xc3};
constexpr uint8_t kSetCameraBytes[] = {
    0x55,0x8b,0xec,0x83,0xe4,0xf0,0x83,0xec,0x18,0x8b,0x45,0x08,0x8b,0x55,0x0c,
    0x0f,0x28,0x00,0x56,0x57
};

using ManagerGetter = void* (__cdecl*)();
using ObjectLookup = void* (__thiscall*)(void*, uint32_t, uint32_t);
using MatrixGetter = float* (__thiscall*)(void*, float*);
using SceneUpdate = void (__thiscall*)(void*);
using SceneCamera = void* (__thiscall*)(void*);
struct alignas(16) Float4 { float x, y, z, w; };
using SetCamera = void (__thiscall*)(void*, const Float4*, const Float4*, const Float4*);
using GetObjectPosition = void* (__cdecl*)(void*, uint32_t, uint32_t);
using WorldRaycast = uint8_t (__thiscall*)(void*, const Float4*, uint32_t, void*);
GetObjectPosition g_originalGetPosition = nullptr;
WorldRaycast g_worldRaycast = nullptr;
ManagerGetter g_spatialManager = nullptr;
const DWORD* g_simulatorThread = nullptr;

struct WorldSweep {
    uint32_t pending, low, high;
    float from[3], to[3], headingFrom[2], headingTo[2];
    uint32_t hitLow, hitHigh;
    float normalX, normalZ, lateral, longitudinal;
    uint32_t ignoredCount, ignoredIds[4][2];
};
static_assert(offsetof(WorldSweep, hitLow) == 52, "Managed world collision layout");
static_assert(offsetof(WorldSweep, ignoredIds) == 80, "Managed world collision exclusions");

enum Status : int { Valid = 1, Unsupported = 2, NoManager = 3,
    NoObject = 4, InvalidMatrix = 5, NativeException = 6, InvalidRequest = 8 };

std::atomic<bool> g_supported{false};
std::atomic<DWORD> g_renderThread{0}, g_sceneThread{0};
std::atomic<volatile unsigned char*> g_shared{nullptr};
ManagerGetter g_managerGetter = nullptr;
ObjectLookup g_objectLookup = nullptr;
MatrixGetter g_matrixGetter = nullptr;
SceneUpdate g_originalSceneUpdate = nullptr;
SceneCamera g_sceneCamera = nullptr;
SetCamera g_setCamera = nullptr;
uint32_t g_lastFollowSequence = 0;
ULONGLONG g_lastFollowRefresh = 0;
std::atomic<uint32_t> g_sceneCalls{0}, g_endSceneCalls{0};
uint32_t g_applied = 0, g_matrixRejected = 0, g_requestRejected = 0, g_cameraRejected = 0;
ULONGLONG g_nextSceneLog = 0;
bool g_loggedFirstApply = false;

struct FollowRequest {
    uint32_t sequence = 0, low = 0, high = 0, mode = 0;
    float eye[3]{}, aim[3]{};
};

uint32_t Word(const volatile unsigned char* p) {
    return *reinterpret_cast<const volatile uint32_t*>(p);
}
bool HashExecutable(std::array<uint8_t, 32>& digest) {
    wchar_t path[MAX_PATH]{};
    DWORD length = GetModuleFileNameW(nullptr, path, MAX_PATH);
    if (!length || length >= MAX_PATH) return false;
    HANDLE file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr, OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, nullptr);
    if (file == INVALID_HANDLE_VALUE) return false;
    HCRYPTPROV provider = 0;
    HCRYPTHASH hash = 0;
    bool okay = CryptAcquireContextW(&provider, nullptr, nullptr, PROV_RSA_AES, CRYPT_VERIFYCONTEXT) &&
        CryptCreateHash(provider, CALG_SHA_256, 0, 0, &hash);
    uint8_t bytes[65536];
    DWORD count = 0;
    while (okay) {
        if (!ReadFile(file, bytes, sizeof(bytes), &count, nullptr)) { okay = false; break; }
        if (!count) break;
        okay = CryptHashData(hash, bytes, count, 0) != FALSE;
    }
    DWORD hashLength = static_cast<DWORD>(digest.size());
    if (okay) okay = CryptGetHashParam(hash, HP_HASHVAL, digest.data(), &hashLength, 0) &&
        hashLength == digest.size();
    if (hash) CryptDestroyHash(hash);
    if (provider) CryptReleaseContext(provider, 0);
    CloseHandle(file);
    return okay;
}
bool ExecutableAt(const uint8_t* p, size_t length) {
    MEMORY_BASIC_INFORMATION memory{};
    if (VirtualQuery(p, &memory, sizeof(memory)) != sizeof(memory) || memory.State != MEM_COMMIT ||
        (memory.Protect & (PAGE_GUARD | PAGE_NOACCESS))) return false;
    const DWORD protection = memory.Protect & 0xff;
    if (protection != PAGE_EXECUTE && protection != PAGE_EXECUTE_READ &&
        protection != PAGE_EXECUTE_READWRITE && protection != PAGE_EXECUTE_WRITECOPY) return false;
    return reinterpret_cast<uintptr_t>(p) + length <=
        reinterpret_cast<uintptr_t>(memory.BaseAddress) + memory.RegionSize;
}
bool Signature(const uint8_t* p, const uint8_t* expected, size_t length) {
    return ExecutableAt(p, length) && std::memcmp(p, expected, length) == 0;
}
bool MatrixPlausible(const float* matrix) {
    for (int i = 0; i < 16; ++i)
        if (!std::isfinite(matrix[i]) || std::fabs(matrix[i]) > 1000000.f) return false;
    return std::fabs(matrix[12]) < 100000.f && std::fabs(matrix[13]) < 10000.f &&
        std::fabs(matrix[14]) < 100000.f && std::fabs(matrix[15] - 1.f) < 0.25f;
}
Status ReadMatrix(uint32_t low, uint32_t high, float* out) {
    if (!g_supported.load(std::memory_order_acquire)) return Unsupported;
    if (!low && !high) return InvalidRequest;
    if (!out) return InvalidRequest;
    __try {
        void* manager = g_managerGetter();
        if (!manager) return NoManager;
        void* object = g_objectLookup(manager, low, high);
        if (!object) return NoObject;
        alignas(16) float matrix[16]{};
        if (g_matrixGetter(object, matrix) != matrix || !MatrixPlausible(matrix))
            return InvalidMatrix;
        std::memcpy(out, matrix, sizeof(matrix));
        return Valid;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return NativeException; }
}
bool ReadFollowRequest(const volatile unsigned char* shared, FollowRequest& request) {
    __try {
        if (Word(shared) != kMagic) return false;
        const uint32_t before = Word(shared + 4);
        if (!before || (before & 1)) return false;
        request.low = Word(shared + 8);
        request.high = Word(shared + 12);
        request.mode = Word(shared + 16);
        for (int i = 0; i < 3; ++i) {
            const uint32_t eye = Word(shared + 20 + 4 * i);
            const uint32_t aim = Word(shared + 32 + 4 * i);
            std::memcpy(&request.eye[i], &eye, sizeof(eye));
            std::memcpy(&request.aim[i], &aim, sizeof(aim));
        }
        MemoryBarrier();
        if (before != Word(shared + 4)) return false;
        request.sequence = before;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool FollowPlausible(const FollowRequest& request) {
    if (request.mode != 2 || (!request.low && !request.high)) return false;
    for (int i = 0; i < 3; ++i)
        if (!std::isfinite(request.eye[i]) || !std::isfinite(request.aim[i]) ||
            std::fabs(request.eye[i]) > 100.f || std::fabs(request.aim[i]) > 100.f) return false;
    const float dx = request.aim[0] - request.eye[0];
    const float dy = request.aim[1] - request.eye[1];
    const float dz = request.aim[2] - request.eye[2];
    return dx * dx + dy * dy + dz * dz > 0.25f;
}
bool TransformPoint(const float* m, const float* local, Float4& world) {
    const float rightLength = std::sqrt(m[0] * m[0] + m[2] * m[2]);
    const float atLength = std::sqrt(m[8] * m[8] + m[10] * m[10]);
    if (rightLength < 0.2f || atLength < 0.2f) return false;
    world = Float4{m[12] + m[0] / rightLength * local[0] + m[8] / atLength * local[2],
        m[13] + local[1],
        m[14] + m[2] / rightLength * local[0] + m[10] / atLength * local[2], 1.f};
    return true;
}
bool ApplyGraphicCamera(void* scene, const FollowRequest& request, const float* matrix,
    float& eyeReadbackError) {
    __try {
        void* camera = g_sceneCamera(scene);
        if (!camera) return false;
        alignas(16) Float4 eye{}, aim{};
        alignas(16) Float4 up{0.f, 1.f, 0.f, 0.f};
        if (!TransformPoint(matrix, request.eye, eye) ||
            !TransformPoint(matrix, request.aim, aim)) return false;
        static uint64_t lastCar = 0;
        static POINT lastCursor{};
        static bool dragging = false;
        static float yaw = 0.f, pitch = 0.f;
        const uint64_t car = (static_cast<uint64_t>(request.high) << 32) | request.low;
        if (car != lastCar) { lastCar = car; yaw = pitch = 0.f; dragging = false; }
        DWORD foreground = 0;
        GetWindowThreadProcessId(GetForegroundWindow(), &foreground);
        POINT cursor{};
        const bool pressed = foreground == GetCurrentProcessId() &&
            (GetAsyncKeyState(VK_RBUTTON) & 0x8000) && GetCursorPos(&cursor);
        if (pressed && dragging) {
            yaw = std::remainder(yaw - (cursor.x - lastCursor.x) * 0.008f, 6.2831853f);
            pitch += (lastCursor.y - cursor.y) * 0.006f;
            pitch = (std::max)(-0.40f, (std::min)(0.73f, pitch));
        }
        dragging = pressed;
        lastCursor = cursor;
        if (yaw != 0.f || pitch != 0.f) {
            const float dx = eye.x - aim.x, dy = eye.y - aim.y, dz = eye.z - aim.z;
            const float flat = std::hypot(dx, dz);
            const float radius = std::hypot(flat, dy);
            const float angle = std::atan2(dx, dz) + yaw;
            const float elevation = std::atan2(dy, flat) + pitch;
            eye.x = aim.x + radius * std::cos(elevation) * std::sin(angle);
            eye.y = aim.y + radius * std::sin(elevation);
            eye.z = aim.z + radius * std::cos(elevation) * std::cos(angle);
        }
        g_setCamera(camera, &eye, &up, &aim);
        const float* applied = reinterpret_cast<const float*>(reinterpret_cast<const uint8_t*>(camera) + 0x60);
        const float dx = applied[0] - eye.x, dy = applied[1] - eye.y, dz = applied[2] - eye.z;
        eyeReadbackError = std::sqrt(dx * dx + dy * dy + dz * dz);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
void __fastcall HookedSceneUpdate(void* scene, void*) {
    const DWORD thread = GetCurrentThreadId();
    if (g_sceneThread.load(std::memory_order_acquire) != thread) {
        g_sceneThread.store(thread, std::memory_order_release);
        g_sceneCalls.store(0, std::memory_order_release);
    }
    g_sceneCalls.fetch_add(1, std::memory_order_relaxed);
    // The game's update changes the camera, not the object's visual matrix.
    // Read the committed request afterwards so a heartbeat or Q/V transition
    // during the original call cannot invalidate a same-frame adjustment.
    g_originalSceneUpdate(scene);
    FollowRequest request{};
    alignas(16) float matrix[16]{};
    bool ready = false;
    volatile unsigned char* shared = g_shared.load(std::memory_order_acquire);
    bool requested = scene && shared && ReadFollowRequest(shared, request);
    const ULONGLONG now = GetTickCount64();
    if (requested) {
        if (request.sequence != g_lastFollowSequence) {
            g_lastFollowSequence = request.sequence;
            g_lastFollowRefresh = now;
        }
        if (request.mode == 2) {
            if (now - g_lastFollowRefresh > 1000 || !FollowPlausible(request)) ++g_requestRejected;
            else {
                ready = ReadMatrix(request.low, request.high, matrix) == Valid;
                if (!ready) ++g_matrixRejected;
            }
        }
    }
    float eyeError = -1.f;
    if (ready) {
        if (ApplyGraphicCamera(scene, request, matrix, eyeError)) {
            ++g_applied;
            if (!g_loggedFirstApply) {
                g_loggedFirstApply = true;
                Logger::Info("Drive graphic follow first applied sceneThread=" +
                    std::to_string(thread) + " endSceneThread=" +
                    std::to_string(g_renderThread.load(std::memory_order_acquire)) +
                    " eyeReadbackError=" + std::to_string(eyeError));
            }
        } else ++g_cameraRejected;
    }
    if (requested && request.mode == 2 && now >= g_nextSceneLog) {
        g_nextSceneLog = now + 1000;
        Logger::Info("Drive graphic follow qa sceneCalls=" +
            std::to_string(g_sceneCalls.load(std::memory_order_relaxed)) +
            " endSceneCalls=" + std::to_string(g_endSceneCalls.load(std::memory_order_relaxed)) +
            " sceneThread=" + std::to_string(thread) +
            " endSceneThread=" + std::to_string(g_renderThread.load(std::memory_order_acquire)) +
            " applied=" + std::to_string(g_applied) +
            " matrixRejected=" + std::to_string(g_matrixRejected) +
            " requestRejected=" + std::to_string(g_requestRejected) +
            " cameraRejected=" + std::to_string(g_cameraRejected) +
            " guidHigh=" + std::to_string(request.high) +
            " guidLow=" + std::to_string(request.low) +
            " matrixReady=" + std::to_string(ready) +
            " modelPosition=(" + std::to_string(matrix[12]) + "," +
                std::to_string(matrix[13]) + "," + std::to_string(matrix[14]) + ")" +
            " modelUpY=" + std::to_string(matrix[5]) +
            " eyeReadbackError=" + std::to_string(eyeError));
    }
}

void SweepWorldGeometry(WorldSweep* request) {
    __try {
        const auto manager = static_cast<const uint8_t*>(g_spatialManager());
        void* tree = manager ? *reinterpret_cast<void* const*>(manager + 8) : nullptr;
        if (!tree) return;
        float earliest = 2.f;
        for (const float front : {2.12f, -2.12f, 0.f, 1.05f, -1.05f}) {
            for (const float side : {0.f, -0.49f, 0.49f, -0.98f, 0.98f}) {
                if (std::fabs(front) < 2.f && std::fabs(side) < 0.9f) continue;
                const auto fx = request->headingFrom[0], fz = request->headingFrom[1];
                const auto tx = request->headingTo[0], tz = request->headingTo[1];
                const float x = request->from[0] + fx * front + fz * side;
                const float z = request->from[2] + fz * front - fx * side;
                const float dx = request->to[0] + tx * front + tz * side - x;
                const float dz = request->to[2] + tz * front - tx * side - z;
                const float length = std::sqrt(dx * dx + dz * dz);
                if (!std::isfinite(length) || length < 0.001f || length > 2.f) continue;
                const float ux = dx / length, uz = dz / length;
                if ((fx * ux + fz * uz) * front < -0.20f &&
                    (fz * ux - fx * uz) * side < 0.10f) continue;
                constexpr float skin = 0.16f;
                for (const float height : {0.13f, 0.48f, 0.88f, 1.20f}) {
                    const Float4 ray[2] = {{x - ux * skin, request->from[1] + height, z - uz * skin, 1.f},
                        {ux, 0.f, uz, 0.f}};
                    alignas(16) uint8_t hit[48]{};
                    if (!g_worldRaycast(tree, ray, 0x10010, hit)) continue;
                    const float distance = *reinterpret_cast<const float*>(hit + 32);
                    if (!(distance >= 0.f && distance <= length + skin + 0.10f)) continue;
                    const auto shape = *reinterpret_cast<const uint8_t* const*>(hit + 36);
                    const auto normal = reinterpret_cast<const float*>(hit + 16);
                    if (!shape || std::fabs(normal[1]) > 0.8f ||
                        normal[0] * ux + normal[2] * uz >= -0.015f) continue;
                    const auto id = reinterpret_cast<const uint32_t*>(shape + 64);
                    if (!(id[0] || id[1]) || (id[0] == request->low && id[1] == request->high)) continue;
                    bool ignored = false;
                    for (uint32_t i = 0; i < request->ignoredCount && i < 4; ++i)
                        if (id[0] == request->ignoredIds[i][0] && id[1] == request->ignoredIds[i][1]) {
                            ignored = true;
                            break;
                        }
                    if (ignored) continue;
                    const float fraction = (distance - skin) / length;
                    if (fraction >= earliest - 0.015f) continue;
                    earliest = fraction;
                    request->hitLow = id[0];
                    request->hitHigh = id[1];
                    request->normalX = normal[0];
                    request->normalZ = normal[2];
                    request->lateral = side;
                    request->longitudinal = front;
                }
            }
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) { return; }
}

void* __cdecl HookedGetObjectPosition(void* destination, uint32_t low, uint32_t high) {
    void* result = g_originalGetPosition(destination, low, high);
    auto shared = g_shared.load(std::memory_order_acquire);
    if (!shared || *g_simulatorThread != GetCurrentThreadId()) return result;
    DispatchBuildWalls(shared - 8800, low, high);
    // g_shared is relative to the graphical request at absolute ring offset 8800.
    auto request = reinterpret_cast<WorldSweep*>(const_cast<unsigned char*>(shared) + 200);
    if (request->pending != 0x31505753 || request->low != low || request->high != high) return result;
    request->pending = 0;
    SweepWorldGeometry(request);
    return result;
}
}

namespace DriveVisualPose {
void Initialize() {
    std::array<uint8_t, 32> digest{};
    if (!HashExecutable(digest) || digest != kSteamSha256) {
        Logger::Info("Drive visual pose disabled: TS3W.exe SHA-256 is not the validated Steam build.");
        return;
    }
    const auto base = reinterpret_cast<const uint8_t*>(GetModuleHandleW(nullptr));
    if (!base) return;
    const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0 || dos->e_lfanew > 4096) return;
    const auto nt = reinterpret_cast<const IMAGE_NT_HEADERS32*>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR32_MAGIC ||
        nt->OptionalHeader.SizeOfImage <= kLookupRva + sizeof(kLookupBytes)) return;
    if (!Signature(base + kGetterRva, kGetterBytes, sizeof(kGetterBytes)) ||
        !Signature(base + kLookupRva, kLookupBytes, sizeof(kLookupBytes)) ||
        !Signature(base + kMatrixRva, kMatrixBytes, sizeof(kMatrixBytes)) ||
        !Signature(base + kSceneUpdateRva, kSceneUpdateBytes, sizeof(kSceneUpdateBytes)) ||
        !Signature(base + kSceneCameraRva, kSceneCameraBytes, sizeof(kSceneCameraBytes)) ||
        !Signature(base + kSetCameraRva, kSetCameraBytes, sizeof(kSetCameraBytes))) {
        Logger::Error("Drive visual pose disabled: native function signatures differ.");
        return;
    }
    g_managerGetter = reinterpret_cast<ManagerGetter>(const_cast<uint8_t*>(base + kGetterRva));
    g_objectLookup = reinterpret_cast<ObjectLookup>(const_cast<uint8_t*>(base + kLookupRva));
    g_matrixGetter = reinterpret_cast<MatrixGetter>(const_cast<uint8_t*>(base + kMatrixRva));
    g_sceneCamera = reinterpret_cast<SceneCamera>(const_cast<uint8_t*>(base + kSceneCameraRva));
    g_setCamera = reinterpret_cast<SetCamera>(const_cast<uint8_t*>(base + kSetCameraRva));
    g_supported.store(true, std::memory_order_release);
    Logger::Info("Drive visual pose enabled for validated Steam TS3W.exe.");
}

void InstallSceneHook() {
    if (!g_supported.load(std::memory_order_acquire)) return;
    auto base = reinterpret_cast<uint8_t*>(GetModuleHandleW(nullptr));
    if (!base || MH_CreateHook(base + kSceneUpdateRva, &HookedSceneUpdate,
            reinterpret_cast<void**>(&g_originalSceneUpdate)) != MH_OK) {
        Logger::Error("Drive visual pose scene hook unavailable.");
        return;
    }
    Logger::Info("Drive visual pose scene hook installed after camera follow update.");
    g_worldRaycast = reinterpret_cast<WorldRaycast>(base + 0x281e50);
    g_spatialManager = reinterpret_cast<ManagerGetter>(base + 0x286a90);
    g_simulatorThread = reinterpret_cast<const DWORD*>(base + 0xdd8a8c);
    if (MH_CreateHook(base + 0x344db0, &HookedGetObjectPosition,
            reinterpret_cast<void**>(&g_originalGetPosition)) == MH_OK)
        Logger::Info("Drive world geometry ray queries available.");
}

void UpdateShared(volatile unsigned char* shared) {
    g_renderThread.store(GetCurrentThreadId(), std::memory_order_release);
    g_endSceneCalls.fetch_add(1, std::memory_order_relaxed);
    g_shared.store(shared, std::memory_order_release);
}
}
