<!-- project-agility-rule -->
Permanent rule: act quickly, avoid overengineering, reuse what exists and validate in a focused way; deepen with REA/Ghidra only when necessary. See AGENTS.md at the project root and docs/NRAAS-REFERENCE.md.

# Chat and presence in The Sims 3

Historical local chat implementation from October 2026. The current `/2` server uses authenticated event/chat channels and the `/10` relay; its temporary public-link experiment wraps those channels in WSS. The ports, process identity and local-only claims below describe the old prototype. See [NETWORK-AND-SERVER.md](NETWORK-AND-SERVER.md) and [DIRECT-LINK-TEST.md](DIRECT-LINK-TEST.md).

## Current chat localization

Classic and SAMP chat use the same overlay catalog for their controls and system notices. The overlay translates connection, presence and action-cancellation notices for each recipient. Player-authored messages and chat bubbles are displayed as sent. The automated relay test checks the three catalogs, system notice mappings, UTF-8 messages, bubbles and reconnection. Visual verification of the translated overlay in the game is pending. [Localization workflow](LOCALIZATION.md)

## Historical implementation

The original `.asi` was copied to `native/chat_overlay`, integrated into the chat relay and compiled. The original installed has been preserved in `artifacts/TS3ChatOverlay-original.asi`. The overlay from the networked version, before scaling, has been preserved in `artifacts/TS3ChatOverlay-first-network.asi`. The corrected scaling file is installed as `Game/Bin/TS3ChatOverlay.asi`.

The `Start-TS3-Multiplayer.cmd` launcher turns on local services, opens the game and the second profile in windowed mode, and starts `TS3WindowLayout.exe` to keep the two windows side by side. Do not run it with other `TS3W.exe` instances open. The current supervisor process terminates its relay when the two instances it started terminate. There are backups of previous mod packs in `artifacts/`.

The chat has an exclusive TCP connection with the local service `127.0.0.1:47638`. Each process receives a random name, stable during reconnections on the same service. The screen shows presence when connecting and leaving. The relay correlates the PID of the overlay connection with the bridge events and announces loading complete when it receives an observation from the world queue, in addition to the event types that are already captured. This does not establish that all possible game events are observed. Text transport is limited to the local computer, without authentication, and is not an internet server.

In a visual test on 10/29/2026, the windows were side by side. The first sent `Teste de chat real`, the other displayed the message; the second sent `Resposta do segundo jogador`, displayed in the first. Coordinate adjustment relates the size of the Direct3D backbuffer to the physical size of the window, correcting the field click area after resizing. Tests `node .\tools\test-chat-relay.js` and `node .\tools\test-event-relay.js` passed.

## Text above Sims

REA identified `World.GetObjectScreenSpacePos(ObjectGuid, Vector3, out Vector2)`, `World.GetScreenSpacePos` and `World.IsObjectOnScreen` in `SimIFace.dll` (evidence `ev_36d2b47ed0ed1f6ec5895f1a9c628acd52641e6af44afcc67e5865ce5062ff42`); the wrapper in `ScriptCore.World` forwards to native (`ev_afecf5b1862bb27e8fe1ea7b9c571c8ab03cbf8ac096f7d7a013ee95a8994835`). One way is to project the position above the Sim and draw the temporary message on the overlay, updating as the camera and Sim move. To do this, we still need to associate the player's identity with their Sim, transport the message with that identity and validate visibility, scale and cropping.

Another possibility observed in IL is a headline effect tied to the Sim by `ParentHeadlineFx`, with `SetEffectHeadlineTextureOverride(string)` (evidence `ev_2f8353d40f30b8a988e2bee1222ba5c0efd3a8a0a01925bcf5aac86c739dc755`). The existence of the string in the call does not prove that arbitrary text appears correctly. The implementation below opted for projection on the overlay.

## Subtitle implementation and testing — 10/29/2026
The relay associates the chat connection with the PID of the game bridge and maintains the `SimDescriptionId` announced by the mod or obtained in selection/position events. For each text, the relay also sends `BUBBLE <simId> <texto em base64>` to clients. Each overlay displays the message for eight seconds and uses a placeholder in the bridge's own memory (`TS3NETRINGV002!!`, offset 8336) to ask the mod to project that Sim. The mod calls `World.GetObjectScreenSpacePos` with a vertical offset of 2 units, and the overlay draws text and background at the returned coordinates. A new message replaces the previous caption; the history text is independent of the caption.

The first attempt used a Windows named mapping, but the game rejected this call: in the actual test, the mod's diagnostics reported the mapping failed to open. The v29 version uses the memory already recognized by the bridge and does not make this call from the mod.

Actual test with the instances side by side: the text `teste`, sent in instance 20084, appeared above the selected Sim in window 13368. A message from instance 13368 also appeared above the Sim in window 20084. REA/Frida inspected the state in both instances after sending: both registered request 4, `SimDescriptionId` 152, projection 4 and visibility 1; evidence `ev_bbc1f71f0185b2c549cc726c1cd0d041b0e2d607d4f34c708fa7a15aba1cf4bd` and `ev_0d6f05180ca4e2201ac48cd26eb84624ec9270d1cb6b574f0f79450574f7d649`. This proves the case tested with both games in the same save; Multiple Sims, moving camera, and paused game still require testing.

The shortcut now checks both relays with `PING` before opening the game and recognizes its own instances already running. The chat shows separately when the game bridge is connected. In the test, ports 47637 and 47638 had two connections each, and the relay recorded positions of instance 20084 forwarded to the other client. Connection and forwarding are not in themselves confirmation that every event was applied remotely.
