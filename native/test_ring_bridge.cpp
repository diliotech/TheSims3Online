// Isolated Win32 contract test. It never starts, attaches to, or modifies TS3.
#include "ring_bridge.cpp"
#include <cstdlib>
#include <string>

static void Require(bool condition, const char* message) {
    if (!condition) { fprintf(stderr, "FAIL: %s (Win32=%lu)\n", message, GetLastError()); std::exit(1); }
}
static std::string ReadTestFile(const wchar_t* path) {
    FILE* file = nullptr;
    Require(_wfopen_s(&file, path, L"rb") == 0 && file, "open test file");
    std::string text;
    char bytes[512] = {};
    size_t amount;
    while ((amount = fread(bytes, 1, sizeof(bytes), file)) != 0) text.append(bytes, amount);
    fclose(file);
    return text;
}
static void Request(FileMailbox* mailbox, volatile unsigned char* ring, uint32_t operation, const wchar_t* source, const wchar_t* destination = L"") {
    memset(mailbox, 0, sizeof(*mailbox));
    mailbox->operation = operation;
    wcscpy_s(mailbox->source, source);
    wcscpy_s(mailbox->destination, destination);
    MemoryBarrier();
    InterlockedExchange(&mailbox->state, 1);
    ServiceNativeMailbox(ring);
    Require(mailbox->state == 2, "mailbox completion");
}
static FatalMailbox* testFatalMailbox = nullptr;
static FileMailbox* testFileMailbox = nullptr;
static bool testDedicatedFatal = true;
static unsigned testAlertCount = 0, testExitCount = 0;
static DWORD testFatalProcess = 0;
static std::wstring testAlertText;
static SOCKET testFatalPeerSocket = INVALID_SOCKET, testFatalClientSocket = INVALID_SOCKET;
static void OpenFatalTransportFixture() {
    SOCKET listener = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    sockaddr_in address = {}; address.sin_family = AF_INET; address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    Require(listener != INVALID_SOCKET && bind(listener, reinterpret_cast<sockaddr*>(&address), sizeof(address)) == 0 && listen(listener, 1) == 0, "fatal transport fixture listener");
    int length = sizeof(address);
    Require(getsockname(listener, reinterpret_cast<sockaddr*>(&address), &length) == 0, "fatal transport fixture address");
    testFatalClientSocket = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    Require(testFatalClientSocket != INVALID_SOCKET && connect(testFatalClientSocket, reinterpret_cast<sockaddr*>(&address), sizeof(address)) == 0, "fatal transport fixture connection");
    testFatalPeerSocket = accept(listener, nullptr, nullptr); closesocket(listener);
    Require(testFatalPeerSocket != INVALID_SOCKET, "fatal transport fixture peer");
    activeTransportSocket = testFatalClientSocket; SetTransportConnected(true);
}
static void CloseFatalTransportFixture() {
    ClearActiveTransportSocket(testFatalClientSocket);
    if (testFatalClientSocket != INVALID_SOCKET) closesocket(testFatalClientSocket);
    if (testFatalPeerSocket != INVALID_SOCKET) closesocket(testFatalPeerSocket);
    testFatalClientSocket = testFatalPeerSocket = INVALID_SOCKET;
}
static int TestFatalAlert(HWND, const wchar_t* message, const wchar_t*, UINT flags) {
    Require((flags & MB_TOPMOST) && (flags & MB_ICONERROR), "fatal alert must be visible and explicit");
    Require(GetCurrentProcessId() == testFatalProcess, "fatal alert belongs to this process");
    if (testDedicatedFatal) {
        Require(testFatalMailbox->state == 2, "dedicated fatal accepted before alert");
        Require(testFileMailbox->state == 1, "fatal works while ordinary IO remains busy");
    } else Require(testFileMailbox->state == 2 && testFileMailbox->result == 1, "compatibility fatal accepted before alert");
    if (testFatalPeerSocket != INVALID_SOCKET) {
        fd_set readable; FD_ZERO(&readable); FD_SET(testFatalPeerSocket, &readable);
        timeval timeout = {}; timeout.tv_usec = 200000;
        Require(select(0, &readable, nullptr, nullptr, &timeout) == 1, "relay observes withdrawal before modal alert begins");
        char byte = 0;
        Require(recv(testFatalPeerSocket, &byte, 1, 0) == 0, "relay receives EOF before alert acknowledgment");
        int type = 0, typeLength = sizeof(type);
        Require(activeTransportSocket == INVALID_SOCKET && getsockopt(testFatalClientSocket, SOL_SOCKET, SO_TYPE, reinterpret_cast<char*>(&type), &typeLength) == 0,
            "fatal detaches and shuts down socket without taking worker closesocket ownership");
    }
    ++testAlertCount;
    testAlertText = message;
    return IDOK;
}
static void TestFatalExit(UINT code) {
    Require(code == FatalExitCode && testAlertCount == testExitCount + 1, "termination follows exactly one acknowledged alert");
    Require(GetCurrentProcessId() == testFatalProcess, "fatal termination targets this process only");
    ++testExitCount;
}
static void TestWatchdogContracts(volatile unsigned char* ring, FatalMailbox* fatal) {
    SetEnvironmentVariableW(L"TS3_MP_SPAWN", nullptr);
    StartMultiplayerWatchdog(1000);
    Require(CheckMultiplayerWatchdog(nullptr, 1000 + RingStartupTimeout) == WatchdogFailure::None, "legacy startup has no watchdog");
    SetEnvironmentVariableW(L"TS3_MP_SPAWN", L"1");
    StartMultiplayerWatchdog(1000);
    Require(CheckMultiplayerWatchdog(nullptr, 1000 + RingStartupTimeout - 1) == WatchdogFailure::None, "loading grace before missing ring timeout");
    Require(CheckMultiplayerWatchdog(nullptr, 1000 + RingStartupTimeout) == WatchdogFailure::MissingRing, "missing managed ring startup deadline");
    fatal->flags = 0;
    Require(CheckMultiplayerWatchdog(ring, 1000 + RingStartupTimeout * 2) == WatchdogFailure::None, "world loading does not consume relay deadline");
    fatal->flags = 1;
    Require(CheckMultiplayerWatchdog(ring, 2000000) == WatchdogFailure::None, "relay grace starts when world becomes active");
    Require(CheckMultiplayerWatchdog(ring, 2000000 + RelayUnavailableTimeout - 1) == WatchdogFailure::None, "relay transient outage allowed");
    Require(CheckMultiplayerWatchdog(ring, 2000000 + RelayUnavailableTimeout) == WatchdogFailure::RelayUnavailable, "active relay outage deadline");
    SetTransportConnected(true);
    Require(CheckMultiplayerWatchdog(ring, 3000000) == WatchdogFailure::None, "relay recovery clears deadline");
    SetTransportConnected(false);
    Require(CheckMultiplayerWatchdog(ring, 3000001) == WatchdogFailure::RelayUnavailable, "established session fails immediately after its bounded transport deadline");
    fatal->flags = 3;
    Require(CheckMultiplayerWatchdog(ring, 4000000) == WatchdogFailure::None, "quit bit overrides active bit");
    fatal->flags = 2;
    Require(CheckMultiplayerWatchdog(ring, 5000000) == WatchdogFailure::None, "world quit never triggers relay failure");
    fatal->flags = 1;
    Require(CheckMultiplayerWatchdog(ring, 5000001) == WatchdogFailure::None, "reloaded world receives fresh relay deadline");
    fatal->flags = 0;
}
struct HeartbeatFixture { SOCKET listener; int mode; };
static DWORD WINAPI ServeHeartbeatFixture(LPVOID value) {
    auto fixture = static_cast<HeartbeatFixture*>(value);
    SOCKET peer = accept(fixture->listener, nullptr, nullptr);
    if (peer == INVALID_SOCKET) return 1;
    char request[80] = {};
    int count = recv(peer, request, sizeof(request) - 1, 0);
    if (count > 0 && fixture->mode == 1) SendLine(peer, "PONG 1234567890123456789\n");
    else if (count > 0 && fixture->mode == 2) SendLine(peer, "PONG 7\n");
    else Sleep(180);
    closesocket(peer); return 0;
}
static void TestHeartbeatContracts() {
    WSADATA data = {};
    Require(WSAStartup(MAKEWORD(2,2), &data) == 0, "heartbeat Winsock fixture");
    watchdog.enabled = false;
    for (int mode = 0; mode <= 2; ++mode) {
        HeartbeatFixture fixture = {socket(AF_INET, SOCK_STREAM, IPPROTO_TCP), mode};
        sockaddr_in address = {}; address.sin_family = AF_INET; address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        Require(fixture.listener != INVALID_SOCKET && bind(fixture.listener, reinterpret_cast<sockaddr*>(&address), sizeof(address)) == 0 && listen(fixture.listener, 1) == 0, "heartbeat loopback listener");
        int length = sizeof(address);
        Require(getsockname(fixture.listener, reinterpret_cast<sockaddr*>(&address), &length) == 0, "heartbeat fixture port");
        HANDLE worker = CreateThread(nullptr, 0, ServeHeartbeatFixture, &fixture, 0, nullptr);
        SOCKET client = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
        Require(worker && client != INVALID_SOCKET && connect(client, reinterpret_cast<sockaddr*>(&address), sizeof(address)) == 0, "heartbeat fixture TCP connection");
        ULONGLONG started = GetTickCount64();
        bool healthy = ProbeRelayHeartbeat(client, nullptr, 1234567890123456789ULL, 80);
        Require(healthy == (mode == 1), "heartbeat requires exact live nonce response, not merely TCP");
        if (mode == 0) Require(GetTickCount64() - started < 500, "connected blackhole has bounded response deadline");
        closesocket(client); WaitForSingleObject(worker, 1000); CloseHandle(worker); closesocket(fixture.listener);
    }
    WSACleanup();
}
static void TestFatalContracts(volatile unsigned char* ring, FatalMailbox* fatal, FileMailbox* mailbox) {
    WSADATA data = {};
    Require(WSAStartup(MAKEWORD(2,2), &data) == 0, "fatal transport Winsock fixture");
    testFatalMailbox = fatal;
    testFileMailbox = mailbox;
    testFatalProcess = GetCurrentProcessId();
    fatalAlertHook = TestFatalAlert;
    fatalExitHook = TestFatalExit;
    SetEnvironmentVariableW(L"TS3_MP_SPAWN", nullptr);
    StartMultiplayerWatchdog(GetTickCount64());
    OpenFatalTransportFixture();
    Request(mailbox, ring, 7, L"legacy", L"LEGACY");
    Require(mailbox->error == ERROR_NOT_SUPPORTED && testAlertCount == 0 && testExitCount == 0, "legacy rejects compatibility fatal without modal or exit");
    memset(fatal, 0, sizeof(*fatal));
    wcscpy_s(fatal->code, L"LEGACY"); wcscpy_s(fatal->message, L"legacy");
    InterlockedExchange(&fatal->state, 1);
    ServiceNativeMailbox(ring);
    Require(fatal->state == 2 && testAlertCount == 0 && testExitCount == 0, "legacy dedicated fatal remains non-destructive");
    Require(activeTransportSocket == testFatalClientSocket, "legacy ignored fatal must preserve its healthy connection");

    SetEnvironmentVariableW(L"TS3_MP_SPAWN", L"1");
    StartMultiplayerWatchdog(GetTickCount64());
    memset(fatal, 0, sizeof(*fatal));
    fatal->flags = 2;
    wcscpy_s(fatal->code, L"STALE_QUIT"); wcscpy_s(fatal->message, L"stale error while quitting");
    InterlockedExchange(&fatal->state, 1);
    ServiceNativeMailbox(ring);
    Require(fatal->state == 2 && testAlertCount == 0 && testExitCount == 0 && fatalLatched == 0, "world quit suppresses stale fatal requests");
    memset(mailbox, 0, sizeof(*mailbox));
    mailbox->operation = 99; InterlockedExchange(&mailbox->state, 1);
    memset(fatal, 0, sizeof(*fatal));
    wcscpy_s(fatal->code, L"BOOTSTRAP_TEST");
    wcscpy_s(fatal->message, L"Falha visivel \u00e1 \U0001f642");
    MemoryBarrier(); InterlockedExchange(&fatal->state, 1);
    ServiceNativeMailbox(ring);
    Require(testAlertCount == 1 && testExitCount == 1 && fatalLatched == 1 && testAlertText.find(L"BOOTSTRAP_TEST") != std::wstring::npos, "dedicated fail-stop contract");
    CloseFatalTransportFixture();
    Require(ReadTestFile(managedLogPath).find("Falha visivel \xc3\xa1 \xf0\x9f\x99\x82") != std::string::npos, "fatal diagnostics preserve UTF8");
    InterlockedExchange(&fatal->state, 1);
    ServiceNativeMailbox(ring);
    Require(fatal->state == 2 && testAlertCount == 1 && testExitCount == 1, "fatal latch suppresses duplicate alerts and exits");

    InterlockedExchange(&fatalLatched, 0);
    for (auto& c : fatal->code) c = L'x';
    for (auto& c : fatal->message) c = L'x';
    InterlockedExchange(&fatal->state, 1);
    ServiceNativeMailbox(ring);
    Require(testAlertCount == 2 && testExitCount == 2 && testAlertText.find(L"INVALID_FATAL_PAYLOAD") != std::wstring::npos, "malformed fatal still reports and fails closed");

    InterlockedExchange(&fatalLatched, 0);
    memset(fatal, 0, sizeof(*fatal));
    testDedicatedFatal = false;
    OpenFatalTransportFixture();
    Request(mailbox, ring, 7, L"compatibility error", L"COMPAT_TEST");
    Require(testAlertCount == 3 && testExitCount == 3 && testAlertText.find(L"COMPAT_TEST") != std::wstring::npos, "compatibility fatal does not use IO timeout");
    CloseFatalTransportFixture();
    InterlockedExchange(&fatalLatched, 0);
    testDedicatedFatal = true; fatal->state = 2; fatal->flags = 1; mailbox->state = 1;
    StartMultiplayerWatchdog(GetTickCount64()); OpenFatalTransportFixture(); SetTransportConnected(false);
    ServiceMultiplayerWatchdog(ring);
    Require(testAlertCount == 4 && testExitCount == 4 && testAlertText.find(L"NATIVE_RELAY_TIMEOUT") != std::wstring::npos,
        "transport watchdog also withdraws before its acknowledged alert");
    CloseFatalTransportFixture();
    InterlockedExchange(&fatalLatched, 0);
    fatalAlertHook = nullptr; fatalExitHook = nullptr;
    WSACleanup();
}
static unsigned profileChecks = 0, profileImportCalls = 0, profileAlerts = 0, profileExits = 0;
static const char* failedProfileImport = nullptr;
static void ProfileRequire(bool condition, const char* message) { ++profileChecks; Require(condition, message); }
static bool ProfileImportFixture(const char*, const char* function, void*, void**) {
    ++profileImportCalls; return !failedProfileImport || strcmp(function, failedProfileImport);
}
static int ProfileAlertFixture(HWND, const wchar_t* message, const wchar_t*, UINT flags) {
    ProfileRequire((flags & MB_TOPMOST) && (flags & MB_ICONERROR), "profile failure is visibly fatal");
    ProfileRequire(wcsstr(message, L"ISOLATED_PROFILE") != nullptr, "profile failure identifies isolation rather than falling back");
    ++profileAlerts; return IDOK;
}
static void ProfileExitFixture(UINT code) {
    ProfileRequire(code == FatalExitCode && profileAlerts == profileExits + 1, "profile failure exits only after its alert");
    ++profileExits;
}
static void TestProfileIsolation(const wchar_t* fixture) {
    wchar_t first[96] = {}, second[96] = {}, repeated[96] = {};
    const wchar_t* known = L"0xb9ab00183ae38de0";
    LPCWSTR firstName = IsolatedMutexName(known, GetCurrentProcessId(), first);
    LPCWSTR secondName = IsolatedMutexName(known, GetCurrentProcessId() + 1, second);
    ProfileRequire(wcscmp(firstName, secondName) != 0, "two isolated instances cannot share a fixed Peer2 mutex");
    ProfileRequire(!wcscmp(firstName, IsolatedMutexName(L"0xB9AB00183AE38DE0", GetCurrentProcessId(), repeated)), "known mutex matching remains case insensitive");
    ProfileRequire(IsolatedMutexName(nullptr, 1, repeated) == nullptr, "unnamed mutex preserved");
    const wchar_t* unrelated = L"TS3-unrelated-contract";
    ProfileRequire(IsolatedMutexName(unrelated, 1, repeated) == unrelated, "unrelated engine mutex preserved");
    realCreateMutexW = CreateMutexW; realOpenMutexW = OpenMutexW;
    HANDLE own = InspectCreateMutexW(nullptr, FALSE, known);
    ProfileRequire(own && GetLastError() != ERROR_ALREADY_EXISTS, "isolated known mutex created");
    HANDLE opened = InspectOpenMutexW(SYNCHRONIZE, FALSE, known);
    ProfileRequire(opened != nullptr, "OpenMutex resolves the same per-process name as CreateMutex");
    HANDLE another = CreateMutexW(nullptr, FALSE, secondName);
    ProfileRequire(another && GetLastError() != ERROR_ALREADY_EXISTS, "another process identity has independent known mutex");
    CloseHandle(another); CloseHandle(opened); CloseHandle(own);
    SetEnvironmentVariableW(L"TS3_MP_SPAWN", L"1");
    SetEnvironmentVariableW(L"TS3_MP_SERVER_URL", L"http://127.0.0.1:1");
    SetEnvironmentVariableW(L"TS3_TEST_DOCUMENTS", nullptr); SetEnvironmentVariableW(L"TS3_MP_DOCUMENTS", nullptr);
    ConfigureProfileIsolation(ProfileImportFixture);
    ProfileRequire(profileHookFailed && profileImportCalls == 0, "network startup requires isolated Documents before attempting hooks");
    SetEnvironmentVariableW(L"TS3_TEST_DOCUMENTS", fixture);
    ConfigureProfileIsolation(ProfileImportFixture);
    ProfileRequire(profileHookFailed && profileImportCalls == 0, "network startup requires matching configured and redirected Documents");
    SetEnvironmentVariableW(L"TS3_MP_DOCUMENTS", fixture);
    ConfigureProfileIsolation(ProfileImportFixture);
    ProfileRequire(!profileHookFailed && profileImportCalls == 4, "valid isolated network profile requires folder and mutex imports");
    wchar_t path[MAX_PATH] = {}; swprintf_s(path, L"%s\\", fixture);
    SetEnvironmentVariableW(L"TS3_MP_DOCUMENTS", path);
    ConfigureProfileIsolation(ProfileImportFixture);
    ProfileRequire(!profileHookFailed, "equivalent absolute directory spelling is accepted");
    for (const char* function : {"CreateMutexW", "OpenMutexW", "SHGetFolderPathW"}) {
        failedProfileImport = function; ConfigureProfileIsolation(ProfileImportFixture);
        ProfileRequire(profileHookFailed, "missing required import must fail instead of using real Documents or shared mutex");
    }
    failedProfileImport = nullptr;
    std::wstring tooLong(MAX_PATH + 5, L'x'); SetEnvironmentVariableW(L"TS3_TEST_DOCUMENTS", tooLong.c_str());
    ConfigureProfileIsolation(ProfileImportFixture); ProfileRequire(profileHookFailed, "oversized isolated path rejected");
    SetEnvironmentVariableW(L"TS3_TEST_DOCUMENTS", L".");
    ConfigureProfileIsolation(ProfileImportFixture); ProfileRequire(profileHookFailed, "relative isolated path rejected");
    swprintf_s(path, L"%s\\missing", fixture); SetEnvironmentVariableW(L"TS3_TEST_DOCUMENTS", path);
    ConfigureProfileIsolation(ProfileImportFixture); ProfileRequire(profileHookFailed, "missing isolated path rejected");
    swprintf_s(path, L"%s\\not-directory", fixture);
    HANDLE file = CreateFileW(path, GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    ProfileRequire(file != INVALID_HANDLE_VALUE, "isolation file fixture created"); CloseHandle(file);
    SetEnvironmentVariableW(L"TS3_TEST_DOCUMENTS", path);
    ConfigureProfileIsolation(ProfileImportFixture); ProfileRequire(profileHookFailed, "file cannot replace isolated directory");
    ProfileRequire(DeleteFileW(path) != FALSE, "isolation file fixture removed");
    SetEnvironmentVariableW(L"TS3_TEST_DOCUMENTS", fixture);
    wchar_t parent[MAX_PATH] = {}; GetTempPathW(MAX_PATH, parent); SetEnvironmentVariableW(L"TS3_MP_DOCUMENTS", parent);
    ConfigureProfileIsolation(ProfileImportFixture); ProfileRequire(profileHookFailed, "two different existing directories are refused");
    SetEnvironmentVariableW(L"TS3_MP_DOCUMENTS", fixture); failedProfileImport = "SHGetFolderPathW";
    ConfigureProfileIsolation(ProfileImportFixture);
    fatalAlertHook = ProfileAlertFixture; fatalExitHook = ProfileExitFixture;
    ProfileRequire(Worker(nullptr) == 23 && profileAlerts == 1 && profileExits == 1 && running == 0,
        "worker refuses unsafe profile before network/ring work with stubbed visible alert and exit");
    ProfileRequire(Worker(nullptr) == 23 && profileAlerts == 1 && profileExits == 1, "startup profile failure is latched");
    fatalAlertHook = nullptr; fatalExitHook = nullptr; InterlockedExchange(&fatalLatched, 0);
    SetEnvironmentVariableW(L"TS3_MP_SERVER_URL", nullptr); SetEnvironmentVariableW(L"TS3_TEST_DOCUMENTS", nullptr);
    ConfigureProfileIsolation(ProfileImportFixture); ProfileRequire(!profileHookFailed, "legacy startup without redirect does not gain a new fatal requirement");
    SetEnvironmentVariableW(L"TS3_MP_SERVER_URL", L"http://127.0.0.1:1"); SetEnvironmentVariableW(L"TS3_MP_SPAWN", nullptr);
    ConfigureProfileIsolation(ProfileImportFixture); ProfileRequire(!profileHookFailed, "single-player startup never enables multiplayer profile failure");
    SetEnvironmentVariableW(L"TS3_MP_SERVER_URL", nullptr); SetEnvironmentVariableW(L"TS3_MP_DOCUMENTS", nullptr);
    testDocuments[0] = 0; failedProfileImport = nullptr;
    printf("Isolated native profiles: %u checks passed; matching paths, required hooks, per-process mutex Create/Open and stubbed fail-stop.\n", profileChecks);
}
int main() {
    SetEnvironmentVariableW(L"TS3_LAUNCHER_LANGUAGE", L"en");
    SetEnvironmentVariableW(L"TS3_GAME_LOCALE", L"pt-br");
    const auto& portuguese = RingBridgeWords();
    Require(wcsstr(ManagedFailureWords(portuguese, L"PLAYER_CREATION_CANCELED"), L"sessão") != nullptr,
        "Portuguese game locale overrides the English launcher for fatal dialogs");
    SetEnvironmentVariableW(L"TS3_GAME_LOCALE", L"es-mx");
    const auto& spanish = RingBridgeWords();
    Require(wcsstr(ManagedFailureWords(spanish, L"BASE_GAME_REQUIRED"), L"juego base") != nullptr,
        "Mexican Spanish uses the Spanish fatal dialog strings");
    SetEnvironmentVariableW(L"TS3_GAME_LOCALE", L"fr-fr");
    Require(wcsstr(RingBridgeWords().managedFailure, L"multiplayer") != nullptr,
        "additional game locales without native translations use English");
    SetEnvironmentVariableW(L"TS3_GAME_LOCALE", nullptr);
    SetEnvironmentVariableW(L"TS3_LAUNCHER_LANGUAGE", nullptr);
    const uint32_t serverControls[] = {0xffffffad, 0xffffffc2, 0xffffffc3, 0xffffffc4, 0xffffffc6};
    for (uint32_t type : serverControls) {
        Require(RelayControlOriginValid(type, "0-0", 123), "server control accepted");
        Require(!RelayControlOriginValid(type, "123-456", 123), "client cannot forge server control");
    }
    Require(RelayControlOriginValid(0xffffffb1, "0-0", 3), "server conflict is a soft action failure");
    Require(!RelayControlOriginValid(0xffffffb1, "0-0", 4), "server cannot impersonate user cancellation");
    Require(RelayControlOriginValid(0xffffffc7, "0-0", 0), "server checkpoint retry NACK");
    Require(RelayControlOriginValid(0xffffffc7, "123-456", 123), "checkpoint echo retains client source");
    Require(!RelayControlOriginValid(0xffffffb0, "0-0", 123), "server cannot replay a client command as control");
    wchar_t temporary[MAX_PATH] = {}, fixture[MAX_PATH] = {};
    Require(GetTempPathW(MAX_PATH, temporary) != 0, "temporary path");
    Require(GetTempFileNameW(temporary, L"t3r", 0, fixture) != 0, "fixture name");
    Require(DeleteFileW(fixture) != 0 && CreateDirectoryW(fixture, nullptr) != 0, "fixture directory");
    TestProfileIsolation(fixture);
    SetEnvironmentVariableW(L"TS3_TEST_DOCUMENTS", fixture);
    SetEnvironmentVariableW(L"TS3_MP_DOCUMENTS", nullptr);
    SetEnvironmentVariableW(L"TS3_MP_SPAWN", nullptr);
    SetEnvironmentVariableW(L"TS3_MP_PLAYER_SLOT", nullptr);
    SetEnvironmentVariableW(L"TS3_MP_PLAYER_ID", nullptr);
    SetEnvironmentVariableW(L"TS3_MP_PLAYER_NAME", nullptr);
    SetEnvironmentVariableW(L"TS3_MP_SESSION_DIR", nullptr);
    std::vector<unsigned char> bytes(RequiredRingBytes, 0);
    auto ring = bytes.data();
    auto configuration = reinterpret_cast<PlayerConfiguration*>(ring + PlayerConfigurationOffset);
    auto mailbox = reinterpret_cast<FileMailbox*>(ring + FileMailboxOffset);
    auto fatal = reinterpret_cast<FatalMailbox*>(ring + FatalMailboxOffset);
    auto logs = reinterpret_cast<ManagedLogRing*>(ring + ManagedLogOffset);
    PublishPlayerConfiguration(ring);
    Require(configuration->magic == 0x3143504d && configuration->ready == 1 && configuration->enabled == 0, "disabled configuration still ready");
    SetEnvironmentVariableW(L"TS3_MP_SPAWN", L"1");
    SetEnvironmentVariableW(L"TS3_MP_PLAYER_SLOT", L"2");
    SetEnvironmentVariableW(L"TS3_MP_PLAYER_ID", L"guest");
    SetEnvironmentVariableW(L"TS3_MP_PLAYER_NAME", L"Jogador \u00e1");
    SetEnvironmentVariableW(L"TS3_MP_SESSION_DIR", fixture);
    PublishPlayerConfiguration(ring);
    Require(configuration->ready == 1 && configuration->enabled == 1 && configuration->slot == 2, "enabled configuration");
    Require(!wcscmp(configuration->playerId, L"guest") && !wcscmp(configuration->name, L"Jogador \u00e1") && !wcscmp(configuration->sessionDirectory, fixture), "configuration UTF16 fields");
    SetEnvironmentVariableW(L"TS3_TEST_DOCUMENTS", nullptr);
    SetEnvironmentVariableW(L"TS3_MP_DOCUMENTS", fixture);
    PublishPlayerConfiguration(ring);
    wchar_t expectedLibrary[1024] = {};
    swprintf_s(expectedLibrary, L"%s\\Electronic Arts\\The Sims 3\\Library", fixture);
    Require(!wcscmp(configuration->libraryPath, expectedLibrary) && !testDocuments[0], "explicit host Documents resolves config without enabling profile hook");

    Request(mailbox, ring, 3, configuration->libraryPath);
    Require(mailbox->result == 1 && mailbox->error == 0, "recursive mkdir");
    Request(mailbox, ring, 3, configuration->libraryPath);
    Require(mailbox->result == 1 && mailbox->error == 0, "existing directory succeeds");
    Request(mailbox, ring, 1, configuration->libraryPath);
    Require((mailbox->result & FILE_ATTRIBUTE_DIRECTORY) && mailbox->error == 0, "directory attributes");
    wchar_t source[1024] = {}, destination[1024] = {}, missing[1024] = {};
    swprintf_s(source, L"%s\\source.txt", fixture);
    swprintf_s(destination, L"%s\\copy.txt", fixture);
    swprintf_s(missing, L"%s\\missing.txt", fixture);
    Request(mailbox, ring, 1, missing);
    Require(mailbox->result == INVALID_FILE_ATTRIBUTES && mailbox->error == ERROR_FILE_NOT_FOUND, "missing attributes preserve Win32 error");
    Request(mailbox, ring, 4, source, L"Ol\u00e1 \U0001f642\r\n");
    Require(mailbox->result == 1 && mailbox->error == 0, "UTF8 append operation");
    Request(mailbox, ring, 4, source, L"second");
    Require(mailbox->result == 1 && mailbox->error == 0, "second append operation");
    Require(ReadTestFile(source) == "Ol\xc3\xa1 \xf0\x9f\x99\x82\r\nsecond", "append preserves Unicode and existing content");
    Request(mailbox, ring, 2, source, destination);
    Require(mailbox->result == 1 && mailbox->error == 0 && ReadTestFile(destination) == ReadTestFile(source), "file copy bytes");
    Request(mailbox, ring, 2, source, destination);
    Require(mailbox->result == 1 && mailbox->error == 0, "copy overwrite");
    Request(mailbox, ring, 6, source);
    Require(mailbox->result == 1 && mailbox->error == 0 && ReadTestFile(source).empty(), "wire truncate");
    Request(mailbox, ring, 8, source);
    Require(mailbox->result == 1 && mailbox->error == 0 && !wcscmp(const_cast<const wchar_t*>(mailbox->destination), L"0:cbf29ce484222325"), "empty binary fingerprint");
    Request(mailbox, ring, 4, source, L"hello");
    Request(mailbox, ring, 8, source);
    Require(mailbox->result == 1 && mailbox->error == 0 && !wcscmp(const_cast<const wchar_t*>(mailbox->destination), L"5:a430d84680aabd0b"), "canonical FNV64 file fingerprint");
    HANDLE binary = CreateFileW(source, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    Require(binary != INVALID_HANDLE_VALUE, "binary fingerprint fixture");
    const unsigned char binaryBytes[] = {0, 128, 255};
    DWORD binaryWritten = 0;
    Require(WriteFile(binary, binaryBytes, sizeof(binaryBytes), &binaryWritten, nullptr) && binaryWritten == sizeof(binaryBytes), "binary fixture bytes");
    CloseHandle(binary);
    Request(mailbox, ring, 8, source);
    Require(mailbox->result == 1 && mailbox->error == 0 && !wcscmp(const_cast<const wchar_t*>(mailbox->destination), L"3:d79a37186a9dda16"), "binary fingerprint preserves zero and non-ASCII bytes");
    Request(mailbox, ring, 8, missing);
    Require(mailbox->result == 0 && mailbox->error == ERROR_FILE_NOT_FOUND, "binary fingerprint failure propagates");
    Request(mailbox, ring, 6, source);
    Request(mailbox, ring, 4, source, L"WIRE-test-123");
    memset(mailbox, 0, sizeof(*mailbox));
    mailbox->operation = 5;
    mailbox->error = 5;
    wcscpy_s(mailbox->source, source);
    InterlockedExchange(&mailbox->state, 1);
    ServiceNativeMailbox(ring);
    Require(mailbox->state == 2 && mailbox->result == 8 && mailbox->error == 0 && !wcscmp(const_cast<const wchar_t*>(mailbox->destination), L"test-123"), "wire read offset");
    Request(mailbox, ring, 5, missing);
    Require(mailbox->result == 0 && mailbox->error == ERROR_FILE_NOT_FOUND, "wire read failure");
    Request(mailbox, ring, 99, source);
    Require(mailbox->result == 0 && mailbox->error == ERROR_INVALID_FUNCTION, "invalid operation");
    memset(mailbox, 0, sizeof(*mailbox));
    for (auto& c : mailbox->source) c = L'x';
    mailbox->operation = 1;
    InterlockedExchange(&mailbox->state, 1);
    ServiceNativeMailbox(ring);
    Require(mailbox->state == 2 && mailbox->error == ERROR_INVALID_DATA, "unterminated request rejected");

    wcscpy_s(logs->entries[0], L"ring \u00e1");
    MemoryBarrier();
    InterlockedExchange(&logs->write, 1);
    ServiceNativeMailbox(ring);
    Require(logs->read == 1 && ReadTestFile(managedLogPath).find("ring \xc3\xa1") != std::string::npos, "managed log drain in UTF8 without network");
    TestWatchdogContracts(ring, fatal);
    TestHeartbeatContracts();
    TestFatalContracts(ring, fatal, mailbox);
    Require(DeleteFileW(source) && DeleteFileW(destination) && DeleteFileW(managedLogPath), "remove fixture files");
    Require(RemoveDirectoryW(configuration->libraryPath), "remove fixture Library");
    wchar_t profile[1024] = {}, electronicArts[1024] = {};
    swprintf_s(profile, L"%s\\Electronic Arts\\The Sims 3", fixture);
    swprintf_s(electronicArts, L"%s\\Electronic Arts", fixture);
    Require(RemoveDirectoryW(profile) && RemoveDirectoryW(electronicArts) && RemoveDirectoryW(fixture), "remove fixture directories");
    printf("Native bridge: config/file/log contracts, binary file fingerprints, dedicated fatal layout, ACK before stubbed modal/exit, UTF8, fatal latch, legacy isolation and lifecycle-aware watchdog deadlines verified (no real dialog or termination)\n");
    return 0;
}
