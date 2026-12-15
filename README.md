# LovenseOSR — play Lovense-integrated games with an OSR through MultiFunPlayer

A [MultiFunPlayer](https://github.com/Yoooi0/MultiFunPlayer) (MFP) plugin that pretends to be the
**Lovense Remote** app's local "Game Mode" API. Games with Lovense integration talk to it as if it
were Lovense Remote, and the plugin drives an MFP axis instead — so an OSR / SR6 / any T-code device
(or anything else MFP can output to) follows the game. No ESP32, no Lovense app, no Lovense toy.

> **Needs a Patreon build of MFP (1.34.x).** It does not work with the latest public release on
> GitHub (1.32.1): that version can't compile the plugin.

```
 Game (Lovense integration)  --HTTP POST /command-->  LovenseOSR plugin (inside MFP)  -->  MFP  -->  OSR (T-code)
```

In MFP the plugin is just its header bar: on/off, status, the IP and port to enter in the game (hover the (i) for the HTTPS port and details), and a **gear** that opens the settings. MFP's expand arrow opens a read-only view: the selected Lovense toy, where each of its functions goes, and a live bar per function showing what the game sends. Nothing there can be changed; that is done in the settings window:

![The LovenseOSR section in MultiFunPlayer: header with on/off, status, IP and port and the settings gear; expanded, the toy and its functions with live bars](docs/mfp-panel.png)

The settings have their own window (in MFP's theme colours, frame included), so MFP's window doesn't grow:

![The LovenseOSR settings window: toy dropdown, Stroker axis L0, the default routing, live bars showing what a game sends](docs/panel.png)

Inspired by [LR_spoofer](https://github.com/mistletinn/LR_spoofer) (which forwards to Intiface).

by **CactusJuice** · [MIT license](LICENSE) · <https://github.com/CactusJuice9/mfp-lovense-bridge>

## Status

| | |
|---|---|
| MFP 1.34.4 (Patreon) | **Tested end-to-end**: game-style commands → plugin → MFP → T-code on MFP's UDP output (captured and checked); v1.8.0 also tested live: L0, V0 and V1 follow game commands, and all three are handed back after Stop |
| MFP 1.34.7 (Patreon) | **Tested live**: loads at startup, answers game commands over HTTP/HTTPS, drives L0 (short strokes at low intensity, full 0–100 % at max) and hands L0 back after Stop. Needs the .NET 11 Desktop Runtime |
| MFP 1.34.7, v1.1 routing | **Tested live**: typed port saved and used, empty box shows the default; `Vibrate1:20,Vibrate2:10,Thrusting:10` → V0 100 %, V1 50 %, L0 stroking at 1.5/s, all three axes handed back after Stop |
| MFP 1.32.1 (latest public release) | **Not supported**: the plugin doesn't compile there |
| Third Crisis | **Tested with the real game** |
| Steam Deck / SteamOS (GE-Proton11-6, MFP 1.34.7) | **Tested live**: HTTP and HTTPS both work, and game commands drive L0 and V0 |
| Real OSR hardware | Not tested yet (no device connected) |

## Install

You need a Patreon build of MFP, 1.34.x (see *Status*); 1.34.7 also needs the .NET 11 Desktop Runtime.

1. Copy `plugin/LovenseOSR.cs` and `plugin/LovenseOSR.xaml` into `<MFP folder>\Plugins\`.
2. Start MFP. The plugin compiles and starts by itself (Plugins section of MFP); it listens on
   `127.0.0.1:20010` (HTTP) and `127.0.0.1:30010` (HTTPS). To use other ports, type them into the
   port boxes in the plugin's Settings window (an empty box shows the default greyed out and uses it).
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
| `Function` Vibrate / Vibrate1–3 / Rotate / Thrusting / Oscillate / Pump / Suction / Fingering / Depth / All | Whatever you route each function to (see *Routing* below). By default `Thrusting` strokes — intensity 0–20 sets the **speed** (default 0.5 → 2.5 strokes/s) and, optionally, the **stroke length** (default 30 % → 100 % of the range); `Depth` (0–3) sets the stroke length; Vibrate 1 / 2 drive `V0` / `V1`; the rest is off. `timeSec`, `loopRunningSec`/`loopPauseSec` and `stopPrevious` are honoured. |
| `Function` `Stroke:min-max` | Narrows the stroke window (within your range). |
| `Pattern` (rule + strength list) | Same as above, intensity follows the pattern steps. |
| `Preset` (pulse, wave, fireworks, earthquake) | Built-in intensity patterns. |
| `Position` (0–100, Solace Pro) | Moves the axis directly to that position (glides between streamed points). |
| `PatternV2` (Setup / Play / InitPlay / Stop / SyncTime) | Plays the position timeline directly. |
| `Stop` / `Function Stop` | Stops; the axis eases back to the rest position. |
| `GetToys` / `GetToyName` | Reports one connected toy: the one picked under *Lovense toy*, with only its functions (default *All functions*: every function incl. Position, as a `solace pro`). |
| Old Lovense Connect URLs (`/Vibrate?v=10`, `/Vibrate2?v=5`, `/GetToys`, …) | Also understood. |

## Routing: which function drives which axis

**Lovense toy.** Pick the toy the game should see. Games choose their commands by toy, so this
decides what the game sends, and the routing grid then lists only that toy's functions:

| Toy | Functions |
|---|---|
| All functions (default) | everything, incl. Position (reported as a Solace Pro) |
| Solace Pro | Thrusting, Depth, Position |
| Solace | Thrusting, Depth |
| Gravity | Vibrate, Thrusting |
| Lush, Hush, Domi, Ambi | Vibrate |
| Edge, Dolce, Gemini | Vibrate 1, Vibrate 2 |
| Lapis | Vibrate 1–3 |
| Nora, Ridge | Vibrate, Rotate |
| Max | Vibrate, Pump |
| Osci | Oscillate |
| Flexer | Vibrate, Fingering |
| Tenera | Suction |

(The per-toy lists come from the toys' features; Lovense's public docs only give a few examples. If a
game does not react to a toy, use *All functions*.)

Lovense games send two kinds of motion, and the plugin keeps them apart:

* **Positions** (`Position`, `PatternV2` from stroker games) move an axis directly. By default that
  is the stroker axis (*Position: Stroker Axis (L0)*); pick another axis (e.g. `R1`) or *Off* in the
  Position dropdown to send them elsewhere.
* **Strokes** go to the one **Stroker axis** (dropdown: `L0`, `L1`, …). Functions set to
  **Stroker Axis Speed (L0)** become strokes on it: their intensity sets the speed, and `Depth`
  (set to **Stroker Axis Depth (L0)**) sets how long the strokes are. Only one axis strokes.
* **Everything else** can go to any axis: pick an axis (`V0`, `V1`, `R0`, …) in a function's dropdown
  and that axis gets the function's intensity as 0–100 %. Several functions on one axis: the strongest wins.

Hover the (i) next to *Stroker axis* for a summary (the (i) next to *Server* covers ports and the axis takeover).

| Dropdown value | Meaning |
|---|---|
| Stroker Axis Speed (L0) | Intensity = stroke speed on the stroker axis (`Thrusting`'s default) |
| Stroker Axis Depth (L0) | `Depth` only (its default): sets the stroke length; alone it also strokes |
| Like Vibrate 1 | Vibrate 2 / 3 only: goes wherever Vibrate 1 goes |
| Stroker Axis (L0) | Position only (its default): positions go to the stroker axis |
| Off | Ignored (the default for Rotate, Oscillate, Pump, Suction, Fingering, Vibrate 3) |
| an axis name | That axis follows the intensity (0–20 → 0–100 %); Vibrate 1 → `V0` and Vibrate 2 → `V1` by default |

**Defaults:** Position, Thrusting and Depth drive the stroker axis, Vibrate 1 / 2 go to `V0` / `V1`,
everything else is *Off*. Many games send the same intensity on every function at once, and with
several functions on the stroke the strongest one wins; Lovense's `Pump` is scaled 0–3, so a game's
`Vibrate:2, Pump:1` makes Pump read 33 % against 10 % and it would set the speed on its own. Turn a
function on (pick *Stroker Axis Speed* or an axis) if your game only uses that one, e.g. a game that
only sends `Vibrate`: set Vibrate 1 → *Stroker Axis Speed* to make the OSR stroke from it.
A plain `Vibrate` command drives every motor (so `V0` and `V1`); `Vibrate1` / `Vibrate2` / `Vibrate3` one each.
Examples:

* **Vibrate-only game, OSR strokes:** Vibrate 1 → *Stroker Axis Speed*, Vibrate 2 → *Like Vibrate 1*.
* **Two-motor toy:** toy *Edge*; Vibrate 1 → `V0`, Vibrate 2 → `V1` (the defaults).
* **Rotate** (Nora, Ridge) is a *spin speed*, not an angle. On an OSR it works best as stroke speed;
  sent to `R0` it would only hold a twist angle proportional to the speed.

The stroker axis is not offered again in the functions' dropdowns: sending a function to it *is*
"Stroker Axis Speed". If you make an axis the stroker axis while a function already points at it,
that function switches to *Stroker Axis Speed*. The dropdowns list the axes of the device selected in MFP.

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

## Settings (Settings window, saved in `Plugins\LovenseOSR.config.json`)

| Setting | Default | |
|---|---|---|
| HTTP port / HTTPS port | *(empty)* = 20010 / 30010 | What you type into the game. Empty box = default (shown greyed out); a port you type is saved. HTTP `0` = off |
| Allow games on other devices (LAN) | off | Listen on all interfaces (game on another PC / phone; use this PC's IP) |
| Lovense toy | All functions | The toy reported to the game; only its functions are listed. A toy name typed in older versions picks that toy if it is in the list (the old default `solace pro` becomes *All functions*) |
| Stroker axis | `L0` | The axis that strokes / follows positions (dropdown) |
| Function routing | Thrusting → Stroker Axis Speed, Depth → Stroker Axis Depth, Vibrate 1 / 2 → V0 / V1, the rest Off | See *Routing* above. Routes left at the pre-1.8 defaults (everything on the stroke) switch to these once; routes you changed are kept. A *Vibration axis* from older versions becomes "Vibrate 1 → that axis" |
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

Under Wine / Proton the usual way to create that certificate fails, so the plugin builds it another way
there by itself; nothing to set.

## Troubleshooting

* **Nothing moves** — open `http://127.0.0.1:20010/status`: `mode` should change when the game
  sends something, and `mfpAxisValues.L0.Value` should move. If the log says nothing, the game is
  not reaching the plugin (IP/port, HTTPS, firewall with LAN mode).
* **"port in use"** — Lovense Remote (or another copy of the plugin) is running. Close it or change
  the ports in the plugin and the game.
* **Plugin does not appear / compile error** — MFP shows the compiler error in its Plugins section.
  The plugin needs a Patreon build of MFP (1.34.x); the public 1.32.1 does not support the `#:` plugin
  directives and plugin API it uses. MFP 1.34.7 silently skips a
  plugin file whose header has no `#:plugin` line (nothing in the log, empty Plugins list).

## Development

* `plugin/` — the plugin (single C# file + XAML view, compiled by MFP at runtime).
* `tests/` — console self-tests: `cd tests && dotnet run`. They compile the plugin against the
  installed MFP DLLs with MFP's global usings, run MFP's own internal plugin compiler on it, parse
  the XAML, and test the command engine, the stroke generator and the HTTP/HTTPS server with
  simulated game requests, plus routing, settings migration and save/load (36 tests).
  MFP 1.34.7 is built on .NET 11; until a .NET 11 *SDK* is installed (the runtime alone is not
  enough) the tests build against the 1.34.4 DLLs (`-p:MfpVersion=1.34.7 -p:TestTfm=net11.0-windows` once it is).
* MFP plugin API notes (1.34.x): `Axis::Value::Set(axis, value, duration, DeviceAxisUpdateType)` —
  the enum is internal, so the plugin builds that call by reflection; values sent as `PolledUpdate`
  never reach fixed-rate (serial/UDP) outputs, so the plugin always uses `FixedUpdate`.
