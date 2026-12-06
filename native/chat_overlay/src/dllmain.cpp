#include "d3d9_hook.h"
#include "drive_visual_pose.h"
#include "logger.h"
#include <Windows.h>
#include <thread>

namespace {
DWORD WINAPI StartPlugin(LPVOID) {
    Logger::Initialize();
    Logger::Info("TS3ChatOverlay carregado pelo ASI Loader.");
    DriveVisualPose::Initialize();
    if (!D3D9Hook::Install()) {
        Logger::Error("The plugin could not install the overlay.");
    }
    return 0;
}
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        DisableThreadLibraryCalls(module);
        HANDLE thread = CreateThread(nullptr, 0, StartPlugin, nullptr, 0, nullptr);
        if (thread) CloseHandle(thread);
    }
    return TRUE;
}
