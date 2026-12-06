#pragma once
#include <Windows.h>

namespace ChatOverlay {
void Initialize(HWND gameWindow);
void Shutdown();
void Render();
void Toggle();
void ToggleStyle();
bool CloseInput();
bool IsVisible();
bool WantsMouseInput();
bool WantsKeyboardInput();
bool DriveModeActive();
unsigned MovementInputMode();
void ClearDriveKeys();
}
