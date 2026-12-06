# TheSims3Online launcher

The local Windows player installer includes the launcher and a private Node runtime. Its updater checks the latest stable release and verifies the installer before opening it. Reinstalling in the same directory preserves the room files and personal CAS model. Five startup stages are reported by each game process, ending with the server's readiness confirmation.

The official Windows entry point is `release/TheSims3OnlineLauncher.exe`. It is a small .NET Framework Windows Forms shell with an HTML/CSS interface rendered by the shared Microsoft WebView2 Runtime. It is not Electron. Run it from the repository layout; it needs `launcher/`, `tools/`, `assets/launcher/`, `release/`, the bundled baseline and Node.js. If WebView2 Runtime is absent on a supported Windows 10/11 installation, the launcher downloads Microsoft's Evergreen installer for the current user.

## What the player sees

- The supplied neighborhood background, logo and blue/green icon; the icon is also embedded in the executable and shown at the top of `README.md`.
- The launcher selects English, Brazilian Portuguese or Spanish from Windows or its explicit language override. The in-game chat overlay and native error dialogs use the game locale. **Game language** is a separate setting under the player name. It lists the locales declared by the selected installation in `Game/Bin/Default.ini`. Choose one before Play, Host or the two-window test. The launcher remembers the selection and uses the installed default if the selected installation does not list it. Both test windows receive the same choice. [Localization and edition support](LOCALIZATION.md)
- One player name across **Play**, **Host** and **Rooms**, with the same 2–24 character Latin-letter/digit and single-space rule in the UI and launcher. The name is stored under `%LOCALAPPDATA%\TheSims3Online`.
- A Steam 1.67/base-game check at startup, a picker for `TS3W.exe` when needed, a 30-second internet status check, setup on first use, and an error panel with a copy button. The setup checks the bundled save and installed components.
- A game-running overlay. **End Game** first requests a normal close of the exact `TS3W.exe` processes started by this session. After five seconds, it terminates any of those recorded processes still running. The launcher checks the process name and original start time before either action, so a reused PID cannot target an unrelated process. The overlay clears after the session exits. The force fallback can discard progress in the temporary multiplayer session. The button was tested with two local game instances on 29 November 2026: both processes exited and the overlay cleared.
- **Test with 2 windows** starts the existing local two-client test from the launcher. It creates an isolated `/2` room on loopback, verifies and copies the bundled Sunset Valley world, creates two separate caches and temporary Documents profiles, uses the launcher name for player one, launches two windowed `TS3W.exe` processes about 20 seconds apart, and invokes `TS3WindowLayout.exe` to place them side by side. The small debug button sits in the launcher footer. The overlay follows both PIDs and **End Game** closes both, using the five-second force fallback if necessary. This button does not use a public tunnel or VPN. The graphical button was tested on 29 November 2026: both clients loaded the same world, showed both Sims and exchanged local chat messages. This does not validate two separate PCs.

## Room choices

| Host choice | What happens | What friends use |
| --- | --- | --- |
| Local network | Server binds a private LAN address and chooses free ports. No internet directory or public tunnel is used. | A `TS3LAN-...` code on the same Wi-Fi/LAN. |
| Virtual network | The host enters this PC's IPv4 address from a VPN they configured separately, such as Hamachi, Radmin VPN or Tailscale. The launcher refuses an address not assigned to this PC. It does not download or configure VPN software. | A `TS3VPN-...` code from another PC on the same private network. |
| Internet | The server stays on loopback while a temporary localhost.run tunnel carries HTTP and event/chat traffic over HTTPS/WSS. The launcher tries to create the public connection and reports a failure if it cannot. | A private `TS3-...` code. A normal browser request is denied by the bridge. |

The host creates a room first, copies its code, then clicks **Start Game**. Internet rooms begin private. **Make room visible** becomes available after creation when the public directory is configured; **Hide from list** removes the listing. The **Rooms** tab lists only visible public-room metadata and has a one-click **Join** button. The list is currently unavailable in the distributed launcher because no Cloudflare directory URL has been configured or deployed for players.

The directory implementation is in `cloudflare/room-directory.mjs` with `cloudflare/wrangler.jsonc`. When deployed, set an HTTPS origin in `TS3_PUBLIC_DIRECTORY_URL` or `launcher/directory-url.txt`. Never put owner keys, signing keys or invitation secrets in that file. The Worker lists room name, language, population and capacity, issues short-lived signed admission tickets when a player clicks Join, and removes rooms on owner close or heartbeat expiry. `tools/public-room-directory.js` is the launcher-side client; `tools/direct-link/transport-bridge.js` verifies tickets before opening public channels. This code has local tests; it has not been deployed to the maintainer's Cloudflare account.

## Network and safety boundaries

The internet code contains a private bridge credential despite hiding the `https://` address. Do not place it in the public directory. The public listing uses a separate ticket flow. The bridge denies ordinary browser navigation, restricts routes, channels and request sizes. The server checks player identity, ownership, sizes and hashes. Graphical clients verify the server's initial world against the bundled baseline and use that local copy. The launcher host enables the structural DBPF resource guard for generated player `.package` files, and the remote bridge checks downloaded player packages before handing them to the game.

These checks are incomplete protection against a modified participant. A syntactically valid game command can still have unsafe effects, and an allowed DBPF resource may contain malicious game data. A hash proves integrity, not safety. No claim of a fully safe public multiplayer service is made. Do not enable open public discovery for unknown players until the package semantics, command validation, admission limits and two-PC gameplay are reviewed. LAN/VPN mode exposes the server on the selected private interface, so Windows Firewall and the chosen network's access control also matter.

## Windows protection and connectivity

The current launcher executable is unsigned. Microsoft Defender SmartScreen may warn about a new download; Defender Antivirus may also block a release it judges suspicious. Signing future releases with a trusted publisher identity and submitting any false positive for analysis are release tasks. Do not tell players to disable protection.

Internet hosting binds the game server to `127.0.0.1` and creates an outbound SSH tunnel to localhost.run; it does not open a router port or add a Windows Firewall inbound exception. The tunnel can fail if outbound SSH is blocked or the third-party service is unavailable. Room listing additionally needs the separate Cloudflare directory, which has not been deployed. LAN and virtual-network rooms bind Node to a private interface, so Windows Firewall can block incoming connections or ask the player to allow `node.exe`. The launcher does not silently change firewall policy. A second-PC connection test is still needed for each network mode. Neither a firewall exception nor the tunnel makes the game server safe against every malicious client.

## Build and verification

`launcher/WebLauncher.cs` owns the window, WebView2 navigation restrictions, preflight and session lifecycle. `launcher/ui/index.html`, `style.css` and `app.js` own the interface. The scrollable card has a stable scrollbar gutter and no backdrop blur on the scrolling surface to avoid WebView2 redraw flicker. `tools/direct-link-session.js` starts the server and tunnel or binds a LAN/VPN address, then launches the existing game path. The two-window button uses `tools/test-two-games-local-isolated.js` and `tools/start-two-games.js`; it does not create a second multiplayer protocol.

The source icon is `assets/launcher/icon.png`; `assets/launcher/icon.ico` contains 256, 64, 48, 32 and 16-pixel frames. Rebuild the ICO from the PNG with `node .\scripts\build-launcher-icon.js` when FFmpeg is available. Then run `node .\scripts\build-launcher.js` to embed it in the executable, run en/pt-BR/es self-tests, and refresh `release/launcher-manifest.json` with the hashes of the executable and assets.

Focused checks without opening TS3:

```powershell
node .\scripts\build-launcher.js
node .\tools\test-launcher-host.js
node .\tools\test-virtual-network.js
node .\tools\test-public-admission.js
node .\cloudflare\test-room-directory.mjs
node .\tools\test-player-package-guard.js
```

The manual-IP virtual test can use an existing private adapter on this PC; it does not prove that two physical PCs can reach each other over a specific VPN. The public-admission and directory tests are local and do not prove a production deployment. See [network architecture](NETWORK-AND-SERVER.md), [direct-link tests](DIRECT-LINK-TEST.md), [setup and build](SETUP-AND-BUILD.md), and [AI contributor guide](AI-CONTRIBUTOR-GUIDE.md).
