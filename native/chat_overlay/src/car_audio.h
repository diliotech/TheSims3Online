#pragma once
#include <Windows.h>

namespace CarAudio {
void Initialize();
void Update(const volatile unsigned char* sharedState, bool foreground);
void Shutdown();
}
