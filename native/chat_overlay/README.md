# TheSims3Online chat overlay

This x86 ASI renders the multiplayer chat inside The Sims 3 through Direct3D 9 and Dear ImGui. It connects to the chat relay configured by the official launcher. The classic floating chat window opens by default. Press `Insert` to show or hide it. `F7` switches to the SAMP-style panel below the upper-left action queue and back. In the SAMP-style panel, click **Write a message** or press `Insert` to open the message field. `Enter` sends and closes the field after a successful send. `Insert` and `Escape` also close the field. The overlay also renders player names and supported speech bubbles using state shared with `TS3RingBridge.asi`.

The overlay loads `TS3ChatOverlay-strings.txt` beside its ASI at startup. Its `[en]`, `[pt-BR]`, and `[es]` sections contain the chat controls, system status, and ride request translations. The ride banner resolves the requesting player's name from the live room roster and uses a separate channel from the radio station banner. The overlay uses the selected game locale or reads the installed default. If the installed locale cannot be read, the overlay falls back to the launcher or Windows UI language. Translate a value after `=` without changing its key or the `{player}` placeholder. Player-written messages are displayed as sent. The source file is [`chat-strings.txt`](chat-strings.txt) and staging copies it to `release/` and `Game/Bin` with the ASI; a catalog-only edit can use the existing ASI. [Localization and chat tests](../../docs/LOCALIZATION.md)

## Files in the game installation

The official launcher copies these first-party binaries beside the selected game executable:

```text
The Sims 3\Game\Bin\TS3RingBridge.asi
The Sims 3\Game\Bin\TS3ChatOverlay.asi
```

It reads source binaries from `artifacts/native/TS3RingBridge.asi` and `artifacts/native/TS3ChatOverlay-real.asi`; the [release directory](../../release/README.md) contains copies and hashes. A compatible third-party ASI loader must already be present in `Game\Bin`. The launcher also manages the separate upstream S3MM component when required. The C# mod package belongs in each clean temporary Documents profile, not in `Game\Bin`.

Each multiplayer client appends to `TS3ChatOverlay.log` in its own session cache (`TS3_MP_SESSION_DIR`). If that directory is unavailable, the overlay appends to `Game\Bin\TS3ChatOverlay.log`. The log records Direct3D initialization, opening and closing the chat input, and changes to driving controls. Player messages are not needed to trace these controls.

## Build from source

The same ASI handles driving input, the graphical follow camera, the native static-geometry sweep and per-car sound. These paths share the multiplayer ring. The camera and world geometry functions are enabled after validation of the supported Steam executable. [Manual driving guide](../../docs/MANUAL-DRIVING.md)

Use Visual Studio 2022 C++ Build Tools, CMake, and an x86/Win32 target from the repository root:

```powershell
cmake -S .\native\chat_overlay -B .\artifacts\native\chat-overlay-build -A Win32
cmake --build .\artifacts\native\chat-overlay-build --config Release
Copy-Item .\artifacts\native\chat-overlay-build\Release\TS3ChatOverlay.asi .\artifacts\native\TS3ChatOverlay-real.asi
```

The CMake build fetches the pinned Dear ImGui and MinHook versions. `native/build_chat_overlay.cmd` is an alternative when their sources already exist under `artifacts/chat-deps/`; it is not the clean-clone route. The official launcher verifies and installs the resulting ASI with the game closed. Do not run the standalone `scripts/Install.ps1` for the current multiplayer setup.

See [setup and build](../../docs/SETUP-AND-BUILD.md) for the complete mod, bridge, S3MM, save, and two-instance procedure. The bundled overlay includes third-party code; its notices are in [release](../../release/README.md) and [dependency notes](LICENSE_NOTES.md).
