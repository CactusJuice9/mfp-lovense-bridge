# LovenseOSR — play Lovense-integrated games with an OSR through MultiFunPlayer

A [MultiFunPlayer](https://github.com/Yoooi0/MultiFunPlayer) (MFP) plugin that pretends to be the
**Lovense Remote** app's local "Game Mode" API. Games with Lovense integration talk to it as if it
were Lovense Remote, and the plugin drives an MFP axis instead — so an OSR / SR6 / any T-code device
(or anything else MFP can output to) follows the game. No ESP32, no Lovense app, no Lovense toy.

```
 Game (Lovense integration)  --HTTP POST /command-->  LovenseOSR plugin (inside MFP)  -->  MFP  -->  OSR (T-code)
```

![The LovenseOSR panel in MultiFunPlayer: Edge-style setup with vibration motor 1 on V0, motor 2 on V1, Thrusting stroking L0](docs/panel.png)

Inspired by [LR_spoofer](https://github.com/mistletinn/LR_spoofer) (which forwards to Intiface).

by **CactusJuice** · [MIT license](LICENSE) · <https://github.com/CactusJuice9/mfp-lovense-bridge>

## Status

| | |
|---|---|
| MFP 1.34.4 (Patreon) | **Tested end-to-end**: game-style commands → plugin → MFP → T-code on MFP's UDP output (captured and checked) |
| MFP 1.34.7 (Patreon) | **Tested live**: loads at startup, answers game commands over HTTP/HTTPS, drives L0 (short strokes at low intensity, full 0–100 % at max) and hands L0 back after Stop. Needs the .NET 11 Desktop Runtime |
| MFP 1.34.7, v1.1 routing | **Tested live**: typed port saved and used, empty box shows the default; `Vibrate1:20,Vibrate2:10,Thrusting:10` → V0 100 %, V1 50 %, L0 stroking at 1.5/s, all three axes handed back after Stop |
| Third Crisis | Uses Lovense's Unity SDK (`http(s)://<ip>:<port>/command`). Not yet tried with the real game |
| Real OSR hardware | Not tested yet (no device connected) |

## Install

1. Copy `plugin/LovenseOSR.cs` and `plugin/LovenseOSR.xaml` into `<MFP folder>\Plugins\`.
2. Start MFP. The plugin compiles and starts by itself (Plugins section of MFP); it listens on
   `127.0.0.1:20010` (HTTP) and `127.0.0.1:30010` (HTTPS). To use other ports, type them into the
   port boxes in the plugin panel (an empty box shows the default greyed out and uses it).
3. Connect your OSR in MFP as usual (Serial / UDP / WebSocket output).
4. **Close the real Lovense Remote app** if it runs on this PC (it uses the same ports).
5. In the game's Lovense settings enter IP **127.0.0.1** and port **20010**. The plugin's panel in MFP
   (and its toolbar, and the log) shows exactly what to enter, based on the ports that really started;
   with "Allow games on other devices" on it also lists this PC's LAN IP.
   If the game only offers HTTPS, use **30010** (see *HTTPS* below).
6. Optional: open <http://127.0.0.1:20010/status> in a browser to see what the plugin receives and
   what MFP's axis is doing.

## What the game's commands do

| Lovense command | On the OSR |
|---|---|
| `Function` Vibrate / Vibrate1–3 / Rotate / Thrusting / Oscillate / Pump / Suction / Fingering / Depth / All | Whatever you route each function to (see *Routing* below). By default: stroking — intensity 0–20 sets the **speed** (default 0.5 → 2.5 strokes/s) and, optionally, the **stroke length** (default 30 % → 100 % of the range); the strongest function wins; `Depth` (0–3) sets the stroke length. `timeSec`, `loopRunningSec`/`loopPauseSec` and `stopPrevious` are honoured. |
| `Function` `Stroke:min-max` | Narrows the stroke window (within your range). |
| `Pattern` (rule + strength list) | Same as above, intensity follows the pattern steps. |
| `Preset` (pulse, wave, fireworks, earthquake) | Built-in intensity patterns. |
| `Position` (0–100, Solace Pro) | Moves the axis directly to that position (glides between streamed points). |
| `PatternV2` (Setup / Play / InitPlay / Stop / SyncTime) | Plays the position timeline directly. |
| `Stop` / `Function Stop` | Stops; the axis eases back to the rest position. |
| `GetToys` / `GetToyName` | Reports one connected toy (name configurable, default `solace pro`, all functions incl. Position). |
| Old Lovense Connect URLs (`/Vibrate?v=10`, `/Vibrate2?v=5`, `/GetToys`, …) | Also understood. |

## Routing: which function drives which axis

Lovense games send two kinds of motion, and the plugin keeps them apart:

* **Movement** goes to the one **Stroke axis** (dropdown: `L0`, `L1`, … whatever you pick).
  `Position` and `PatternV2` move it directly. Functions set to **Speed → L0** become strokes on it:
  their intensity sets the speed, and `Depth` (set to **Depth → L0**) sets how long the strokes are.
  Speed and depth therefore always end up on the same axis, and only one axis strokes at a time.
  The labels follow the stroke axis: pick `L1` and they read *Speed → L1* / *Depth → L1*.
  The first line of the routing grid, **Position → L0**, is fixed text (nothing to choose): it shows
  where position commands go and follows the stroke axis too.
* **Everything else** can go to any axis: pick an axis (`V0`, `V1`, `R0`, …) in a function's dropdown
  and that axis gets the function's intensity as 0–100 %. Several functions on one axis: the strongest wins.

| Dropdown value | Meaning |
|---|---|
| Speed → (stroke axis) | Intensity = stroke speed on the stroke axis (default for every function) |
| Depth → (stroke axis) | `Depth` only (its default): sets the stroke length; alone it also strokes |
| Like motor 1 | Vibrate motor 2 / 3 only (their default): goes wherever motor 1 goes |
| Off | Ignored |
| an axis name | That axis follows the intensity (0–20 → 0–100 %) |

A plain `Vibrate` command drives every vibration motor; `Vibrate1` / `Vibrate2` / `Vibrate3` drive one
motor each. Examples:

* **Vibrator on V0, OSR strokes from the rest:** Vibrate / motor 1 → `V0` (motors 2 and 3 follow).
* **Two-motor toy like the Edge:** Vibrate / motor 1 → `V0`, Vibrate motor 2 → `V1`. Report a
  two-motor model to the game if it only sends `Vibrate1`/`Vibrate2` to such toys (toy name `edge`).
* **Twist from Rotate:** Rotate → `R0` (the intensity becomes the twist position).

The stroke axis is not offered again in the functions' dropdowns: sending a function to it *is*
"Speed → that axis". If you make an axis the stroke axis while a function already points at it, that
function switches to *Speed → axis*. The dropdowns list the axes of the device selected in MFP.

**Live bars.** Under every line of the routing grid a thin bar (in the MFP theme's primary colour)
shows what the game is sending on that function right now: the intensity for each function, the
position for *Position*. Leave the game running and watch which bars move to see which functions
it uses, then route those. Note that Lovense scales `Pump` and `Depth` 0–3 (the others 0–20), so
`Pump:3` is a full bar.

Number boxes accept `0.5` or `0,5`. An empty or unreadable entry is dropped, and a value outside the
allowed range is clamped; either way the box shows the value actually in use once you leave it.

## Taking over the axis

MFP only lets an external value move an axis when that axis has **no motion provider selected**
and **no script playing**, and auto-home otherwise keeps pulling it back home. So while the game is
sending commands the plugin temporarily turns off the axis's motion provider, bypasses its script
and disables auto-home — and restores all three about a second after the game goes idle
("Take over axis while game plays", on by default). The log shows every takeover / restore.

When control switches, MFP blends into the new motion over a moment (its *sync* feature), so the
first second after a takeover is softer than the rest — that is MFP's safety behaviour.

## Settings (plugin panel in MFP, saved in `Plugins\LovenseOSR.config.json`)

| Setting | Default | |
|---|---|---|
| HTTP port / HTTPS port | *(empty)* = 20010 / 30010 | What you type into the game. Empty box = default (shown greyed out); a port you type is saved. HTTP `0` = off |
| Allow games on other devices (LAN) | off | Listen on all interfaces (game on another PC / phone; use this PC's IP) |
| Stroke axis | `L0` | The axis that strokes / follows positions (dropdown) |
| Function routing | everything Speed → L0, Depth → L0 (stroke length) | See *Routing* above. A *Vibration axis* from older versions becomes "Vibrate / motor 1 → that axis" |
| Toy name sent to game | `solace pro` | Some games pick commands by toy model. `solace pro` (Lovense's SDK: Thrusting + Position) lets position-capable games stream positions; use `lush` if a game only accepts vibrators |
| Speed at lowest / full intensity | 0.5 / 2.5 strokes/s | |
| Smoothing | 0.3 s | How fast speed follows intensity changes |
| Range min / max | 0 / 100 % | Usable part of the axis (MFP's own limits still apply) |
| Stroke length grows with intensity, from | on, 30 % | |
| Rest position | 50 % | Where the axis goes when the game stops |
| Invert | off | |
| Take over axis while game plays | on | See above |
| Safety stop after | 0 (off) | Stop if the game goes silent for this many seconds |
| Update rate | 50 Hz | |

Buttons: **Test** (half intensity for 5 s, no game needed), **Stop**, **Clear log**.

## HTTPS

Some games only talk HTTPS to Lovense Remote (`https://127-0-0-1.lovense.club:30010`). The plugin
serves HTTPS with a self-signed certificate; a game that accepts any certificate works, a game that
checks it will fail the handshake (the log says so). Prefer the HTTP port whenever the game allows it.

## Troubleshooting

* **Nothing moves** — open `http://127.0.0.1:20010/status`: `mode` should change when the game
  sends something, and `mfpAxisValues.L0.Value` should move. If the log says nothing, the game is
  not reaching the plugin (IP/port, HTTPS, firewall with LAN mode).
* **"port in use"** — Lovense Remote (or another copy of the plugin) is running. Close it or change
  the ports in the plugin and the game.
* **Plugin does not appear / compile error** — MFP shows the compiler error in its Plugins section.
  The plugin needs an MFP version with `#:` plugin directives (1.34.x). MFP 1.34.7 silently skips a
  plugin file whose header has no `#:plugin` line (nothing in the log, empty Plugins list).

## Development

* `plugin/` — the plugin (single C# file + XAML view, compiled by MFP at runtime).
* `tests/` — console self-tests: `cd tests && dotnet run`. They compile the plugin against the
  installed MFP DLLs with MFP's global usings, run MFP's own internal plugin compiler on it, parse
  the XAML, and test the command engine, the stroke generator and the HTTP/HTTPS server with
  simulated game requests, plus routing, settings migration and save/load (33 tests).
  MFP 1.34.7 is built on .NET 11; until a .NET 11 *SDK* is installed (the runtime alone is not
  enough) the tests build against the 1.34.4 DLLs (`-p:MfpVersion=1.34.7 -p:TestTfm=net11.0-windows` once it is).
* MFP plugin API notes (1.34.x): `Axis::Value::Set(axis, value, duration, DeviceAxisUpdateType)` —
  the enum is internal, so the plugin builds that call by reflection; values sent as `PolledUpdate`
  never reach fixed-rate (serial/UDP) outputs, so the plugin always uses `FixedUpdate`.
