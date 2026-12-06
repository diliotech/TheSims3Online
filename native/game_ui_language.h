#pragma once

#include <windows.h>
#include <cwchar>

#pragma comment(lib, "advapi32.lib")

enum class GameUiLanguage { English, Portuguese, Spanish };

inline GameUiLanguage GameUiLanguageFromLocale(const wchar_t* value) {
    if (!_wcsicmp(value, L"pt-BR")) return GameUiLanguage::Portuguese;
    if (!_wcsicmp(value, L"es-ES") || !_wcsicmp(value, L"es-MX")) return GameUiLanguage::Spanish;
    return GameUiLanguage::English;
}

inline GameUiLanguage ReadGameUiLanguage() {
    wchar_t value[32]{};
    const DWORD count = GetEnvironmentVariableW(L"TS3_GAME_LOCALE", value, _countof(value));
    if (count && count < _countof(value)) return GameUiLanguageFromLocale(value);

    const wchar_t* registryKeys[] = {L"SOFTWARE\\Sims(Steam)\\The Sims 3", L"SOFTWARE\\Sims\\The Sims 3"};
    for (const wchar_t* key : registryKeys) {
        DWORD size = sizeof(value);
        if (RegGetValueW(HKEY_LOCAL_MACHINE, key, L"Locale", RRF_RT_REG_SZ | RRF_SUBKEY_WOW6432KEY,
                nullptr, value, &size) == ERROR_SUCCESS) return GameUiLanguageFromLocale(value);
    }

    DWORD launcherLength = GetEnvironmentVariableW(L"TS3_LAUNCHER_LANGUAGE", value, _countof(value));
    if (!launcherLength || launcherLength >= _countof(value))
        launcherLength = GetEnvironmentVariableW(L"TS3_PUBLIC_ROOM_LANGUAGE", value, _countof(value));
    if (launcherLength && launcherLength < _countof(value)) {
        if (!_wcsicmp(value, L"pt")) return GameUiLanguage::Portuguese;
        if (!_wcsicmp(value, L"es")) return GameUiLanguage::Spanish;
        return GameUiLanguageFromLocale(value);
    }
    const WORD locale = PRIMARYLANGID(GetUserDefaultUILanguage());
    return locale == LANG_PORTUGUESE ? GameUiLanguage::Portuguese :
           locale == LANG_SPANISH ? GameUiLanguage::Spanish : GameUiLanguage::English;
}
