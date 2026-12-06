#include "logger.h"
#include <Windows.h>
#include <fstream>
#include <filesystem>
#include <mutex>
#include <sstream>
#include <iomanip>

namespace {
std::ofstream g_log;
std::mutex g_mutex;

std::string Timestamp() {
    SYSTEMTIME st{};
    GetLocalTime(&st);
    std::ostringstream out;
    out << std::setfill('0')
        << std::setw(2) << st.wHour << ':'
        << std::setw(2) << st.wMinute << ':'
        << std::setw(2) << st.wSecond << '.'
        << std::setw(3) << st.wMilliseconds;
    return out.str();
}

void Write(const char* level, const std::string& message) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!g_log.is_open()) return;
    g_log << '[' << Timestamp() << "] [" << level << "] " << message << std::endl;
}
}

namespace Logger {
void Initialize() {
    char modulePath[MAX_PATH]{};
    HMODULE self = nullptr;
    GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                       GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                       reinterpret_cast<LPCSTR>(&Initialize), &self);
    GetModuleFileNameA(self, modulePath, MAX_PATH);
    std::string path(modulePath);
    const auto slash = path.find_last_of("\\/");
    path = (slash == std::string::npos ? std::string() : path.substr(0, slash + 1)) + "TS3ChatOverlay.log";
    wchar_t sessionDirectory[32768]{};
    const DWORD count = GetEnvironmentVariableW(L"TS3_MP_SESSION_DIR", sessionDirectory, 32768);
    if (count && count < 32768) {
        g_log.open(std::filesystem::path(sessionDirectory) / L"TS3ChatOverlay.log", std::ios::app);
    }
    if (!g_log.is_open()) g_log.open(path.c_str(), std::ios::app);
    Write("INFO", "Logger started.");
}
void Shutdown() {
    Write("INFO", "Logger stopped.");
    std::lock_guard<std::mutex> lock(g_mutex);
    if (g_log.is_open()) g_log.close();
}
void Info(const std::string& message) { Write("INFO", message); }
void Error(const std::string& message) { Write("ERROR", message); }
}
