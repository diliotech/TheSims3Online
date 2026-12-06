#pragma once
#include <Windows.h>

namespace DriveVisualPose {
// Shared request at sBufferPtr+8800: +0 magic GFX1, +4 request sequence,
// +8/+12 GUID low/high, +16 mode (0 off, 1 sample, 2 follow), +20..28 eye
// offset xyz, +32..40 aim offset xyz. Managed code marks sequence odd, writes
// fields, then commits the next even sequence at least twice per second.
// The rest of this shared area is unused. Expired follow never moves the camera.
// Steam TS3W.exe only. Called once from the plugin startup thread.
void Initialize();

// Creates an optional pre-draw scene hook inside the already initialized
// MinHook session. Failure leaves the rest of the overlay operational.
void InstallSceneHook();

// Called from D3D9 EndScene only to publish the ring pointer and count frames.
void UpdateShared(volatile unsigned char* shared);
}
