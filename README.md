<div align="center">

# Hud Shelf: Essentials

**Makes Vintage Story's vanilla HUDs draggable through [HudShelf](https://github.com/Elocrypt/HudShelf).**

</div>

Hud Shelf: Essentials is the first-party bridge that wires the seven
built-in vanilla HUD elements — hotbar, health/oxygen/saturation bars,
block info, temporal stability gear, coordinates, minimap, and chat —
into the HudShelf drag-to-position ecosystem. Drag any of them
anywhere; positions persist across sessions.

<div align="center">

[![CI](https://github.com/Elocrypt/HudShelfEssentials/actions/workflows/ci.yml/badge.svg)](https://github.com/Elocrypt/HudShelfEssentials/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/Elocrypt/HudShelfEssentials?include_prereleases)](https://github.com/Elocrypt/HudShelfEssentials/releases)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![VS 1.22.7](https://img.shields.io/badge/Vintage%20Story-1.22.7-purple)](https://www.vintagestory.at/)

</div>

---

> **Status: pre-1.0.** Behaviour may shift between minor versions while
> the HudShelf library itself is still pre-1.0. See `CHANGELOG.md` for
> what changes between releases.

## What Hud Shelf: Essentials does

- Harmony-patches seven vanilla HUD classes to intercept their compose
  and render paths.
- Registers each element with HudShelf, supplying vanilla pixel
  positions as defaults so a fresh user sees the exact vanilla layout.
- Redirects `ElementBounds` positioning to respect HudShelf's saved
  anchors and offsets.
- Ships independent registration for each statbar (health, oxygen,
  saturation) so all three can be dragged to separate locations.
- Renders a replacement hover tooltip for the temporal stability gear
  (the vanilla tooltip stops working once the gear floats free of the
  hotbar dialog rect).
- Defeats vanilla's 250ms auto-stacking clobber on the coordinates HUD
  so it stays where you put it.

## What Hud Shelf: Essentials does not do

- It does not rewrite any vanilla HUD logic. It intercepts and
  redirects; vanilla rendering and update code runs unchanged.
- It does not resize HUDs — positioning and snapping only.
- It does not affect HUDs from other mods. Those register through
  HudShelf's own API.
- It does not run on the server.
- It does not crash or alter the game if HudShelf is absent — patches
  disable cleanly and vanilla behaviour is unchanged.

## End-user usage

Press <kbd>Ctrl</kbd>+<kbd>F8</kbd> (or your rebound key) to enter
HudShelf edit mode. Registered HUDs get a draggable outline. Drag any
outline to reposition; release to snap to the nearest anchor zone.
Press the hotkey again to exit.

Positions persist across sessions in
`ModConfig/hudshelf/positions.json`.

### Minimap note

The vanilla <kbd>F6</kbd>+<kbd>Shift</kbd> hotkey cycles the minimap
through four screen corners. Once the minimap is registered with
HudShelf, the cycle hotkey is overridden — the patch re-applies the
stored position whenever the minimap re-opens. Use edit mode to
reposition the minimap instead. The override is logged once on first
registration.

## Configuration

A client config is written to
`ModConfig/hudshelfessentials/hudshelfessentials.json` on first run with
default values. Changes take effect on the next game start (the config is
read once at startup).

- `StandaloneBars` (bool, default `true`) — when HudUI 1.1.1+ is
  installed, splits HudUI's edge bars (health, saturation, oxygen,
  temporal stability, thirst) out of the hotbar cluster into individual
  draggable dialogs. Set to `false` to keep them in the cluster. No
  effect when HudUI is absent or older than 1.1.1.
- `PersistDialogPositions` (bool, default `true`) — remembers the
  position of moveable, title-bar-draggable dialogs (inventory,
  character sheet, chests, crafting tables, looted entities, etc.)
  across sessions, stored in
  `ModConfig/hudshelfessentials/hudshelfessentials-dialogs.json`. Set to
  `false` to skip the dialog-persistence patches entirely and use vanilla
  positions each open. This is the master switch — off means everything
  below it is inactive too.
- `CascadeBlockDialogs` (bool, default `true`) — controls only the
  block-dialog cascade (chests, crafting tables, looted entities). Set to
  `false` to leave those windows completely vanilla — they open where the
  game puts them and don't remember a position — while hotkey-toggleable
  windows (inventory, character sheet, etc.) still persist. Use this if
  you want your inventory to stay put but don't want chests auto-arranged.
- `MaxConcurrentBlockDialogs` (int, default `0` = unlimited) — optional
  ceiling on how many block dialogs of one type can be open at once.
  Above `0`, opening one more auto-closes the oldest of that type. Left at
  `0`, the cascade just keeps packing and the viewport clamp keeps every
  window reachable.
- `CascadeWrapDirection` (`Left` or `Right`, default `Left`) — direction
  the spawn-style dialog cascade (below) wraps into new columns. `Left`
  suits ultrawide setups where the anchor sits toward screen-right;
  `Right` mirrors it for anchors on the left. No effect when
  `CascadeBlockDialogs` is `false`.
- `TrashSlotFollowsHotbar` (bool, default `true`) — with
  [RedSpecsTrashSlot](https://mods.vintagestory.at/redspecstrashslot)
  installed, moving the hotbar moves the trash slot by the same amount,
  so it stays docked beside it. The trash slot can still be dragged on
  its own; set to `false` to make it fully independent. No effect when
  HudUI replaces the hotbar.

### Dialog cascade behavior

Container windows — chests, crafting tables, looted creature
inventories, and any other block-entity window, vanilla or modded —
share a single saved position per type, used as an **anchor**. The first one
opens at the anchor; each additional one of the same type opens
directly below the previous, like a stack of bags, stacked by each
window's own height so mixed sizes (chest, trunk, vessel) pack flush
without overlap. When a column would run off the bottom of the screen it
slides up to make room, then wraps to a new column in the
`CascadeWrapDirection`. If you open more windows than physically fit, row
gaps tighten and, past that, the surplus is clamped to the screen edge
(overlapping but still reachable) rather than disappearing off-screen.
Closing a dialog compacts the column so it never leaves a gap. Only the
anchor's true (un-shifted) position is ever saved back, so the
remembered spot doesn't drift no matter which one you close. On a
brand-new config the first batch anchors at wherever the first window
opens, so it arranges cleanly even before you've placed an anchor by
hand. Hotkey-toggleable dialogs (inventory, character sheet, etc.) are
not cascaded — each simply reopens where you last left it. Other windows
without a hotkey (World Edit panels, mod config windows, confirmations)
are left entirely to the game.

To turn the cascade off entirely (leaving block windows vanilla) set
`CascadeBlockDialogs` to `false`; to disable position memory for
*everything* including the inventory, set `PersistDialogPositions` to
`false`.

Note: while **Immersive Mouse Mode** is enabled, position memory stands
down and windows open at their vanilla spots — forcing positions in that
mode otherwise leaves storage windows off-screen.

## Compatibility

<!-- COMPATIBILITY (hand-maintained - do not auto-overwrite) -->
- Vintage Story 1.22.0+
- [HudShelf](https://mods.vintagestory.at/hudshelf) 0.3.3+ — required
- Client-side only
- Built against .NET 10 / latest C# (build-from-source requirement; the
  shipped build runs on the runtime bundled with Vintage Story)
<!-- /COMPATIBILITY -->

### Tested with

The following mods were installed concurrently during development
without conflict: HudClock, AltMapIconRendererContinued,
MobsRadar,
HydrateOrDiedrate.

## Building from source

Requires the **.NET 10 SDK** (the project targets .NET 10 / C# 12).

1. Set the `VINTAGE_STORY` environment variable to your VS install dir
   (the directory containing `VintagestoryAPI.dll`):
   - Windows: `%APPDATA%\Vintagestory`
   - Linux: `~/.local/share/Vintagestory`
2. Close Vintage Story (it locks PDBs while running).
3. `dotnet build -c Release` from the repo root.
4. The output zip is produced by `package.ps1` (also runs as part of
   the release workflow).

## Troubleshooting

**Nothing drags.** Confirm HudShelf is installed. The client log will
show a startup line such as `HudShelfEssentials build v0.5.0 starting`
followed by either `Active. Draggable elements: …` (working) or
`HudShelf library not detected` (HudShelf missing or failed to load).

**One HUD won't drag.** Its patch failed at startup. Search the client
log (`VintagestoryData/Logs/client-main.txt`) for:
```
[HudShelfEssentials] Patch '<name>' failed:
```
Each patch is isolated — a failure in one doesn't affect the others.
Please report with the full log if the failure follows a VS update.

**Positions look wrong after upgrading from a pre-release build.**
During development the hotbar key changed from `:hotbar` to
`:hotbar.v2` (to align the outline with visible content). The old key
is orphaned and harmless; remove any `hudshelfessentials:hotbar`
entry (without `.v2`) from `ModConfig/hudshelf/positions.json` to
clean it up.

## Credits

<!-- CREDITS (hand-maintained - do not auto-overwrite) -->
Written by [Elocrypt](https://mods.vintagestory.at/show/user/341F988399701B22FFDA).
MIT licensed; see `LICENSE`.
<!-- /CREDITS -->
