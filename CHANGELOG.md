# Changelog

All notable changes to Hud Shelf: Essentials will be documented here.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).
Hud Shelf: Essentials follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html)
**after 1.0**. Pre-1.0 minor versions may include breaking changes to
saved position keys; those are called out below when they happen.

## [Unreleased]

(Nothing parked.)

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
