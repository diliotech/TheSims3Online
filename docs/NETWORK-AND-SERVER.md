<!-- project-agility-rule -->
Permanent rule: agility without overengineering, reuse what exists and validate in a focused way. Consult AGENTS.md and NRAAS-REFERENCE.md.

# Clients on separate computers

Current optimizations, measurements and compiled hashes: [MULTIPLAYER-PERFORMANCE.md](MULTIPLAYER-PERFORMANCE.md).

All clients now use [clean temporary profiles](TEMPORARY-PROFILES.md), including both players on the same PC. Persistent identity, network cache and Documents used by the game are separate paths.

Version policy and expansion selection: [BASE-GAME-AND-VERSION.md](BASE-GAME-AND-VERSION.md). The current handshake requires the supported Steam build and base-only mode; Installed but disabled expansions do not distinguish customer fingerprints.

The current flow uses `TS3-MULTIPLAYER/2` and event relay `/10`. Clock coordinated by the server, simultaneous action reservations, verification of divergences and recovery through checkpoints are described in [SYNCHRONIZATION-AND-RECOVERY.md](SYNCHRONIZATION-AND-RECOVERY.md). The `/1` gameplay test recorded below is historical. Specific `/2` tests on two local instances include `GoHome flags=0` and, with one client crossing a temporary public HTTPS/WSS tunnel, introductions, a remote Chat cancellation and a subsequent Gossip. They do not validate general gameplay, late entry, long sessions or two physical machines. See [DIRECT-LINK-TEST.md](DIRECT-LINK-TEST.md) and [LIVE-STATE-RESUME.md](LIVE-STATE-RESUME.md).

The current design uses no shared folder between games. Each client has a unique local cache; the server receives and delivers families, inventories, interactions, teleportation plans and event records. The server publishes the initial save manifest with sizes and SHA-256. Graphical clients require it to match the bundled baseline and copy that local save; other client paths may download the save. The cache continues to exist on disk for the TS3 import APIs, but no client needs to access another's disk.

## Order and responsibilities

1. Server manages the base save, creates the session and assigns identity, slot and credentials to each player. Windows PID does not identify players on the network.
2. Launcher receives the world over the network, checks the files and creates a disposable copy in the local profile. Cache ends at the same sessionId on all clients to preserve the seed of replicated decisions.
3. Client publishes immutable content and proposes an action. Server checks owner, content and checksum, admits the action and transmits the commit to everyone, including the author. The original interaction awaits this confirmation; the return does not create a second interaction.
4. No player has a fixed host role. Server validates and orders commits, decides the reporter of each pair of relationships based on the accepted actions and stores the canonical state. Cancellation/failure continues to stop the group in the replicas.
5. Stocks share atomic reserves of resources. The server waits for drain receipts from the replicas before finalizing the root; Old continuations cannot reopen a finished root.
6. The returning private credential regains the same identity with a new incarnation. The Sim is restored from the last confirmed checkpoint, without replaying the previous command queue.

Customers continue to run the EA engine. Node does not calculate animations, routes, arbitrary effects of interactions or the entire economy of TS3 on its own. The authority of this step is identity, admission, ordering, validation and commits; Full simulation on the server would require implementing additional rules or running a dedicated instance of the engine. The initial configuration maintains two players per room, the limit already handled by bootstrap.

## Start files
- `Start-Multiplayer-Server.cmd`: opens the network server; the example configuration selects the included Sunset Valley save through `server.worldDirectory`.
- `Start-TS3-Online.cmd`: opens a client in the configured room and server.
- `Start-TS3-Multiplayer.cmd`: continues testing with two instances on the same PC. Both do JOIN, download the world and use separate caches, using the same network transport as the other PCs. The window organizer continues to allow maximizing.
- `Reconnect-Player-2.cmd`: retrieves only the second profile (`start-network-game.js --second-profile`) while the first can remain open.
- `New-Multiplayer-Session.cmd`: starts an explicitly new game with `--new-session`; normal start uses persisted identities and can resume the previous room.

Run `node .\tools\setup-multiplayer.js --game "<TS3W.exe path>"` on each supported player PC. It writes `multiplayer.config.json`; use `--server-url`, `--room`, `--player-name`, and `--bind` to set connection details. For another PC, `serverUrl` must name the machine running the server. On that machine, `server.bind` controls where to listen; the default `127.0.0.1` is reachable only locally. Default ports are HTTP `47649`, events `47647`, and chat `47648`. Allow those ports through the server firewall for the intended network. The command does not configure a VPS, DNS, or router.

For a controlled internet experiment without opening all three raw ports, `node .\tools\direct-link-session.js host` starts the server on loopback and publishes one temporary HTTPS invitation. The other player uses `node .\tools\direct-link-session.js join "<invitation>" --play`; the bridge wraps events and chat in WSS. Follow [DIRECT-LINK-TEST.md](DIRECT-LINK-TEST.md) for setup and safety limits. This does not deploy a central VPS or a room-code service.

The graphical launcher wraps the same invitation as a private `TS3-...` code and reconstructs the HTTPS address internally. The code contains the bridge secret; obscuring the address does not grant public admission safety. It also offers local-network rooms (`TS3LAN-...`) and user-configured virtual-network rooms (`TS3VPN-...`). The latter requires the host to enter an IPv4 address actually assigned to this PC by its separately configured VPN. Other players on the same network use the complete code; no VPN client is supplied by this project. The Cloudflare directory and signed admission-ticket code are present in the repository but are not configured or deployed for players. Untrusted player commands and imported `.package` data remain security blockers for open public rooms.

The lightweight graphical path is [`release/TheSims3OnlineLauncher.exe`](../release/TheSims3OnlineLauncher.exe): Host selects LAN, virtual network or Internet, starts the server on free ports, shows a room code, then waits for **Start Game**; Play accepts a private code and Rooms lists visible public rooms when the directory is configured. Internet mode uses the temporary tunnel and can publish a listing only after the room is created. The launcher calls the existing setup command on a fresh installation, keeps the network process alive while the game runs, and can request a normal game-window close through **End Game**. Its language follows Windows (English, pt-BR or Spanish). See [LAUNCHER.md](LAUNCHER.md) for exact UI and deployment state. The command-line paths above remain available for diagnostics.

The example configuration selects the [included Sunset Valley baseline](BASELINE-SAVE.md). The server may instead use another administrator-selected save; it does not choose a joining player's personal save. Never edit the selected baseline while the server is active. Clients' original saves are not sent or modified. Run `node .\tools\setup-multiplayer.js --game "<TS3W.exe path>"` on each supported player PC to prepare and install the required components. A dedicated server without TS3 still needs a compatibility record from a prepared client.

To run the server without a TS3 installation, clone this repository on the server, install Node.js, and copy `artifacts/server-compatibility.json` from a client that completed setup. Set `server.compatibilityFile` to that JSON path in the server's private `multiplayer.config.json`, keep `server.worldDirectory` pointed at the included save, set `server.bind` to the server's reachable address, and run `Start-Multiplayer-Server.cmd`. The setup command generates the compatibility JSON; `node .\tools\verify-network-baseline.js` can also generate it during a two-cache transport test. Recopy it whenever the supported game or mod component hashes change. The server does not need a local game installation when using the compatibility file.

## Compatibility and limits

The driver simulates the car locally. The relay forwards recent poses for observers to smooth and carries ordered messages for impacts, ride requests and parking. The server serializes completed parking proposals and distributes the same accepted or rejected result to both clients. [Vehicle protocol and behavior](MANUAL-DRIVING.md)

Handshake compares hashes of the executable, mod package, bridge, overlay, ASI S3MM and interaction hook; The content fingerprint includes the base game's `skuversion.txt`, packages in the clean temporary profile and additional configured `contentFiles`. Expansions installed but filtered by the bridge do not enter the fingerprint. This does not audit all EA installation files, DCCache/Store content, or external native mods. A broad publication requires a closed list of supported versions/content.
Session tokens are temporary, should not appear in logs, and are not written to cache manifests. The launcher's private return credential is separate from these manifests. HTTP(S) uses Bearer credentials and the server restricts file keys to the player's namespace and incarnation. Direct event/chat sockets are authenticated TCP without TLS; use a trusted LAN or the experimental HTTPS/WSS bridge. The bridge denies ordinary browser requests and limits traffic, but an invited player with a modified client can fabricate protocol-valid messages. Player-supplied `.package` files are imported by other clients; hashes alone do not establish that their contents are safe. Do not open this build to untrusted players. The server retains player checkpoints and recovery metadata, but this is not equivalent to persisting the entire EA world or allowing unrestricted entry during any interaction. Progress after the last confirmed checkpoint may be lost.

## Historical validation of the protocol /1

Transport tests use different profiles/caches and actual HTTP/TCP downloads. Compilation and isolated tests do not replace testing TS3 on two physical machines. In this change, no existing game should be closed or started automatically during validation.

Validation completed on 11/01/2026, preserving instance23744:

| Verification | Result |
| --- | --- |
| HTTP/TCP server, identity, ownership, rejection of old commands and commits | 128 checks |
| Launcher/client with two independent profiles and caches | 27 checks |
| True native transport HTTP/TCP, SHA,404,401, redirects and concurrent heartbeat | 82 checks; 53 heartbeats during slow upload |
| Production C# transport wrappers | 18 checks |
| Lifecycle, own commit and wait for bootstrap | 160 checks |
| Registration and blocking of legacy publications | 39 checks |
| Relationships/funds and inventory references | 30+30 checks |
| Inventory/import and readiness | 60+16 checks |
| Travel/teleport | 105 verifications |
| Previous relay, ownership and chat | Three suites passed |
| EA package compilation, bridge and overlay | Passed |
| Distribution of the real save for two disposable profiles | 12 scans; 5 files, 26,275,311 bytes per client |

The receipt `artifacts/network-baseline-verification.json` now identifies the `/2` distribution, without gameplay. The `/1` package from the historical round had SHA-256 `ccafea066d7a6303463a79bcd538e05d5ca41cfa1110811a3883dde99e2cafdc`; bridge `5a2f87092912b34b9c83513d485d5f25a17cb9be84bfc064999ba047982e362b`; overlay `eaa6885fb73e26cd2ac399d23c11f77d9e4e5d58950ee864aa05cc2834797061`. These hashes do not identify the sync delivery/recovery `/2`.

The real `/1` test of two instances was authorized and completed, including actions in both directions, cancellations by the author and participant, disconnection and new action by the survivor. Result and scope proven in [REAL-NETWORK-TEST.md](REAL-NETWORK-TEST.md). Do not transfer this proof to the `/2` version: its specific tests, including one same-PC client through a public tunnel, do not cover general gameplay, different physical machines, all interactions or open public rooms. See [SYNCHRONIZATION-AND-RECOVERY.md](SYNCHRONIZATION-AND-RECOVERY.md), [DIRECT-LINK-TEST.md](DIRECT-LINK-TEST.md), and [LIVE-STATE-RESUME.md](LIVE-STATE-RESUME.md).
