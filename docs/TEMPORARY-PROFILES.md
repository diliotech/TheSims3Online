<!-- project-agility-rule -->
Permanent rule: agility without overengineering, reuse what exists and validate in a focused way. Consult AGENTS.md and NRAAS-REFERENCE.md.

# Temporary documents for each start

The profile design below remains the active approach. Hashes and test counts in the dated validation section describe the original implementation, not the latest build; use the release manifests for current distributable hashes. [MULTIPLAYER-PERFORMANCE.md](MULTIPLAYER-PERFORMANCE.md) records a later dated optimization round.

Implemented on 11/01/2026. The official local peer, online client, restart, and reconnect shortcuts use a new per-process folder in `%LOCALAPPDATA%/TS3Multiplayer/runtime/<UUID>/Documents`. If LOCALAPPDATA is missing, use the system temporary folder. The personal profile and the old second profile are only sources of preferences and stable identifiers.

The previous behavior was not a clean throwaway profile: the first player used Documents directly; the second reused `artifacts/second-game/Documents`, receiving personal packages via `prepareLocalTestContent`. This copy of mods no longer participates in the initialization flow.

## Content allowed

- Copies only `Options.ini`, applying the common autonomy/progression/aging policy. Without this file, generate `[Options]` with the policy.
- Creates own `Mods/Resource.cfg`, allowing only `Packages/TS3MultiplayerObservation.package`, and copies the known multiplayer package from the artifacts.
- Create new Saves and Library. The world comes from the server via HTTP, without copying each player's local saves.
- Does not copy personal Mods, personal Resource.cfg, DCCache, DCBackup, InstalledWorlds, SavedSims, Collections, UserPresets or old caches. None of these folders are deleted or edited in the personal profile.

## Sim selection at the start of a new session

`recoverPersonalSim` controls whether the launcher reads the last personal package. `openCasWhenNoSavedSim` controls whether a player without a package opens the customized CAS. Both default to `true` in `multiplayer.config.json`.

| Recover last Sim | Saved package | Open CAS if no package | Result |
| --- | --- | --- | --- |
| Yes | Valid | Either | Load that Sim directly into the world; skip CAS. |
| Yes | Missing | Yes | Generate a random Sim in CAS; save a personal package after confirmation. |
| Yes | Missing | No | Generate a random Sim directly in the world; do not save a personal package. |
| Yes | Rejected | Either | Delete the package and generate a random Sim directly in the world; do not save a personal package. |
| No | Ignored | Yes | Generate a random Sim in CAS; confirmation replaces the saved personal package. |
| No | Ignored | No | Generate a random Sim directly in the world; leave any saved personal package untouched. |

The personal package lives under `%LOCALAPPDATA%/TS3Multiplayer/saved-sims`, keyed by the stable `identityDocuments` path. The package and its local HMAC seal are hidden in Explorer. Before staging a package in the temporary Library, the launcher checks its seal and restricted DBPF resources. The game then checks for exactly one uninstantiated young adult human Sim with installed base-game outfit parts. Reconnection to the same session uses the server checkpoint and ignores both options. The hidden attribute and local seal deter accidental edits; they are not a trust boundary against the owner of the PC.

On 30 November 2026, a live Steam 1.67 test created a Sim in the customized CAS, confirmed his first checkpoint, then opened a new session. The launcher staged the personal package, and the mod accepted and selected the same Sim without requesting CAS. The altered-package fallback and the other option combinations passed focused local tests; they have not all been exercised in TS3.

On 1 December, the archived slot-one game log for session `673452a3-f9a5-432d-b1b6-8c5623c8b55d` recorded import, direct world entry and successful selection of Sim `17026703872222773136` in sequence. The launcher now retries when it first sees an incomplete native export. A filesystem read error preserves the last personal model, and a game-rejected model ends capture for that launch. The CAS pipeline tests cover all three cases.

New saves live under `%LOCALAPPDATA%/TS3Multiplayer/saved-sims/<profile-hash>.<generation>/` with three hidden files named `sim.package`, `sim.json` and `sim.key`. The profile hash identifies the stable Documents identity. The launcher writes the three files to a pending directory on the same volume, then publishes the complete generation with one directory rename. An interrupted replacement leaves the prior generation readable until publication. Older profiles using the three sibling files `<profile-hash>.package`, `<profile-hash>.json` and `<profile-hash>.key` remain readable and migrate on their next successful CAS save. Process-interruption tests cover first saves, legacy migration and later replacements.

### Which progress belongs to the room?

The local CAS package represents the player's starting character for a new room. Progress earned in a room belongs to that room's confirmed checkpoint. The server already records the family and inventory packages, funds, outfit, transform, relationship state between players, clock and light settings. Clothing selected in CAS travels in the personal model. The currently worn outfit category and index also travel in each room checkpoint.

In the local two-window 1.67.2 test on December 1, player 1 caught a minnow, disconnected after the checkpoint and returned to the pond. The restored Sim's Collection Journal showed one Minnow and a heaviest catch of 0.1 kg. The server also confirmed exactly one fish with the original inventory token after the return. This validates those journal fields for that catch.

The Steam 1.67.2 game assembly contains matching export and import code for the following data.

| Data | Evidence from the game's export and import methods | Check on rejoin |
| --- | --- | --- |
| Fishing journal | `Fishing.ExportContent` and `ImportContent` handle total catches, unique fish, heaviest fish, and money made from fishing. | Record the journal before and after the first catch. After a confirmed checkpoint, compare both the journal and the inventory item on rejoin. |
| Cooking journal | `Cooking.ExportContent` and `ImportContent` handle recipes prepared, best dish and best food points. | Prepare one dish, confirm the checkpoint, reconnect and compare count and best dish. |
| Lifetime happiness | `SimDescription.ExportContent` and `ImportContent` handle total lifetime happiness and the spendable balance separately. | Record both values around a single reward, then compare them after recovery. Replaying the reward event can award points twice. |

The local assembly used for this inspection is `artifacts/references/Sims3GameplaySystems.dll`, MVID `93888136-f497-44aa-b399-a2926b2454fc`. The corresponding IL is in `artifacts/autoload-managed/managed-flow-Sims3GameplaySystems-all.il`. NRaas references at commit `2f57186714e5d2c5805fd3bd2942083186708594` include `MasterControllerSpace/Sims/Status/PersonalStatus.cs` for the two happiness balances. These findings establish what the engine's methods serialize. Whether a particular multiplayer checkpoint restores each value still requires a round trip through that checkpoint.

On 11/2/2026, the user explicitly requested NoIntroMaxis. The 14 video resources in this package have been isolated in the canonical source `probe/resources/NoIntroMaxis.package` and are incorporated into the multiplayer package by `tools/embed-nointro.js`. The runtime continues to load only `TS3MultiplayerObservation.package`; no launcher consults or copies personal Mods to obtain NoIntroMaxis. The revised asset has SHA-256 `f640358b905870a85e4eb7a02179efe70bcc82a845887f659df1556f7fa7e645`: just 14 72-byte `B1CC1AF6` resources and a NameMap, with no managed code. The merge includes only the videos and retains the bytes of the original MP resources, including script, XML and NameMap.

`node .\tools\test-nointro.js` passed 14 provenance checks, merge, original package preservation, repetition without duplicates and conflict/changed resource rejection. The clean profile test continues by checking the list of a single package and its hash. This validation is static; the absence of EA/Maxis openings still depends on observation at the next start of the game.

Before running, `runtimeProfile.verify()` confirms the identity and folder paths, preference policy, exact Resource.cfg, restricted list of files, and SHA-256 of the package. Reject links/junctions and extra content. The launcher requires this verified profile; shortcuts do not install packages or change Options.ini in Personal Documents.

## Identity, redirection and termination
`documents` indicates the temporary path actually used by the game. `identityDocuments` identifies the player's persistent logical profile. Return credentials and locks are located outside the disposable folder, in LOCALAPPDATA/TS3Multiplayer/identities. Changing UUID does not create another player or lose the checkpoint.

The environment always points `TS3_TEST_DOCUMENTS` and `TS3_MP_DOCUMENTS` to the same runtime. The bridge intercepts the SHGetFolderPathW consumer already proven historically in the second profile. Now requires the two valid/equivalent paths and the necessary hooks; a failure generates `ISOLATED_PROFILE` and terminates the instance with warning, without continuing to use real Documents. The game's known mutex now uses one name per PID, with the same translation in Create/Open, allowing the two instances to be isolated.

After each process terminates, the `TS3MultiplayerObservation.log` log is copied to `diagnostics` in the cache for that connection. The temporary folder is then removed, checking the bookmark and declining links before deletion. If the launcher is closed abruptly, a folder may remain for diagnosis; a new start always creates another UUID and does not reuse it.

The server calculates a clean canonical fingerprint without consulting personal Mods. Each client checks the contents of its runtime. The handshake now includes `contentmode=base-only-clean-profile-v1`; the original server-administered baseline path remains the same.

## Validation

They passed 37 checks for the clean profile, 10 for the launcher with simulated process, 12 for real JOIN/download with two runtimes and Mods/CC in personal sources, 35 for reconnection between different folders, 8 for compatibility, 27 for the client and 586 for the network set. The bridge compiled and passed legacy tests with 28 new redirect/mutex/visible failure checks. No games were opened in this round.

Hashes from this 1 November round: package `c77771fbfe83032dc90d5c458697611a50a8768bef571057c3b67750bb1a902b`; bridge `5681cc0aad8c826b9ece5fcb596bf6c53029cbb63f3a5fde39d44008c9c39e6a`. At that date, the first TS3 test of this policy was pending. Later two-instance `/2` tests ran with clean profiles; see [README.md](../README.md) and [DIRECT-LINK-TEST.md](DIRECT-LINK-TEST.md). These tests do not prove every dynamic folder access by the engine.
