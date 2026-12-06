<!-- project-agility-rule -->
Permanent rule: act quickly, avoid overengineering, reuse what exists and validate in a focused way; deepen with REA/Ghidra only when necessary. See AGENTS.md at the project root and docs/NRAAS-REFERENCE.md.

# Common multiplayer session policy

The `ensureSessionPolicy(documentsRoots)` preflight from `tools/session-policy.js` applies the same set of gameplay options to all profiles before opening the game. It preserves other options (graphics, resolution, audio), checks all files before writing, creates unique backups next to each `Options.ini` and validates the result. Running it again without changes does not create another backup.

`probe/SessionPolicy.cs` applies the corresponding controls in the simulator, after the world loads, after creating/importing players and in periodic checks called by the mod.

| System | Common Options | Managed control |
|---|---|---|
| Sims and pets | autonomy UI 0; selected disabled | `AutonomyRestrictions.SetLevel(OffForAllSims)` and `SetPetLevel(OffForAllSims)` |
| EA History | `EnableStoryProgression=0` | `StoryProgressionService.SetMode(Disabled)` removes your alarm |
| Aging | `EnableAging=0` | `AgingManager.Singleton.Enabled=false` unschedules transitions and aborts age-up tasks |
| Pet/celebrity population | `EnablePets=0`, `EnableCelebrities=0` | Keys consumed by history demographics; do not remove existing Sims |
| Climate | fog, rain, snow and hail 0 | `SetWeatherEnabled(false)` and reset the queue when necessary |
| Seasons | only summer enabled | `SetSeasonEnabled` and `ForceRequestSeason(Summer)` when necessary |
| Moon | automatic cycle and phase 0; configured phase 4 | `EndLunarCycle` and `ForceLunarPhase(4)` fix new moon and remove cycle callbacks |
| Tutorials | tutorial and introduction 0 | Shared options in `DeviceConfig` |
| Minimization | `SimWhileMinimized=1` | The launcher must also pass `-SimWhileMinimized:true`, as the examined native consumer reads the launch key |

**The difference between the UI and the API is relevant:** `autonomylevel=0` in the INI is not the `OffForAllSims` enum. `OptionsModel.GetAutonomyLevelSavedOption()` maps UI 0 to enum `One=2`. The policy directly uses the enum `OffForAllSims=0` in all instances.

`LogSessionPolicy()` records the actual autonomy levels, the state of the aging manager, the private mode of the history service when reflection is available, the lunar phase, and the queried configuration values. It does not replace checking the application of commands or establish complete synchronization of all engine timers.

## Evidence in the extracted DLLs

- `artifacts/autoload-managed/managed-flow-Sims3GameplaySystems-all.il:1999611`: mapping of saved autonomy.
- `artifacts/AutonomyRestrictions.il`: enum and direct autonomy controls.
- `artifacts/multiplayer-options/StoryProgressionService.il:265`: `SetMode`; `Schedule` removes alarms in Disabled.
- `artifacts/autoload-managed/managed-flow-Sims3GameplaySystems-all.il:1972554`: `AgingManager.Enabled`.
- `artifacts/autoload-managed/managed-flow-Sims3GameplaySystems-all.il:374451`: control of weather types.
- `artifacts/autoload-managed/managed-flow-Sims3GameplaySystems-all.il:2625932`: `EndLunarCycle`.
- `artifacts/autoload-managed/managed-flow-Sims3GameplaySystems-all.il:1864343`: `EnablePets` key in pet population demographics.
## Fixed speed and player restrictions

`probe/SessionClock.cs` sets Normal speed, no request/clock state packets. In Live mode, after the player is selected, first compare the current speed and use `Gameflow.SetGameSpeed(Normal, Automation)` if necessary. Then use `Gameflow.LockGameSpeed(Normal)`. The API locks control in the engine and prompts the UI with `locked=true`; speed buttons are disabled. A subsequent change simply schedules a new conference in the simulator.

The policy respects a lock belonging to loading, CAS or engine dialog. Does not use the GameStates context to force execution of a state that should be temporarily blocked. `SimWhileMinimized=1` and the corresponding native argument handle pausing by minimization.

`probe/SessionRestrictions.cs` enables Buy for the selected Sim on a lot when the simulation is running and the required S3MM hooks are installed. The Buy button and F2 use the same guarded entry path. The diagnostic package also enables the Build button and F3 when its Build hooks are ready. An editor claim applies to the selected lot, and unauthorized transitions return to Live. The mod restores the lot flags when the world closes. [Live Buy and Build](LIVE-BUILD-BUY.md)

The native input filter blocks the public cheat console and gates F3 on diagnostic mode. Internal commands used by the mod remain registered. The session also disables `sAlwaysAllowBuildBuy`, testing cheats and MovieMaker cheats.

`SimClock.CurrentTicks` sums simulator ticks, start and advance ticks. The public setters `StartTime` and `TicksAdvanced` also change the native clock; they do not realign, by themselves, all alarms and interaction states. Therefore, correcting the displayed time does not prove synchronization of the simulation. These setters are not used by this policy.

## Validation

A mod crash in multiplayer stops bootstrap and replication, writes code/motif, and publishes a fatal request independent of the file channel. The native bridge presents a Windows alert and only terminates that instance after the warning is acknowledged. This covers invalid configuration, incomplete initialization, codec error, command transport/apply failure, and internal exceptions. User cancellation, normal preemption, and route failure from the game itself continue in the normal cycle of interaction.

The fatal channel uses offset 21200 (state 0, flags 4, UTF-16 code at 8 and message at 136), without waiting for Simulator.Sleep or a busy IO operation. Managed and native tests verify the same layout, single publish, accept before dialog, and terminate only the corresponding process. Native watchdogs apply limits of 15 minutes without the scripting component and 60 seconds without relay with the world active; normal charging and output do not consume this second period. The mod does not auto-save on failure.
```powershell
node .\tools\session-policy.test.js
node .\scripts\check-session-policy-build.js
```
The tests exercise temporary profiles, preservation of local preferences, idempotence, backups, key equality and refusal of duplicate keys. The C# check compiles the current `Bootstrap` partials into a separate artifact, using only the references extracted from the game.
