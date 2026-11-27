# Changelog

All notable changes to Hud Shelf: Essentials will be documented here.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).
Hud Shelf: Essentials follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html)
**after 1.0**. Pre-1.0 minor versions may include breaking changes to
saved position keys; those are called out below when they happen.

## [Unreleased]

## [0.5.2] — 2026/11/27

### Added
- **Trash slot follows the hotbar.** With RedSpecsTrashSlot installed,
  moving the hotbar (drag, nudge, reset) now moves the trash slot by the
  same amount, so it stays docked next to it as the trash mod intended.
  It can still be dragged on its own. New config flag
  `TrashSlotFollowsHotbar` (default `true`); set to `false` for the
  0.5.1 fully independent behavior. Vanilla hotbar only; ignored when
  HudUI replaces the hotbar.
- Unit tests (`tests/HudShelfEssentials.Tests`) for the cascade packer
  and the dialog classifier, both moved into VS-free classes under
  `src/HudShelfEssentials/Layout/`.

### Fixed
- **World Edit panels no longer drift.** The World Edit toolbar, tool
  options, settings and controls panels are generic `GuiJsonDialog`
  windows with no toggle hotkey, so they were treated as spawn-style
  dialogs: they shared one saved position and were stacked into the
  chest cascade, which moved them further up (or off screen) each time
  World Edit was opened.
- **Only real containers are cascaded.** The root cause of the above:
  every window without a hotkey was treated like a chest. The cascade
  now applies only to block-entity windows (`GuiDialogBlockEntity`
  subclasses, vanilla or modded) and looted creature inventories
  (`GuiDialogCreatureContents`). Other hotkey-less windows (mod config
  dialogs, confirmations) are left entirely to the game.
- **Chat no longer slides off-screen after a fullscreen toggle.** The
  chat history text was re-positioned using its live offset from the chat
  frame, which a window resize could leave out of step, so after
  switching fullscreen modes the text ended up off the left edge while
  the frame stayed put. The offsets measured on the vanilla layout are
  now reused.
- **Vanilla HUDs keep their layout when the GUI scale changes** (with
  HudShelf 0.3.3, which now converts positions on a scale change). The
  trash slot doesn't treat that conversion as a hotbar move.
- **Chat history stays inside the chat frame when the GUI scale
  changes.** The history offsets were kept in screen pixels from the
  last compose, so after a scale change the text was placed at the old
  scale's spacing. They're now stored unscaled, and the chat's size is
  refreshed before it's repositioned.
- **Chat input no longer looks pushed up after lowering the GUI scale.**
  On a scale change the game only redraws the existing chat, keeping its
  background texture at the largest size it has ever been, so an extra
  band of background showed under the input (a vanilla quirk). The chat
  is now rebuilt after a scale change, the same as `/debug recomposechat`.
  A half-typed message is kept.
- Startup log listed empty entries (`, , ,`) for integrations that
  weren't active.
- **Leaving a world no longer keeps it in memory.** The hotbar, statbar
  and block-info patches held the previous session's bridge (and with it
  the client API and world) in static fields until the next world
  started. They now release it on unload like the other patches.

### Changed
- Built and tested against Vintage Story 1.22.7; `modinfo.json` game
  dependency raised to 1.22.7. All vanilla patch targets verified
  against the 1.22.7 sources.
- Requires HudShelf 0.3.3 or newer. HudShelf now hit-tests HUDs without
  a single composer itself, so Essentials no longer patches HudShelf's
  `HitTester` (the patch is still applied on older HudShelf builds).
- **Per-frame cost reduced.**
  - Reading a HUD's HudShelf position (done every frame for the sanity
    gear and HudUI bars) uses a compiled accessor instead of reflection,
    which also allocated a string per read.
  - The sanity-gear render override uses compiled field, property and
    shader accessors instead of a dozen reflection calls a frame, and
    reads the hotbar composer through the public API.
  - The hover-text suppression prefix, which runs for every GUI element
    drawn, no longer does a type-name check per element.
  - HudUI dialogs' `WindowPos` and root size are set and read through
    compiled accessors instead of a reflected constructor call and boxed
    values each frame.
- Closing a dialog that wasn't moved no longer rewrites the dialog
  position file.
- `build/package.ps1` reads `modinfo.json` from the repo root and
  refuses to package if the DLL's file version doesn't match it.

## [0.5.1] — 2026/05/31

Adds the mod's first optional third-party integration: the trash slot from
[RedSpecsTrashSlot](https://mods.vintagestory.at/redspecstrashslot) becomes
draggable through HudShelf, with its position remembered across sessions.
No effect — and no overhead beyond one reflection lookup at startup — when
that mod isn't installed.

### Added
- **RedSpecsTrashSlot integration.** When the trash-slot mod is present,
  its `TrashSlotGui` HUD element is registered with HudShelf and becomes
  draggable in edit mode like the vanilla hotbar; its position persists
  under the key `hudshelfessentials:trashslot`. The integration is
  reflection-only against `RedSpecsTrashSlot.src.TrashSlotGui`, so the
  mod carries no compile-time dependency on it — if the type can't be
  resolved at startup, `TrashSlotPatches.TryApply` logs one Info line and
  returns, and the rest of Hud Shelf: Essentials is unaffected. Drag-click
  registration reuses the existing generic anchor+offset HitTester fallback
  in `HudShelfPatches`; no trash-slot-specific input handling was needed.
- **`IntegrationHudIds.TrashSlot`** position key, in a new
  `IntegrationHudIds` registry — a sibling to `VanillaHudIds` that holds
  ids for optional third-party integrations, so the vanilla registry stays
  engine-only. The same "never change this key" contract as the vanilla
  ids applies.

### Notes
- The trash slot becomes independently positionable. The trash mod
  normally parks it just right of the hotbar at compose time (a one-shot
  anchor), so it does not trail the hotbar when the hotbar is dragged —
  with this release that pin is effectively replaced by the slot's own
  saved HudShelf position. Re-linking it to follow the hotbar would be a
  separate feature.
- `TrashSlotPatches` follows the same per-patch error-isolation pattern as
  the other patches: a failure disables only the trash-slot integration.

## [0.5.0] — 2026/05/31

Reworks the spawn-style dialog cascade into a variable-size packer, fixes
the off-screen position drift, arranges the first batch of windows on a
fresh config instead of scattering them, moves the mod's config into its
own folder, and adds two new config options (a cascade opt-out and a
concurrent-window cap).

> **Saved-data note (pre-1.0).** This release moves
> `hudshelfessentials.json` and `hudshelfessentials-dialogs.json` into a
> new `ModConfig/hudshelfessentials/` subfolder and bumps the dialog
> store to format v2. Both are migrated automatically on first launch —
> config settings are preserved; saved dialog positions are cleared once
> (they re-save as windows close) — and the old flat files are removed.
> No manual action required.

### Added
- **`CascadeBlockDialogs`** config flag (default `true`). When `false`,
  spawn-style dialogs (chests, crafting tables, looted entities) are left
  fully vanilla — no anchor, no restore on open, no cascade — while
  hotkey-toggleable dialogs (inventory, character sheet, etc.) still
  remember their positions. A finer opt-out than `PersistDialogPositions`,
  which disables the whole layer. Keeping persistence while disabling the
  cascade is intentionally not offered: it would stack every chest on a
  single saved point, which is worse than vanilla's scatter, so "cascade
  off" means "spawn-style dialogs go vanilla".
- **`MaxConcurrentBlockDialogs`** config flag (default `0` = unlimited).
  When set above `0`, opening a spawn-style dialog past the ceiling
  auto-closes the oldest open dialog of that type. Off by default —
  auto-closing a window the player opened is surprising — and offered for
  players who'd rather bound the on-screen clutter.

### Changed
- **Spawn-style cascade rewritten as a variable-size packer.** Each open
  dialog of a type is now stacked using its OWN measured height, so a
  column of differently-sized windows (chest vs trunk vs storage vessel)
  packs flush with no overlap and no gaps; columns wrap by their widest
  member. Previously a single uniform slot height was applied to the
  whole column, which overlapped mixed-size dialogs.
- **Over-full screens stay usable.** When a column is taller than the
  screen its row gaps now compress toward zero, and as a last resort
  every dialog's top-left is clamped into the viewport — so opening more
  windows than physically fit piles the surplus at the screen edge
  (overlapping but on-screen and clickable) instead of marching
  off-screen.
- **First batch on a fresh config now arranges immediately.** The cascade
  establishes a stable anchor on the first open of a batch (the first
  window's spawn point, or the saved position if one exists) instead of
  waiting for the first close to write one — so opening several same-type
  windows on brand-new config files cascades cleanly rather than
  scattering. The anchor is dropped when the last window of a type closes.
- **Config moved into its own folder.** `hudshelfessentials.json` and
  `hudshelfessentials-dialogs.json` now live under
  `ModConfig/hudshelfessentials/`, matching how HudShelf and HudClock
  organize their files. Existing flat files migrate into the folder
  automatically on first launch and the old copies are deleted.

### Fixed
- **Off-screen position drift.** Spawn-style dialogs that were never
  dragged — tool-mode select, clayforming mode select, freshly-placed
  containers — walked further off-screen on every open/close cycle. The
  store recorded the post-alignment absolute position while also keeping
  the dialog's compose-time alignment, so restore re-applied that
  alignment offset on top of an already-absolute coordinate each open.
  Capture now normalizes every entry to `alignment: None` + absolute, and
  restore pulls the dialog to the saved absolute regardless of stored
  alignment — which also auto-heals legacy entries. The viewport clamp
  rescues positions that were already saved off-screen. The dialog store
  is bumped to format v2 and the old data cleared once on update.

### Notes
- The 0.4.0 known limitation still stands: dragging the anchor dialog
  while sibling dialogs of the same type are open does not re-align the
  live cascade — siblings re-anchor on their next open.
- The Immersive Mouse Mode stand-down from 0.4.1 is unchanged; position
  memory still defers to vanilla while IMM is active.

## [0.4.1] — 2026/05/29

### Fixed
- **Immersive Mouse Mode compatibility.** Storage and inventory windows
  no longer fail to appear when Immersive Mouse Mode (IMM) is enabled.
  The dialog-position-persistence layer now stands down while IMM is
  active and lets Vintage Story position those windows itself — forcing
  a saved position in that mode was leaving them off-screen. The
  `immersiveMouseMode` client setting is read at each dialog open/close,
  so toggling IMM mid-session takes effect on the next open. Reads are
  fail-safe: any problem reading the setting is treated as "off", so the
  normal persistence path is never lost to a bad read. Closing a window
  under IMM still clears its cascade bookkeeping, so toggling IMM while a
  window is open can't leave a phantom slot in the next cascade.

## [0.4.0] — 2026/05/29

Per-bar dragging for HudUI's edge bars, position persistence for
moveable vanilla and block-entity dialogs (with a WoW-bag-style cascade
for spawn-style windows). Requires HudUI 1.1.1+
for per-bar dragging; older HudUI versions fall back to 0.3.0's
cluster-only behaviour.

### Added
- **Dialog position persistence.** Moveable, title-bar-draggable
  dialogs now remember where they were left, across sessions, stored in
  `ModConfig/hudshelfessentials-dialogs.json` (separate from HudShelf's
  own `positions.json`). Implemented as Postfixes on the base
  `GuiDialog.TryOpen` / `TryClose`, so any dialog that routes through
  them is covered without enumerating subclasses. Centered/modal dialogs
  (escape menu, death screen, etc.) and HUD-type dialogs are skipped.
  - **Two-tier behaviour.** Singleton dialogs (those with a
    `ToggleKeyCombinationCode` — inventory, character sheet, macro
    editor) save on close and restore on open. Spawn-style dialogs (no
    toggle code — chests, crafting tables, looted entities) treat the
    saved position as an anchor and cascade WoW-bag style: each new
    dialog of a type opens below the previous, the column shifts up when
    it would overflow the bottom edge, and wraps to a new column once
    full.
  - **Compact-on-close re-layout.** Closing a cascaded dialog removes it
    from the type's ordered live list and re-flows the rest, so the
    column relaxes back down and never leaves a visual gap. Closing a
    middle slot pulls everything below it up by one.
  - **Un-shifted anchor persistence.** Only slot 0 (the anchor) writes
    back to the store on close, and it subtracts the column's current
    shift before capturing — so the persisted anchor reflects the
    dialog's true resting position and never drifts, even if the user
    closes a middle slot, wanders off, then closes slot 0. Higher slots
    are ephemeral and never write back.
- **Off-screen-dialog fix.** Some internal VS layout passes re-apply an
  alignment offset after our restore, leaving the dialog off-screen.
  `ApplyEntry` now measures the realised `absX/absY` against the saved
  target and pushes `fixedOffsetX/Y` to close the gap (alignment=None
  entries only); `CaptureEntry` writes `fixedX = absX/scale` with a
  zeroed `fixedOffsetX` so prior compensation never accumulates across
  opens.
- **Per-bar dragging.** When HudUI 1.1.1+ is loaded, each edge bar
  (health, saturation, oxygen, temporal stability, and thirst when
  HydrateOrDiedrate is installed) is rehomed out of the HudHotbar
  cluster into its own `HudStandaloneBar` dialog and registered with
  HudShelf as an independent draggable. The cluster collapses to just
  the hotbar; the bars distribute around the screen at sensible
  defaults that the user can then drag to taste. Positions persist.
- **`HudUIStandaloneBarPatches`** does the rehoming in two stages:
  - A one-shot initial pass at `StartClientSide` for bars HudUI
    registered before our patches loaded (health, saturation,
    temporal stability, thirst).
  - A Prefix on `EdgeBarController.AddBar` that intercepts known bar
    ids registered after startup. The oxygen bar is the only one
    HudUI adds lazily (it appears when the player enters water and
    disappears when oxygen recovers), so without this prefix it would
    still pop into the cluster.
- **`GuiBase.OnRenderGUI` Postfix** applies the HudShelf-stored
  position to each rehomed bar every frame. The postfix is gated on a
  `ConditionalWeakTable` lookup so dialogs we haven't registered cost
  one weak-table probe and nothing else.
- **Client config** at `ModConfig/hudshelfessentials.json`, written on
  first run with default values. Exposes three flags:
  - `StandaloneBars` (default `true`) — when set to `false`, HudUI's
    edge bars stay inside the hotbar cluster and none of the standalone
    bar machinery loads. Useful for players who prefer the original
    HudUI layout. Changes take effect on next game start.
  - `PersistDialogPositions` (default `true`) — when set to `false`, the
    dialog-position-persistence patches are skipped entirely and
    moveable dialogs fall back to vanilla positions each open.
  - `CascadeWrapDirection` (`Left`/`Right`, default `Left`) — direction
    the spawn-style dialog cascade wraps into new columns. `Left` suits
    ultrawide setups where the anchor sits toward screen-right.
  - Pre-release builds called the first flag `RehomeAllBars`. The legacy
    key is migrated automatically on first load with the new name —
    users who explicitly set it to `false` will keep that preference.

### Notes
- HudUI version detection is reflection-based. If `AddStandaloneBar`
  and `TryGetBar` aren't present (HudUI 1.1.0 or earlier), the
  standalone bar patches skip and the rest of the mod continues
  exactly as in 0.3.0.
- Bar position keys are namespaced as `hudui:bar:<id>` (e.g.
  `hudui:bar:health`). Editing or deleting entries in
  `ModConfig/hudshelf/positions.json` will reset individual bars to
  their default screen positions.
- Other mods that register their own bars via
  `EdgeBarController.AddBar` are not intercepted — only the known
  HudUI ids are rehomed.
- **Known limitation (dialog cascade):** dragging the anchor dialog
  while sibling dialogs of the same type are open does not re-align the
  live cascade — siblings stay positioned relative to the previously
  saved anchor until the next time they open.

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
