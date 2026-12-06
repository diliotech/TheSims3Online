# Prepare, compile and start multiplayer

This guide is for an AI working with a person who has **their own installation** of The Sims 3. Run commands in the root of this repository, in Windows/PowerShell. The Steam edition `TS3W.exe` 1.67.2.024037 is the only one that the current bridge supports. Anyone who has EA App/1.69 or another edition can contribute to the investigation described at the end; You should not bypass the version check to start multiplayer.

## First-time player setup

Install Git and a current Node.js with built-in `fetch` and `AbortSignal.timeout`. Clone the repository and locate the owner's `TS3W.exe`. With the game closed, run:

```powershell
node .\tools\setup-multiplayer.js --game "C:\path\to\The Sims 3\Game\Bin\TS3W.exe"
```

The command first checks the supported SKU and the SHA-256 hashes of `TS3W.exe`, `simcore.package`, `scripts.package`, and `gameplay.package` against the tested Steam build. It checks for conflicting loader, bridge, overlay, and S3MM files before writing to `Game/Bin`. It then checks the [included starting save](BASELINE-SAVE.md), stages the reviewed mod package, bridge, chat, window tool, and interaction observer, downloads and verifies the pinned upstream ASI loader and S3MM, installs the native files, and writes local configuration plus a server compatibility record. It does not launch the game. Use `--server-url http://SERVER-IP:47649`, `--room ROOM`, `--player-name NAME`, and `--bind SERVER-IP` where applicable. `--prepare-only` stages and checks downloads without writing to the game installation. Existing conflicting files are preserved and reported for investigation. A failed download, blocked installation permission, or unavailable external service remains a specific setup blocker; installation cannot be guaranteed on every PC without running it there.

The official client launch copies the package into a disposable Documents profile. Start the server on its chosen machine with `Start-Multiplayer-Server.cmd`, then start one client per player's PC with `Start-TS3-Online.cmd`. [Network and server setup](NETWORK-AND-SERVER.md) explains the ports and dedicated-server path. Two local clients are useful for testing but are not required for normal play. The included save and binaries still need a real multiplayer game test from a clean setup.

For the graphical path, open [`release/TheSims3OnlineLauncher.exe`](../release/TheSims3OnlineLauncher.exe) on both PCs. It has Play, Host and Rooms tabs. Host can choose local LAN, a separately configured virtual network with a manually supplied local VPN IPv4, or a temporary public internet tunnel. The host copies the generated code, then starts their game. Internet hosting can make a room visible after creation when a Cloudflare directory is configured; the directory is not deployed for players yet. The launcher checks for a supported Steam 1.67 installation, offers to locate `TS3W.exe`, checks internet every 30 seconds, and runs the existing setup command on first use. See [LAUNCHER.md](LAUNCHER.md) for interface behavior and [DIRECT-LINK-TEST.md](DIRECT-LINK-TEST.md) for transport tests and security limits.

The **Test with 2 windows** button starts the isolated local two-instance test with the included baseline, separate temporary profiles, and the existing side-by-side window helper. It uses the `/2` server on loopback and does not need a VPN or public tunnel. The graphical button has been built but still needs a real-game test. Do not run it while another TS3 instance is open.

To rebuild the HTML/CSS launcher from source, run `node .\scripts\build-launcher.js`. It uses the .NET Framework compiler and included WebView2 SDK assemblies, embeds `assets/launcher/icon.ico`, writes `release/TheSims3OnlineLauncher.exe`, runs language and icon self-tests, and refreshes `release/launcher-manifest.json`. To rebuild the ICO from `assets/launcher/icon.png`, run `node .\scripts\build-launcher-icon.js` with FFmpeg available. The UI is in `launcher/ui/`; all English, Brazilian Portuguese and Spanish text is in `launcher/strings.txt`; logo, background and icon are in `assets/launcher/`. There is no Electron or npm package. The shared WebView2 Runtime is required at run time and installed from Microsoft's Evergreen bootstrapper if absent on supported Windows 10/11. The SDK version is 1.0.4370.26, with its license and notice in `release/`.

After setup, contributors can build replacement loading music, artwork, and captions with the one-command recipes in [LOADING-ASSETS.md](LOADING-ASSETS.md). These optional client packages enter the same clean temporary profiles; they are separate from compiling the multiplayer mod DLL and package below.

The remaining sections document a source rebuild and manual component inspection. A player using the included release does not need s3pe, extracted EA DLLs, `csc.exe`, `ildasm.exe`, Visual Studio, REA, or Ghidra.

## Source rebuild and manual setup

### 1. Check the status before updating
```powershell
git status --short
```
Update with `git pull` only after reviewing and preserving local changes. Read [AGENTS.md](../AGENTS.md) and [AI-CONTRIBUTOR-GUIDE.md](AI-CONTRIBUTOR-GUIDE.md). Close all `TS3W.exe` instances before installing new binaries. Never test on the only copy of a personal save.

Copy `multiplayer.config.example.json` to `multiplayer.config.json`:
```powershell
Copy-Item .\multiplayer.config.example.json .\multiplayer.config.json
```
Adjust `gameExecutable`, `documents`, `serverUrl`, `room` and **`server.worldDirectory`**. The example selects the included Sunset Valley baseline; another `.sims3` save needs at least two available residential lots. The private configuration is outside of Git. For testing on the same PC, keep `serverUrl` and `server.bind` at `127.0.0.1`.

### Verify or prepare the ASI loader

The current game integration needs a **Win32 ASI loader** next to `TS3W.exe`. This project's tested Steam installation used ThirteenAG's Ultimate ASI Loader `v9.7.2` as `Game\Bin\wininet.dll`. TS3W imports `WININET.dll`; the tested file had SHA-256 `c7277e832f6f07af64903a99ecebab2936260cbf55eda70787c5d7b2d5b9fe60`. The loader is third-party software and is not included in this repository. Read the [official release](https://github.com/ThirteenAG/Ultimate-ASI-Loader/releases/tag/v9.7.2) before installing it.

With the game closed, check whether `Game\Bin\wininet.dll` already exists. If it does, identify it and preserve it. If its hash matches the value above, the tested loader is already present. If it differs, investigate compatibility and ownership before changing anything; never overwrite an unknown DLL. If it is absent, prepare the pinned release in ignored `artifacts/`:

```powershell
New-Item -ItemType Directory -Force .\artifacts\asi-loader | Out-Null
Invoke-WebRequest -Uri "https://github.com/ThirteenAG/Ultimate-ASI-Loader/releases/download/v9.7.2/Ultimate-ASI-Loader.zip" -OutFile .\artifacts\asi-loader\Ultimate-ASI-Loader.zip
Get-FileHash .\artifacts\asi-loader\Ultimate-ASI-Loader.zip -Algorithm SHA256
Expand-Archive -LiteralPath .\artifacts\asi-loader\Ultimate-ASI-Loader.zip -DestinationPath .\artifacts\asi-loader\unpacked
Get-FileHash .\artifacts\asi-loader\unpacked\dinput8.dll -Algorithm SHA256
```

The archive must hash to `0f34758b30eaa0efb59f7ae04100db789914e1a08891b89878b8fdb189c2a7c5`; its Win32 `dinput8.dll` must hash to `c7277e832f6f07af64903a99ecebab2936260cbf55eda70787c5d7b2d5b9fe60`. Only after both checks pass and `Game\Bin\wininet.dll` is absent, copy that `dinput8.dll` there **under the name `wininet.dll`** and verify the installed hash (replace the example path with the verified game path):

```powershell
if (Test-Path "C:\path\to\The Sims 3\Game\Bin\wininet.dll") { throw "Existing loader: inspect it; do not overwrite." }
Copy-Item .\artifacts\asi-loader\unpacked\dinput8.dll "C:\path\to\The Sims 3\Game\Bin\wininet.dll"
Get-FileHash "C:\path\to\The Sims 3\Game\Bin\wininet.dll" -Algorithm SHA256
```

Do not use the x64 archive or replace another proxy/loader. This exact loader was observed loading a test ASI on the supported Steam build; another edition or loader version needs its own validation.

## 2. Extract the DLLs from the game itself

Prerequisites: supported installation, s3pe/s3pi in `C:\Program Files\s3pe` (or `TS3_S3PE_DIR` pointing to its folder), and compiler `C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe`. The `simcore.package`, `scripts.package` and `gameplay.package` packages must be alongside the configured `TS3W.exe`.
```powershell
node .\tools\inventory-game-edition.js --exe "C:\path\to\The Sims 3\Game\Bin\TS3W.exe"
node .\tools\extract-game-references.js
```
The first command is read-only and reports the executable and package versions and hashes. The second requires exact hashes of the supported Steam build, reads the packages, extracts ten `S3SA` resources under `artifacts/simcore/`, `artifacts/scripts/`, and `artifacts/gameplay/`, verifies any existing copies byte for byte, and prepares named references in `artifacts/references/`. It never writes to the game installation. If the build or hashes differ, stop: do not mix DLLs between editions or relax `game-version-policy.js`. See [INVESTIGATION.md](INVESTIGATION.md) for expected IDs and hashes. Extracted game DLLs remain local under the [EA user agreement](https://www.ea.com/legal/user-agreement).

## 3. Compile the DLL and assemble the `.package`

For the single-file Windows player distribution, stage the mod, build the launcher with `node .\scripts\build-launcher.js`, then run `node .\scripts\build-player-installer.js` using x64 Node and Inno Setup 6 (`ISCC_EXE` can point to its compiler). The build writes `artifacts/player-installer/TheSims3OnlineSetup.exe` and includes a private Node runtime. Players can install over the same directory for upgrades. First-time game setup still downloads its pinned third-party components. The launcher's update button checks the latest stable GitHub release for the versioned tag and the asset named `TheSims3OnlineSetup.exe`, verifies its published SHA-256 digest and size, then opens the installer.

The builder compiles the mod against the extracted game assemblies and embeds the fourteen reviewed NoIntroMaxis video replacements. It generates and verifies 23 STBL resources from the mod's translation catalog, with English text for locales awaiting translation. [Catalog and language verification](LOCALIZATION.md)
```powershell
node .\tools\build-player-spawn-package.js
Get-FileHash .\artifacts\TS3MultiplayerObservation-v35.package -Algorithm SHA256
```
The output is `artifacts/TS3MultiplayerObservation-v35.package`. Stage it for distribution with the command below. Staging verifies all fourteen video resources against the pinned asset.
```powershell
node .\tools\stage-public-package.js
```
To use the [prebuilt package with NoIntroMaxis](../release/README.md), run:

```powershell
New-Item -ItemType Directory -Force .\artifacts | Out-Null
Copy-Item .\release\TS3MultiplayerObservation-v35.package .\artifacts\TS3MultiplayerObservation-v35.package
```

## 4. Prepare the native components

Rebuild the native chat overlay alongside the managed package when changing the follow camera or world collision. On Steam, the overlay supplies the renderer callback and static spatial raycast. Match the server, package and overlay builds before testing car synchronization. [Vehicle build and behavior](MANUAL-DRIVING.md)

The [native release](../release/README.md) includes the bridge, chat overlay, and window layout executable built from this source. Put them in the paths expected by the launcher:

```powershell
New-Item -ItemType Directory -Force .\artifacts\native | Out-Null
Copy-Item .\release\TS3RingBridge.asi .\artifacts\native\TS3RingBridge.asi
Copy-Item .\release\TS3ChatOverlay.asi .\artifacts\native\TS3ChatOverlay-real.asi
Copy-Item .\release\TS3WindowLayout.exe .\artifacts\native\TS3WindowLayout.exe
```

The official launcher later installs `TS3RingBridge.asi` and `TS3ChatOverlay.asi` in the selected game's `Game\Bin`, beside `TS3W.exe`. It does not install the mod package there: that goes into each clean temporary Documents profile. The first-time setup command downloads and verifies the pinned ASI loader when it is absent; this repository does not distribute one. The overlay writes `Game\Bin\TS3ChatOverlay.log`. Keep the game closed during native installation.

To rebuild the native components from source, use the steps below. Rebuilt hashes may differ from the release manifest; the launcher compares local `artifacts/native` against the installed copies.

The native bridge and organizer for both windows use Visual Studio 2022 Build Tools with x86 compiler and current `.cmd` scripts:
```powershell
.\native\build_ring_bridge.cmd test
.\native\build_window_layout.cmd
```
Results: `artifacts/native/TS3RingBridge.asi` and `artifacts/native/TS3WindowLayout.exe`. The scripts assume Build Tools in the default path; adjust `vcvarsall.bat` if your Visual Studio installation differs.

For the overlay, use CMake with Win32 generator. The first setup downloads the pinned versions of Dear ImGui and MinHook to the build directory:
```powershell
cmake -S .\native\chat_overlay -B .\artifacts\native\chat-overlay-build -A Win32
cmake --build .\artifacts\native\chat-overlay-build --config Release
Copy-Item .\artifacts\native\chat-overlay-build\Release\TS3ChatOverlay.asi .\artifacts\native\TS3ChatOverlay-real.asi
```
The S3MM interaction hook is also required for the current session. This upstream component is separate from the first-party bridge and chat overlay; its `Sims3MonoModder.asi` is installed in `Game\Bin`, and the observer is installed in the S3MM Mods folder. The first-time setup command downloads the pinned upstream `1.3.0-beta` release and uses the included first-party observer. To **rebuild the observer from source**, generate IL from the **same local EA DLL** and set `TS3_INVENTORY_ILDASM` to your `ildasm.exe` path if it is not in `PATH`:
```powershell
node .\tools\prepare-s3mm-experiment.js --fetch-release
node .\scripts\managed-flow-inspect.js dump artifacts\references\Sims3GameplaySystems.dll all
node .\tools\build-s3mm-interaction-observer.js
```
The IL dump can exceed 200 MB and is located in `artifacts/`. The builder checks the expected method and token; failure in another build is portability information, not an invitation to remove verification. With the loader, package, native binaries, and S3MM observer prepared, close the game and run the prelaunch installer:

```powershell
node .\tools\install-prepared-client.js
node .\tools\manage-s3mm-interaction-observer.js --status
```

`install-prepared-client.js` checks the tested loader, supported game version, and closed processes. It then uses the existing receipt-backed installers to place and verify S3MM, the interaction observer, bridge, and chat overlay without starting TS3. The S3MM folder comes from the stable `documents` path in `multiplayer.config.json`. The manager refuses conflicting files or an occupied S3MM Mods folder; investigate a refusal rather than deleting someone else's content. The mod package remains staged in `artifacts/` and is copied into each launch's **temporary** Documents profile, never permanently into personal Mods. Final runtime placement and loading still require a game test. Read `tools/manage-s3mm-interaction-observer.js` before changing an existing installation.

## 5. Start the server and clients

For separate computers, configure `server.bind` on the server machine and point each client's `serverUrl` to that reachable server. Start `Start-Multiplayer-Server.cmd` on the server, then `Start-TS3-Online.cmd` on each player's PC. The default loopback address does not connect other PCs. Use a trusted network or protected tunnel; the event/chat TCP channels do not yet have TLS. See [network and server](NETWORK-AND-SERVER.md).

For a local test of the same protocol with two clients on one PC, after preparing the components and closing the game, execute **once**:

```powershell
.\New-Multiplayer-Session.cmd
```
The launcher validates the version, installs or updates bridge/overlay if necessary, checks S3MM, starts the local server if it is not already running, creates two identities/caches and two temporary Documents directories, downloads the same copy of the baseline for each one and opens the second `TS3W.exe` about 20 seconds after the first. Both processes use the `/2` transport; there is no shared game folder and no host/guest roles. The package is copied **only to temporary profiles**. Native installation writes ASIs to `Game/Bin` and may require Windows permission; backups/receipts are in `artifacts/`.

To return to the existing room, use `Start-TS3-Multiplayer.cmd`. To keep one player open and only reconnect the second one after its instance closes, use `Reconnect-Player-2.cmd`. `Start-TS3-Online.cmd` opens a single client; on separate machines, start `Start-Multiplayer-Server.cmd` on the server computer and configure the clients' `serverUrl`. The default is loopback. For internet experiments, use the protected bridge described above; do not expose the raw event/chat ports publicly.

The baseline save stays unchanged during the session. The mod blocks UI saving, Edit Town, and controls that would diverge between clients. Buy and diagnostic Build use the guarded editor path described in the [Live Buy and Build guide](LIVE-BUILD-BUY.md). When an instance closes, its temporary profile is discarded and its log is archived in the local cache. [Project README](../README.md) · [Synchronization and recovery](SYNCHRONIZATION-AND-RECOVERY.md)

For a new session, `multiplayer.config.json` accepts `openCasWhenNoSavedSim` and `recoverPersonalSim`, both booleans defaulting to `true`. With recovery enabled, a valid saved Sim enters the world directly. If no package exists, the CAS option determines whether a random Sim opens in the customized CAS or enters the world directly. If a saved package fails integrity or CAS-content validation, it is deleted and a random Sim enters the world without CAS. With recovery disabled, the saved package is ignored and the CAS option determines the route. Only completion of the customized CAS writes a personal package. A reconnect to the same session always uses the server checkpoint, regardless of these options.

For example, to enter the world without opening CAS while still loading a valid personal Sim, add these properties inside the existing `multiplayer.config.json` object and keep its other settings:

```json
{
  "openCasWhenNoSavedSim": false,
  "recoverPersonalSim": true
}
```

These are JSON booleans, not strings. When the package is absent, this example generates a random Sim in the world. If it is rejected, the launcher deletes it and the game generates a random Sim in the world. Neither fallback creates a personal package; only confirmation in the customized CAS does. See the full decision table in [temporary profiles](TEMPORARY-PROFILES.md).

## Other editions: contribution path

For EA App/1.69 or any build not yet supported, start with the **read-only inventory** with the executable for that edition and record the package version, hashes and directories. Compare S3SA features and managed APIs to supported Steam, then bridge and S3MM native subscriptions/hook sites. The defined policy is the latest version of each supported edition, with build allowed per channel; technical support has not yet been ported. Don't reuse Steam addresses, don't mix DLLs between channels, and don't declare compatibility after changing just one constant. The investigation procedure is in [ENGINE-RESEARCH-GUIDE.md](ENGINE-RESEARCH-GUIDE.md).

To extract DLLs from another edition **for research**, set `TS3_S3PE_DIR` and pass that edition's executable to the command below. It stores all `S3SA` assemblies by resource ID under `artifacts/editions/<executable SHA-256>/`, with an `inventory.json`. It does not copy them to production `artifacts/references/`, build a compatible mod, or change the game installation.
```powershell
node .\tools\extract-edition-assemblies.js --exe "C:\path\to\Game\Bin\TS3.exe"
```
Use `TS3W.exe` if that is the name in your edition. The script assumes that `skuversion.txt` and the three packages are in `Game/Bin`; if the layout is different, document it before adapting the extractor. Identify each assembly by metadata/MVID with REA or another .NET tool; the hexadecimal name is the Instance ID, not an interchangeable DLL name. To make them compile in the project, first port the APIs and hooks from your build and create a tested version policy for the corresponding channel.
