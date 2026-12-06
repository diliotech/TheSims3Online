# Loading-screen asset workshop

These commands let a contributor replace the two loading tracks, the artwork on both loading screens, and the ten English loading captions. Run them from the repository root on Windows after [multiplayer setup](SETUP-AND-BUILD.md). They build client packages; they do not write to the game installation or personal Mods folder. The launcher copies selected packages into each clean temporary Documents profile.

## Tools

- Node.js, with no `npm install` step for these scripts.
- FFmpeg in `PATH` for audio and non-PNG images. Set `TS3_FFMPEG` to a full `ffmpeg.exe` path if needed.
- s3pe/s3pi in `C:\Program Files\s3pe`, or set `TS3_S3PE_DIR` to its directory.
- The Windows .NET Framework v4 compiler at `C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe`.
- Your own game installation for image and caption packages. The builders read `Game\Bin\UI\UI.package` and base-game resources from it; they do not modify it. The current layout IDs and runtime were validated on the supported Steam 1.67 build. Inventory another edition before adapting the builder.

For music, the command obtains the pinned EALayer3 0.6.2 encoder through [`download-ealayer3.js`](../scripts/download-ealayer3.js) and verifies both archive and executable SHA-256 values. Supply audio that you have permission to use.

## Replace music

```powershell
node .\scripts\create-loading-assets.js music "C:\path\to\world-loading.wav" "C:\path\to\initial-theme.mp3"
```

The **first file** plays during world/save loading (`music_load`); the **second** replaces the initial theme (`music_theme`). FFmpeg accepts common audio formats and normalizes them to 44.1 kHz stereo MP3. EALayer3 produces the `.sns` and `.snr` pairs. The builder puts four replacement audio resources in `TS3MultiplayerLoadingMusic.package` under the game's existing IDs. It does not create a shuffled playlist. For audio resource evidence and technical limits, read [LOADING-MUSIC.md](LOADING-MUSIC.md).

The default encoded package is included in `release\`. Its source MP3s stay outside Git. To make your own replacement, pass two local audio files to the command above; the resulting package is selected for your next session.

## Replace artwork on both screens

```powershell
node .\scripts\create-loading-assets.js image "C:\path\to\artwork.jpg" "C:\path\to\The Sims 3"
```

You can pass the game root or its `Game\Bin\TS3W.exe`. If `multiplayer.config.json` already has the correct executable, omit the second argument. PNG, JPEG, WebP, BMP, TIFF, and GIF are accepted; GIF uses its first frame. Non-PNG inputs are converted to PNG without resizing. Keep the important design near the center: the game lays the image behind a 4:3 UI and may crop the sides on some window sizes.

The generated `TS3MultiplayerLoadingScreen.package` contains the image plus locally derived `AppLoadingScreen` and `GameLoadingScreen` layouts. It hides the startup flash effects and the world-loading family/tip panel while keeping both progress bars. The builder requires the exact expected controls and fails when another game's layout differs. It never edits `UI.package` itself. The project's current artwork is [`assets/loading-screen.png`](../assets/loading-screen.png).

## Change the captions

Edit the ten English strings in [`loading-text.json`](../loading-text.json) and their translations at the same positions in [`loading-text-translations.json`](../loading-text-translations.json). Build the captions with this command.

```powershell
node .\scripts\create-loading-assets.js text "C:\path\to\The Sims 3" .\loading-text.json
```

The game selects captions in its own order. Keep each entry short, on one line and understandable by itself. The default build writes ten replacement captions to each of four sparse STBL resources for English, Brazilian Portuguese, Spanish (Spain) and Spanish (Mexico). [Loading caption keys and custom input format](LOADING-TEXT.md)

## Output and installation

Each command creates a new directory under ignored `artifacts\loading-assets\`, so previous builds remain available for comparison. When `multiplayer.config.json` exists, it also selects the new package in `loadingMusicPackage`, `loadingScreenPackage`, or `loadingTextPackage`. Add `--no-configure` to build without changing that local configuration. Run `node .\scripts\create-loading-assets.js --help` for the command summary.

Restart the server as a **new session** after changing a package. Every connected client must select the same bytes; the server checks package hashes. Normal launch copies the selected package to `Mods\Packages` inside that client's disposable profile and writes an exact `Resource.cfg` entry. Do not place these packages in personal Mods or beside `TS3W.exe`. A dedicated server uses a compatibility manifest generated from a client with the chosen packages; see [NETWORK-AND-SERVER.md](NETWORK-AND-SERVER.md).

For a pull request, include the builder and source changes, source media you can publicly distribute, and clear reproduction commands. Keep generated packages in `artifacts\` during development. Update a `release\` package only after testing the exact candidate in game, then run `node .\scripts\update-loading-assets-manifest.js` and `node .\scripts\check-github-readiness.js` to verify the published hashes. Record which edition and both loading phases you observed. Preserve the original save and use a disposable session for visual tests.
