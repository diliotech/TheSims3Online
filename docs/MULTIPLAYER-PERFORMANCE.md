<!-- project-agility-rule -->
Permanent rule: agility without overengineering, reuse what exists and validate in a focused way. Consult AGENTS.md and NRAAS-REFERENCE.md.

# Multiplayer performance

## Action latency in a local two-game session

Run `node .\tools\report-local-room-latency.js .\artifacts\local-game-test\<test-id>` during or after an isolated test. Supply a second path to write the JSON report. It reads both slots, including their reconnected game processes, from their separate caches and temporary game logs. Each process uses its own monotonic tick differences from queue capture through local start. Each stage reports the nearest-rank median, p95, maximum, sample count and missing values. Source-only timings count as inapplicable on the replica.

For this same-PC test, the report also intersects each process's confirmed-ready log marker with its last timestamp. Reconnection gaps between incarnations are excluded. This is the span covered by available logs. Individual commands provide latency samples, and a long idle interval provides none.

### December 1 local fishing and reconnection test

Two Steam 1.67 processes used separate temporary profiles and a loopback TCP room with package `c29afb62` (SHA-256 prefix). The local test directory is `artifacts/local-game-test/5710f053-8512-4ca6-8042-3d7a39eb09ef`. Its `latency.json` covers both player slots and their incarnations.

At 23:26:19 local time, both processes recorded one catch at the end of fishing action `4294971525`. At skill level 1, the owner recorded 1,826.80493 XP and the replica recorded 1,827.1991 XP. The server confirmed the owner's checkpoint, then issued one fishing XP repair at commit order 239. At 23:26:21.165 the replica applied 1,826.80493 XP and read a native catch count of one immediately before and after the update. Three subsequent replica state reports independently recorded the owner's exact single-precision value (bits `1155815874`).

The owner's second process joined using checkpoint `4294967309`. At READY, both games independently reported fishing level 1, 1,826.80493 XP and one journal catch. The first common READY interval ended at 23:26:39.234. The next started at 23:28:47.905, excluding 128.671 seconds of reconnection from the overlap.

Round of 01/11/2026. The queue/interaction paths, inventory, recovery, simulation monitors, relays, network files and native logs were reviewed. Verification cadences, security guards and protocol were maintained. No games were opened in this round: the measurements below are from CLR fixtures, Node and real Windows files, with no conclusion about FPS or total time of a match.

## Changes applied

| Front | Change | Evidence before → after |
| --- | --- | --- |
| Interactions | `NetworkLifecycle.IsWireMemberPresent` queries Running/Transition and the live queue directly, without creating/deduplicating a list on each query. | 10 thousand queries/64 entries: running member, 640 thousand visits → 0; queued member, 20.8 million comparisons → 640 thousand. Queued case: 96.659 → 9.525 ms. |
| Inventory | Reuses `FieldInfo[]` metadata by type; continues reading current values ​​and collections with each check. Clear cache on shutdown. | 100 thousand queries, median of 3 rounds: 43.238 → 24.778 ms. |
| Recovery | Checks pending commit/timer before inspecting queues, postures and inventory when no checkpoint is due. | 10 thousand pumps with pending confirmation or hot timer: 20 thousand inspections → 0 in each case. Immediate readiness and guards before/after export preserved. |
| Network integrity | FNV-1a64 uses 32-bit arithmetic in the loop, maintaining exactly the UTF-16 code units of the protocol. | 2 Mi ASCII units: 9.502 → 5.915 ms; UTF-16: 10.161 → 5.697 ms. 2,033 parity checks. |
| Chat/presence | Encodes the broadcast once per message; reuses the label table and the PLAYER package as long as Sim/name are the same. | 20 thousand events/2 destinations: 60 thousand encodings → 20 thousand, same 40 thousand deliveries; 41.127 → 13.573 ms. |
| Native Logs | Opens the file once per drain of up to 64 entries and reuses the UTF-8 buffer. Each entry continues to be recorded and confirmed individually. | 1,920 messages per sample: 1,920 opens → 30; median of 3 samples, 198.471 → 10.005 ms. |
| Download the world | Asynchronous file reading, with new identity/token/room verification after waiting and SHA/size before delivery. | 12 PONGs arrived during an artificially withheld reading; pending reading does not block the heartbeat. Revoked credential and changed file were rejected. |

The times depend on the machine and the load. Operation counts and equivalence tests support the changes; Acceleration factors do not represent overall game performance.

Autonomy, presentation, map icons, Sims status and world cleaning have been revised. The frequencies of these monitors were not reduced, nor was changeable inventory/queue values ​​reused. Keepalive of imported native resources and transactional checks are still present. Historical tombstone scanning and native TCP reading are future candidates that require additional lifecycle changes; were left out of this round.

## Validation

Vehicle poses use a replaceable stream. Ordered impact and parking events retain their delivery guarantees. The local driver checks short movement segments against terrain, vehicle footprints and static world geometry. The Steam follow camera reads the interpolated car pose in the render callback. [Driving diagnostics and recorded comparisons](MANUAL-DRIVING.md)

- Server: 586 synchronization, recovery, coordination, integrity and bootstrap checks.
- Lifecycle: 187 existing and 15 new presence/equivalence checks.
- Inventory: guards 33, codec 60, readiness 16, digestion 8, divergences 19; recovery 37.
- Hash: 2,033 parities, including all 65,536 UTF-16 code units, surrogates, 20 wires and 7 real graphs.
- Logs: 13 order/UTF-8 checks, recorded prefix, retry, opening failure, counter wrap and empty ring.
- Responsive download: 16 checks with real HTTP/TCP and retained disk read.
- Bridge compiled with contract tests and 28 isolated profile checks. Native transport: 83 checks; 54 heartbeats during slow upload.
- Clean profiles: 12 real JOIN/download checks; recovery launcher: 35. Actual baseline: 5 files/26,275,311 bytes delivered separately to each client, 12 scans.
- Complete package recompiled against EA DLLs. No TS3 processes were started by these tests.

Receipts: `artifacts/performance-native-logs.json`, `wire-presence-performance.json`, `performance-wire-hash.json`, `performance-chat-broadcast.json`, `performance-inventory-reference.txt`, `performance-player-recovery-before.txt`, `performance-player-recovery.txt` and `network-baseline-verification.json`. Previous copies for review are in `artifacts/performance-before-20261101`.

Focused commands to repeat measurements:
```powershell
node .\tools\test-wire-presence-performance.js
node .\tools\test-inventory-commit-safety.js --benchmark
node .\tools\test-player-recovery.js --benchmark
node .\tools\bench-wire-hash.js
node .\tools\bench-chat-broadcast.js
node .\tools\test-native-log-performance.js
node .\tools\test-world-download-responsiveness.js
```
## Prepared files

- Package: `d3025189852617f75f135912b941ec286d195ddd6554194fba516bfbf88115dd`.
- Bridge: `79bfcd53ce8ab4c54b1386e16e21bbf90f5a8893829f8b6ad39ea13e7aa9fa85`.
- Overlay: `eaa6885fb73e26cd2ac399d23c11f77d9e4e5d58950ee864aa05cc2834797061`.

At the close of this 1 November round, `artifacts/player-package-update.pending` prepared the installation for the next official start and real-game synchronization with these exact builds was still pending. Later `/2` tests used two instances, server identities, temporary profiles and separate caches; see [README.md](../README.md) for their limited results. The hashes above identify this dated performance build, not the latest release.
