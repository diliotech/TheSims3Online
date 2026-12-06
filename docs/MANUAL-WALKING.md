# Manual Sim movement

Select **Walk with WASD** on your own standing Sim. WASD moves relative to the camera, Shift runs, and Q returns control to the normal interaction queue. The Windows overlay captures these keys only in the foreground game while chat input is closed. The menu and control hint use the game locale (English, Brazilian Portuguese and Spanish).

The game starts one synchronized interaction for the entire session. The owner integrates motion in short substeps and checks terrain, solid floor, walls and object placement before each move. An approaching Sim can hand off to the game's native stair or door routing for one portal. The other instance interpolates transient positions and receives a terminal pose. The normal checkpoint logic resumes once the Sim returns to idle.

## References

- [MANUAL-DRIVING.md](MANUAL-DRIVING.md) documents the shared input path, movement loop, pose publication and collision investigation from the car implementation.
- The reference download was [The Third Person Mod](https://modthesims.info/d/625595), by Victor Andrade. The archive SHA-256 is `19fc49881f7c4ca73bd1b456f53dbfbfe8f74bcfbb46d35bd4906c9ee21cf90`. The author-supplied DLL uses a tracker, tests a short route, sets facing and corrects floor height. Its animation supplies horizontal movement. The stair transition pushes the built-in `Stairs.ClimbStairs` continuation. REA found these paths in `OnTick`, `RouteToTracker`, `CollisionCheck` and `UseNearbyStairs`. The local evidence is under `artifacts/references/QuackGames_ThirdPerson/` and `artifacts/references/third-person/`.
- NRaas commit `2f57186714e5d2c5805fd3bd2942083186708594`, `NRaasAnimator/AnimatorSpace/Interactions/PlaySpecificLoopingAnimationEx.cs:56`, corroborates the base-game `single_looping_animation` state machine. The Steam base game `FullBuild0.package` supplies the clips. The first test exposed horizontal motion from the animation graph. The free controller now keeps its own validated position across animation updates. The game owns the stair animation during native traversal on the originating instance. The observer plays a local stair clip aligned with the streamed poses.
- REA evidence `ev_e55179fe87ae8bf79dcc7c039f22d08d56e2a3164eb78329e86540f01096de08` covers the shipped SimIFace assembly. The local GameplaySystems disassembly supplies the EA stair route, portal slots and non-Sim-task guard. These are static observations. The runtime trial checks their behavior separately.

## Local validation and logs

Build the overlay using the existing Win32 CMake project and build the diagnostic package separately from the player release. The build embeds the 14 verified NoIntroMaxis videos and verifies the STBL catalogs.

```powershell
$env:TS3_LOCAL_MANUAL_WALK_TRIAL = '1'
node .\tools\build-player-spawn-package.js --output artifacts/manual-walk/TS3MultiplayerObservation-v35.package
Remove-Item Env:TS3_LOCAL_MANUAL_WALK_TRIAL
node .\tools\test-two-games-local-isolated.js --manual-walk
```

The diagnostic uses two disposable profiles and a loopback room. It queues the regular action through multiplayer and feeds the controller walk, diagonal run, reverse, stop and exit commands. It then places the test Sim at both sides of an existing stair, near a solid wall and in front of a door. The wall check samples logical and displayed positions against the wall plane. The door check requires the Sim to finish on the other side at the same level. The observer must receive a terminal pose for each stage and enter the stock walk, run and stair animation states.

Each run records its room in `artifacts/local-game-test/<run>/session.json`. Read `manual-walk-player-1.log` and `manual-walk-player-2.log` for movement, gait, position, display position, floor, blocked steps, animation state requests, portal completion and terminal poses. `server.log` records admission and relayed gait transitions. The original full logs are archived with the disposable session.

For physical keyboard input and visual inspection in a disposable room, build the player package with `TS3_LOCAL_MANUAL_WALK_TRIAL` unset and start the interactive mode. Close both test windows when finished.

```powershell
node .\tools\build-player-spawn-package.js --output artifacts/manual-walk/player/TS3MultiplayerObservation-v35.package
node .\tools\test-two-games-local-isolated.js --manual-walk-interactive
```

## Verified on 6 December 2026

The two-window Steam 1.67 test `d1d4714d-d614-486f-b399-3d9abc0608e1` passed all five scenarios. Both clients entered walk and run animation states. The owner traversed the straight stair from level 1 to 2 and back, changing height by 3 world units per transition. The observer entered both stair animation states and received five terminal poses. The wall stopped the Sim after 0.111 units and neither sampled position crossed its plane at 0.626 units. The Sim crossed an ordinary door and remained on level 1.

The test validated scripted controller input, one straight stair, one solid wall, one ordinary door and two instances on the same PC. A separate interactive run (`43b38f8b-4fd8-4326-bb38-2fee8db71c6b`) verified actor-menu admission, physical WASD and Shift input, stopping when released, and relay deliveries to the other instance. Spiral stairs, other layouts and separate physical PCs still need runtime coverage.
