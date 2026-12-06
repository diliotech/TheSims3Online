#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <windows.h>
#include <shlobj.h>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <cstddef>
#include <cwchar>
#include <vector>
#include "network_transport.h"
#include "base_game_filter.h"
#include "ring_bridge_strings.h"

#pragma comment(lib, "user32.lib")

// Experimental SPSC ring: producer is the game's simulator thread, consumer is
// this worker. Header offsets 16/20/24 are write/read/dropped; entries are 32 B.
static volatile LONG running = 0;
static bool baseGameFilterFailed = false;
static bool profileHookFailed = false;
static void Log(const char* msg);
static bool RelayControlOriginValid(uint32_t type, const char* source, uint64_t target) {
    const bool server = !strcmp(source, "0-0");
    const bool serverOnly = type == 0xffffffad || type == 0xffffffc2 || type == 0xffffffc3 || type == 0xffffffc4 || type == 0xffffffc6;
    const bool serverAllowed = serverOnly || type == 0xffffffc7 || (type == 0xffffffb1 && target == 3);
    return server ? serverAllowed : !serverOnly;
}
static wchar_t testDocuments[MAX_PATH] = {};
#pragma pack(push, 4)
struct PlayerConfiguration {
    uint32_t magic;
    uint32_t enabled;
    uint32_t slot;
    volatile LONG ready;
    wchar_t playerId[64];
    wchar_t name[64];
    wchar_t sessionDirectory[1024];
    wchar_t libraryPath[1024];
};
struct FileMailbox {
    volatile LONG state;
    uint32_t operation;
    uint32_t result;
    uint32_t error;
    wchar_t source[1024];
    wchar_t destination[1024];
};
struct FatalMailbox {
    volatile LONG state;
    volatile LONG flags;
    wchar_t code[64];
    wchar_t message[1024];
};
struct ManagedLogRing {
    volatile LONG write;
    volatile LONG read;
    volatile LONG dropped;
    uint32_t reserved;
    wchar_t entries[64][1024];
};
#pragma pack(pop)
static_assert(sizeof(wchar_t) == 2, "The VM mailbox requires UTF-16 wchar_t");
static_assert(offsetof(PlayerConfiguration, ready) == 12, "configuration ready offset");
static_assert(offsetof(PlayerConfiguration, playerId) == 16, "configuration id offset");
static_assert(offsetof(PlayerConfiguration, name) == 144, "configuration name offset");
static_assert(offsetof(PlayerConfiguration, sessionDirectory) == 272, "configuration session offset");
static_assert(offsetof(PlayerConfiguration, libraryPath) == 2320, "configuration library offset");
static_assert(sizeof(PlayerConfiguration) == 4368, "configuration size");
static_assert(offsetof(FileMailbox, operation) == 4, "mailbox operation offset");
static_assert(offsetof(FileMailbox, result) == 8, "mailbox result offset");
static_assert(offsetof(FileMailbox, error) == 12, "mailbox error offset");
static_assert(offsetof(FileMailbox, source) == 16, "mailbox source offset");
static_assert(offsetof(FileMailbox, destination) == 2064, "mailbox destination offset");
static_assert(sizeof(FileMailbox) == 4112, "mailbox size");
static_assert(offsetof(FatalMailbox, flags) == 4, "fatal lifecycle flags offset");
static_assert(offsetof(FatalMailbox, code) == 8, "fatal code offset");
static_assert(offsetof(FatalMailbox, message) == 136, "fatal message offset");
static_assert(sizeof(FatalMailbox) == 2184, "fatal mailbox size");
static_assert(offsetof(ManagedLogRing, entries) == 16, "managed log slots offset");
static_assert(sizeof(ManagedLogRing) == 16 + 64 * 2048, "managed log ring size");
static constexpr size_t PlayerConfigurationOffset = 12288;
static constexpr size_t FileMailboxOffset = 17000;
static constexpr size_t FatalMailboxOffset = 21200;
static constexpr size_t ManagedLogOffset = 24576;
static constexpr size_t RequiredRingBytes = ManagedLogOffset + sizeof(ManagedLogRing);
static wchar_t managedLogPath[1024] = {};
static volatile LONG fatalLatched = 0;
// The worker owns closesocket. Fatal handling only detaches/shuts down its
// current transport so the relay sees departure before the blocking alert.
static SOCKET activeTransportSocket = INVALID_SOCKET;
static constexpr UINT FatalExitCode = 0x5453334d;
static constexpr ULONGLONG RingStartupTimeout = 15 * 60 * 1000;
static constexpr ULONGLONG RelayUnavailableTimeout = 60 * 1000;
static constexpr ULONGLONG RelayHeartbeatInterval = 1000;
static constexpr DWORD RelayResponseTimeout = 3000;
using FatalAlertHook = int (*)(HWND, const wchar_t*, const wchar_t*, UINT);
using FatalExitHook = void (*)(UINT);
// Internal test seams. Production leaves both null and uses the Win32 actions.
static FatalAlertHook fatalAlertHook = nullptr;
static FatalExitHook fatalExitHook = nullptr;
struct MultiplayerWatchdog {
    bool enabled;
    ULONGLONG started;
    ULONGLONG relayUnavailableSince;
    bool relayUnavailable;
    volatile LONG connected;
    bool everConnected;
};
static MultiplayerWatchdog watchdog = {};

static bool MultiplayerRequested() {
    wchar_t value[8] = {};
    return GetEnvironmentVariableW(L"TS3_MP_SPAWN", value, 8) == 1 && value[0] == L'1';
}
static bool BaselinePreparationRequested() {
    wchar_t value[8] = {};
    return GetEnvironmentVariableW(L"TS3_MP_PREPARE_BASE", value, 8) == 1 && value[0] == L'1';
}
static void StartMultiplayerWatchdog(ULONGLONG now) {
    watchdog.enabled = MultiplayerRequested();
    watchdog.started = now;
    watchdog.relayUnavailableSince = 0;
    watchdog.relayUnavailable = false;
    watchdog.everConnected = false;
    InterlockedExchange(&watchdog.connected, 0);
}
static void SetTransportConnected(bool connected) {
    InterlockedExchange(&watchdog.connected, connected ? 1 : 0);
    if (connected) { watchdog.relayUnavailable = false; watchdog.everConnected = true; }
}
static void ClearActiveTransportSocket(SOCKET socket) {
    if (activeTransportSocket == socket) activeTransportSocket = INVALID_SOCKET;
}
static void ShutdownActiveTransportSocket() {
    const SOCKET socket = activeTransportSocket;
    activeTransportSocket = INVALID_SOCKET;
    if (socket != INVALID_SOCKET) shutdown(socket, SD_BOTH);
    SetTransportConnected(false);
}
enum class WatchdogFailure { None, MissingRing, RelayUnavailable };
static WatchdogFailure CheckMultiplayerWatchdog(volatile unsigned char* ring, ULONGLONG now) {
    if (!watchdog.enabled || fatalLatched) return WatchdogFailure::None;
    if (!ring) return now - watchdog.started >= RingStartupTimeout ? WatchdogFailure::MissingRing : WatchdogFailure::None;
    auto fatal = reinterpret_cast<volatile FatalMailbox*>(ring + FatalMailboxOffset);
    const LONG flags = InterlockedCompareExchange(&fatal->flags, 0, 0);
    // Loading and world quit are explicit lifecycle states, not transport failures.
    if (!(flags & 1) || (flags & 2) || watchdog.connected) {
        watchdog.relayUnavailable = false;
        if (flags & 2) watchdog.everConnected = false;
        return WatchdogFailure::None;
    }
    // Once a live session has connected, a failed response already consumed
    // the bounded network deadline. Do not allow a minute of divergent play.
    if (watchdog.everConnected) return WatchdogFailure::RelayUnavailable;
    if (!watchdog.relayUnavailable) {
        watchdog.relayUnavailable = true;
        watchdog.relayUnavailableSince = now;
    }
    return now - watchdog.relayUnavailableSince >= RelayUnavailableTimeout ? WatchdogFailure::RelayUnavailable : WatchdogFailure::None;
}

static bool ReadEnvironment(const wchar_t* name, wchar_t* destination, DWORD capacity) {
    destination[0] = 0;
    DWORD length = GetEnvironmentVariableW(name, destination, capacity);
    if (!length) return false;
    if (length >= capacity) { destination[0] = 0; Log("player environment value exceeds field capacity"); return false; }
    return true;
}
static void PublishPlayerConfiguration(volatile unsigned char* ring) {
    PlayerConfiguration configuration = {};
    configuration.magic = TS3Network::ReadConfiguration().mode ? 0x3243504d : 0x3143504d;
    wchar_t value[64] = {};
    configuration.enabled = ReadEnvironment(L"TS3_MP_SPAWN", value, 64) && !wcscmp(value, L"1") ? 1 : 0;
    if (!configuration.enabled && BaselinePreparationRequested()) configuration.enabled = 2;
    if (ReadEnvironment(L"TS3_MP_PLAYER_SLOT", value, 64)) {
        wchar_t* end = nullptr;
        unsigned long slot = wcstoul(value, &end, 10);
        if (end != value && !*end && slot >= 1 && slot <= 8) configuration.slot = slot;
    }
    ReadEnvironment(L"TS3_MP_PLAYER_ID", configuration.playerId, 64);
    ReadEnvironment(L"TS3_MP_PLAYER_NAME", configuration.name, 64);
    ReadEnvironment(L"TS3_MP_SESSION_DIR", configuration.sessionDirectory, 1024);
    wchar_t documents[1024] = {};
    const bool configuredDocuments = GetEnvironmentVariableW(L"TS3_MP_DOCUMENTS", nullptr, 0) != 0;
    const bool isolatedDocuments = GetEnvironmentVariableW(L"TS3_TEST_DOCUMENTS", nullptr, 0) != 0;
    // This path only configures the mod. InstallTestFolderHook still checks
    // TS3_TEST_DOCUMENTS alone before enabling profile and mutex redirection.
    if (configuredDocuments) ReadEnvironment(L"TS3_MP_DOCUMENTS", documents, 1024);
    else if (isolatedDocuments) ReadEnvironment(L"TS3_TEST_DOCUMENTS", documents, 1024);
    else {
        // The DLL imports Shell32 directly, independently of the game's IAT hook.
        if (FAILED(SHGetFolderPathW(nullptr, CSIDL_PERSONAL, nullptr, SHGFP_TYPE_CURRENT, documents))) documents[0] = 0;
    }
    if (documents[0] && _snwprintf_s(configuration.libraryPath, _TRUNCATE, L"%s\\Electronic Arts\\The Sims 3\\Library", documents) < 0) configuration.libraryPath[0] = 0;
    managedLogPath[0] = 0;
    if (documents[0] && _snwprintf_s(managedLogPath, _TRUNCATE, L"%s\\Electronic Arts\\The Sims 3\\TS3MultiplayerObservation.log", documents) < 0) managedLogPath[0] = 0;
    auto shared = reinterpret_cast<PlayerConfiguration*>(const_cast<unsigned char*>(ring + PlayerConfigurationOffset));
    InterlockedExchange(&shared->ready, 0);
    memcpy(shared, &configuration, sizeof(configuration));
    MemoryBarrier();
    InterlockedExchange(&shared->ready, 1);
    char message[200] = {};
    sprintf_s(message, "player config ready enabled=%lu slot=%lu id=%s session=%s library=%s", configuration.enabled, configuration.slot,
        configuration.playerId[0] ? "set" : "missing", configuration.sessionDirectory[0] ? "set" : "missing", configuration.libraryPath[0] ? "set" : "missing");
    Log(message);
}
static bool CopyMailboxString(const volatile wchar_t* source, wchar_t (&destination)[1024]) {
    for (size_t i = 0; i < 1024; ++i) { destination[i] = source[i]; if (!destination[i]) return true; }
    destination[1023] = 0;
    return false;
}
using AppendOpenHook = HANDLE (*)(const wchar_t*);
static AppendOpenHook appendOpenHook = nullptr;
static HANDLE OpenAppendFile(const wchar_t* path) {
    return appendOpenHook ? appendOpenHook(path) : CreateFileW(path, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
}
static bool EncodeUtf8(const wchar_t* text, std::vector<char>& bytes, DWORD& error) {
    const int textLength = static_cast<int>(wcslen(text));
    const int byteLength = textLength ? WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text, textLength, nullptr, 0, nullptr, nullptr) : 0;
    if (textLength && !byteLength) { error = GetLastError(); return false; }
    bytes.resize(static_cast<size_t>(byteLength));
    if (byteLength && !WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text, textLength, bytes.data(), byteLength, nullptr, nullptr)) { error = GetLastError(); return false; }
    return true;
}
static bool AppendBytes(HANDLE file, const std::vector<char>& bytes, DWORD& error) {
    DWORD written = 0;
    bool success = true;
    while (written < bytes.size()) {
        DWORD amount = 0;
        if (!WriteFile(file, bytes.data() + written, static_cast<DWORD>(bytes.size()) - written, &amount, nullptr)) { error = GetLastError(); success = false; break; }
        if (!amount) { error = ERROR_WRITE_FAULT; success = false; break; }
        written += amount;
    }
    return success;
}
static bool AppendUtf8(const wchar_t* path, const wchar_t* text, DWORD& error) {
    std::vector<char> bytes;
    if (!EncodeUtf8(text, bytes, error)) return false;
    TS3Network::FileHandle file(OpenAppendFile(path));
    if (file.value == INVALID_HANDLE_VALUE) { error = GetLastError(); return false; }
    return AppendBytes(file.value, bytes, error);
}
static void LogFatal(const wchar_t* code, const wchar_t* message) {
    SYSTEMTIME now = {}; GetLocalTime(&now);
    wchar_t line[1400] = {};
    _snwprintf_s(line, _TRUNCATE, L"%04u-%02u-%02u %02u:%02u:%02u.%03u FATAL code=%s message=%s\r\n",
        now.wYear, now.wMonth, now.wDay, now.wHour, now.wMinute, now.wSecond, now.wMilliseconds, code, message);
    DWORD error = 0;
    if (managedLogPath[0]) AppendUtf8(managedLogPath, line, error);
    wchar_t temporary[MAX_PATH] = {}, path[MAX_PATH] = {};
    if (GetTempPathW(MAX_PATH, temporary) && _snwprintf_s(path, _TRUNCATE, L"%sTS3RingBridge-%lu.log", temporary, GetCurrentProcessId()) >= 0)
        AppendUtf8(path, line, error);
}
struct OwnedWindowSearch { DWORD process; HWND window; };
static BOOL CALLBACK FindOwnedGameWindow(HWND window, LPARAM context) {
    auto search = reinterpret_cast<OwnedWindowSearch*>(context);
    DWORD process = 0; GetWindowThreadProcessId(window, &process);
    if (process == search->process && IsWindowVisible(window) && !GetWindow(window, GW_OWNER)) {
        search->window = window;
        return FALSE;
    }
    return TRUE;
}
static bool FatalShutdown(const wchar_t* code, const wchar_t* message, const wchar_t* displayMessage = nullptr) {
    if ((!MultiplayerRequested() && !BaselinePreparationRequested()) || InterlockedCompareExchange(&fatalLatched, 1, 0)) return false;
    ShutdownActiveTransportSocket();
    LogFatal(code, message);
    OwnedWindowSearch search = {GetCurrentProcessId(), nullptr};
    EnumWindows(FindOwnedGameWindow, reinterpret_cast<LPARAM>(&search));
    wchar_t alert[1400] = {};
    const auto& words = RingBridgeWords();
    _snwprintf_s(alert, _TRUNCATE, words.alert, displayMessage ? displayMessage : ManagedFailureWords(words, code), code);
    const UINT flags = MB_OK | MB_ICONERROR | MB_SETFOREGROUND | MB_TOPMOST | MB_TASKMODAL;
    int result = fatalAlertHook ? fatalAlertHook(search.window, alert, words.title, flags) : MessageBoxW(search.window, alert, words.title, flags);
    if (!result && !fatalAlertHook) {
        Log("fatal owned dialog failed; retrying visible unowned dialog");
        result = MessageBoxW(nullptr, alert, words.title, flags);
    }
    Log(result ? "fatal alert acknowledged; terminating this game process" : "fatal alert unavailable; terminating this game process");
    if (fatalExitHook) fatalExitHook(FatalExitCode);
    else if (!TerminateProcess(GetCurrentProcess(), FatalExitCode)) ExitProcess(FatalExitCode);
    return true;
}
static void ProcessFatalMailbox(volatile unsigned char* ring) {
    if (!ring) return;
    auto fatal = reinterpret_cast<volatile FatalMailbox*>(ring + FatalMailboxOffset);
    if (InterlockedCompareExchange(&fatal->state, 1, 1) != 1) return;
    MemoryBarrier();
    wchar_t code[64] = {}, message[1024] = {};
    bool validCode = false;
    for (size_t index = 0; index < 64; ++index) {
        code[index] = fatal->code[index];
        if (!code[index]) { validCode = true; break; }
    }
    if (!validCode || !code[0]) wcscpy_s(code, L"INVALID_FATAL_PAYLOAD");
    if (!CopyMailboxString(fatal->message, message) || !message[0])
        wcscpy_s(message, L"No managed failure details");
    // Acceptance is published before the dialog. The game VM never has to wait
    // for either ordinary file IO or for the user to acknowledge the alert.
    MemoryBarrier();
    InterlockedExchange(&fatal->state, 2);
    if (InterlockedCompareExchange(&fatal->flags, 0, 0) & 2) {
        Log("ignoring stale fatal request during world quit");
        return;
    }
    FatalShutdown(code, message);
}
static void ServiceMultiplayerWatchdog(volatile unsigned char* ring) {
    const WatchdogFailure failure = CheckMultiplayerWatchdog(ring, GetTickCount64());
    if (failure == WatchdogFailure::MissingRing)
        FatalShutdown(L"NATIVE_RING_TIMEOUT", L"Managed ring startup timed out", RingBridgeWords().ringTimeout);
    else if (failure == WatchdogFailure::RelayUnavailable)
        FatalShutdown(L"NATIVE_RELAY_TIMEOUT", L"Event relay watchdog timed out", RingBridgeWords().relayTimeout);
}
static bool FileFingerprint(const wchar_t* path, wchar_t (&fingerprint)[1024], DWORD& error) {
    fingerprint[0] = 0;
    // Immutable snapshots must not be modified or replaced during hashing.
    HANDLE file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) { error = GetLastError(); return false; }
    LARGE_INTEGER length = {};
    if (!GetFileSizeEx(file, &length)) { error = GetLastError(); CloseHandle(file); return false; }
    if (length.QuadPart < 0 || static_cast<uint64_t>(length.QuadPart) > 256ULL * 1024 * 1024) {
        error = ERROR_FILE_TOO_LARGE; CloseHandle(file); return false;
    }
    uint64_t hash = 0xcbf29ce484222325ULL, total = 0;
    std::vector<unsigned char> bytes(64 * 1024);
    for (;;) {
        DWORD count = 0;
        if (!ReadFile(file, bytes.data(), static_cast<DWORD>(bytes.size()), &count, nullptr)) {
            error = GetLastError(); CloseHandle(file); return false;
        }
        if (!count) break;
        total += count;
        if (total > static_cast<uint64_t>(length.QuadPart)) { error = ERROR_INVALID_DATA; CloseHandle(file); return false; }
        for (DWORD index = 0; index < count; ++index) hash = (hash ^ bytes[index]) * 0x100000001b3ULL;
    }
    CloseHandle(file);
    if (total != static_cast<uint64_t>(length.QuadPart)) { error = ERROR_HANDLE_EOF; return false; }
    swprintf_s(fingerprint, L"%llu:%016llx", total, hash);
    return true;
}
struct ArtifactJob {
    TS3Network::Configuration configuration;
    std::wstring source;
    uint32_t operation, result = 0;
    DWORD error = 0;
    volatile FileMailbox* mailbox;
    HANDLE thread = nullptr;
};
static ArtifactJob* activeArtifactJob = nullptr;
static DWORD WINAPI ArtifactWorker(LPVOID parameter) {
    ArtifactJob* job = static_cast<ArtifactJob*>(parameter);
    job->result = TS3Network::TransferArtifact(job->configuration, job->operation, job->source, job->error);
    return 0;
}
static void ProcessFileMailbox(volatile unsigned char* ring) {
    if (!ring) return;
    auto mailbox = reinterpret_cast<volatile FileMailbox*>(ring + FileMailboxOffset);
    if (activeArtifactJob) {
        // The HTTP thread never holds or dereferences game memory. Only this
        // worker publishes its result, after the thread has completely exited.
        if (WaitForSingleObject(activeArtifactJob->thread, 0) != WAIT_OBJECT_0) return;
        ArtifactJob* job = activeArtifactJob; activeArtifactJob = nullptr;
        if (mailbox == job->mailbox && mailbox->state == 1 && mailbox->operation == job->operation) {
            mailbox->result = job->result; mailbox->error = job->error;
            MemoryBarrier(); InterlockedExchange(&mailbox->state, 2);
        }
        char message[128] = {};
        sprintf_s(message, "artifact mailbox op=%lu result=%lu error=%lu", job->operation, job->result, job->error); Log(message);
        CloseHandle(job->thread); delete job;
        return;
    }
    if (InterlockedCompareExchange(&mailbox->state, 1, 1) != 1) return;
    MemoryBarrier();
    const uint32_t operation = mailbox->operation;
    const uint32_t readOffset = mailbox->error;
    wchar_t source[1024] = {}, destination[1024] = {};
    DWORD error = ERROR_SUCCESS;
    uint32_t result = 0;
    if (!CopyMailboxString(mailbox->source, source) || !CopyMailboxString(mailbox->destination, destination)) error = ERROR_INVALID_DATA;
    else if (operation == 9 || operation == 10) {
        ArtifactJob* job = new ArtifactJob(); job->configuration = TS3Network::ReadConfiguration();
        job->source = source; job->operation = operation; job->mailbox = mailbox;
        job->thread = CreateThread(nullptr, 0, ArtifactWorker, job, 0, nullptr);
        if (job->thread) { activeArtifactJob = job; return; }
        error = GetLastError(); delete job;
    }
    else if (operation == 1) {
        result = GetFileAttributesW(source);
        if (result == INVALID_FILE_ATTRIBUTES) error = GetLastError();
    } else if (operation == 2) {
        result = CopyFileW(source, destination, FALSE) ? 1 : 0;
        if (!result) error = GetLastError();
    } else if (operation == 3) {
        int directoryError = SHCreateDirectoryExW(nullptr, source, nullptr);
        if (directoryError == ERROR_SUCCESS || directoryError == ERROR_ALREADY_EXISTS || directoryError == ERROR_FILE_EXISTS) {
            DWORD attributes = GetFileAttributesW(source);
            result = attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY) ? 1 : 0;
            if (!result) error = attributes == INVALID_FILE_ATTRIBUTES ? GetLastError() : ERROR_DIRECTORY;
        } else error = static_cast<DWORD>(directoryError);
    } else if (operation == 4) result = AppendUtf8(source, destination, error) ? 1 : 0;
    else if (operation == 5) {
        HANDLE file = CreateFileW(source, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file == INVALID_HANDLE_VALUE) error = GetLastError();
        else {
            LARGE_INTEGER at = {}; at.QuadPart = readOffset;
            if (!SetFilePointerEx(file, at, nullptr, FILE_BEGIN)) error = GetLastError();
            else {
                char bytes[1023] = {}; DWORD count = 0;
                if (!ReadFile(file, bytes, sizeof(bytes), &count, nullptr)) error = GetLastError();
                else {
                    result = count;
                    for (DWORD i = 0; i < count; ++i) {
                        if (static_cast<unsigned char>(bytes[i]) > 127 || bytes[i] == 0) { error = ERROR_INVALID_DATA; result = 0; break; }
                        mailbox->destination[i] = static_cast<wchar_t>(bytes[i]);
                    }
                    mailbox->destination[result] = 0;
                }
            }
            CloseHandle(file);
        }
    } else if (operation == 6) {
        HANDLE file = CreateFileW(source, GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file == INVALID_HANDLE_VALUE) error = GetLastError();
        else { CloseHandle(file); result = 1; }
    } else if (operation == 8) {
        wchar_t fingerprint[1024] = {};
        if (FileFingerprint(source, fingerprint, error)) {
            for (size_t index = 0; index <= wcslen(fingerprint); ++index) mailbox->destination[index] = fingerprint[index];
            result = 1;
        }
    } else if (operation == 7) {
        // Compatibility route. The dedicated fatal mailbox is independent of IO
        // and is the official fail-stop contract used by the managed mod.
        if (!MultiplayerRequested()) error = ERROR_NOT_SUPPORTED;
        else {
            mailbox->result = 1;
            mailbox->error = ERROR_SUCCESS;
            MemoryBarrier();
            InterlockedExchange(&mailbox->state, 2);
            FatalShutdown(destination[0] ? destination : L"MANAGED_FAILURE", source[0] ? source : L"No managed failure details");
            return;
        }
    }
    else error = ERROR_INVALID_FUNCTION;
    mailbox->result = result;
    mailbox->error = error;
    MemoryBarrier();
    InterlockedExchange(&mailbox->state, 2);
    if (operation != 4 || error) {
        char message[128] = {};
        sprintf_s(message, "file mailbox op=%lu result=%lu error=%lu", operation, result, error);
        Log(message);
    }
}
static void DrainManagedLog(volatile unsigned char* ring) {
    if (!ring || !managedLogPath[0]) return;
    auto logs = reinterpret_cast<volatile ManagedLogRing*>(ring + ManagedLogOffset);
    uint32_t write = static_cast<uint32_t>(logs->write);
    uint32_t read = static_cast<uint32_t>(logs->read);
    if (static_cast<uint32_t>(write - read) > 64) { Log("invalid managed log counters"); return; }
    // One handle per bounded drain; acknowledge each entry only after its own
    // validated bytes are written. A failed entry remains pending as before.
    TS3Network::FileHandle file(INVALID_HANDLE_VALUE);
    std::vector<char> bytes;
    while (read != write) {
        MemoryBarrier();
        wchar_t message[1024] = {};
        if (CopyMailboxString(logs->entries[read % 64], message)) {
            SYSTEMTIME now = {}; GetLocalTime(&now);
            wchar_t line[1100] = {};
            swprintf_s(line, L"%04u-%02u-%02u %02u:%02u:%02u.%03u %s\r\n", now.wYear, now.wMonth, now.wDay, now.wHour, now.wMinute, now.wSecond, now.wMilliseconds, message);
            DWORD error = 0;
            if (!EncodeUtf8(line, bytes, error)) return;
            if (file.value == INVALID_HANDLE_VALUE) file.value = OpenAppendFile(managedLogPath);
            if (file.value == INVALID_HANDLE_VALUE || !AppendBytes(file.value, bytes, error)) return; // Keep this entry for retry.
        } else Log("discarding unterminated managed log entry");
        ++read;
        MemoryBarrier();
        InterlockedExchange(&logs->read, static_cast<LONG>(read));
    }
}
static void ServiceNativeMailbox(volatile unsigned char* ring) {
    ProcessFatalMailbox(ring);
    ServiceMultiplayerWatchdog(ring);
    if (fatalLatched) return;
    DrainManagedLog(ring);
    ProcessFileMailbox(ring);
}
static void ServicePause(volatile unsigned char* ring, DWORD duration) {
    const ULONGLONG end = GetTickCount64() + duration;
    do { ServiceNativeMailbox(ring); Sleep(10); } while (GetTickCount64() < end);
}
static HRESULT (WINAPI* originalFolder)(HWND, int, HANDLE, DWORD, LPWSTR) = nullptr;
static HANDLE (WINAPI* realCreateMutexA)(LPSECURITY_ATTRIBUTES, BOOL, LPCSTR) = nullptr;
static HANDLE (WINAPI* realCreateMutexW)(LPSECURITY_ATTRIBUTES, BOOL, LPCWSTR) = nullptr;
static HANDLE (WINAPI* realOpenMutexW)(DWORD, BOOL, LPCWSTR) = nullptr;
static LPCWSTR IsolatedMutexName(LPCWSTR name, DWORD process, wchar_t (&isolated)[96]) {
    if (!name || _wcsicmp(name, L"0xb9ab00183ae38de0")) return name;
    swprintf_s(isolated, L"0xb9ab00183ae38de0-TS3Net-%lu", process);
    return isolated;
}
static HANDLE WINAPI InspectCreateMutexA(LPSECURITY_ATTRIBUTES a, BOOL own, LPCSTR name) {
    HANDLE h = realCreateMutexA(a, own, name); DWORD err = GetLastError();
    if (name) { char text[512]; sprintf_s(text, "CreateMutexA name=%s result=%lu", name, err); Log(text); }
    SetLastError(err); return h;
}
static HANDLE WINAPI InspectCreateMutexW(LPSECURITY_ATTRIBUTES a, BOOL own, LPCWSTR name) {
    wchar_t isolated[96] = {};
    LPCWSTR actual = IsolatedMutexName(name, GetCurrentProcessId(), isolated);
    HANDLE h = realCreateMutexW(a, own, actual); DWORD err = GetLastError();
    if (name) { char text[512]; sprintf_s(text, "CreateMutexW name=%ls actual=%ls result=%lu", name, actual, err); Log(text); }
    SetLastError(err); return h;
}
static HANDLE WINAPI InspectOpenMutexW(DWORD access, BOOL inherit, LPCWSTR name) {
    wchar_t isolated[96] = {};
    LPCWSTR actual = IsolatedMutexName(name, GetCurrentProcessId(), isolated);
    HANDLE h = realOpenMutexW(access, inherit, actual); DWORD err = GetLastError();
    if (name) { char text[512]; sprintf_s(text, "OpenMutexW name=%ls actual=%ls result=%lu", name, actual, err); Log(text); }
    SetLastError(err); return h;
}
static bool HookImport(const char* module, const char* function, void* replacement, void** original) {
    auto base = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
    if (!base) return false;
    auto dos = reinterpret_cast<IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) return false;
    auto nt = reinterpret_cast<IMAGE_NT_HEADERS*>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE) return false;
    auto imp = reinterpret_cast<IMAGE_IMPORT_DESCRIPTOR*>(base + nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT].VirtualAddress);
    for (; imp->Name; ++imp) {
        if (_stricmp(reinterpret_cast<char*>(base + imp->Name), module)) continue;
        auto names = reinterpret_cast<IMAGE_THUNK_DATA*>(base + imp->OriginalFirstThunk);
        auto entries = reinterpret_cast<IMAGE_THUNK_DATA*>(base + imp->FirstThunk);
        for (; names->u1.AddressOfData; ++names, ++entries) {
            if (IMAGE_SNAP_BY_ORDINAL(names->u1.Ordinal)) continue;
            auto named = reinterpret_cast<IMAGE_IMPORT_BY_NAME*>(base + names->u1.AddressOfData);
            if (strcmp(reinterpret_cast<char*>(named->Name), function)) continue;
            if (entries->u1.Function == reinterpret_cast<ULONG_PTR>(replacement)) return *original != nullptr;
            DWORD old = 0; if (!VirtualProtect(&entries->u1.Function, sizeof(entries->u1.Function), PAGE_READWRITE, &old)) return false;
            *original = reinterpret_cast<void*>(entries->u1.Function);
            entries->u1.Function = reinterpret_cast<ULONG_PTR>(replacement);
            DWORD ignored; return VirtualProtect(&entries->u1.Function, sizeof(entries->u1.Function), old, &ignored) != FALSE;
        }
    }
    return false;
}
static volatile LONG redirectedCalls = 0;
static HRESULT WINAPI TestFolder(HWND owner, int csidl, HANDLE token, DWORD flags, LPWSTR output) {
    if ((csidl & 0xff) == CSIDL_PERSONAL && output && testDocuments[0]) {
        wcscpy_s(output, MAX_PATH, testDocuments);
        InterlockedIncrement(&redirectedCalls);
        return S_OK;
    }
    return originalFolder(owner, csidl, token, flags, output);
}
static bool ReadProfileDirectory(const wchar_t* variable, wchar_t (&destination)[MAX_PATH]) {
    wchar_t configured[MAX_PATH] = {};
    DWORD length = GetEnvironmentVariableW(variable, configured, MAX_PATH);
    if (!length || length >= MAX_PATH) return false;
    if (!(configured[0] == L'\\' && configured[1] == L'\\') &&
        !(length >= 3 && configured[1] == L':' && (configured[2] == L'\\' || configured[2] == L'/'))) return false;
    length = GetFullPathNameW(configured, MAX_PATH, destination, nullptr);
    if (!length || length >= MAX_PATH || length <= 3) return false;
    while (length > 3 && destination[length - 1] == L'\\') destination[--length] = 0;
    DWORD attrs = GetFileAttributesW(destination);
    return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY) && !(attrs & FILE_ATTRIBUTE_REPARSE_POINT);
}
static bool ReadIsolatedDocuments(bool requireMatchingDocuments) {
    testDocuments[0] = 0;
    wchar_t documents[MAX_PATH] = {}, configured[MAX_PATH] = {};
    if (!ReadProfileDirectory(L"TS3_TEST_DOCUMENTS", documents)) return false;
    if (requireMatchingDocuments && (!ReadProfileDirectory(L"TS3_MP_DOCUMENTS", configured) || _wcsicmp(documents, configured))) return false;
    wcscpy_s(testDocuments, documents); return true;
}
using ProfileImportHook = bool (*)(const char*, const char*, void*, void**);
// Both clients use their own per-process Documents and known engine mutex.
static bool InstallTestFolderHook(ProfileImportHook hook = HookImport) {
    if (!ReadIsolatedDocuments(false)) return false;
    hook("KERNEL32.dll", "CreateMutexA", reinterpret_cast<void*>(&InspectCreateMutexA), reinterpret_cast<void**>(&realCreateMutexA));
    const bool create = hook("KERNEL32.dll", "CreateMutexW", reinterpret_cast<void*>(&InspectCreateMutexW), reinterpret_cast<void**>(&realCreateMutexW));
    const bool open = hook("KERNEL32.dll", "OpenMutexW", reinterpret_cast<void*>(&InspectOpenMutexW), reinterpret_cast<void**>(&realOpenMutexW));
    const bool folder = hook("SHELL32.dll", "SHGetFolderPathW", reinterpret_cast<void*>(&TestFolder), reinterpret_cast<void**>(&originalFolder));
    return create && open && folder;
}
static void ConfigureProfileIsolation(ProfileImportHook hook = HookImport) {
    const bool required = BaselinePreparationRequested() ||
        (MultiplayerRequested() && GetEnvironmentVariableW(L"TS3_MP_SERVER_URL", nullptr, 0) != 0);
    if (required && !ReadIsolatedDocuments(true)) { profileHookFailed = true; return; }
    const bool installed = InstallTestFolderHook(hook);
    profileHookFailed = required && !installed;
}
static volatile unsigned char* FindRing() {
    SYSTEM_INFO info; GetSystemInfo(&info);
    uintptr_t at = reinterpret_cast<uintptr_t>(info.lpMinimumApplicationAddress);
    uintptr_t end = reinterpret_cast<uintptr_t>(info.lpMaximumApplicationAddress);
    MEMORY_BASIC_INFORMATION mb = {};
    while (at < end && VirtualQuery(reinterpret_cast<void*>(at), &mb, sizeof(mb)) == sizeof(mb)) {
        uintptr_t next = reinterpret_cast<uintptr_t>(mb.BaseAddress) + mb.RegionSize;
        if (next <= at) break;
        if (mb.State == MEM_COMMIT && mb.Type == MEM_PRIVATE && mb.RegionSize >= 8 * 1024 * 1024 &&
            (mb.Protect == PAGE_READWRITE || mb.Protect == PAGE_EXECUTE_READWRITE)) {
            __try {
                volatile unsigned char* p = reinterpret_cast<volatile unsigned char*>(mb.BaseAddress);
                for (size_t i = 0; i + RequiredRingBytes <= mb.RegionSize; i += 4) {
                    if (p[i]=='T' && p[i+1]=='S' && p[i+2]=='3' && p[i+3]=='N' && p[i+4]=='E' && p[i+5]=='T' &&
                        p[i+6]=='R' && p[i+7]=='I' && p[i+8]=='N' && p[i+9]=='G' && p[i+10]=='V' && p[i+11]=='0' &&
                        p[i+12]=='0' && p[i+13]=='2' && p[i+14]=='!' && p[i+15]=='!') return p+i;
                }
            } __except (EXCEPTION_EXECUTE_HANDLER) { }
        }
        at = next;
    }
    return nullptr;
}
static bool SendLine(SOCKET s, const char* line) {
    int total = static_cast<int>(strlen(line)), done = 0;
    while (done < total) { int n = send(s, line + done, total - done, 0); if (n <= 0) return false; done += n; }
    return true;
}
static bool ReadLine(SOCKET s, char* line, size_t capacity, volatile unsigned char* ring, DWORD timeout = RelayResponseTimeout) {
    const ULONGLONG deadline = GetTickCount64() + timeout;
    size_t n = 0;
    while (n + 1 < capacity) {
        ServiceNativeMailbox(ring);
        if (GetTickCount64() >= deadline) return false;
        fd_set readable; FD_ZERO(&readable); FD_SET(s, &readable);
        timeval wait = {}; wait.tv_usec = 10000;
        int available = select(0, &readable, nullptr, nullptr, &wait);
        if (available == SOCKET_ERROR) return false;
        if (!available) continue;
        if (recv(s, line + n, 1, 0) != 1) return false;
        if (line[n++] == '\n') { line[n] = 0; return true; }
    }
    return false;
}
static bool ProbeRelayHeartbeat(SOCKET socket, volatile unsigned char* ring, uint64_t nonce, DWORD timeout = RelayResponseTimeout) {
    char request[80] = {}, expected[80] = {}, response[80] = {};
    sprintf_s(request, "PING %llu\n", nonce);
    sprintf_s(expected, "PONG %llu\n", nonce);
    return SendLine(socket, request) && ReadLine(socket, response, sizeof(response), ring, timeout) && !strcmp(response, expected);
}
static bool PollRelay(SOCKET socket, volatile unsigned char* ring) {
    if (ring[8300] != 0) return true;
    char response[160] = {}, line[160] = {};
    if (!SendLine(socket, "POLL\n") || !ReadLine(socket, response, sizeof(response), ring)) return false;
    if (!strcmp(response, "NONE\n")) return true;
    char source[64] = {}; unsigned long sequence = 0, type = 0;
    unsigned long long sim = 0, actor = 0, target = 0;
    if (sscanf_s(response, "MSG %63s %lu %lu %llu %llu %llu", source, static_cast<unsigned>(sizeof(source)), &sequence, &type, &sim, &actor, &target) != 6) return false;
    if (!RelayControlOriginValid(type, source, target)) { Log("invalid relay control origin"); return false; }
    *reinterpret_cast<volatile uint32_t*>(ring+8304) = type;
    *reinterpret_cast<volatile uint64_t*>(ring+8308) = sim;
    *reinterpret_cast<volatile uint64_t*>(ring+8316) = actor;
    *reinterpret_cast<volatile uint64_t*>(ring+8324) = target;
    MemoryBarrier(); ring[8300] = 2;
    sprintf_s(line, "DELACK %s %lu\n", source, sequence);
    return SendLine(socket, line) && ReadLine(socket, response, sizeof(response), ring) && !strcmp(response, "DELIVERED\n");
}
static void Log(const char* msg) {
    char tmp[MAX_PATH] = {}, path[MAX_PATH] = {};
    if (!GetTempPathA(MAX_PATH, tmp)) return;
    if (sprintf_s(path, "%sTS3RingBridge-%lu.log", tmp, GetCurrentProcessId()) < 0) return;
    FILE* f = nullptr; if (!fopen_s(&f, path, "a") && f) { fprintf(f, "%llu %s\n", GetTickCount64(), msg); fclose(f); }
}
static DWORD WINAPI Worker(LPVOID) {
    if (profileHookFailed) {
        FatalShutdown(L"ISOLATED_PROFILE", L"Isolated profile activation failed", RingBridgeWords().isolatedProfile);
        return 23;
    }
    if (baseGameFilterFailed) {
        FatalShutdown(L"BASE_GAME_FILTER", L"Base game filter activation failed", RingBridgeWords().baseGameFilter);
        return 22;
    }
    if (InterlockedCompareExchange(&running, 1, 0)) return 20;
    // This ASI has persistent event/artifact workers. Pin its code for the
    // process lifetime; asynchronous IO never races a FreeLibrary unload.
    HMODULE pinnedModule = nullptr;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
        reinterpret_cast<LPCWSTR>(&Worker), &pinnedModule);
    StartMultiplayerWatchdog(GetTickCount64());
    const TS3Network::Configuration network = TS3Network::ReadConfiguration();
    if (network.mode && !network.valid) {
        FatalShutdown(L"NETWORK_CONFIG", L"Invalid multiplayer server configuration", RingBridgeWords().networkConfig);
        return 21;
    }
    WSADATA ws; const bool networkReady = WSAStartup(MAKEWORD(2,2), &ws) == 0;
    if (!networkReady) Log("WSAStartup failed; native file/log service remains active");
    char session[64] = {}; sprintf_s(session, "%lu-%llu", GetCurrentProcessId(), GetTickCount64());
    if (network.mode) strcpy_s(session, TS3Network::Identity(network).c_str());
    Log(testDocuments[0] ? (originalFolder ? "worker started; isolated Documents hook installed" : "worker started; isolated Documents hook FAILED") : "worker started");
    volatile unsigned char* ring = nullptr;
    for (;;) {
        if (!ring) {
            ring = FindRing();
            if (!ring) { ServiceNativeMailbox(nullptr); Sleep(1000); continue; }
            Log("ring found");
            PublishPlayerConfiguration(ring);
            if (testDocuments[0]) Log(redirectedCalls ? "isolated Documents used" : "isolated Documents NOT observed");
        }
        ServiceNativeMailbox(ring);
        if (!networkReady) { ServicePause(ring, 500); continue; }
        SOCKET s = TS3Network::Connect(network.mode ? network.host : L"127.0.0.1", network.eventPort);
        if (s == INVALID_SOCKET) { ServicePause(ring, 1000); continue; }
        activeTransportSocket = s;
        DWORD timeout = 3000; setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<char*>(&timeout), sizeof(timeout));
        setsockopt(s, SOL_SOCKET, SO_SNDTIMEO, reinterpret_cast<char*>(&timeout), sizeof(timeout));
        char line[320] = {}, response[160] = {}, expected[160] = {};
        strcpy_s(line, TS3Network::Hello(network, session).c_str());
        if (SendLine(s, line) && ReadLine(s, response, sizeof(response), ring) && !strcmp(response, "WELCOME\n")) {
            // A successful TCP handshake alone does not prove a responsive
            // relay, particularly while the managed inbound mailbox is busy.
            uint64_t heartbeat = GetTickCount64();
            if (!ProbeRelayHeartbeat(s, ring, heartbeat)) { ClearActiveTransportSocket(s); closesocket(s); ServicePause(ring, 500); continue; }
            SetTransportConnected(true);
            Log("connected");
            for (;;) {
                ServiceNativeMailbox(ring);
                if (GetTickCount64() - heartbeat >= RelayHeartbeatInterval) {
                    heartbeat = GetTickCount64();
                    if (!ProbeRelayHeartbeat(s, ring, heartbeat)) { Log("relay heartbeat failed"); break; }
                }
                // Consult inbound work before an outbound burst. A public
                // tunnel can otherwise keep the worker busy acknowledging
                // state frames while interaction commands wait at the relay.
                if (!PollRelay(s, ring)) break;
                uint32_t write = *reinterpret_cast<volatile uint32_t*>(ring + 16);
                uint32_t read = *reinterpret_cast<volatile uint32_t*>(ring + 20);
                if (static_cast<uint32_t>(write - read) > 256) { Log("invalid ring counters"); break; }
                if (write != read) {
                    // One remote round trip per frame cannot keep up with the
                    // simulator over a tunnel. Send a bounded FIFO batch, then
                    // advance the ring only for individually confirmed ACKs.
                    const uint32_t count = (write - read) < 8 ? write - read : 8;
                    char batch[8192] = {};
                    size_t used = 0;
                    MemoryBarrier();
                    bool valid = true;
                    for (uint32_t offset = 0; offset < count; ++offset) {
                        const uint32_t sequence = read + offset;
                        volatile unsigned char* entry = ring + 64 + (sequence % 256) * 32;
                        const uint32_t type = *reinterpret_cast<volatile uint32_t*>(entry);
                        const uint64_t sim = *reinterpret_cast<volatile uint64_t*>(entry+4);
                        const uint64_t actor = *reinterpret_cast<volatile uint64_t*>(entry+12);
                        const uint64_t target = *reinterpret_cast<volatile uint64_t*>(entry+20);
                        const int length = sprintf_s(batch + used, sizeof(batch) - used,
                            "EVENT %s %lu %lu %llu %llu %llu\n", session, sequence, type, sim, actor, target);
                        if (length <= 0) { valid = false; break; }
                        used += static_cast<size_t>(length);
                    }
                    if (!valid || !SendLine(s, batch)) break;
                    for (uint32_t offset = 0; offset < count; ++offset) {
                        const uint32_t sequence = read + offset;
                        sprintf_s(expected, "ACK %s %lu\n", session, sequence);
                        if (!ReadLine(s, response, sizeof(response), ring) || strcmp(response, expected)) {valid = false; break;}
                        MemoryBarrier(); *reinterpret_cast<volatile uint32_t*>(ring+20) = sequence + 1;
                    }
                    if (!valid) break;
                }
                ServicePause(ring, 30);
            }
            Log("connection lost; retaining unacknowledged event");
        }
        SetTransportConnected(false);
        ServiceMultiplayerWatchdog(ring);
        ClearActiveTransportSocket(s);
        closesocket(s); ServicePause(ring, 500);
    }
}
BOOL WINAPI DllMain(HINSTANCE module, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        DisableThreadLibraryCalls(module);
        wchar_t path[MAX_PATH] = {}; GetModuleFileNameW(nullptr, path, MAX_PATH);
        const wchar_t* name = wcsrchr(path, L'\\'); name = name ? name + 1 : path;
        if (!_wcsicmp(name, L"TS3W.exe")) {
            wchar_t baseOnly[8] = {};
            if ((MultiplayerRequested() || BaselinePreparationRequested()) &&
                GetEnvironmentVariableW(L"TS3_MP_BASE_ONLY", baseOnly, 8) == 1 && baseOnly[0] == L'1')
                baseGameFilterFailed = !TS3BaseGame::Install(GetModuleHandleW(nullptr));
            ConfigureProfileIsolation();
            HANDLE t = CreateThread(nullptr, 0, Worker, nullptr, 0, nullptr); if (t) CloseHandle(t);
        }
    }
    return TRUE;
}
