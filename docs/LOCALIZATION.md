# Localization

English, Brazilian Portuguese and Spanish are the minimum required languages. Contributors can add more. The Sims 3 reads string tables from DBPF resources of type `0x220557DA` (STBL). The high byte of the resource instance selects the game locale. The mod package generates all 23 documented locale tables (`00` through `16` in hex). It uses English for entries awaiting translation, with Brazilian Portuguese in `11` and the shared Spanish translation in `13` and `14`. The separate loading-caption package ships the four translated locale tables. The native overlay and startup dialogs use the same game locale selection. [TS3 locale IDs](https://modthesims.info/wiki.php?title=Sims3:Locales)

## Text rendered by The Sims 3

1. Add a stable key to `probe/resources/strings.json` with the three required values in order `en`, `pt-BR`, `es`. Use an ASCII key like `Drive.RequestRide`. The build hashes the full lowercased `TheSims3Online:Drive.RequestRide` key with FNV-64, and writes the values as UTF-16LE.
2. Call `ModText("Drive.RequestRide")` at the point of display, including in `GetInteractionName`, `GetPath`, notifications, and disabled-interaction tooltips. Keep whole sentences in the catalog. Use TS3 placeholders such as `{0.String}` for names or other supplied text and pass the matching strings to `ModText` in argument order. Keep the placeholder set identical across languages and let translators move each placeholder within the sentence. Keep built-in interaction and catalog labels sourced from the game.
3. Keep keys and display text out of wire fingerprints, saves used as identifiers, and protocol decisions. Keep user-entered names, chat messages, and game-owned strings as data. Put actionable player guidance behind translation keys and preserve raw exception details in diagnostics.
4. For loading captions, update both `loading-text.json` and `loading-text-translations.json` at the same caption index. See [LOADING-TEXT.md](LOADING-TEXT.md).

The standalone tutorial probe uses its own STBL namespace and `probe/resources/tutorial-strings.json`. Run `node .\tools\build-tutorial-check.js` to rebuild its diagnostic package.

## Other player interfaces

Use **Game language** in the launcher to request any locale listed under `[Version] languages` in the selected installation's `Game/Bin/Default.ini`. The list is read even for executables that fail multiplayer preflight. With the installed default, the launcher omits the switch. Otherwise the shared game launcher passes `-l:<locale>` to the executable, after checking that the language is listed and the executable build is supported. Both local test windows use the same selection. Known localized Documents names resolve to the same verified temporary profile. The game locale also controls the in-game chat interface. The launcher interface has its own language.

All project text displayed by the game process follows the game locale. This includes tooltips, notifications, driving controls, ride prompts, classic and SAMP chat controls and system messages, and native startup and error dialogs. Use STBL for managed text, including radio-off and managed status messages. The native overlay and bridge share `ReadGameUiLanguage()` in `native/game_ui_language.h`. It checks `TS3_GAME_LOCALE` first and then the installed locale for **Use installed game language**. When neither is available, it checks the launcher language, the room language, then the Windows UI language. The native catalog uses English for locales awaiting translations. The launcher interface has its own language. Preserve player-authored text and keep raw event and exception details in logs.

### EA App 1.69 and other Windows editions

Reading the language list is independent of the store. The launcher can inspect an EA App installation by selecting its `Game/Bin/TS3.exe`. The 21 advertised locales were read from the local Steam installation, and a synthetic `TS3.exe` fixture exercised language discovery without launching the game. Runtime behavior on a real EA App 1.69 installation has not been verified.

Before enabling multiplayer starts on a new executable build, confirm the locale argument on that executable and verify its game and loading resources. Identify the exact SKU and executable hash, extract and compare the managed assemblies, and port or confirm the native loader, process-local Documents and base-game hooks, and build-specific overlay features. Then verify clean profiles, mod and STBL loading, and both players joining with independently selected locales. Register the edition in the compatibility policy after the checks. The same path applies to disc and other store builds with a different executable. [Edition requirements](BASE-GAME-AND-VERSION.md)

### Where to add text

- Add launcher and WebView accessibility text to the three sections in `launcher/strings.txt`. Look up the key with `word()` in JS or the strings dictionary in C#. Run `node .\scripts\build-launcher.js` to rebuild the executable, test locale selection, and refresh its manifest.
- Add native overlay text to the three sections in `native/chat_overlay/chat-strings.txt` and use `Words()`. When adding a system notice in `tools/chat-relay.js`, `tools/network-server.js` or `chat_network.cpp`, update the mapping in `TranslateSystem` and verify that the notice gets translated in both SAMP and classic chat. Keep chat messages and player names as supplied by players. Run `node .\tools\test-chat-relay.js` and rebuild and stage the native files following [SETUP-AND-BUILD.md](SETUP-AND-BUILD.md).
- Add fatal startup and bridge-dialog strings to `native/ring_bridge_strings.h` for all three languages. These dialogs can run before the game has loaded the STBL resources. Use stable error codes and keep raw reasons in the log. Build with `native\build_ring_bridge.cmd test`.

## Add a language

### Mod and loading captions

Add a fourth item to a catalog entry, using an object whose keys are two-digit lowercase hexadecimal TS3 locale IDs. For French, use `"Drive.Start": ["Drive", "Dirigir", "Conducir", {"07": "Conduire"}]`. The table already exists as part of every mod build. Keys without a French override display their English value. Keep placeholders identical across translations. Rebuild and stage the mod. To translate the separate loading captions, add the ten aligned captions to `loading-text-translations.json` and map the locale in `scripts/build-loading-text.js`. Rebuild the caption package and refresh its release manifest.

### Launcher

Add a complete section such as `[fr]` to `launcher/strings.txt` using the English section's keys and placeholders. Extend the `--language` argument and `LauncherForm.Language()` in `launcher/WebLauncher.cs` so they recognize the new code for manual selection, Windows detection and inheritance by native components. Include the new culture in the self-tests in `scripts/build-launcher.js`. If it will also be a public room language, update the room language label in `launcher/ui/app.js` and the validation in `tools/public-room-directory.js` and `cloudflare/room-directory.mjs`. Rebuild the launcher and its manifest.

### Chat and native startup dialogs

Add the same language section to `native/chat_overlay/chat-strings.txt` with all English keys and placeholders. Extend section parsing and lookup in `native/chat_overlay/src/chat_overlay.cpp` and locale selection in `native/game_ui_language.h`. Update the language checks in `tools/stage-public-native.js` and `tools/test-chat-relay.js` to accept the new section while requiring the original three and matching keys. For startup alerts, extend the translated rows in `native/ring_bridge_strings.h`. Rebuild the changed native components, run the chat relay and bridge tests, and stage the overlay with its updated catalog.

## Verification

The 6 December 2026 build verified four STBL resources in each of the mod and loading-caption packages, all fourteen NoIntroMaxis replacements, and the launcher self-tests for English, Brazilian Portuguese and Spanish. The chat relay test covered system notice mappings, UTF-8 messages, bubbles and reconnection. The Windows installer was built locally. Visual checks inside TS3 remain pending for the new translations.

### Verify without opening TS3

Start at the display call and trace the entire message, including any arguments. Check `ModText` calls for embedded prose, enum names and exception strings. For native overlays, trace `Words()` to `ReadGameUiLanguage()`. For native dialogs, trace `RingBridgeWords()` to the same resolver. A matching catalog entry alone does not establish that an overlay selects the correct language.

Run the checks relevant to the change from the repository root.

| Command | What it verifies |
| --- | --- |
| `node --test .\tools\game-startup.test.js` | Locale argument in windowed and fullscreen starts, and game defaults when no locale is selected. |
| `node .\tools\test-runtime-launcher.js` | A simulated game process receives the selected locale and resolves the localized temporary profile. |
| `node .\tools\test-chat-relay.js` | English, Brazilian Portuguese and Spanish catalog coverage, overlay keys and placeholders, notice mappings, and UTF-8 chat transport. |
| `.\native\build_ring_bridge.cmd test` | Native dialog language with an English launcher and Brazilian Portuguese game, Mexican Spanish and English fallback. The tests use stubbed alerts and process exit. |
| `node .\tools\test-world-load-dispatch.js` | Notification and initialization dispatch under simulated world loading and failure. |
| `node .\tools\build-player-spawn-package.js` | Literal STBL keys, catalog and placeholders, all 14 NoIntroMaxis videos, and all 23 tables reopened and compared byte for byte. |

For overlay source changes, rebuild the x86 ASI following [SETUP-AND-BUILD.md](SETUP-AND-BUILD.md). These checks verify source routing, wiring, catalog coverage and packaged resources. The game itself is required to confirm rendered text, font coverage and layout. Run any such visual check only when authorized and use disposable profiles.

The NRaas sources consulted were `NRaas/Common.cs` for `Localization.LocalizeString`, `STBL/Program.cs` for the binary format, and `NRaasDebugEnabler/StringTables/StringTableEnglish.txt` for placeholders, at commit `2f57186714e5d2c5805fd3bd2942083186708594`. The format and API are also checked against the local Steam edition's loading text and extracted game assemblies. [NRaas source](https://github.com/Chain-Reaction/NRaas/tree/2f57186714e5d2c5805fd3bd2942083186708594)
