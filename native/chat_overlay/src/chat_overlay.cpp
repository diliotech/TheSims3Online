#include "chat_overlay.h"
#include "chat_network.h"
#include "car_audio.h"
#include "drive_visual_pose.h"
#include "logger.h"
#include "../../game_ui_language.h"
#include "imgui.h"
#include <algorithm>
#include <chrono>
#include <cfloat>
#include <cstdio>
#include <cstdint>
#include <cstring>
#include <ctime>
#include <map>
#include <string>
#include <vector>

extern "C" uint32_t __cdecl TS3DriveKeys();

namespace {
struct Message {
    std::string author;
    std::string text;
    std::string time;
};

bool g_visible = true;
bool g_sampStyle = false;
bool g_inputActive = false;
bool g_focusInput = false;
bool g_scrollToBottom = true;
ImFont* g_chatFont = nullptr;
char g_input[256]{};
std::vector<Message> g_messages;
GameUiLanguage g_language = GameUiLanguage::English;
std::map<std::string, std::map<std::string, std::string>> g_words;
volatile unsigned char* g_bubbleView = nullptr;
HWND g_audioWindow = nullptr;
ULONGLONG g_nextRingScan = 0;
std::string g_bubbleText;
LONG g_bubbleSequence = 0;
std::chrono::steady_clock::time_point g_bubbleUntil;
std::string g_radioBanner;
LONG g_radioSequence = 0;
std::chrono::steady_clock::time_point g_radioChanged;
std::string g_rideBanner;
LONG g_rideSequence = 0;
std::chrono::steady_clock::time_point g_rideChanged;

const char* Words(const char* key, const char* fallback) {
    const char* language = g_language == GameUiLanguage::Portuguese ? "pt-BR" :
        g_language == GameUiLanguage::Spanish ? "es" : "en";
    const auto section = g_words.find(language);
    if (section == g_words.end()) return fallback;
    const auto word = section->second.find(key);
    return word == section->second.end() ? fallback : word->second.c_str();
}

void LoadWords() {
    g_words.clear();
    HMODULE module = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            reinterpret_cast<LPCWSTR>(&LoadWords), &module)) return;
    wchar_t file[MAX_PATH]{};
    const DWORD length = GetModuleFileNameW(module, file, MAX_PATH);
    if (!length || length >= MAX_PATH) return;
    wchar_t* slash = wcsrchr(file, L'\\');
    if (!slash) return;
    wcscpy_s(slash + 1, MAX_PATH - (slash + 1 - file), L"TS3ChatOverlay-strings.txt");
    FILE* stream = nullptr;
    if (_wfopen_s(&stream, file, L"rb") || !stream) {
        Logger::Info("Overlay translation catalog could not be opened; using English defaults.");
        return;
    }
    std::string contents;
    char chunk[4096]; size_t count;
    while ((count = fread(chunk, 1, sizeof(chunk), stream)) != 0 && contents.size() < 65536)
        contents.append(chunk, count);
    fclose(stream);
    if (contents.size() >= 3 && static_cast<unsigned char>(contents[0]) == 0xef &&
        static_cast<unsigned char>(contents[1]) == 0xbb && static_cast<unsigned char>(contents[2]) == 0xbf)
        contents.erase(0, 3);
    std::string language;
    size_t at = 0;
    while (at < contents.size()) {
        const size_t end = contents.find('\n', at);
        std::string line = contents.substr(at, end == std::string::npos ? std::string::npos : end - at);
        at = end == std::string::npos ? contents.size() : end + 1;
        if (!line.empty() && line.back() == '\r') line.pop_back();
        if (line.empty() || line.front() == '#') continue;
        if (line == "[en]" || line == "[pt-BR]" || line == "[es]") { language = line.substr(1, line.size() - 2); continue; }
        const size_t equal = line.find('=');
        if (!language.empty() && equal != std::string::npos && equal > 0)
            g_words[language][line.substr(0, equal)] = line.substr(equal + 1);
    }
}

bool EndsWith(const std::string& text, const char* suffix) {
    const size_t length = std::strlen(suffix);
    return text.size() >= length && text.compare(text.size() - length, length, suffix) == 0;
}

std::string TranslateSystem(const std::string& line) {
    struct Fixed { const char* en; const char* key; };
    const Fixed fixed[] = {
        {"invalid server configuration.", "system.invalidConfig"},
        {"network unavailable.", "system.networkUnavailable"},
        {"connection lost; retrying.", "system.connectionLost"},
        {"game synchronization bridge connected.", "system.bridgeConnected"},
        {"select a Sim to display the message above them.", "system.selectSim"},
        {"The interaction ended because a participant left the room.", "action.participantLeft"},
        {"The player who started the action left the room.", "action.sourceLeft"},
        {"The Sim or object is busy and the action queue is full.", "action.queueFull"},
        {"Your Sim is not ready to start this action yet.", "action.simNotReady"},
        {"The action was interrupted to synchronize a joining player.", "action.joinBarrier"},
        {"Wait for the other player to finish joining before starting an action.", "action.waitForJoin"},
        {"The server could not confirm this action.", "action.unconfirmed"},
    };
    for (const Fixed& item : fixed) if (line == item.en) return Words(item.key, item.en);
    struct Status { const char* en; const char* key; };
    const Status statuses[] = {
        {" joined and is loading.", "system.joined"},
        {" is loading.", "system.loading"},
        {" appeared in the world.", "system.appeared"},
        {" loaded the world and is ready.", "system.worldReady"},
        {" is ready.", "system.ready"},
        {"'s game bridge connected.", "system.playerBridge"},
        {" disconnected or left.", "system.disconnected"},
        {" left.", "system.left"},
        {" selected a Sim.", "system.selectedSim"},
        {" started an interaction.", "system.startedInteraction"},
        {" queued an interaction.", "system.queuedInteraction"},
        {" canceled an interaction.", "system.canceledInteraction"},
        {" changed an object.", "system.changedObject"},
        {" removed an object.", "system.removedObject"},
        {" changed walls.", "system.changedWalls"},
    };
    for (const Status& item : statuses)
        if (EndsWith(line, item.en))
            return line.substr(0, line.size() - std::strlen(item.en)) + Words(item.key, item.en);
    const size_t event = line.find(": game event #");
    if (event != std::string::npos)
        return line.substr(0, event + 2) + Words("system.gameEvent", "game event #") + line.substr(event + 14);
    return line;
}

volatile unsigned char* FindBubbleView() {
    SYSTEM_INFO info{}; GetSystemInfo(&info);
    uintptr_t at = reinterpret_cast<uintptr_t>(info.lpMinimumApplicationAddress);
    const uintptr_t end = reinterpret_cast<uintptr_t>(info.lpMaximumApplicationAddress);
    MEMORY_BASIC_INFORMATION block{};
    while (at < end && VirtualQuery(reinterpret_cast<void*>(at), &block, sizeof(block)) == sizeof(block)) {
        const uintptr_t next = reinterpret_cast<uintptr_t>(block.BaseAddress) + block.RegionSize;
        if (next <= at) break;
        if (block.State == MEM_COMMIT && block.Type == MEM_PRIVATE && block.RegionSize >= 8 * 1024 * 1024 &&
            (block.Protect == PAGE_READWRITE || block.Protect == PAGE_EXECUTE_READWRITE)) {
            __try {
                volatile unsigned char* p = reinterpret_cast<volatile unsigned char*>(block.BaseAddress);
                for (size_t i = 0; i + 155888 <= block.RegionSize; i += 4) {
                    if (p[i]=='T' && p[i+1]=='S' && p[i+2]=='3' && p[i+3]=='N' && p[i+4]=='E' && p[i+5]=='T' &&
                        p[i+6]=='R' && p[i+7]=='I' && p[i+8]=='N' && p[i+9]=='G' && p[i+10]=='V' && p[i+11]=='0' &&
                        p[i+12]=='0' && p[i+13]=='2' && p[i+14]=='!' && p[i+15]=='!') return p+i+8336;
                }
            } __except (EXCEPTION_EXECUTE_HANDLER) { }
        }
        at = next;
    }
    return nullptr;
}
void UpdateBubbles() {
    if (!g_bubbleView && GetTickCount64() >= g_nextRingScan) { g_nextRingScan = GetTickCount64() + 1000; g_bubbleView = FindBubbleView(); }
    // The game's managed VM reads this aligned slot directly; P/Invoke cannot
    // resolve arbitrary functions exported by the ASI loader.
    if (g_bubbleView) {
        const LONG keys = static_cast<LONG>(TS3DriveKeys());
        const LONG previous = InterlockedExchange(reinterpret_cast<volatile LONG*>(g_bubbleView + 40), keys);
        if (keys != previous && ChatOverlay::DriveModeActive())
            Logger::Info("Drive input mask=" + std::to_string(keys));
    }
    for (const auto& bubble : ChatNetwork::DrainBubbles()) {
        if (!g_bubbleView) continue;
        g_bubbleText = bubble.text;
        g_bubbleUntil = std::chrono::steady_clock::now() + std::chrono::seconds(8);
        *reinterpret_cast<volatile unsigned long long*>(g_bubbleView + 8) = bubble.sim;
        InterlockedExchange(reinterpret_cast<volatile LONG*>(g_bubbleView + 20), 0);
        g_bubbleSequence = InterlockedIncrement(reinterpret_cast<volatile LONG*>(g_bubbleView + 4));
    }
    if (!g_bubbleView || g_bubbleText.empty() || std::chrono::steady_clock::now() >= g_bubbleUntil ||
        *reinterpret_cast<volatile LONG*>(g_bubbleView + 16) != g_bubbleSequence ||
        !*reinterpret_cast<volatile LONG*>(g_bubbleView + 20)) return;
    const float x = *reinterpret_cast<volatile float*>(g_bubbleView + 24);
    const float y = *reinterpret_cast<volatile float*>(g_bubbleView + 28);
    const ImVec2 size = ImGui::CalcTextSize(g_bubbleText.c_str(), nullptr, false, 260.0f);
    const ImVec2 p(x - size.x * 0.5f, y - size.y - 12.0f);
    ImDrawList* draw = ImGui::GetForegroundDrawList();
    draw->AddRectFilled(ImVec2(p.x - 6, p.y - 4), ImVec2(p.x + size.x + 6, p.y + size.y + 4), IM_COL32(15, 15, 15, 220), 5.0f);
    draw->AddText(ImGui::GetFont(), ImGui::GetFontSize(), p, IM_COL32_WHITE, g_bubbleText.c_str(), nullptr, 260.0f);
}

void DrawRadioBanner() {
    if (!g_bubbleView) return;
    volatile unsigned char* header = g_bubbleView + (8600 - 8336);
    if (*reinterpret_cast<volatile LONG*>(header) == 0x31444152) {
        const LONG sequence = *reinterpret_cast<volatile LONG*>(header + 4);
        if (!(sequence & 1) && sequence != g_radioSequence) {
            const LONG length = *reinterpret_cast<volatile LONG*>(header + 8);
            if (length >= 0 && length <= 64) {
                char name[65]{};
                for (LONG i = 0; i < length; ++i) name[i] = static_cast<char>(header[12 + i]);
                MemoryBarrier();
                if (*reinterpret_cast<volatile LONG*>(header + 4) == sequence) {
                    g_radioSequence = sequence;
                    g_radioBanner.assign(name, length);
                    g_radioChanged = std::chrono::steady_clock::now();
                }
            }
        }
    }
    if (g_radioBanner.empty()) return;
    const float age = std::chrono::duration<float>(std::chrono::steady_clock::now() - g_radioChanged).count();
    const float alpha = std::clamp(std::min(age / 0.28f, (3.5f - age) / 0.65f), 0.f, 1.f);
    if (alpha <= 0.f) return;
    ImFont* font = ImGui::GetFont();
    const float fontSize = ImGui::GetFontSize() * 1.45f;
    const ImVec2 size = font->CalcTextSizeA(fontSize, FLT_MAX, 0.f, g_radioBanner.c_str());
    const float x = (ImGui::GetIO().DisplaySize.x - size.x) * 0.5f, y = 46.f;
    ImDrawList* draw = ImGui::GetForegroundDrawList();
    draw->AddRectFilled(ImVec2(x - 22.f, y - 11.f), ImVec2(x + size.x + 22.f, y + size.y + 11.f),
        IM_COL32(10, 16, 22, static_cast<int>(172.f * alpha)), 7.f);
    draw->AddText(font, fontSize, ImVec2(x, y), IM_COL32(255, 255, 255, static_cast<int>(255.f * alpha)), g_radioBanner.c_str());
}

void DrawDriveControls() {
    static unsigned previous = 0;
    static std::chrono::steady_clock::time_point entered, changed;
    const unsigned state = g_bubbleView ?
        *reinterpret_cast<volatile unsigned*>(g_bubbleView + (8384 - 8336)) : 0U;
    const unsigned mode = state & 15U;
    if (mode < 1 || mode > 3) { previous = 0; return; }
    const auto now = std::chrono::steady_clock::now();
    if (!previous || (previous >> 8) != (state >> 8)) entered = now;
    if (previous != state) changed = now;
    previous = state;
    const float entryAge = std::chrono::duration<float>(now - entered).count();
    const float changeAge = std::chrono::duration<float>(now - changed).count();
    const bool help = entryAge < 10.f;
    if (!help && changeAge >= 2.8f) return;
    const char* title = mode == 1 ? Words("drive.follow", "Follow camera") :
        mode == 2 ? Words("drive.segments", "Fixed camera shots") : Words("drive.free", "Free camera");
    std::string text = title;
    if (help) {
        text += "\n";
        text += Words("drive.cameraKeys", "V  Switch between follow, fixed shots and free camera");
        if (!(state & 0x10U)) {
            text += "\n";
            text += Words("drive.pedals", "W  Accelerate    S  Brake / reverse");
            text += "\n";
            text += Words("drive.steer", "A / D  Steer    H  Horn");
            text += "\n";
            text += Words("drive.radio", "R  Next station    T  Radio on / off");
        }
        text += "\n";
        text += Words("drive.exit", "Q  Leave vehicle");
    }
    const auto screen = ImGui::GetIO().DisplaySize;
    ImFont* font = ImGui::GetFont();
    const float fontSize = ImGui::GetFontSize();
    const float wrap = std::min(365.f, std::max(120.f, screen.x * 0.44f - 24.f));
    const ImVec2 size = font->CalcTextSizeA(fontSize, FLT_MAX, wrap, text.c_str());
    const ImVec2 pos(std::max(12.f, screen.x - size.x - 20.f),
        std::max(118.f, screen.y * 0.53f - size.y));
    const int alpha = static_cast<int>(255.f * std::clamp(
        std::max(10.f - entryAge, 2.8f - changeAge) / 0.4f, 0.f, 1.f));
    ImDrawList* draw = ImGui::GetForegroundDrawList();
    draw->AddRectFilled(ImVec2(pos.x - 8.f, pos.y - 6.f),
        ImVec2(pos.x + size.x + 8.f, pos.y + size.y + 6.f), IM_COL32(10, 16, 22, alpha * 3 / 4), 5.f);
    draw->AddText(font, fontSize, pos, IM_COL32(255, 255, 255, alpha), text.c_str(), nullptr, wrap);
}

std::string RideBannerText(unsigned int message, unsigned long long playerSim) {
    const char* key = nullptr;
    const char* fallback = nullptr;
    switch (message) {
        case 1: key = "ride.promptStopped"; fallback = "{player} requests a ride. Y accept  N decline"; break;
        case 2: key = "ride.promptMoving"; fallback = "{player} requests a ride. Stop to accept  N decline"; break;
        case 3: key = "ride.waiting"; fallback = "Waiting to confirm {player}'s ride..."; break;
        case 4: key = "ride.moveCloser"; fallback = "Move closer to {player} to accept the ride"; break;
        case 5: key = "ride.stopCar"; fallback = "Stop the car to accept {player}'s ride"; break;
        case 6: key = "ride.accepted"; fallback = "Accepted {player}'s ride"; break;
        case 7: key = "ride.declinedDriver"; fallback = "Declined {player}'s ride"; break;
        case 8: key = "ride.declinedPassenger"; fallback = "{player} declined your ride request"; break;
        default: return {};
    }
    const auto players = ChatNetwork::Players();
    const auto player = std::find_if(players.begin(), players.end(), [playerSim](const ChatNetwork::Player& item) {
        return item.sim == playerSim;
    });
    const std::string name = player != players.end() ? player->name :
        std::string(Words("ride.playerFallback", "Player")) + " " +
            std::to_string(playerSim >= 0x5453335000000000ULL ? playerSim - 0x5453335000000000ULL : 0);
    std::string result = Words(key, fallback);
    const size_t marker = result.find("{player}");
    if (marker != std::string::npos) result.replace(marker, 8, name);
    return result;
}

void DrawRideBanner() {
    if (!g_bubbleView) return;
    volatile unsigned char* header = g_bubbleView + (8688 - 8336);
    if (*reinterpret_cast<volatile LONG*>(header) == 0x31444952) {
        const LONG sequence = *reinterpret_cast<volatile LONG*>(header + 4);
        if (!(sequence & 1) && sequence != g_rideSequence) {
            const unsigned int message = *reinterpret_cast<volatile unsigned int*>(header + 8);
            const unsigned long long player = *reinterpret_cast<volatile unsigned long long*>(header + 12);
            MemoryBarrier();
            if (*reinterpret_cast<volatile LONG*>(header + 4) == sequence) {
                g_rideSequence = sequence;
                g_rideBanner = RideBannerText(message, player);
                g_rideChanged = std::chrono::steady_clock::now();
            }
        }
    }
    if (g_rideBanner.empty()) return;
    const float age = std::chrono::duration<float>(std::chrono::steady_clock::now() - g_rideChanged).count();
    const float alpha = std::clamp(std::min(age / 0.18f, (4.5f - age) / 0.5f), 0.f, 1.f);
    if (alpha <= 0.f) return;
    ImFont* font = ImGui::GetFont();
    const float fontSize = ImGui::GetFontSize() * 1.10f;
    const float wrap = std::max(240.f, ImGui::GetIO().DisplaySize.x - 56.f);
    const ImVec2 size = font->CalcTextSizeA(fontSize, FLT_MAX, wrap, g_rideBanner.c_str());
    const float x = (ImGui::GetIO().DisplaySize.x - size.x) * 0.5f, y = 94.f;
    ImDrawList* draw = ImGui::GetForegroundDrawList();
    draw->AddRectFilled(ImVec2(x - 16.f, y - 7.f), ImVec2(x + size.x + 16.f, y + size.y + 7.f),
        IM_COL32(10, 16, 22, static_cast<int>(172.f * alpha)), 6.f);
    draw->AddText(font, fontSize, ImVec2(x, y), IM_COL32(255, 255, 255, static_cast<int>(255.f * alpha)),
        g_rideBanner.c_str(), nullptr, wrap);
}

void DrawPlayerNames() {
    if (!g_bubbleView) return;
    volatile unsigned char* header = g_bubbleView + (155680 - 8336);
    if (*reinterpret_cast<volatile unsigned long*>(header) != 0x314c504d) return;
    const LONG sequence = *reinterpret_cast<volatile LONG*>(header + 4);
    if (sequence & 1) return;
    const LONG count = *reinterpret_cast<volatile LONG*>(header + 8);
    if (count < 0 || count > 8) return;
    struct Anchor { unsigned long long sim; float x, y; bool visible; } anchors[8]{};
    for (LONG i = 0; i < count; ++i) {
        volatile unsigned char* item = header + 16 + i * 24;
        anchors[i] = {*reinterpret_cast<volatile unsigned long long*>(item),
                      *reinterpret_cast<volatile float*>(item + 8), *reinterpret_cast<volatile float*>(item + 12),
                      *reinterpret_cast<volatile LONG*>(item + 16) != 0};
    }
    MemoryBarrier();
    if (*reinterpret_cast<volatile LONG*>(header + 4) != sequence) return;
    const auto players = ChatNetwork::Players();
    ImDrawList* draw = ImGui::GetForegroundDrawList();
    for (LONG i = 0; i < count; ++i) {
        const auto& anchor = anchors[i];
        if (!anchor.visible) continue;
        const auto player = std::find_if(players.begin(), players.end(), [&](const ChatNetwork::Player& item) { return item.sim == anchor.sim; });
        const std::string name = player == players.end() ?
            std::string(Words("ride.playerFallback", "Player")) + " " + std::to_string(anchor.sim - 0x5453335000000000ULL) : player->name;
        const ImVec2 size = ImGui::CalcTextSize(name.c_str());
        // Chat grows upward from the head; the permanent name stays below it.
        const ImVec2 p(anchor.x - size.x * 0.5f, anchor.y + 6.0f);
        draw->AddRectFilled(ImVec2(p.x - 5, p.y - 3), ImVec2(p.x + size.x + 5, p.y + size.y + 3), IM_COL32(12, 24, 34, 205), 4.0f);
        draw->AddText(p, IM_COL32(164, 224, 255, 255), name.c_str());
    }
}

void AddMessage(const std::string& author, const std::string& text) {
    std::time_t now = std::time(nullptr);
    std::tm local{};
    localtime_s(&local, &now);
    char time[16]{};
    std::strftime(time, sizeof(time), "%H:%M:%S", &local);
    g_messages.push_back({author, text, time});
    if (g_messages.size() > 200) {
        g_messages.erase(g_messages.begin(), g_messages.begin() + 50);
    }
    g_scrollToBottom = true;
}

bool SendInput() {
    std::string text(g_input);
    const auto first = text.find_first_not_of(" \t\r\n");
    const auto last = text.find_last_not_of(" \t\r\n");
    if (first == std::string::npos) return false;
    text = text.substr(first, last - first + 1);
    if (!ChatNetwork::Send(text)) { AddMessage("System", Words("chat.sendFailed",
        "Chat disconnected or queue full; message not sent.")); return false; }
    std::memset(g_input, 0, sizeof(g_input));
    g_focusInput = true;
    return true;
}

void RenderSampChat() {
    const ImVec2 screen = ImGui::GetIO().DisplaySize;
    if (screen.x < 320.f || screen.y < 300.f) return;
    // TS3's action queue occupies the upper-left strip. Keep the chat below it.
    const float x = 18.f, top = std::max(138.f, screen.y * 0.145f);
    const float padding = 12.f;
    const float width = std::min(620.f, screen.x * 0.52f);
    const float height = std::min(280.f, screen.y * 0.32f);
    ImFont* font = ImGui::GetFont();
    const float size = ImGui::GetFontSize();
    const float textWidth = width - 2 * padding;
    struct Line { std::string time, name, body; bool system; float bodyHeight, height; };
    std::vector<Line> lines;
    float used = 0.f;
    for (auto it = g_messages.rbegin(); it != g_messages.rend() && lines.size() < 14; ++it) {
        std::string name = it->author, body = it->text;
        if (name.empty()) {
            const size_t colon = body.find(':');
            if (colon != std::string::npos && colon > 0 && colon <= 32) {
                name = body.substr(0, colon);
                body.erase(0, colon + 1);
                if (!body.empty() && body.front() == ' ') body.erase(0, 1);
            }
        }
        const bool system = name == "System";
        const std::string label = system ? Words("chat.system", "System") : name;
        const float bodyHeight = font->CalcTextSizeA(size, FLT_MAX, textWidth, body.c_str()).y;
        const float lineHeight = size + 2.f + bodyHeight + 8.f;
        if (used + lineHeight > height && !lines.empty()) break;
        lines.push_back({it->time, label, body, system, bodyHeight, lineHeight});
        used += lineHeight;
    }
    ImDrawList* draw = ImGui::GetForegroundDrawList();
    const float bottom = top + std::min(used, height) + padding;
    draw->AddRectFilled(ImVec2(x, top), ImVec2(x + width, bottom), IM_COL32(13, 19, 29, 235), 7.f);
    draw->PushClipRect(ImVec2(x + padding, top + 8.f), ImVec2(x + width - padding, bottom - 4.f), true);
    float y = top + 8.f;
    for (auto it = lines.rbegin(); it != lines.rend(); ++it) {
        const float timeWidth = font->CalcTextSizeA(size, FLT_MAX, 0.f, it->time.c_str()).x;
        const float timeX = x + width - padding - timeWidth;
        draw->PushClipRect(ImVec2(x + padding, y), ImVec2(timeX - 8.f, y + size), true);
        draw->AddText(font, size, ImVec2(x + padding, y),
                      it->system ? IM_COL32(255, 211, 140, 255) : IM_COL32(153, 221, 255, 255), it->name.c_str());
        draw->PopClipRect();
        draw->AddText(font, size, ImVec2(timeX, y), IM_COL32(177, 190, 207, 255), it->time.c_str());
        const float bodyY = y + size + 2.f - std::max(0.f, it->bodyHeight + size + 10.f - height);
        draw->PushClipRect(ImVec2(x + padding, y + size + 2.f), ImVec2(x + width - padding, bottom), true);
        draw->AddText(font, size, ImVec2(x + padding, bodyY), IM_COL32_WHITE, it->body.c_str(), nullptr, textWidth);
        draw->PopClipRect();
        y += it->height;
    }
    draw->PopClipRect();
    const char* openInput = Words("chat.openInput", "Write a message (Insert)");
    ImGui::SetNextWindowPos(ImVec2(x, bottom + 4.f), ImGuiCond_Always);
    ImGui::SetNextWindowSize(ImVec2(g_inputActive ? width : ImGui::CalcTextSize(openInput).x + 20.f,
                                   size + 12.f), ImGuiCond_Always);
    const ImGuiWindowFlags flags = ImGuiWindowFlags_NoDecoration | ImGuiWindowFlags_NoMove |
        ImGuiWindowFlags_NoSavedSettings | ImGuiWindowFlags_NoBackground | ImGuiWindowFlags_NoScrollbar;
    ImGui::PushStyleVar(ImGuiStyleVar_WindowPadding, ImVec2(0.f, 0.f));
    ImGui::PushStyleVar(ImGuiStyleVar_FramePadding, ImVec2(10.f, 6.f));
    if (ImGui::Begin("##SampChatInput", nullptr, flags)) {
        if (g_inputActive) {
            ImGui::SetNextItemWidth(-1.f);
            if (g_focusInput) { ImGui::SetKeyboardFocusHere(); g_focusInput = false; }
            const bool enter = ImGui::InputTextWithHint("##SampMessage", Words("chat.messageHint", "Message..."),
                g_input, sizeof(g_input), ImGuiInputTextFlags_EnterReturnsTrue);
            if (enter && SendInput()) ChatOverlay::CloseInput();
            else if (enter) g_focusInput = true;
        } else if (ImGui::Button(openInput)) {
            ChatOverlay::Toggle();
        }
    }
    ImGui::End();
    ImGui::PopStyleVar(2);
}

}

namespace ChatOverlay {
void Initialize(HWND gameWindow) {
    auto* fonts = ImGui::GetIO().Fonts;
    fonts->AddFontDefault();
    ImFontConfig chatFont;
    chatFont.SizePixels = 17.f;
    g_chatFont = fonts->AddFontDefault(&chatFont);
    g_language = ReadGameUiLanguage();
    LoadWords();
    g_audioWindow = gameWindow;
    CarAudio::Initialize();
    g_messages.clear();
    ChatNetwork::Start();
    AddMessage("System", Words("chat.connecting", "Connecting to chat..."));
    AddMessage("System", Words("chat.controls", "Insert: write a message. F7: change chat style."));
    Logger::Info("ChatOverlay initialized.");
}

void Shutdown() {
    ClearDriveKeys();
    CarAudio::Shutdown();
    g_audioWindow = nullptr;
    ChatNetwork::Stop();
    g_bubbleView = nullptr;
    g_messages.clear();
    Logger::Info("ChatOverlay shut down.");
}

void Toggle() {
    if (g_sampStyle) {
        g_inputActive = !g_inputActive;
        g_focusInput = g_inputActive;
        Logger::Info(g_inputActive ? "Insert: message field opened." : "Insert: message field closed.");
        return;
    }
    g_visible = !g_visible;
    if (g_visible) g_focusInput = true;
}

void ToggleStyle() {
    g_sampStyle = !g_sampStyle;
    g_visible = true;
    g_inputActive = false;
    g_focusInput = false;
    AddMessage("System", g_sampStyle ? Words("chat.sampEnabled", "SAMP chat enabled. F7 restores the classic window.") :
        Words("chat.classicEnabled", "Classic chat enabled. F7 restores SAMP style."));
}

bool CloseInput() {
    if (!g_sampStyle || !g_inputActive) return false;
    g_inputActive = false; g_focusInput = false;
    return true;
}

bool IsVisible() { return g_sampStyle || g_visible; }

bool WantsMouseInput() {
    if (!IsVisible() || ImGui::GetCurrentContext() == nullptr) return false;
    return ImGui::GetIO().WantCaptureMouse;
}

bool WantsKeyboardInput() {
    if (g_sampStyle) return g_inputActive;
    return g_visible && ImGui::GetCurrentContext() && ImGui::GetIO().WantTextInput;
}

bool DriveModeActive() {
    return MovementInputMode() != 0;
}

unsigned MovementInputMode() {
    return g_bubbleView ? *reinterpret_cast<volatile unsigned*>(g_bubbleView + 44) : 0;
}

void ClearDriveKeys() {
    if (g_bubbleView) InterlockedExchange(reinterpret_cast<volatile LONG*>(g_bubbleView + 40), 0);
}

void Render() {
    for (const auto& line : ChatNetwork::Drain()) {
        if (line.compare(0, 8, "System: ") == 0) AddMessage("System", TranslateSystem(line.substr(8)));
        else if (line.compare(0, 9, "Sistema: ") == 0) AddMessage("System", line.substr(9));
        else AddMessage("", line);
    }
    UpdateBubbles();
    // EndScene reads the completed visual transform on the graphics thread.
    DriveVisualPose::UpdateShared(g_bubbleView ? g_bubbleView + (8800 - 8336) : nullptr);
    CarAudio::Update(g_bubbleView ? g_bubbleView + 64 : nullptr, GetForegroundWindow() == g_audioWindow);
    DrawRadioBanner();
    DrawDriveControls();
    DrawRideBanner();
    DrawPlayerNames();
    if (g_sampStyle) {
        ImGui::PushFont(g_chatFont);
        RenderSampChat();
        ImGui::PopFont();
        return;
    }
    if (!g_visible) return;

    ImGui::SetNextWindowSize(ImVec2(430.0f, 300.0f), ImGuiCond_FirstUseEver);
    ImGui::SetNextWindowPos(ImVec2(22.0f, 80.0f), ImGuiCond_FirstUseEver);

    const ImGuiWindowFlags flags = ImGuiWindowFlags_NoCollapse;
    const std::string title = std::string(Words("chat.title", "TS3 Multiplayer Chat")) + "###TS3MultiplayerChat";
    if (!ImGui::Begin(title.c_str(), &g_visible, flags)) {
        ImGui::End();
        return;
    }

    const std::string name = ChatNetwork::Name();
    ImGui::TextDisabled("%s | %s", name.empty() ? Words("chat.connectingShort", "Connecting") : name.c_str(),
        ChatNetwork::Connected() ? Words("chat.connected", "connected") : Words("chat.disconnected", "disconnected"));
    ImGui::Separator();

    const float footer = ImGui::GetFrameHeightWithSpacing() + 8.0f;
    if (ImGui::BeginChild("ChatHistory", ImVec2(0, -footer), true, ImGuiWindowFlags_HorizontalScrollbar)) {
        for (const Message& message : g_messages) {
            if (message.author == "System") {
                ImGui::PushStyleColor(ImGuiCol_Text, ImVec4(0.65f, 0.78f, 1.0f, 1.0f));
            }
            if (message.author.empty()) ImGui::TextWrapped("%s", message.text.c_str());
            else ImGui::TextWrapped("%s: %s", message.author == "System" ? Words("chat.system", "System") : message.author.c_str(), message.text.c_str());
            if (message.author == "System") ImGui::PopStyleColor();
        }
        if (g_scrollToBottom) {
            ImGui::SetScrollHereY(1.0f);
            g_scrollToBottom = false;
        }
    }
    ImGui::EndChild();

    ImGui::SetNextItemWidth(-82.0f);
    if (g_focusInput) {
        ImGui::SetKeyboardFocusHere();
        g_focusInput = false;
    }
    const bool enter = ImGui::InputTextWithHint(
        "##message",
        Words("chat.messageHint", "Message..."),
        g_input,
        sizeof(g_input),
        ImGuiInputTextFlags_EnterReturnsTrue
    );
    ImGui::SameLine();
    const bool clicked = ImGui::Button(Words("chat.send", "Send"), ImVec2(72.0f, 0.0f));
    if (enter || clicked) SendInput();

    ImGui::End();
}
}
