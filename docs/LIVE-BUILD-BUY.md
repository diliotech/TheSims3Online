# Live Buy and Build in multiplayer

The multiplayer mod opens the original The Sims 3 editor on Steam 1.67 with base-game content. It keeps the simulation and the network command clock running at Normal speed while one player edits. The other player can stay in Live Mode. The game tests below used two clients on one Windows PC and a disposable Sunset Valley save.

## Controls

| Action | Controls | Availability |
| --- | --- | --- |
| Open Buy | Click your own Sim and choose **Enter Buy Mode**, click the Buy button, or press **F2** | The selected Sim must be inside a lot, the simulation must be running, and the required editor hooks must be ready |
| Open Build | Choose **Enter Build Mode (diagnostics)** on your Sim, click the Build button, or press **F3** | Local diagnostic build with the same lot and hook requirements |
| Return to Live | Click Live Mode or press **F1** | Releases the editor claim and restores the Sim's presentation |
| Edit | Select a catalog item or construction tool, position it on the native grid and confirm. **K** selects the sledgehammer. Use the editor's Undo and Redo buttons for history | A peer editing the same lot blocks a competing edit |
| Inspect stories | Use **Page Up** and **Page Down** to change the camera's floor in Live Mode | Applies to the displayed lot, including a replicated basement |

The editor's Sim fades and temporarily loses its interaction menu for other players. Its tooltip shows Buy Mode or Build Mode in the game's language. The Sim returns to its normal presentation when the editor closes. [Localization guide](LOCALIZATION.md)

## What the peer receives

- **Objects.** Placement uses the catalog resource, position, rotation and finish. Later moves, design changes and removals use the object's multiplayer identity. Confirmed restoration after deletion receives a fresh identity. The local test removed a red and a green chair together with K, then restored both with their original colors.
- **Construction.** The diagnostic build captures committed edits from the native editor and sends the affected geometry and materials. Coverage includes walls and wall finishes, floors, terrain height and paint, ponds, roofs, foundations, basements, modular stairs and railings, pools, and fountains. The peer applies the confirmed changes after the gesture commits, so dragging a preview does not place anything remotely.
- **Lot updates.** The peer refreshes affected floor visibility, room data and routing after applying edits. The author also refreshes routing for confirmed edits that need it while the editor stays open. The basement test uses the game's residential greeting for a registered visitor already physically on another player's residential lot with a confirmed basement. This gives the visitor the same room-access checks as a normal in-game guest.

For code, start with `probe/LiveBuy.cs`, `probe/LiveBuyPlacement.cs`, `probe/LiveBuildSurfaces.cs`, `probe/LiveBuildBasements.cs`, and `native/chat_overlay/src/build_wall_sync.cpp`. The relay and its payload validators live in `tools/live-buy-placements.js` and `tools/live-build-walls.js`. [Session policy](SESSION-POLICY.md)

## In-game validation

| Scenario | Observed result |
| --- | --- |
| First foundation on a lot | The peer received the brick sides and top floor, switched to level 1, and rendered an object placed on the slab. An extra L-shaped line can still appear on the first mirrored slab. |
| Modular staircase and railings | Both railings arrived. A Sim reached the same foundation destination in both clients while the author stayed in Build. |
| Basement and furniture | The visiting player in Live opened the chair's menu, sat, then walked to a separate basement floor point. Both clients completed the actions at the same positions while the author stayed in Buy. |
| Pool and fountain | Both displayed their matching surfaces in the tested fixtures. A Sim swam while the author stayed in Build. K and Undo removed and restored the same pool section on both clients. |
| Room and roof | A roofed room built on a foundation produced the same room-light classification in both clients. Buy Mode can temporarily light a room for preview. Manual lamp changes still need an end-to-end check. |

The clock samples taken during editor use reported `paused=False` and `speed=Normal`. These tests cover the listed fixtures and sampled clock state. Cross-PC sessions, persistence of construction across reconnects, and the full catalog of tools, objects and finishes still need in-game validation. Use disposable saves for these tests. [Construction evidence and open issues](BUILD-INVESTIGATION.md) · [Buy research](LIVE-BUY-RESEARCH.md)

## Run the diagnostic build locally

Complete the [Windows setup](SETUP-AND-BUILD.md) and close the game before starting a fresh pair. From the repository root in PowerShell, build the Win32 overlay and the diagnostic package. Package generation embeds all 14 verified NoIntroMaxis videos.

```powershell
cmake -S .\native\chat_overlay -B .\artifacts\native\build-wall-interop -A Win32
cmake --build .\artifacts\native\build-wall-interop --config Release
$env:TS3_LOCAL_NATIVE_BUILD_TRACE = '1'
node .\tools\build-player-spawn-package.js --output artifacts/native-build-trace/TS3MultiplayerObservation-v35.package
Remove-Item Env:\TS3_LOCAL_NATIVE_BUILD_TRACE
node .\tools\test-two-games-local-isolated.js --launcher --walls
```

Use F2 or F3 in the first window and leave the second in Live Mode. Confirm an edit, check it on the peer, then use K and Undo. Test routing by selecting a destination or a usable object from the second window while the first window stays in the editor. The session file under `artifacts/local-game-test/<id>/session.json` lists the two runtime logs. Check `native buy trial sample` for the clock, `buy placement` and `construction ... applied` for the edits, and the completion records for the Sim's actions.

Focused checks for contributors run without launching the game.

```powershell
node .\tools\test-live-buy.js
node .\tools\test-drive-ride-server.js
node .\tools\test-network-travel.js
node .\tools\test-world-clock.js
```
