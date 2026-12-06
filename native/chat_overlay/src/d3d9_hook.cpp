#include "d3d9_hook.h"
#include "chat_overlay.h"
#include "drive_visual_pose.h"
#include "logger.h"
#include "MinHook.h"
#include "imgui.h"
#include "imgui_impl_dx9.h"
#include "imgui_impl_win32.h"
#include <d3d9.h>
#include <atomic>
#include <thread>

extern LRESULT ImGui_ImplWin32_WndProcHandler(HWND, UINT, WPARAM, LPARAM);

namespace {
using EndSceneFn = HRESULT(__stdcall*)(IDirect3DDevice9*);
using ResetFn = HRESULT(__stdcall*)(IDirect3DDevice9*, D3DPRESENT_PARAMETERS*);

EndSceneFn g_originalEndScene = nullptr;
ResetFn g_originalReset = nullptr;
WNDPROC g_originalWndProc = nullptr;
HWND g_gameWindow = nullptr;
bool g_multiplayerRestrictions = false;
bool g_buildShortcutEnabled = false;
std::atomic<bool> g_initialized{false};
std::atomic<bool> g_installing{false};
std::atomic<unsigned> g_chatPresses{0};
unsigned g_previousChatKeys = 0;

bool ActiveGameWindow() {
    DWORD foregroundProcess = 0;
    GetWindowThreadProcessId(GetForegroundWindow(), &foregroundProcess);
    return g_gameWindow && IsWindowEnabled(g_gameWindow) && foregroundProcess == GetCurrentProcessId();
}

// TS3 can consume window keyboard messages before our window procedure sees
// them. Sample the foreground keyboard each frame, retaining short message taps.
void UpdateChatShortcuts() {
    const unsigned taps = g_chatPresses.exchange(0);
    unsigned down = 0;
    if (GetAsyncKeyState(VK_INSERT) & 0x8000) down |= 1;
    if (GetAsyncKeyState(VK_F7) & 0x8000) down |= 2;
    if (GetAsyncKeyState(VK_ESCAPE) & 0x8000) down |= 4;
    const unsigned pressed = (down | taps) & ~g_previousChatKeys;
    // A window message is already routed to this game's window. Only the
    // system-wide polling fallback needs the foreground check.
    const unsigned shortcuts = ActiveGameWindow() ? pressed : (pressed & taps);
    g_previousChatKeys = down & (g_previousChatKeys | shortcuts);
    if (shortcuts & 2) ChatOverlay::ToggleStyle();
    if (shortcuts & 1) ChatOverlay::Toggle();
    if (shortcuts & 4) ChatOverlay::CloseInput();
}

LRESULT CALLBACK HookedWndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam) {
    static bool delivered[256]{};
    if (msg == WM_KILLFOCUS || (msg == WM_ACTIVATEAPP && !wParam)) {
        ChatOverlay::ClearDriveKeys();
        g_chatPresses.store(0);
        ZeroMemory(delivered, sizeof(delivered));
    }
    const bool keyUp = msg == WM_KEYUP || msg == WM_SYSKEYUP;
    const bool deliverRelease = keyUp && wParam < 256 && delivered[wParam];
    if (deliverRelease) delivered[wParam] = false;
    if (g_multiplayerRestrictions && (msg == WM_KEYDOWN || msg == WM_KEYUP || msg == WM_SYSKEYDOWN || msg == WM_SYSKEYUP)) {
        if ((wParam == VK_F3 && !g_buildShortcutEnabled) || wParam == VK_F5) return 0;
        if (wParam == 'S' && (GetKeyState(VK_CONTROL) & 0x8000)) return 0;
        if (wParam == 'C' && (GetKeyState(VK_CONTROL) & 0x8000) && (GetKeyState(VK_SHIFT) & 0x8000)) return 0;
    }
    const bool keyDown = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
    if (g_initialized.load() && (keyDown || keyUp)) {
        // E0 52 is the dedicated Insert key, independent of its virtual-key mapping.
        const bool insert = wParam == VK_INSERT || ((lParam >> 16) & 0x1ff) == 0x152;
        const unsigned shortcut = insert ? 1U : wParam == VK_F7 ? 2U :
            wParam == VK_ESCAPE && ChatOverlay::WantsKeyboardInput() ? 4U : 0U;
        if (shortcut != 0) {
            if (keyDown && !(lParam & (1L << 30))) g_chatPresses.fetch_or(shortcut);
            if (shortcut != 4U) return 0;
        }
    }

    if (g_initialized.load()) {
        ImGui_ImplWin32_WndProcHandler(hwnd, msg, wParam, lParam);
        // Keyboard focus in the chat must not consume clicks on the world.
        // ImGui still sees every event so an outside click can release text focus.
        switch (msg) {
            case WM_MOUSEMOVE:
            case WM_LBUTTONDOWN:
            case WM_LBUTTONUP:
            case WM_LBUTTONDBLCLK:
            case WM_RBUTTONDOWN:
            case WM_RBUTTONUP:
            case WM_RBUTTONDBLCLK:
            case WM_MBUTTONDOWN:
            case WM_MBUTTONUP:
            case WM_MBUTTONDBLCLK:
            case WM_XBUTTONDOWN:
            case WM_XBUTTONUP:
            case WM_XBUTTONDBLCLK:
            case WM_MOUSEWHEEL:
            case WM_MOUSEHWHEEL:
                if (ChatOverlay::WantsMouseInput()) return 0;
                break;
            case WM_KEYDOWN:
            case WM_KEYUP:
            case WM_CHAR:
            case WM_SYSKEYDOWN:
            case WM_SYSKEYUP:
            case WM_SYSCHAR:
                if (!deliverRelease && ChatOverlay::WantsKeyboardInput()) return 0;
                break;
        }
    }
    // Physical key polling still sees these keys, while the game's camera
    // controller no longer receives its normal movement commands.
    const unsigned movementMode = ChatOverlay::MovementInputMode();
    if (!deliverRelease && movementMode != 0 &&
        (msg == WM_KEYDOWN || msg == WM_KEYUP || msg == WM_SYSKEYDOWN || msg == WM_SYSKEYUP) &&
        (wParam == 'W' || wParam == 'A' || wParam == 'S' || wParam == 'D' || wParam == 'Q' ||
         (movementMode == 1 && (wParam == 'H' || wParam == 'R' || wParam == 'T' ||
         wParam == 'Y' || wParam == 'N' || wParam == 'V')))) return 0;
    // Escape is still delivered to ImGui so the chat can release focus, but
    // cannot open the engine's pause/options menu during a multiplayer session.
    if (g_multiplayerRestrictions && wParam == VK_ESCAPE &&
        (msg == WM_KEYDOWN || msg == WM_KEYUP || msg == WM_SYSKEYDOWN || msg == WM_SYSKEYUP)) return 0;
    if ((msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN) && wParam < 256) delivered[wParam] = true;
    return CallWindowProc(g_originalWndProc, hwnd, msg, wParam, lParam);
}

bool InitializeImGui(IDirect3DDevice9* device) {
    wchar_t multiplayer[4] = {};
    g_multiplayerRestrictions = GetEnvironmentVariableW(L"TS3_MP_SPAWN", multiplayer, 4) == 1 && multiplayer[0] == L'1';
    wchar_t buildDiagnostic[4]{};
    g_buildShortcutEnabled = GetEnvironmentVariableW(L"TS3_MP_LOCAL_BUILD_DIAGNOSTIC", buildDiagnostic, 4) == 1 &&
        buildDiagnostic[0] == L'1';
    if (g_initialized.load()) return true;
    bool expected = false;
    if (!g_installing.compare_exchange_strong(expected, true)) return false;

    D3DDEVICE_CREATION_PARAMETERS params{};
    if (FAILED(device->GetCreationParameters(&params)) || !params.hFocusWindow) {
        Logger::Error("Could not find the game window.");
        g_installing.store(false);
        return false;
    }

    g_gameWindow = params.hFocusWindow;
    IMGUI_CHECKVERSION();
    ImGui::CreateContext();
    ImGuiIO& io = ImGui::GetIO();
    io.ConfigFlags |= ImGuiConfigFlags_NavEnableKeyboard;
    io.IniFilename = nullptr;
    ImGui::StyleColorsDark();

    if (!ImGui_ImplWin32_Init(g_gameWindow) || !ImGui_ImplDX9_Init(device)) {
        Logger::Error("Failed to initialize ImGui backends.");
        ImGui::DestroyContext();
        g_installing.store(false);
        return false;
    }

    SetLastError(0);
    g_originalWndProc = reinterpret_cast<WNDPROC>(
        SetWindowLongPtr(g_gameWindow, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(HookedWndProc))
    );
    if (!g_originalWndProc && GetLastError() != ERROR_SUCCESS) {
        Logger::Error("Failed to install the keyboard/mouse hook.");
        ImGui_ImplDX9_Shutdown();
        ImGui_ImplWin32_Shutdown();
        ImGui::DestroyContext();
        g_installing.store(false);
        return false;
    }

    ChatOverlay::Initialize(g_gameWindow);
    g_initialized.store(true);
    g_installing.store(false);
    Logger::Info("ImGui initialized inside TS3.");
    return true;
}

HRESULT __stdcall HookedEndScene(IDirect3DDevice9* device) {
    if (device && InitializeImGui(device)) {
        ImGui_ImplDX9_NewFrame();
        ImGui_ImplWin32_NewFrame();
        // The game retains its original backbuffer when Windows resizes the
        // window. Match ImGui's coordinates to that buffer and translate the
        // physical cursor so drawn controls and hit testing stay aligned.
        IDirect3DSurface9* target = nullptr;
        D3DSURFACE_DESC desc{};
        RECT client{};
        if (SUCCEEDED(device->GetRenderTarget(0, &target)) && target) {
            if (SUCCEEDED(target->GetDesc(&desc)) && GetClientRect(g_gameWindow, &client) && client.right > 0 && client.bottom > 0) {
                ImGuiIO& io = ImGui::GetIO();
                io.DisplaySize = ImVec2(static_cast<float>(desc.Width), static_cast<float>(desc.Height));
                POINT cursor{};
                if (GetForegroundWindow() == g_gameWindow && GetCursorPos(&cursor) && ScreenToClient(g_gameWindow, &cursor))
                    io.AddMousePosEvent(static_cast<float>(cursor.x) * desc.Width / client.right,
                                        static_cast<float>(cursor.y) * desc.Height / client.bottom);
            }
            target->Release();
        }
        ImGui::NewFrame();
        UpdateChatShortcuts();
        ChatOverlay::Render();
        ImGui::EndFrame();
        ImGui::Render();
        ImGui_ImplDX9_RenderDrawData(ImGui::GetDrawData());
    }
    return g_originalEndScene(device);
}

extern "C" __declspec(dllexport) uint32_t __cdecl TS3DriveKeys() {
    if (!g_initialized.load() || !ActiveGameWindow() || !ChatOverlay::DriveModeActive() ||
        ChatOverlay::WantsKeyboardInput()) return 0;
    uint32_t keys = 0;
    if (GetAsyncKeyState('W') & 0x8000) keys |= 1;
    if (GetAsyncKeyState('S') & 0x8000) keys |= 2;
    if (GetAsyncKeyState('A') & 0x8000) keys |= 4;
    if (GetAsyncKeyState('D') & 0x8000) keys |= 8;
    if (GetAsyncKeyState('Q') & 0x8000) keys |= 16;
    if (ChatOverlay::MovementInputMode() == 2) {
        if (GetAsyncKeyState(VK_SHIFT) & 0x8000) keys |= 2048;
        return keys;
    }
    if (GetAsyncKeyState('H') & 0x8000) keys |= 32;
    if (GetAsyncKeyState('R') & 0x8000) keys |= 64;
    if (GetAsyncKeyState('T') & 0x8000) keys |= 128;
    if (GetAsyncKeyState('Y') & 0x8000) keys |= 256;
    if (GetAsyncKeyState('N') & 0x8000) keys |= 512;
    if (GetAsyncKeyState('V') & 0x8000) keys |= 1024;
    return keys;
}

HRESULT __stdcall HookedReset(IDirect3DDevice9* device, D3DPRESENT_PARAMETERS* params) {
    if (g_initialized.load()) ImGui_ImplDX9_InvalidateDeviceObjects();
    const HRESULT result = g_originalReset(device, params);
    if (SUCCEEDED(result) && g_initialized.load()) ImGui_ImplDX9_CreateDeviceObjects();
    return result;
}

bool GetDeviceMethods(void** endScene, void** reset) {
    WNDCLASSEXA wc{sizeof(WNDCLASSEXA), CS_CLASSDC, DefWindowProcA, 0L, 0L,
                   GetModuleHandleA(nullptr), nullptr, nullptr, nullptr, nullptr,
                   "TS3ChatOverlayDummy", nullptr};
    RegisterClassExA(&wc);
    HWND hwnd = CreateWindowA(wc.lpszClassName, "", WS_OVERLAPPEDWINDOW,
                              0, 0, 100, 100, nullptr, nullptr, wc.hInstance, nullptr);
    if (!hwnd) {
        UnregisterClassA(wc.lpszClassName, wc.hInstance);
        return false;
    }

    IDirect3D9* d3d = Direct3DCreate9(D3D_SDK_VERSION);
    if (!d3d) {
        DestroyWindow(hwnd);
        UnregisterClassA(wc.lpszClassName, wc.hInstance);
        return false;
    }

    D3DPRESENT_PARAMETERS pp{};
    pp.Windowed = TRUE;
    pp.SwapEffect = D3DSWAPEFFECT_DISCARD;
    pp.hDeviceWindow = hwnd;

    IDirect3DDevice9* device = nullptr;
    HRESULT hr = d3d->CreateDevice(D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, hwnd,
        D3DCREATE_SOFTWARE_VERTEXPROCESSING, &pp, &device);
    if (FAILED(hr)) {
        hr = d3d->CreateDevice(D3DADAPTER_DEFAULT, D3DDEVTYPE_REF, hwnd,
            D3DCREATE_SOFTWARE_VERTEXPROCESSING, &pp, &device);
    }

    bool ok = false;
    if (SUCCEEDED(hr) && device) {
        void** vtable = *reinterpret_cast<void***>(device);
        *reset = vtable[16];
        *endScene = vtable[42];
        ok = true;
        device->Release();
    }

    d3d->Release();
    DestroyWindow(hwnd);
    UnregisterClassA(wc.lpszClassName, wc.hInstance);
    return ok;
}
}

namespace D3D9Hook {
bool Install() {
    void* endScene = nullptr;
    void* reset = nullptr;
    if (!GetDeviceMethods(&endScene, &reset)) {
        Logger::Error("Failed to locate Direct3D 9 methods.");
        return false;
    }
    if (MH_Initialize() != MH_OK) {
        Logger::Error("MH_Initialize failed.");
        return false;
    }
    if (MH_CreateHook(endScene, &HookedEndScene, reinterpret_cast<void**>(&g_originalEndScene)) != MH_OK ||
        MH_CreateHook(reset, &HookedReset, reinterpret_cast<void**>(&g_originalReset)) != MH_OK) {
        Logger::Error("Failed to create Direct3D 9 hooks.");
        MH_Uninitialize();
        return false;
    }
    DriveVisualPose::InstallSceneHook();
    if (MH_EnableHook(MH_ALL_HOOKS) != MH_OK) {
        Logger::Error("Failed to enable Direct3D 9 hooks.");
        MH_Uninitialize();
        return false;
    }
    Logger::Info("Hooks Direct3D 9 instalados.");
    return true;
}

void Remove() {
    MH_DisableHook(MH_ALL_HOOKS);
    MH_Uninitialize();
    if (g_initialized.load()) {
        ChatOverlay::Shutdown();
        if (g_originalWndProc && g_gameWindow) {
            SetWindowLongPtr(g_gameWindow, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(g_originalWndProc));
        }
        ImGui_ImplDX9_Shutdown();
        ImGui_ImplWin32_Shutdown();
        ImGui::DestroyContext();
        g_initialized.store(false);
    }
}
}
