<!-- project-agility-rule -->
Permanent rule: agility without overengineering, reuse what exists and validate in a focused way. Consult AGENTS.md and NRAAS-REFERENCE.md.

# Synchronization and recovery by the server

Status update, 29 November 2026: this document records the 1 November implementation and static validation. Later real `/2` tests on two local game instances included `GoHome flags=0`, introductions, cancellation of a remote Chat, and a subsequent Gossip. One client in the latter tests traversed a temporary public HTTPS/WSS tunnel. See [LIVE-STATE-RESUME.md](LIVE-STATE-RESUME.md) and [DIRECT-LINK-TEST.md](DIRECT-LINK-TEST.md). General gameplay, two physical PCs, long sessions, and late entry with an ongoing interaction remain unvalidated.

The current protocol is `TS3-MULTIPLAYER/2`, with event relay `/10`. Maintains two players per room and the same transport to separate computers or two instances on the same PC. No player receives a fixed host role; clients run the EA engine, while the server controls identity, admission, order, resource reservations, and committed states.

## World weather

The server maintains a monotonic reference of the calendar, calibrated by client samples. Each client measures the server's response and compares its real `SimClock` with this reference. The game speed remains Normal/1 and the speed control remains locked.

The first alignment precedes the release of commands; a player's return passes through the same barrier. Alignment tolerance is one minute Yes. A fix depends on a safe point: Sims with no routes/interactions actually started or resources in use. Preludes of commands not yet started can wait for alignment without forming a circular block.

The client only advances the calendar. If it is ahead of schedule, it reports its sample to the server and waits for a common reference, without freely rewinding the world. When moving forward, it moves the Global and batch manager alarms by the same delta before adjusting the engine clock. The operation uses the game's alarm APIs and does not execute its callbacks during movement. This preserves the ranges of handled alarms; does not prove synchronization of all private timestamps of buffs, objects or other EA systems.

## Simultaneous actions and divergences

Before admitting an interaction root, the server atomically reserves the Sims, objects and items involved. The complete data and checksum of the proposal are verified before committing. Land or lot travel does not see a global reserve that would prevent all players from walking.

Commands queued while another admitted action still reserves their Sims or objects wait for that group's drain receipts, including commands from the other player. They do not expire merely because a social interaction takes longer than 15 seconds. A click, disconnect or participant loss still cancels a waiting command. A queued command holds no resource claim until it is admitted.

The 29 November 2026 social cleanup correction allows EA's `LeaveConversationImmediately` to run locally on each replica without proposing a new root. Its `Run` only resets the actor's social stance, bridge and posture; treating it as a fresh command led to duplicate cleanup proposals and server conflicts. The lifecycle monitor also detects a user's cancellation after the member leaves the queue and still stops members retained as `CurrentInteraction`. These corrections passed static/transport tests and package compilation; the changed gameplay scenario has not yet been retested in TS3.

The success reported by the author continues to be a receipt, without forcing the end of the replica. Each instance sends `C0` after observing the group drain locally. Reservations are only released when the expected recipients confirm drainage or are removed due to disconnection. The server issues `C4`, which closes that root and prevents old continuations from re-executing it after a new admission. Three empty local passes are a drain heuristic; they do not demonstrate that any future alarm could attempt to raise another child. Blocking continuations after `C4` remains necessary.
Divergence reports use the same canonical revision and only safe states. Position has a tolerance of 0.25m; backgrounds and clothing category/index are compared exactly. Inventory digestion uses logical item identities, types, relatives, grouping, and visibility without relying on the different native IDs of each PC. Fixes reapply the committed state only when the affected Sim and resources are free.

Before adding a reconstructed interaction to the queue, the replica checks that its restored fields and terrain destination still match the command after the setters run. Each drain receipt can also carry a sample of the acting Sim's native posture. The server records different samples from the same command as `action-posture-divergence` in `commits.jsonl`. Each game log records the corresponding posture name. The posture comparison is diagnostic and uses the existing drain receipts.

## Reconnection and checkpoints

The launcher stores a private return credential per server, room and profile. When resuming, the server retains the identity and slot, increases the connection incarnation and rotates the credentials. Commands, revisions and new files belong to this incarnation; the old connection loses access. The old command queue is not reapplied.

The server stores checkpoints confirmed with the Sim/family package and references to inventory, funds, position, direction and outfit. The client publishes a complete checkpoint in a safe state every 10s and can request another after a completed action. Partial files or rejected proposals do not replace the last confirmed checkpoint. A new player's first checkpoint must be confirmed before releasing their actions.

Upon resumption, bootstrap imports the family itself before any random creation, applies the inventory through the existing transaction and restores the other checkpoint fields. Items retain their logical identities. The new incarnation announcement allows the survivor to replace an old instance with a single recovered family. Validations after IO and instantiation prevent a task from the previous incarnation from re-registering an obsolete Sim.

The `recoverPersonalSim` and `openCasWhenNoSavedSim` settings apply only to a new session. They do not replace or disable this checkpoint-based reconnection. A random Sim produced by direct world entry is not saved as a personal package; personal packages are created only after confirmation in the customized CAS.

Upon exit, the Sim, his description and his family continue to be removed from the others' game. The recovery state remains on the server. Recovery uses the last confirmed checkpoint: further progress not yet confirmed may be lost. This mechanism does not persist the entire EA world, all batch objects, or the entire simulation of a dedicated instance.

## Start and return on the same PC

- `Start-TS3-Multiplayer.cmd`: opens the test pair with separate profiles and caches; uses persisted identities and tries to retake the room.
- `New-Multiplayer-Session.cmd`: uses `--new-session` to explicitly start a new game. The server archives the previous metadata rather than silently reusing an incompatible session.
- `Start-TS3-Online.cmd`: opens or recovers the client in the main profile.
- `Reconnect-Player-2.cmd`: uses `node .\tools\start-network-game.js --second-profile` to retrieve the second profile, preserving the first player open.
- `Start-Multiplayer-Server.cmd`: runs the server; closing the two initially open processes should not shut down the server while there are active reconnected clients.

Each profile allows only one active instance. To return after a crash, the old instance of this profile must have closed; another profile can remain open. Updating components loaded by the game still requires respecting installer checks. Local testing preserves side-by-side organization and the ability to maximize windows.

## Validation and limits of this version

Validation closed on 11/01/2026, without opening the game:

| Verification | Result |
| --- | --- |
| HTTP/TCP server, claims, checkpoint, return and preservation of incompatible rooms | 326 checks |
| Launcher, rotated credentials, isolated cache and server maintained for reconnects | 28 checks |
| Cycle of interactions, epochs, drainage and completion | 187 verifications |
| Divergences and repairs using real C# monitors | 19 checks; legacy monitor 29 scenarios |
| C# server and client clock | 23 and 25 checks |
| C# recovery and logical inventory digestion | 32 and 8 checks |
| Interactions/diary and session interruption | 98 and 105 checks |
| Native HTTP/TCP Transport | 85 checks; 56 heartbeats during slow upload |
| Network Launcher and Player Registration | 27 and 39 checks |
| Distribution of the real save to two disposable profiles | 12 checks; 26,275,311 bytes per customer |
| Package compilation against EA DLLs and bridge tests | Passed |

The hashes of this first stage, prior to the base game policy, were: package `3c762837176545a4249aebe73ba7d91a86b723959322133a55ddb3044b0381b1`, bridge `14b3a67c9f45bf42ea6579bc811acec0dcc342ce7da04d188d38ce2a7ea3a0fc` and overlay `eaa6885fb73e26cd2ac399d23c11f77d9e4e5d58950ee864aa05cc2834797061`. The current components are identified in [BASE-GAME-AND-VERSION.md](BASE-GAME-AND-VERSION.md). The `artifacts/player-package-update.pending` marker prepares the installation for the next start; `artifacts/network-baseline-verification.json` identifies the `/2` HTTP distribution without gameplay.

## Robustness of input, return and files

Additional round from 11/01/2026, without changing protocol or recompiling game components:

- A slot not yet assigned enters the bootstrap with incarnation zero. The first JOIN announces `C3/1` to existing customers before `D0`; This allows entry for those who arrived after the other client started. Known slots offline preserve their incarnation to reject old messages.
- Every player in preparation blocks new admissions. Input/return cancels pending successors before active groups. Groups already admitted continue to reserve their resources until receipts `C0`; successors never admitted receive definitive completion. The new client does not receive a replay of old actions.
- Finalized roots cannot be accepted again by retransmissions with another relay sequence. Retransmitting a pending successor does not renew its term or add new recipients. Dropping a participant cancels the pending that needed that Sim and removes its connection from the other recipients before releasing predecessors.
- Reconnection captures the recoverable state before clearing the transform from the previous incarnation. A new publication cannot match its checkpoint to the position of an old connection. JOIN with malformed modes or mixing of `fresh` and resume and refuse before modifying the room.
- The launcher checks session, incarnation, player list and checkpoint references before downloading or renaming saves. A response from another session does not change the previous copy.
- File index restore recalculates checksum and validates UTF-8, tokens and limits. A failure between complete writing of the file and inclusion in the index can be recovered by authorized resending of identical bytes. Different content remains conflict; a partial/corrupted index is not silently accepted.
Focused validation from that round: `node .\tools\test-network-server.js` ran five suites: server326, recovery160, coordinator55, archives22 and bootstrap23, totaling 586 checks. They also passed 35 C# recovery checks, 27 client checks, 28 return launcher checks, and 12 real baseline HTTP distribution checks. The regressions were reproduced before the respective corrections. This was static and transport validation at the time; later real `/2` game tests are summarized above.

The test described in [REAL-NETWORK-TEST.md](REAL-NETWORK-TEST.md) belongs to the previous flow `/1` and does not prove clock, competition or recovery `/2`. Later `/2` gameplay tests proved only the specific actions named above; the public tunnel test used two processes on one PC. The next recovery validation should include a crash during an action, return of the same player, comparison of Sim/inventory/funds/outfit, absence of duplicates, and survivor continuity. Two physical PCs and unrestricted public play remain unvalidated. Direct event/chat TCP still needs transport protection; the temporary HTTPS/WSS bridge provides an experimental protected route but does not make game commands or imported packages safe from an invited malicious client. See [NETWORK-AND-SERVER.md](NETWORK-AND-SERVER.md).
## Room storage and reconnect diagnostics

The launcher host keeps each room under `artifacts/launcher-rooms/<room>/`. The server writes `active-room.json` atomically. This file contains the clock, household funds, relationships, committed light settings and references to each player's latest confirmed checkpoint. The checkpoint family package and inventory manifest and package live in `<session>/artifacts/`. Keep the whole room directory together. Launching Host again creates a new room identifier.

The disposable two-window test records its loopback endpoint in `artifacts/local-game-test/<test>/session.json`. Use `node .\tools\local-recovery-test.js <test-directory> inspect` to print the committed fish identities, lamp settings and Sim positions. With the server still running and the corresponding test game closed, use `join1` or `join2` in place of `inspect` to resume that player's original identity. The `serve` command opens an existing test room on its original loopback port and checks the room identity and prepared build. Keep the checked-in starting save and personal Documents outside the test.

On 1 December 2026 in two local TS3 1.67 processes, player two turned off the lamp beside the Central Park fountain. After a reconnect, the game instantiated that Sim on lot `9038443088839058560` at `(985.4999, 42.1806, 1061.5000)`, facing `(0.7071, 0, 0.7071)`. The reloaded game independently read the off setting on lamp `7787005362544601408` and reached the server-confirmed ready stage. In a separate unconfirmed-catch test the first player caught a fish at Summer Hill Springs, then lost the connection before the next safe checkpoint. On return the restored inventory contained its original two items.

In the confirmed-catch test that day (local room `f09949ed`), the second game applied the first player's three-item inventory after fishing ended. Before disconnect, the server confirmed checkpoint `4294967307` with one fish belonging to Sim `6076256740943331329`, item token `4294967299`. On return, the first game instantiated the Sim on the saved lot `650770281484863392` at `(948.4999, 89.1167, 660.5000)`, facing `(-0.5637, 0, 0.8260)`. It restored all three items and exported the live fish under the same token. The server confirmed the new incarnation's checkpoint `8589934594` with exactly one copy of that fish.

A player returning to the same room spawns at the last complete, recoverable position and facing direction. All three movement frames must agree on sequence and belong to the confirmed inventory generation for the server to combine them with the checkpoint. The server writes a changed, complete idle pose to disk and retains the chosen arrival through another disconnect during loading. The game checks the coordinates against the saved lot before instantiating the Sim. New rooms start at their own arrival point. For internet invitations, the launcher keys the return credential to the remote invitation and the local player profile, so opening the same invitation can use a different loopback port.

For example, a fish becomes recoverable when the server confirms a checkpoint referencing the inventory generation that contains it. A disconnect before that confirmation restores the previous checkpoint. The baseline save stays intact. Each client's diagnostic logs and action timings are archived under its own `artifacts/network-clients/<player>/incarnation-<n>/<session>/diagnostics/`. The server records admissions and the domains involved in a state repair in `<session>/commits.jsonl`. Its admission order identifies the latest action involving the observed Sim at that point. A correlation alone does not establish causation.

When joining during an action, the server gives its current participants up to four seconds to drain it and its owner to publish another checkpoint. New actions wait for room readiness. After the deadline, the normal interruption path runs. Manual light changes on an active lot are keyed by light and lot ID. The server accepts up to 512 light records per room and replays the latest setting on reconnect.

After the server acknowledges a player's initial readiness, that player's own settled household can still checkpoint while the other player's Sim loads. The server checks the inventory generation and active claims for the checkpoint owner. The mod checks clock alignment, routing, interaction queues and inventory references before exporting and verifies the live state again after export. The returning player must still finish the ordinary bootstrap before new commands can start.

### Checking skills, traits and occupations

The mod reads the live skill IDs, levels and points, trait IDs, and occupation ID and level on a shared READY event and after an admitted action has drained and finalized. Only idle Sims are sampled. Action observations cover the owner and participating Sims. For a single session, compare the archived `diagnostics/TS3MultiplayerObservation.log` from each player with `node .\tools\compare-player-profiles.js <first-game.log> <second-game.log>`. The report pairs the same event, player slot and connection generations, lists values by domain, and counts missing or conflicting samples. Older logs can return `insufficient-evidence`. The mod does not change gameplay based on these measurements. The current empty-world policy clears jobs during startup and sweeps to prevent coworkers and bosses from repopulating the save.

Each process also records the local drain receipt (C0) before handling the finalization (C4). The comparator keeps those stages distinct. In the December 1 fishing run, both instances drained the action, but the replica exited during the inventory import before it could record C4. The original logs show 1,216.93506 fishing points on the owner and no comparable post-fishing value from the replica.

After the inventory fix, both games in local room `f09949ed` completed fishing action `4294971526`. Both C0 and C4 (order 179) recorded level 0 with 1,474.40088 points on the owner and 1,466.26685 on the replica. All paired trait and career samples matched.

On 1.67, EA's `Skill.ImportContent` reads the level and points directly. EA stores the journal's catch count, fish records, earnings and challenges separately. The owner's checkpoint now includes the exact 32-bit fishing points when the skill exists. The server checks the observed level, confirmed inventory generation, last admitted action and current idle state. If only the points differ, it returns the owner's absolute value to the reporting replica. The client verifies its live points still equal the reported value before assigning the field. Applying the same repair twice leaves points, level, inventory and catch count unchanged. Each applied repair logs the before/after points and native journal count. READY, drain and finalization also record that count when the skill exists. [Fishing field update](../probe/FishingProgress.cs) · [Server conditions](../tools/network-server.js) · [Repair regression tests](../tools/tests/ServerDivergenceHarness.cs)

In local room `5710f053` on the same two-window setup, the owner and replica reached fishing level 1. The replica accepted one correction from 1,827.1991 to 1,826.80493 XP. Its native journal reported one catch both before and after the update. Its next three state reports matched the owner's exact points. After closing and restarting the owner's game, the Sim appeared on the saved bank at Summer Hill Springs. The restored inventory panel visibly showed both the book and the fish. The new checkpoint contained three items including the hidden phone and exactly one fish with its original token. The repair also rebuilds the game's inventory panel after disposing the temporary import inventory, which shares its owner with the live Sim.

### Other progress worth preserving

1. **Skill journal for each room Sim.** Start with the fishing journal. EA tracks the lifetime catch count separately from the fish in inventory and the skill's level and points. Compare the journal in the owner and replica after catching one fish, then after selling it and reconnecting twice. The expected result is one lifetime catch and zero fish in inventory. First check whether the confirmed household package already restores the journal. If that test demonstrates a loss, bind the journal totals to the same checkpoint revision as the family and inventory. Reapplying that revision must leave the totals unchanged. [Checkpoint publication](../probe/PlayerRecovery.cs) · [Skill observations](../probe/PlayerProfileDiagnostics.cs)

2. **Upgrades on permanent lot objects.** The room currently retains the manual setting of a lamp. A self-cleaning or unbreakable upgrade is another durable outcome that players can verify on a particular fixture. Record the final upgrade only after the action finishes and the game reports the installed upgrade. Identify the fixture by the room's baseline, lot, object and expected type. Test two identical fixtures on one lot, rejoin and restart the server. Only the upgraded fixture should change, with no repeated cost or Handiness points. [Current light handling](../probe/RoomLighting.cs)

3. **What one player knows about the other.** The server already accepts a relationship record for the pair from one selected reporter. The serializer copies scalar relationship fields. EA also maintains a list of traits learned about another Sim. Test player A learning one trait about B, then reconnect each player separately and compare what each knows. If that knowledge is lost, commit the exact learned trait IDs for each observer and subject with the accepted relationship revision. A should still know exactly that one trait, and B's knowledge of A should stay unchanged. [Relationship fields](../probe/PlayerSessionState.cs) · [Room authority](../tools/network-server.js)

4. **Expiry of timed effects.** The room already stores simulation ticks and stops advancing its clock when empty. For a time-limited moodlet, first check how the EA family import handles its remaining duration. If it resets, persist its identity and expiry in room ticks when the player's checkpoint is confirmed. Compare a return while another player stayed online with a return after the room was empty. A still-active effect should have the expected remaining time, and reconnecting twice should never add a second copy or fire a reward twice. This needs a separate test for each supported effect with gameplay side effects. [Room clock](../tools/server-world-clock.js)
