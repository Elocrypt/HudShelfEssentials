# Changelog

All notable changes to Hud Shelf: Essentials will be documented here.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).
Hud Shelf: Essentials follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html)
**after 1.0**. Pre-1.0 minor versions may include breaking changes to
saved position keys; those are called out below when they happen.

## [Unreleased]

(Nothing parked.)

## [0.3.0] — 2026/05/20

Adds compatibility with [HudUI](https://mods.vintagestory.at/hudui) and
its underlying [libGUI](https://mods.vintagestory.at/libgui) framework.
All vanilla patches from 0.2.0 remain unchanged; HudUI users get the
same drag-and-persist behaviour through a separate code path that targets
libGUI dialogs directly.

### Added
- **HudUI compatibility.** When the `hudui` mod is loaded, HudShelf:
  Essentials detects it at startup and bridges HudUI's own dialogs
  instead of patching the vanilla types that HudUI replaces.
  - `HudHotbar` (hotbar + health/saturation/oxygen/stability edge bars
    as a cluster) is draggable via a Postfix on `HudHotbar.SetWindowPos`.
  - `HudBlockInfo` (block and entity info panel) is draggable via a
    Postfix on `HudBlockInfo.UpdateScreenPos`.
  - `HudWorldInteractionHelp` is intentionally not bridged — its
    position is derived from a projected 3D world point and dragging it
    would detach it from the in-world reference immediately.
  - The vanilla `HotbarPatches`, `StatbarPatches`, and `BlockInfoPatches`
    are skipped entirely when HudUI is active to avoid conflicts.
- **`HudUIBridge`** reflection shim resolves `Gui.GuiBase`,
  `HudUI.HudHotbar`, and `HudUI.HudBlockInfo` at runtime with no
  compile-time dependency on either mod. Falls back to vanilla patches
  if type resolution fails.
- **`HudUIHotbarPatches`** and **`HudUIBlockInfoPatches`** follow the
  same per-patch error isolation pattern as the vanilla patches.

### Notes
- The edge bars (health, saturation, oxygen, temporal stability) move
  with the hotbar as a single cluster when HudUI is loaded. HudUI
  renders all of them inside one `GuiBase` window, so per-bar
  positioning is not currently possible. A feature request has been
  filed with the HudUI author.
- `modinfo.json` gains no new dependencies — HudUI compat is opt-in
  via runtime detection only.

## [0.2.0] — 2026/05/18

Initial public release. Wires seven vanilla HUD elements into the
HudShelf ecosystem via Harmony patching.

### Added
- **Hotbar** draggable via a Postfix on `HudHotbar.ComposeGuis`. The
  HudShelf outline and the reported bounds target the inner
  `dialogBounds` (the visible slot grid), not the larger outer
  FlatCopy wrapper — so the drag rectangle matches what's on screen.
- **Health, oxygen, and saturation bars** each register as an
  independent draggable HUD so they can be positioned separately.
  Position is applied directly to each bar's `ElementBounds` via
  `CalcWorldBounds` rather than by re-invoking `ComposeGuis`, which
  preserves existing bar values across drags.
- **Block and entity info** panel draggable via a Postfix on
  `ComposeBlockInfoHud`. Uses a `TopCenter` default anchor so
  captured offsets stay small regardless of content width.
- **Temporal stability gear** draggable via a Prefix on
  `HudHotbar.renderGear` that returns `false` and re-executes the
  same shader + Matrixf call sequence at the HudShelf target position.
  Shader fill uniforms (`ShadeYPos`, `HotbarYPos`) are re-derived from
  the new Y so the stability threshold stays at the correct relative
  height inside the gear. Includes a custom hover tooltip rendered via
  `api.Gui.TextTexture`, replacing the vanilla `GuiElementHoverText`
  which doesn't cooperate once the gear floats outside the hotbar
  dialog rect.
- **Coordinates** HUD draggable via a Postfix on `Every250ms` that
  re-applies the HudShelf position after vanilla's per-tick
  auto-stacking write, cancelling the clobber with a single extra
  `CalcWorldBounds` call.
- **Minimap** (HUD mode of `GuiDialogWorldMap`, requires VSSurvivalMod)
  draggable via a Postfix on `OnGuiOpened`. The vanilla
  <kbd>F6</kbd>+<kbd>Shift</kbd> "cycle corner" hotkey is overridden
  once the minimap is registered; a one-shot log note explains the
  override.
- **Chat panel** draggable via a Postfix on `HudDialogChat.ComposeChatGuis`.
  The main `"chat"` composer and every `"chat-group-*"` history
  composer move in lockstep, preserving their vanilla relative layout.
- **Reflection-only HudShelf bridge** so the mod loads cleanly when
  HudShelf is absent — all patches disable without crashing.
- **Per-patch error isolation**: each of the seven patches runs under
  its own `try`/`catch` so a vanilla-side refactor that breaks one
  element's method signature does not cascade and disable the others.
  Failures log a `Patch '<name>' failed:` warning with full exception
  detail.

### Notes
- Pre-1.0 release. Patch targets and position key names may change
  before 1.0; breaking key changes will be called out here.
- The hotbar position key is `hudshelfessentials:hotbar.v2`. An
  earlier pre-release used `:hotbar`; that key is now orphaned and
  can be removed from `ModConfig/hudshelf/positions.json` manually.
