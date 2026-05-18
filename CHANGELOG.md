# Changelog

All notable changes to **Hud Shelf: Essentials** are documented here.

## 0.2.0 — Initial public release

The first public build of Hud Shelf: Essentials. Makes seven of Vintage
Story's vanilla HUD elements draggable through the HudShelf library:

- **Hotbar** — outline-aligned with the slot grid so the drag rectangle
  matches what's visible on screen, not the larger composer wrapper.
- **Health / Oxygen / Saturation bars** — each statbar registers as its
  own draggable HUD. Existing health/oxygen/saturation values are
  preserved across drags (no flicker, no bars going dark).
- **Block & entity info** — the title + details panel that appears when
  the cursor is on a block or entity. Anchored top-centre by default;
  follows content-length changes via FitToChildren.
- **Temporal stability gear** — the cyan/red animated gear normally
  drawn over the hotbar. Rendered via custom shader hijack; the shader
  fill threshold and rotation are preserved at the new position. Custom
  hover tooltip replaces the vanilla one (which doesn't cooperate once
  the gear floats free of the hotbar).
- **Coordinates** — the X/Y/Z + facing readout. Vanilla's 250ms
  auto-stacking clobber is defeated via a Postfix on the same tick, so
  the HUD stays where you put it regardless of how many other RightTop
  dialogs are present.
- **Minimap** — the HUD-mode minimap.  Registering the minimap with HudShelf
  overrides the vanilla F6+Shift "cycle corner" hotkey — use HudShelf
  edit mode (default Ctrl+F8) to reposition.
- **Chat** — the tabs + history + input panel. Main frame and every
  per-group history composer move in lockstep when dragged.

### Compatibility

- Vintage Story 1.22.0+
- Requires [HudShelf](https://mods.vintagestory.at/hudshelf) (any
  current version).

### Tested compatibility with

The following mods were running concurrently during development testing
without conflict:

- HudClock (via hudclockpatch)
- AltMapIconRendererContinued
- MedievalExpansion (via medievalexpansionpatch)
- MobsRadar
- HydrateOrDiedrate
- RoomTools
- StepUpAdvanced
- LootFilter
- MemLeakInspector

### Architecture notes

- All vanilla HUDs are repositioned via Harmony patches that intercept
  vanilla's compose / render path and substitute screen coordinates.
- A reflection-only bridge to HudShelf means this mod loads cleanly
  even if HudShelf is absent — patches simply don't apply.
- Each patch installs under its own try/catch so a Vintage Story update
  that breaks one element's signature won't cascade and disable the
  others. Failures log a clear "Patch Failed" warning and the affected
  element falls back to vanilla behaviour.
