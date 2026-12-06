# GitHub publication inventory and limits

Initial screening was performed on 27 November 2026. [TheSims3Online](https://github.com/diliotech/TheSims3Online) is now published under `diliotech`. This document records what is published, what stays local, and what a clean clone can reproduce. The maintainer chose to publish without a code license for now.

## Inventory and exclusion decision

The working directory originally contained **48,835 files and about 2.96 GB** outside `.git`. `artifacts/` accounted for **48,389 files and 2.78 GB**, including test saves, extracted EA references, builds, IL, Ghidra projects, logs, dumps, backups, local session credentials, and research evidence. Four root `evidencias-rea*.json` files added about 177 MB. These remain locally available for research but are **excluded from Git**. `.gitignore` excludes generated compiler output, disassembly, additional game saves, private configuration, logs, and binaries except the single reviewed starting save and first-party files under `release/`.

| Group | Decision | Reason |
| --- | --- | --- |
| `probe/*.cs`, `native/*.cpp`, `native/chat_overlay/src/`, `tools/*.js`, probe scripts in `scripts/*.js` | Versioning candidates | Source required to continue and review work. Some old scripts must be read before running. |
| Documents `.md`, `AGENTS.md`, XML/CMake and example configuration | Versioning candidates | Technical context and input for collaborators. Historical documents have their own dates/scope. |
| Other `artifacts/`, `evidencias-rea*.json` | Excluded, kept locally | Large research evidence, often derived from the game or containing runtime information. |
| `artifacts/baselines/Sunset Valley.sims3` and manifest | Published | The one prepared starting save, five files and SHA-256 manifest, used by the default server configuration. |
| `probe/obj/`, `probe/bin/`, root `.obj`, `scripts/*.asm.txt` | Excluded, kept locally | Generated build and disassembly output. |
| Extracted EA DLLs | Excluded | Contributors use their own installation. |
| `probe/resources/NoIntroMaxis.package` | Build input | Pinned data-only source for the 14 opening-video replacements. |
| `release/TS3MultiplayerObservation-v35.package` and `manifest.json` | Release files | Mod with all 14 verified NoIntroMaxis resources, size and SHA-256. |
| `release/TS3RingBridge.asi`, `TS3ChatOverlay.asi`, `TS3WindowLayout.exe`, `native-manifest.json` | Published | First-party native builds and hashes. The overlay's ImGui and MinHook license notices are published alongside them. |
| `release/TS3MP.S3MMInteractionObserver.dll` and manifest | Published | First-party interaction observer and source/upstream identity checks. |
| `assets/loading-screen.png`, `loading-text.json`, and `release/TS3MultiplayerLoading*.package` | Published | Source artwork, English captions, and the default loading packages. The screen package contains adapted layouts from the maintainer's local game installation. The maintainer confirmed they can publicly redistribute the encoded music package; source MP3s stay local. Contributors can build replacements using `LOADING-ASSETS.md`. |
| `launcher/WebLauncher.cs`, `launcher/ui/`, `release/TheSims3OnlineLauncher.exe`, WebView2 SDK files, `assets/launcher/`, `assets/screenshots/` and `release/launcher-manifest.json` | Publication candidates | HTML/CSS Play/Host/Rooms interface using shared WebView2 and the maintainer-supplied logo, background and embedded icon. The SDK license and notice are included. Two local games, both Sims, chat and End Game were tested on 29 November 2026, and the README screenshots were captured from those windows. Separate-PC play remains untested. |
| Old `tools/install-v*` and `tools/deploy-bridge-v*` mutators | Excluded, kept locally | Version-specific installers with obsolete flows or local paths. |
| `multiplayer.config.json` | Excluded | Local paths and choices; use `multiplayer.config.example.json`. |

Do not delete `artifacts/` indiscriminately: research reports refer to specific local hashes and logs. Before physical cleanup, archive a hash inventory and retain the evidence referenced by `LIVE-STATE-RESUME.md` and `SAVE-AND-RESUME.md`. Git exclusion already prevents accidental upload.

## Limits of a clean clone

1. **License:** the maintainer has chosen to publish without `LICENSE` for now. This allows inspection and collaboration on the terms of the platform, but does not grant a general license to reuse or redistribute. The license for third-party tools/SDKs does not transfer to the project.
2. **Build and runtime prerequisites:** [SETUP-AND-BUILD.md](SETUP-AND-BUILD.md) documents the one-command setup for the supported Steam installation, plus optional extraction of ten DLLs and source builds. The starting save and first-party runtime binaries are published. Each player still needs their own supported game installation and internet access to fetch the pinned ASI loader and S3MM from their upstream releases. EA App/1.69 requires a separate port. EA DLLs are not published under the [EA user agreement](https://www.ea.com/legal/user-agreement).
3. **Historical code:** The highest risk old installers and mutators were excluded from the first Git. Other diagnostics from previous versions still have fixed local paths; are in scope of source/research, but should not be advertised as current installation. Later review can archive them in a `legacy/` folder with its own instructions; this will require correcting references and was not done in this round.
4. **Text privacy:** The initial review removed absolute local links and excluded scripts containing fixed local PIDs/paths. Continue checking new text for personal paths, secrets, and game-derived content; `.gitignore` cannot protect committed text.
5. **Network Security:** Loopback remains the default. Direct event/chat TCP has no TLS; the experimental [direct-link bridge](DIRECT-LINK-TEST.md) carries these channels over WSS and has passed specific two-process tests on one PC. The invitation does not make valid-looking game commands or player-supplied `.package` content safe. Publishing code does not deploy a VPS, a room-code service, or a public server for untrusted players.
6. **First screen:** [README.md](../README.md) starts with the supplied icon and actual screenshots of the English launcher, two game windows with both Sims, and chat. It also contains a ready-to-copy AI prompt and the verified clone URL `https://github.com/diliotech/TheSims3Online.git`.
7. **Social preview:** the repository's GitHub social preview uses [a 1280×640 image](../assets/github-social-preview.png) of the launcher icon on a dark background. Recreate the upload file from `assets/launcher/icon.png` with `node .\scripts\create-github-social-preview.js` and FFmpeg when the output does not already exist.

## Check before each push
```powershell
git status --short
git ls-files --others --exclude-standard
git diff --check
git diff
node .\scripts\check-github-readiness.js
```
Check any large file or binary listed individually. Review text files for tokens, personal paths, and game-derived content; do not publish complete logs. The setup has passed a clean-clone `--prepare-only` run with the supported local game installation, including pinned S3MM download, first-party staging and two-cache baseline transfer. A real game test on another machine remains necessary to validate runtime behavior. Before adding new files, check the exact list of candidates.
