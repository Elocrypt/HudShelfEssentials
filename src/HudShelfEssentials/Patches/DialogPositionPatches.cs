using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using HudShelf.Essentials.Persistence;
using Vintagestory.API.Client;

namespace HudShelf.Essentials.Patches;

/// <summary>
/// Harmony bridge that persists the position of moveable, title-bar-
/// draggable vanilla dialogs (inventory, character, macro editor, etc.)
/// and block-entity dialogs (chest, crafting table, etc.).
///
/// This is distinct from the other patch classes in this folder —
/// <c>HotbarPatches</c>, <c>StatbarPatches</c>, etc. — which target
/// passive HUD overlays and route through <see cref="Bridge.ShelfBridge"/>
/// to register with the HudShelf library. Dialogs are interactive,
/// already-draggable, and don't fit HudShelf's HUD-element model; they
/// just need their position remembered across opens and sessions.
///
/// Hook points
/// ===========
///
/// We Postfix two methods on the base <c>GuiDialog</c> class:
///
///   * <c>TryOpen</c>  → restore saved position after the dialog's full
///                       open lifecycle (including subclass overrides
///                       that compose composers inside <c>OnGuiOpened</c>).
///   * <c>TryClose</c> → capture current position before the dialog
///                       goes away.
///
/// Subclass override interaction
/// =============================
///
/// VS dialogs commonly override <c>TryOpen</c> and call
/// <c>base.TryOpen()</c> internally — see <c>GuiDialogInventory.TryOpen</c>
/// for a canonical example (spectator-mode early-out, then
/// <c>return base.TryOpen()</c>). Harmony patches against the BASE
/// method fire on every <c>base.TryOpen()</c> call from any subclass,
/// so a single patch on <c>GuiDialog.TryOpen</c> catches all standard
/// dialogs without needing to enumerate subclass types.
///
/// We do NOT use <see cref="BindingFlags.DeclaredOnly"/> here — that's
/// the right flag when patching a subclass's override (see the rationale
/// in <c>MinimapPatches</c>), but here we want the base method itself.
///
/// Filter — what we skip
/// =====================
///
/// Two filters keep this patch from stomping on things it shouldn't:
///
///   1. <c>DialogType == EnumDialogType.HUD</c> — HUDs are owned by the
///      sibling patch classes in this folder; double-handling would
///      fight their <c>ShelfBridge.ApplyCurrentPosition</c> writes.
///   2. <c>SkipDialogTypes</c> name set — dialogs that should never
///      move (escape menu, death screen, first-launch info) or are
///      genuinely transient (confirm-remapping). Restoring positions
///      for these would either look broken or be pointless.
///
/// Modded dialogs that subclass <c>GuiDialog</c> are NOT filtered out.
/// Position persistence applies to them automatically as a side effect
/// of the base-method patch — by design, because that's exactly the
/// "any moveable dialog" surface we're targeting.
///
/// Two-tier behavior
/// =================
///
/// Dialogs split into two categories based on whether they have a
/// non-null <c>ToggleKeyCombinationCode</c>:
///
///   * SINGLETON dialogs (toggle code set): inventory, character sheet,
///     macro editor, etc. — hotkey-toggleable, at most one instance
///     open at once. Position is saved on close, restored on open.
///     The "old" behavior of this class.
///
///   * SPAWN-STYLE dialogs (no toggle code): chests, crafting tables,
///     looted entity inventories, etc. — interaction-spawned, often
///     several open at the same time. The saved position becomes an
///     ANCHOR: the first instance opens there; simultaneously-open
///     siblings cascade as a vertical column WoW-bag style. Each new
///     dialog stacks directly below the previous one using its OWN
///     measured height, so a column of differently-sized dialogs
///     (chest, trunk, vessel) packs flush — no overlap, no gaps. When
///     the next dialog wouldn't fit in the screen height, the cascade
///     wraps to a new column (by the previous column's widest member)
///     in the direction configured by
///     <c>HudShelfEssentialsConfig.CascadeWrapDirection</c> (leftward
///     by default, suited to ultrawide setups where the anchor lives
///     toward screen-right).
///
///     Three behaviors keep an over-full screen usable, in order of
///     escalation: a column whose natural extent runs off the bottom
///     SHIFTS UP (never past the top edge); a column still taller than
///     the screen COMPRESSES its row gaps toward zero before anything
///     overlaps; and as a last resort every dialog's top-left is
///     CLAMPED into the viewport, so when there's genuinely more dialog
///     area than screen the surplus piles at the edge — overlapping but
///     on-screen and clickable — instead of marching off-screen. An
///     optional <c>MaxConcurrentBlockDialogs</c> cap (off by default)
///     instead auto-closes the oldest dialog of a type once the ceiling
///     is reached, for players who prefer bounded clutter.
///
///     Closing a dialog COMPACTS the column: the dialog is removed
///     from the type's ordered live list, every later dialog re-
///     indexes down (slot 4 becomes slot 3, etc.), and the whole set is
///     re-packed — so the column relaxes back when a slot frees up and
///     never leaves a visual hole. Closing a middle dialog pulls
///     everything below it up; closing one that had pushed the column
///     up lets the rest settle.
///
///     Slot 0 (the anchor dialog) can be visually shifted up by the
///     column push, but only its TRUE (un-shifted) position is written
///     back to the store on close — the applied column offset is
///     subtracted before capture, so the persisted anchor never
///     drifts. Higher slots are ephemeral: they never write back, so
///     dragging a slot-1 copy around for a moment doesn't poison the
///     anchor.
///
/// The per-type ordered live list is a <c>List&lt;WeakReference&gt;</c>;
/// each dialog's currently-applied cascade offset is tracked in a
/// <c>ConditionalWeakTable</c> so re-layout applies exact deltas
/// instead of accumulating, and neither structure holds a dialog past
/// its natural lifetime.
///
/// Key generation
/// ==============
///
/// See <see cref="ResolveDialogKey"/>. Prefer
/// <c>ToggleKeyCombinationCode</c> (stable, human-readable, unique
/// across dialogs), fall back to <c>GetType().FullName</c> for
/// transient/block-entity dialogs that don't expose a toggle code. The
/// FullName fallback naturally groups e.g. all chests of the same class
/// under one key, so all chests share a remembered position.
/// </summary>
internal static class DialogPositionPatches
{
    private static DialogPositionStore? _store;
    private static ICoreClientAPI?      _capi;

    /// <summary>
    /// Type names of dialogs we never persist. Centered/modal dialogs
    /// where remembering position would be confusing, plus transient
    /// dialogs where there's nothing useful to remember.
    /// </summary>
    private static readonly HashSet<string> SkipDialogTypes = new()
    {
        "GuiDialogEscapeMenu",
        "GuiDialogDead",
        "GuiDialogFirstlaunchInfo",
        "GuiDialogConfirmRemapping",
    };

    // Diagnostic budget: log the first few save/restore round-trips (at
    // debug level) to verify composers are targeted on the right dialogs.
    private const int  DiagLimit = 5;
    private static int _diagCount;

    // ---- Cascade state (spawn-style dialogs only) ---------------------------
    //
    // Cascaded siblings flow vertically below the anchor and wrap to a
    // new column when the next dialog wouldn't fit in the screen height.
    // Each dialog's footprint is measured per-layout from its own
    // laid-out OuterWidth/OuterHeight (logical, pre-GUI-scale pixels), so
    // mixed-size dialogs pack without overlap; the Default* constants are
    // fallbacks only, used when a dialog's bounds haven't been laid out
    // yet (e.g. on the very first frame of an open).
    //
    // RowGap / ColumnGap add a small visual separation between dialogs so
    // adjacent title bars don't touch — 6/12 logical px is enough to be
    // visible at every reasonable GUI scale without pushing the layout
    // off-screen on small monitors. RowGap compresses toward 0 when a
    // column is taller than the screen.
    private const double DefaultStepHeight = 200.0;
    private const double DefaultStepWidth  = 300.0;
    private const double RowGap            =   6.0;
    private const double ColumnGap         =  12.0;

    // Column-wrap direction. Left (default) suits ultrawide setups
    // where the saved anchor typically lives toward screen-right —
    // new columns grow toward screen-center and stay near the
    // inventory rather than off the right edge. Settable via
    // Configure() from HudShelfEssentialsConfig.CascadeWrapDirection.
    private static CascadeWrapDirection _wrapDirection = CascadeWrapDirection.Left;

    // Maximum number of spawn-style dialogs of one type allowed open at
    // once. 0 (default) means unlimited — the cascade just keeps packing
    // and the viewport clamp keeps everything reachable. When > 0,
    // opening a dialog past the cap auto-closes the oldest of that type
    // (see EnforceConcurrencyCap). Off by default because auto-closing a
    // dialog the player explicitly opened is surprising; it's offered for
    // players who'd rather bound the on-screen clutter. Set via
    // Configure() from HudShelfEssentialsConfig.MaxConcurrentBlockDialogs.
    private static int _maxConcurrent;

    // Ordered list of currently-open spawn-style dialogs per dialog
    // type. Index in this list IS the cascade slot — slot 0 is the
    // anchor, higher indices cascade down/across. The list is kept
    // contiguous: closing a middle dialog removes it and everyone
    // after re-indexes (slot 4 becomes slot 3, etc.), so the column
    // compacts cleanly with no gaps, WoW-bag style. WeakReference
    // entries are purged lazily so a dialog GC'd without going through
    // TryClose doesn't leak or wedge a slot.
    private static readonly Dictionary<Type, List<WeakReference<GuiDialog>>> _liveDialogs = new();

    // Stable per-type cascade anchor (device px, dialog top-left). The
    // cascade places every dialog as anchor + slotOffset, which only works
    // if all open dialogs of a type share one base position. On fresh
    // files there's no saved entry to snap them to, so each block dialog
    // would otherwise keep its own scattered vanilla spawn and the column
    // would fly apart. We instead lock in an anchor on the FIRST open of a
    // batch (the saved store position if one exists, else that first
    // dialog's spawn point), reuse it for the whole batch, and align each
    // later freshly-spawned dialog's base to it before cascading. Cleared
    // when the last dialog of a type closes; kept in sync with the store
    // entry once one is written.
    private static readonly Dictionary<Type, (double X, double Y)> _typeAnchor = new();

    // The cascade offset (logical px) currently applied to each live
    // dialog's composer bounds, so re-layout can compute an exact
    // delta (desired − applied) instead of accumulating. Without this,
    // each re-layout would stack another full offset on top of the
    // previous one. ConditionalWeakTable keys are weak — entries fall
    // out if a dialog is GC'd without going through TryClose.
    private static readonly ConditionalWeakTable<GuiDialog, AppliedOffset> _appliedOffset = new();

    private sealed class AppliedOffset { public double DxLogical; public double DyLogical; }

    // When false, spawn-style (block/interaction) dialogs are left fully
    // vanilla — no anchor, no restore-on-open, no cascade, no write-back.
    // Singleton dialogs (inventory, character sheet, etc.) still persist
    // either way. Default true. Set via Configure() from
    // HudShelfEssentialsConfig.CascadeBlockDialogs. This is a finer opt-out
    // than PersistDialogPositions (which disables the whole patch set):
    // keeping persistence but disabling cascade WITHOUT going vanilla would
    // pile every chest on one saved point — strictly worse than vanilla's
    // scatter — so "cascade off" deliberately means "spawn-style → vanilla".
    private static bool _cascadeBlockDialogs = true;

    public static void Configure(
        DialogPositionStore  store,
        ICoreClientAPI       capi,
        CascadeWrapDirection wrapDirection             = CascadeWrapDirection.Left,
        int                  maxConcurrentBlockDialogs = 0,
        bool                 cascadeBlockDialogs       = true)
    {
        _store               = store;
        _capi                = capi;
        _wrapDirection       = wrapDirection;
        _maxConcurrent       = Math.Max(0, maxConcurrentBlockDialogs);
        _cascadeBlockDialogs = cascadeBlockDialogs;
    }

    /// <summary>
    /// Immersive Mouse Mode changes how interaction dialogs are presented
    /// and mouse-grabbed; our forced repositioning leaves storage UIs
    /// off-screen under it. While it's on we stand down and let vanilla
    /// place dialogs. Reads the clientsettings.json flag; any problem
    /// reading it is treated as "off" so the normal path is never lost.
    /// </summary>
    private static bool IsImmersiveMouseMode()
    {
        try
        {
            var b = _capi?.Settings?.Bool;
            if (b != null) return b["immersiveMouseMode"];
        }
        catch { /* setting absent / not yet initialised — treat as off */ }
        return false;
    }

    public static bool TryApply(Harmony harmony)
    {
        var guiDialogType = typeof(GuiDialog);

        var tryOpenMethod  = guiDialogType.GetMethod(
            "TryOpen",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            types:  Type.EmptyTypes,
            modifiers: null);

        var tryCloseMethod = guiDialogType.GetMethod(
            "TryClose",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            types:  Type.EmptyTypes,
            modifiers: null);

        if (tryOpenMethod == null || tryCloseMethod == null)
        {
            PatchLogger.Info(
                $"GuiDialog.TryOpen or TryClose not found on base type — " +
                $"dialog position persistence inactive. " +
                $"(TryOpen={tryOpenMethod != null}, TryClose={tryCloseMethod != null}).");
            return false;
        }

        var self = typeof(DialogPositionPatches);
        harmony.Patch(tryOpenMethod,  postfix: new HarmonyMethod(self, nameof(TryOpen_Postfix)));
        harmony.Patch(tryCloseMethod, postfix: new HarmonyMethod(self, nameof(TryClose_Postfix)));
        return true;
    }

    // -------------------------------------------------------------------------
    // TryOpen — restore saved position after the dialog has fully opened.
    //
    // We use the return value (__result) as the gate: if the dialog
    // declined to open (e.g. spectator mode for inventory), there's
    // nothing to restore.
    // -------------------------------------------------------------------------
    public static void TryOpen_Postfix(GuiDialog __instance, bool __result)
    {
        if (_store == null || !__result) return;

        try
        {
            if (IsImmersiveMouseMode()) return;
            if (ShouldSkip(__instance)) return;

            var dialogKey = ResolveDialogKey(__instance);
            if (string.IsNullOrEmpty(dialogKey)) return;

            var composers = __instance.Composers;
            if (composers == null) return;

            // SINGLETON vs SPAWN-STYLE discrimination: ToggleKeyCombinationCode
            // is non-null/non-empty for hotkey-toggleable dialogs (inventory,
            // character sheet, macro editor) — those keep the per-type
            // restore-on-open / save-on-close behavior with no cascade.
            // It's null/empty for spawn-style dialogs (chests, crafting tables,
            // looted entities) — those get registered in the type's live list
            // and laid out as a cascade column in pass 2 below.
            bool isSpawnStyle = string.IsNullOrEmpty(__instance.ToggleKeyCombinationCode);

            // Opt-out: with block-dialog cascade disabled, spawn-style
            // dialogs are left fully vanilla — no restore, no anchor, no
            // cascade. Singletons fall through and persist as normal.
            if (isSpawnStyle && !_cascadeBlockDialogs) return;

            // DlgComposers iteration yields KeyValuePair<string, GuiComposer>;
            // use the property accessors (Key/Value) and the LINQ Count()
            // extension as a value, not a method group.

            // Pass 1: restore saved entries, capture the dialog's
            // laid-out logical dimensions, and capture the anchor's
            // current screen Y so pass 2 can size the column to the
            // actual room available BELOW the anchor (not the full
            // screen height). ApplyEntry calls CalcWorldBounds, so
            // OuterWidth/OuterHeight/absY all reflect the post-restore
            // layout by the time we read them. The max/min reductions
            // across composers are the safe choice for multi-composer
            // dialogs; most spawn-style dialogs have one composer.
            int             restoredCount       = 0;
            double          minAnchorAbsXDevice = double.MaxValue;
            double          minAnchorAbsYDevice = double.MaxValue;

            foreach (var kv in composers)
            {
                var composerName = kv.Key;
                if (string.IsNullOrEmpty(composerName)) continue;
                var composer = kv.Value;
                if (composer == null) continue;

                var entry = _store.Get(dialogKey, composerName);
                if (entry != null)
                {
                    ApplyEntry(composer.Bounds, entry, composer.Api);
                    restoredCount++;
                }

                // absX/absY are in device px (post-scale). Min across
                // composers gives the dialog's top-left edge — the
                // anchor point this freshly-opened dialog will cascade
                // from (it sits at the anchor until the layout pass
                // offsets it). Per-dialog WIDTH/HEIGHT is no longer
                // accumulated here: the variable-size packer measures
                // each live dialog independently so a column of mixed-
                // size dialogs (chest vs trunk vs vessel) stacks without
                // overlap.
                if (composer.Bounds.absX < minAnchorAbsXDevice)
                    minAnchorAbsXDevice = composer.Bounds.absX;
                if (composer.Bounds.absY < minAnchorAbsYDevice)
                    minAnchorAbsYDevice = composer.Bounds.absY;
            }

            // Pass 2: cascade layout (spawn-style only). Register this
            // dialog at the end of its type's ordered live list, then
            // re-flow the whole set of open dialogs of this type into a
            // variable-size WoW-bag column: each dialog stacked directly
            // below the previous one using its OWN measured height (so a
            // tall trunk and a short vessel don't overlap), wrapping to a
            // new column when the next dialog won't fit below the anchor,
            // and finally clamped into the viewport so nothing lands
            // off-screen. Singletons skip this entirely and stay where
            // ApplyEntry (or vanilla) put them.
            CascadePlacement placement = default;
            int              slotIndex = 0;
            double           guiScale  = Vintagestory.API.Config.RuntimeEnv.GUIScale > 0
                ? Vintagestory.API.Config.RuntimeEnv.GUIScale
                : 1.0;

            if (isSpawnStyle)
            {
                var type = __instance.GetType();

                // This dialog's current top-left after pass 1: the saved
                // position if a store entry was restored, else its raw
                // vanilla spawn point.
                double spawnAbsX = minAnchorAbsXDevice < double.MaxValue ? minAnchorAbsXDevice : 0;
                double spawnAbsY = minAnchorAbsYDevice < double.MaxValue ? minAnchorAbsYDevice : 0;
                bool   hadSavedEntry = restoredCount > 0;

                slotIndex = AppendLiveDialog(__instance);

                // Optional clutter cap (off unless configured): close the
                // oldest live dialog(s) of this type until we're within
                // the configured ceiling. No-op when _maxConcurrent <= 0.
                EnforceConcurrencyCap(type, __instance);

                // Resolve the stable batch anchor. A saved entry is
                // authoritative (and refreshes the session anchor);
                // otherwise we lock in the first dialog's spawn point on
                // the batch's first open and reuse it. This is what stops
                // fresh-file batches from scattering before the first
                // close ever writes a store anchor — every dialog now
                // cascades from one fixed point rather than from wherever
                // it happened to spawn.
                if (hadSavedEntry || !_typeAnchor.ContainsKey(type))
                    _typeAnchor[type] = (spawnAbsX, spawnAbsY);

                var (anchorAbsX, anchorAbsY) = _typeAnchor[type];

                // A fresh dialog with no saved entry keeps its own vanilla
                // base, which differs from the shared anchor; align that
                // base to the anchor before cascading so anchor+slotOffset
                // placement lands correctly. Saved-entry dialogs are
                // already at the anchor (ApplyEntry put them there).
                if (!hadSavedEntry)
                    ShiftDialogTopLeftTo(__instance, anchorAbsX, anchorAbsY,
                                         spawnAbsX, spawnAbsY, guiScale);

                placement = ApplyVariableCascade(type, anchorAbsX, anchorAbsY, guiScale, __instance);
            }

            bool didSomething = restoredCount > 0 || isSpawnStyle;
            if (didSomething && _diagCount < DiagLimit)
            {
                _diagCount++;
                string cascadeTail = isSpawnStyle
                    ? $", slot={slotIndex}, col={placement.Column}, row={placement.Row}"
                    : "";
                PatchLogger.Debug(
                    $"DIAG dialog-position restore #{_diagCount}: dialog='{dialogKey}', " +
                    $"restored={restoredCount}, kind={(isSpawnStyle ? "spawn" : "singleton")}" +
                    cascadeTail + ".");
            }
        }
        catch (Exception ex)
        {
            // Never let a save/restore bug crash the dialog open flow.
            PatchLogger.Warn(nameof(TryOpen_Postfix), ex);
        }
    }

    // -------------------------------------------------------------------------
    // TryClose — capture current bounds state before the dialog goes away.
    //
    // We save regardless of __result: even if TryClose returned false
    // (rare — usually means a sub-dialog asked the close to be deferred),
    // the bounds we have are still the latest. Saving them is harmless.
    // -------------------------------------------------------------------------
    public static void TryClose_Postfix(GuiDialog __instance)
    {
        if (_store == null) return;

        try
        {
            // While IMM is on we don't reposition. Still drop any live-list
            // / offset bookkeeping (no-op if this dialog was opened under
            // IMM) so a later IMM-off cascade doesn't count a phantom slot.
            if (IsImmersiveMouseMode())
            {
                RemoveLiveDialog(__instance);
                return;
            }
            if (ShouldSkip(__instance)) return;

            var dialogKey = ResolveDialogKey(__instance);
            if (string.IsNullOrEmpty(dialogKey)) return;

            var composers = __instance.Composers;
            if (composers == null) return;

            bool isSpawnStyle = string.IsNullOrEmpty(__instance.ToggleKeyCombinationCode);

            // Opt-out mirror of TryOpen: spawn-style dialogs are vanilla
            // when cascade is disabled, so there's nothing to write back or
            // re-flow. They were never added to the live list, so no
            // bookkeeping to drop either. Singletons still save on close.
            if (isSpawnStyle && !_cascadeBlockDialogs) return;

            // For spawn-style dialogs, the slot index is the dialog's
            // position in its type's live list. Slot 0 is the anchor —
            // only it writes back to the store. Higher slots are
            // cascaded copies whose positions are purely derived from
            // anchor + offset; feeding them back would corrupt the
            // anchor, so they release without writing.
            int slotIndex = isSpawnStyle ? FindLiveIndex(__instance) : 0;

            // Read this dialog's currently-applied cascade offset so
            // the anchor writeback below can subtract it — we want to
            // persist the dialog's TRUE anchor position, not wherever
            // the column-shift happened to push it on screen.
            _appliedOffset.TryGetValue(__instance, out var applied);

            if (isSpawnStyle && slotIndex > 0)
            {
                RemoveLiveDialog(__instance);
                int relaid = RelayoutType(__instance.GetType(), dialogKey);
                if (_diagCount < DiagLimit)
                {
                    _diagCount++;
                    PatchLogger.Debug(
                        $"DIAG dialog-position save #{_diagCount}: dialog='{dialogKey}', " +
                        $"kind=spawn, released cascade slot={slotIndex}, no anchor write, " +
                        $"relaid={relaid}.");
                }
                return;
            }

            // Slot 0 (or singleton): write back the anchor position,
            // un-shifted, then (spawn-style only) drop it from the live
            // list and re-flow the remaining dialogs so the column
            // compacts cleanly.
            int savedCount = 0;
            foreach (var kv in composers)
            {
                var composerName = kv.Key;
                if (string.IsNullOrEmpty(composerName)) continue;
                var composer = kv.Value;
                if (composer?.Bounds == null) continue;

                _store.Set(dialogKey, composerName, CaptureEntry(composer.Bounds, applied));
                savedCount++;
            }

            int relaidCount = 0;
            if (isSpawnStyle)
            {
                RemoveLiveDialog(__instance);
                relaidCount = RelayoutType(__instance.GetType(), dialogKey);
            }

            if (savedCount > 0 && _diagCount < DiagLimit)
            {
                _diagCount++;
                PatchLogger.Debug(
                    $"DIAG dialog-position save #{_diagCount}: dialog='{dialogKey}', " +
                    $"composers saved={savedCount}, " +
                    $"kind={(isSpawnStyle ? "spawn" : "singleton")}" +
                    (isSpawnStyle ? $", relaid={relaidCount}" : "") + ".");
            }
        }
        catch (Exception ex)
        {
            PatchLogger.Warn(nameof(TryClose_Postfix), ex);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Build the dialog identifier used as the outer key in the JSON
    /// store. Prefer the toggle key combination code (stable, declared
    /// per dialog, e.g. "inventorydialog"); fall back to the full type
    /// name for dialogs that don't expose one (block-entity dialogs,
    /// transient confirmations).
    ///
    /// Public so the store class can reference this method in its
    /// XML docs without copying the logic.
    /// </summary>
    public static string ResolveDialogKey(GuiDialog dialog)
    {
        if (dialog == null) return string.Empty;

        var code = dialog.ToggleKeyCombinationCode;
        if (!string.IsNullOrEmpty(code)) return code;

        return dialog.GetType().FullName ?? dialog.GetType().Name;
    }

    private static bool ShouldSkip(GuiDialog dialog)
    {
        // HUDs are handled by sibling patches via ShelfBridge — don't
        // double-handle. DialogType is a property on GuiDialog that
        // subclasses set (e.g. minimap explicitly sets HUD for its
        // mini variant, Dialog for its full-screen variant).
        if (dialog.DialogType == EnumDialogType.HUD) return true;

        var typeName = dialog.GetType().Name;
        return SkipDialogTypes.Contains(typeName);
    }

    /// <summary>
    /// Pull the positioning quintuple off an <see cref="ElementBounds"/>
    /// into a serializable entry. We capture <c>Alignment</c> +
    /// <c>fixedX/Y</c> + <c>fixedOffsetX/Y</c> rather than just an
    /// (x, y) pair — see <see cref="DialogPositionStore"/> class
    /// remarks for the reasoning.
    ///
    /// fixedX/Y are written as <c>absX/scale</c> (the dialog's
    /// absolute on-screen position in pre-scale pixels), with
    /// fixedOffsetX/Y zeroed. This way the saved (fixedX +
    /// fixedOffsetX) sum directly represents the intended absolute
    /// target, which <see cref="ApplyEntry"/> uses to compute the
    /// post-hoc compensation delta. Without this, any prior-restore
    /// compensation that landed in fixedOffsetX would carry forward
    /// through subsequent saves and accumulate across opens.
    ///
    /// <paramref name="applied"/>, when supplied, is the cascade offset
    /// currently applied to these bounds (column shift + per-slot
    /// stride). We SUBTRACT it so the saved anchor reflects the
    /// dialog's true resting position, not wherever the column-shift
    /// pushed it on screen. Only slot-0 (anchor) closes pass this in.
    /// </summary>
    private static DialogPositionEntry CaptureEntry(ElementBounds bounds, AppliedOffset? applied = null)
    {
        double scale = bounds.fixedWidth > 0
            ? bounds.OuterWidth / bounds.fixedWidth
            : Vintagestory.API.Config.RuntimeEnv.GUIScale;
        if (scale <= 0) scale = 1;

        double appliedDx = applied?.DxLogical ?? 0;
        double appliedDy = applied?.DyLogical ?? 0;

        return new DialogPositionEntry
        {
            // We capture an ABSOLUTE on-screen position (absX/scale), so
            // the stored alignment MUST be None. Persisting the dialog's
            // compose-time alignment here is what caused the off-screen
            // drift: on restore, CalcWorldBounds re-adds that alignment's
            // offset on top of an already-absolute fixedX, so the dialog
            // walks one alignment-offset further per open. (Dragged
            // dialogs only round-tripped cleanly because vanilla's drag
            // already rewrites them to Alignment.None.)
            Alignment    = nameof(EnumDialogArea.None),
            FixedX       = bounds.absX / scale - appliedDx,
            FixedY       = bounds.absY / scale - appliedDy,
            FixedOffsetX = 0,
            FixedOffsetY = 0,
        };
    }

    /// <summary>
    /// Restore an entry into an <see cref="ElementBounds"/>. Calls
    /// <c>CalcWorldBounds</c> at the end so <c>renderX/renderY</c>
    /// reflects the restored position immediately — without this, the
    /// dialog would render at vanilla defaults for one frame.
    ///
    /// If the saved <c>Alignment</c> string can't be parsed (e.g. enum
    /// renamed across VS versions), we leave the current alignment
    /// alone and apply the offsets anyway. Better a partially-correct
    /// position than no position.
    /// </summary>
    private static void ApplyEntry(ElementBounds bounds, DialogPositionEntry entry, ICoreClientAPI? capi = null)
    {
        // ignoreCase: case-insensitive parse avoids a "silently failed to
        // set alignment, dialog falls back to vanilla default" failure for
        // ~zero cost, even though our .ToString() saves already match case.
        if (Enum.TryParse<EnumDialogArea>(entry.Alignment, ignoreCase: true, out var align))
        {
            bounds.Alignment = align;
        }
        bounds.fixedX       = entry.FixedX;
        bounds.fixedY       = entry.FixedY;
        bounds.fixedOffsetX = entry.FixedOffsetX;
        bounds.fixedOffsetY = entry.FixedOffsetY;
        bounds.CalcWorldBounds();

        // Absolute-target correction.
        //
        // Stored fixedX/Y are ALWAYS an absolute on-screen position
        // (CaptureEntry writes absX/scale). Pull the composer to that
        // absolute target REGARDLESS of the stored alignment. Running this
        // for every alignment (not just None) is what stops the
        // toolmode/clayform-select drift — a non-None alignment otherwise
        // re-adds its own offset here on every open. It also auto-heals
        // legacy JSON written before this fix, which still carries a stale
        // non-None alignment: the correction overrides whatever offset that
        // alignment introduced and lands the dialog at the saved absolute.
        double scale = bounds.fixedWidth > 0
            ? bounds.OuterWidth / bounds.fixedWidth
            : Vintagestory.API.Config.RuntimeEnv.GUIScale;
        if (scale <= 0) scale = 1;

        double targetAbsX = scale * (entry.FixedX + entry.FixedOffsetX);
        double targetAbsY = scale * (entry.FixedY + entry.FixedOffsetY);

        // Screen guard: clamp the dialog's top-left into the viewport so a
        // position saved off-screen — legacy drift, or an anchor dragged
        // past the edge on a large monitor (the 2560x1440 report) — snaps
        // back into view instead of vanishing. OuterWidth/Height and the
        // frame dims are all device px (post-scale), so this comparison is
        // in the right space. Skipped when capi is unavailable.
        if (capi != null)
        {
            double frameW = capi.Render.FrameWidth;
            double frameH = capi.Render.FrameHeight;
            if (frameW > 0 && bounds.OuterWidth  > 0)
                targetAbsX = Math.Clamp(targetAbsX, 0, Math.Max(0, frameW - bounds.OuterWidth));
            if (frameH > 0 && bounds.OuterHeight > 0)
                targetAbsY = Math.Clamp(targetAbsY, 0, Math.Max(0, frameH - bounds.OuterHeight));
        }

        double deltaX = targetAbsX - bounds.absX;
        double deltaY = targetAbsY - bounds.absY;
        if (Math.Abs(deltaX) > 0.5 || Math.Abs(deltaY) > 0.5)
        {
            bounds.fixedOffsetX += deltaX / scale;
            bounds.fixedOffsetY += deltaY / scale;
            bounds.CalcWorldBounds();
        }
    }

    // -------------------------------------------------------------------------
    // Cascade live-list + column layout
    // -------------------------------------------------------------------------

    /// <summary>Placement computed for one dialog by the column layout,
    /// surfaced for diagnostics.</summary>
    private readonly struct CascadePlacement
    {
        public readonly int    Column;
        public readonly int    Row;
        public readonly double Dx;
        public readonly double Dy;
        public readonly double Shift;
        public readonly int    Capacity;
        public readonly int    SlotsInColumn;
        public CascadePlacement(int column, int row, double dx, double dy,
                                double shift, int capacity, int slotsInColumn)
        {
            Column = column; Row = row; Dx = dx; Dy = dy;
            Shift = shift; Capacity = capacity; SlotsInColumn = slotsInColumn;
        }
    }

    /// <summary>
    /// Append a dialog to its type's ordered live list and return its
    /// slot index (position in the list). Idempotent: a double-open
    /// returns the existing index rather than duplicating. Prunes dead
    /// weak references first so indices stay contiguous.
    /// </summary>
    private static int AppendLiveDialog(GuiDialog dialog)
    {
        var type = dialog.GetType();
        if (!_liveDialogs.TryGetValue(type, out var list))
        {
            list = new List<WeakReference<GuiDialog>>();
            _liveDialogs[type] = list;
        }
        list.RemoveAll(wr => !wr.TryGetTarget(out _));

        int existing = FindIndexIn(list, dialog);
        if (existing >= 0) return existing;

        list.Add(new WeakReference<GuiDialog>(dialog));
        return list.Count - 1;
    }

    /// <summary>Index of a dialog in its type's live list, or -1.</summary>
    private static int FindLiveIndex(GuiDialog dialog)
    {
        var type = dialog.GetType();
        return _liveDialogs.TryGetValue(type, out var list) ? FindIndexIn(list, dialog) : -1;
    }

    private static int FindIndexIn(List<WeakReference<GuiDialog>> list, GuiDialog dialog)
    {
        for (int i = 0; i < list.Count; i++)
            if (list[i].TryGetTarget(out var d) && ReferenceEquals(d, dialog)) return i;
        return -1;
    }

    /// <summary>
    /// Remove a dialog from its type's live list (compacting the list
    /// so later slots re-index down) and forget its applied offset.
    /// Returns the index it occupied, or -1.
    /// </summary>
    private static int RemoveLiveDialog(GuiDialog dialog)
    {
        _appliedOffset.Remove(dialog);

        var type = dialog.GetType();
        if (!_liveDialogs.TryGetValue(type, out var list)) return -1;

        int idx = FindIndexIn(list, dialog);
        if (idx >= 0)
        {
            list.RemoveAt(idx);
            if (list.Count == 0)
            {
                _liveDialogs.Remove(type);
                // Batch fully closed — drop the session anchor so the next
                // batch re-establishes one (from the store if a position
                // was saved, else from its own first spawn).
                _typeAnchor.Remove(type);
            }
        }
        return idx;
    }

    /// <summary>
    /// Re-flow all remaining live dialogs of a type after a close. Resolves
    /// the anchor (saved entry first, else the first live dialog's
    /// un-offset position) and re-runs the variable-size packer. Returns
    /// the number of live dialogs re-laid (for diagnostics).
    /// </summary>
    private static int RelayoutType(Type dialogType, string dialogKey)
    {
        if (!_liveDialogs.TryGetValue(dialogType, out var list) || list.Count == 0)
            return 0;

        double guiScale = Vintagestory.API.Config.RuntimeEnv.GUIScale > 0
            ? Vintagestory.API.Config.RuntimeEnv.GUIScale
            : 1.0;

        // First live dialog + its first composer give us the anchor.
        GuiDialog? first = null;
        foreach (var wr in list)
            if (wr.TryGetTarget(out var d) && d.Composers != null) { first = d; break; }
        if (first?.Composers == null) return 0;

        GuiComposer? firstComposer = null;
        string?      firstName     = null;
        foreach (var kv in first.Composers)
        {
            if (kv.Value?.Bounds == null) continue;
            firstComposer = kv.Value;
            firstName     = kv.Key;
            break;
        }
        if (firstComposer?.Bounds == null) return 0;

        var bounds = firstComposer.Bounds;

        // Anchor (device px), in priority order:
        //   1. Saved store entry — the source of truth the slot-0 close
        //      just wrote (absolute position, None alignment). Also
        //      refreshes the session anchor so they stay in sync.
        //   2. The stable session anchor (_typeAnchor), set on the batch's
        //      first open — covers fresh files with no store entry yet.
        //   3. The first live dialog's current position minus its applied
        //      cascade offset, recovering the true anchor as a last resort.
        double anchorAbsX, anchorAbsY;
        var entry = firstName != null ? _store?.Get(dialogKey, firstName) : null;
        if (entry != null)
        {
            anchorAbsX = entry.FixedX * guiScale;
            anchorAbsY = entry.FixedY * guiScale;
            _typeAnchor[dialogType] = (anchorAbsX, anchorAbsY);
        }
        else if (_typeAnchor.TryGetValue(dialogType, out var sessionAnchor))
        {
            anchorAbsX = sessionAnchor.X;
            anchorAbsY = sessionAnchor.Y;
        }
        else
        {
            double appliedDx = 0, appliedDy = 0;
            if (_appliedOffset.TryGetValue(first, out var a)) { appliedDx = a.DxLogical; appliedDy = a.DyLogical; }
            anchorAbsX = bounds.absX - appliedDx * guiScale;
            anchorAbsY = bounds.absY - appliedDy * guiScale;
        }

        ApplyVariableCascade(dialogType, anchorAbsX, anchorAbsY, guiScale, null);
        return list.Count;
    }

    /// <summary>
    /// Re-lay-out every live spawn-style dialog of a type into a
    /// variable-size WoW-bag column. Unlike the old uniform-slot model,
    /// each dialog is stacked using its OWN measured height, so a column
    /// of mixed-size dialogs (chest, trunk, vessel) packs flush with no
    /// overlap and no gaps. A column wraps to the next (in the configured
    /// direction, by its widest member) when the next dialog wouldn't fit
    /// in the screen height. Three behaviors keep an over-full screen
    /// usable:
    ///
    ///   * <b>Shift-up</b>: a column whose natural extent would run off
    ///     the bottom slides up (never past the top edge) so it fits.
    ///   * <b>Gap compression</b>: a column still taller than the screen
    ///     tightens its row gaps toward zero before anything overlaps.
    ///   * <b>Viewport clamp</b>: as a last resort every dialog's
    ///     top-left is clamped into the screen, so when there's genuinely
    ///     more dialog area than screen the surplus piles at the edge —
    ///     overlapping but still on-screen and clickable — instead of
    ///     marching off into the void.
    ///
    /// Each dialog's target is applied as a delta from its currently-
    /// applied offset (tracked in <see cref="_appliedOffset"/>), so
    /// repeated calls as dialogs open and close never accumulate error.
    ///
    /// Returns the placement computed for <paramref name="dialogOfInterest"/>
    /// (for diagnostics), or default if it isn't in the list.
    /// </summary>
    private static CascadePlacement ApplyVariableCascade(
        Type dialogType, double anchorAbsX, double anchorAbsY, double guiScale,
        GuiDialog? dialogOfInterest)
    {
        var result = default(CascadePlacement);
        if (!_liveDialogs.TryGetValue(dialogType, out var list)) return result;

        list.RemoveAll(wr => !wr.TryGetTarget(out _));
        if (list.Count == 0) return result;

        // Resolve + measure every live dialog (logical px, each its own
        // footprint). Parallel lists keep index ↔ dialog correspondence
        // through both packing passes.
        var dialogs = new List<GuiDialog>(list.Count);
        var widths  = new List<double>(list.Count);
        var heights = new List<double>(list.Count);
        foreach (var wr in list)
        {
            if (!wr.TryGetTarget(out var d) || d.Composers == null) continue;
            MeasureDialogLogical(d, guiScale, out double dw, out double dh);
            dialogs.Add(d); widths.Add(dw); heights.Add(dh);
        }
        int n = dialogs.Count;
        if (n == 0) return result;

        // Screen extent (logical). Falls back to a ~4-dialog screen if the
        // render frame isn't readable yet (e.g. very early in open).
        double frameW = _capi?.Render.FrameWidth  ?? 0;
        double frameH = _capi?.Render.FrameHeight ?? 0;
        double screenWLogical = frameW > 0 ? frameW / guiScale : DefaultStepWidth  * 4;
        double screenHLogical = frameH > 0 ? frameH / guiScale : DefaultStepHeight * 4;

        double anchorXLogical = anchorAbsX / guiScale;
        double anchorYLogical = anchorAbsY / guiScale;
        int    dirSign        = _wrapDirection == CascadeWrapDirection.Right ? 1 : -1;

        // Phase 1 — assign dialogs to columns by their real heights,
        // wrapping when the next dialog wouldn't fit in the screen height.
        var columns = new List<List<int>>();
        var current = new List<int>();
        double colH = 0;
        for (int i = 0; i < n; i++)
        {
            double add = current.Count == 0 ? heights[i] : RowGap + heights[i];
            if (current.Count > 0 && colH + add > screenHLogical)
            {
                columns.Add(current);
                current = new List<int>();
                colH    = 0;
                add     = heights[i];
            }
            current.Add(i);
            colH += add;
        }
        if (current.Count > 0) columns.Add(current);

        // Phase 2 — place each column. Top starts at the anchor, shifts up
        // only as far as needed (never above 0); gaps compress toward 0
        // when a column is taller than the screen; every dialog is finally
        // clamped into the viewport.
        double columnX = anchorXLogical;
        for (int c = 0; c < columns.Count; c++)
        {
            var members = columns[c];
            double colMaxW = 0, sumH = 0;
            foreach (int i in members) { if (widths[i] > colMaxW) colMaxW = widths[i]; sumH += heights[i]; }

            int    gaps     = Math.Max(0, members.Count - 1);
            double naturalH = sumH + gaps * RowGap;
            double gap      = RowGap;
            double top;
            if (naturalH <= screenHLogical)
            {
                top = Math.Clamp(anchorYLogical, 0, Math.Max(0, screenHLogical - naturalH));
            }
            else
            {
                top = 0;
                if (gaps > 0) gap = Math.Max(0, (screenHLogical - sumH) / gaps);
            }

            double y = top;
            for (int r = 0; r < members.Count; r++)
            {
                int i = members[r];

                double absXL = columnX;
                double absYL = y;
                if (screenWLogical > 0 && widths[i]  > 0)
                    absXL = Math.Clamp(absXL, 0, Math.Max(0, screenWLogical - widths[i]));
                if (screenHLogical > 0 && heights[i] > 0)
                    absYL = Math.Clamp(absYL, 0, Math.Max(0, screenHLogical - heights[i]));

                double desiredDx = absXL - anchorXLogical;
                double desiredDy = absYL - anchorYLogical;

                ApplyOffsetTo(dialogs[i], desiredDx, desiredDy);

                if (dialogOfInterest != null && ReferenceEquals(dialogs[i], dialogOfInterest))
                    result = new CascadePlacement(c, r, desiredDx, desiredDy, top, columns.Count, members.Count);

                y += heights[i] + gap;
            }

            columnX += dirSign * (colMaxW + ColumnGap);
        }

        return result;
    }

    /// <summary>
    /// Measure a dialog's on-screen footprint in logical (pre-GUI-scale)
    /// pixels, reducing across its composers (max width/height) for the
    /// rare multi-composer dialog. Falls back to the Default* sizes if no
    /// composer has been laid out yet, so packing still produces sane
    /// spacing on the very first frame.
    /// </summary>
    private static void MeasureDialogLogical(GuiDialog dialog, double guiScale,
                                             out double wLogical, out double hLogical)
    {
        wLogical = 0; hLogical = 0;
        if (dialog.Composers == null) { wLogical = DefaultStepWidth; hLogical = DefaultStepHeight; return; }

        foreach (var kv in dialog.Composers)
        {
            var b = kv.Value?.Bounds;
            if (b == null) continue;

            // Effective scale mirrors CaptureEntry/ApplyEntry:
            // OuterWidth/fixedWidth, RuntimeEnv.GUIScale as the fallback.
            double s = b.fixedWidth > 0 ? b.OuterWidth / b.fixedWidth : guiScale;
            if (s <= 0) s = 1;

            double w = b.OuterWidth  > 0 ? b.OuterWidth  / s : b.fixedWidth;
            double h = b.OuterHeight > 0 ? b.OuterHeight / s : b.fixedHeight;
            if (w > wLogical) wLogical = w;
            if (h > hLogical) hLogical = h;
        }

        if (wLogical <= 0) wLogical = DefaultStepWidth;
        if (hLogical <= 0) hLogical = DefaultStepHeight;
    }

    /// <summary>
    /// Shift a whole dialog so its top-left moves from its current position
    /// (<paramref name="curAbsX"/>/<paramref name="curAbsY"/>, device px) to
    /// a target (device px), by nudging every composer's fixedOffset by the
    /// same logical delta. Used to align a freshly-spawned dialog's vanilla
    /// base onto the shared batch anchor BEFORE the cascade runs — the
    /// cascade then layers its slot offset on top. This base shift is
    /// deliberately NOT recorded in <see cref="_appliedOffset"/> (which
    /// tracks only the cascade slot offset); the two compose cleanly because
    /// the base shift is constant for the dialog's lifetime and the cascade
    /// delta adjusts only the slot portion.
    /// </summary>
    private static void ShiftDialogTopLeftTo(GuiDialog dialog,
                                             double targetAbsX, double targetAbsY,
                                             double curAbsX, double curAbsY, double guiScale)
    {
        if (dialog.Composers == null) return;
        if (guiScale <= 0) guiScale = 1;

        double dxLogical = (targetAbsX - curAbsX) / guiScale;
        double dyLogical = (targetAbsY - curAbsY) / guiScale;
        if (Math.Abs(dxLogical) <= 0.001 && Math.Abs(dyLogical) <= 0.001) return;

        foreach (var kv in dialog.Composers)
        {
            var b = kv.Value?.Bounds;
            if (b == null) continue;
            b.fixedOffsetX += dxLogical;
            b.fixedOffsetY += dyLogical;
            b.CalcWorldBounds();
        }
    }

    /// <summary>
    /// Move a dialog to a target cascade offset (logical px, relative to
    /// the anchor) by applying only the delta from its currently-applied
    /// offset, then recording the new applied offset. Applying deltas
    /// rather than absolute offsets is what keeps repeated re-layouts from
    /// accumulating error.
    /// </summary>
    private static void ApplyOffsetTo(GuiDialog dialog, double desiredDx, double desiredDy)
    {
        if (dialog.Composers == null) return;

        if (!_appliedOffset.TryGetValue(dialog, out var applied))
        {
            applied = new AppliedOffset();
            _appliedOffset.Add(dialog, applied);
        }

        double deltaX = desiredDx - applied.DxLogical;
        double deltaY = desiredDy - applied.DyLogical;
        if (Math.Abs(deltaX) <= 0.001 && Math.Abs(deltaY) <= 0.001) return;

        foreach (var kv in dialog.Composers)
        {
            var b = kv.Value?.Bounds;
            if (b == null) continue;
            b.fixedOffsetX += deltaX;
            b.fixedOffsetY += deltaY;
            b.CalcWorldBounds();
        }
        applied.DxLogical = desiredDx;
        applied.DyLogical = desiredDy;
    }

    /// <summary>Count of live (non-collected) dialogs in a type's list.</summary>
    private static int CountLive(List<WeakReference<GuiDialog>> list)
    {
        int count = 0;
        foreach (var wr in list) if (wr.TryGetTarget(out _)) count++;
        return count;
    }

    /// <summary>
    /// Enforce the optional concurrent-dialog ceiling for a spawn-style
    /// type by closing the oldest dialog(s) until the live count is within
    /// <see cref="_maxConcurrent"/>. No-op when the cap is 0 (unlimited).
    /// Never closes <paramref name="keep"/> (the dialog just opened).
    ///
    /// Closing routes through the vanilla <c>TryClose</c>, which our
    /// <see cref="TryClose_Postfix"/> sees — it removes the dialog from the
    /// live list and re-flows the remainder, so the column compacts. The
    /// defensive <see cref="RemoveLiveDialog"/> and the iteration guard
    /// cover the case where a close doesn't route through the postfix.
    /// </summary>
    private static void EnforceConcurrencyCap(Type dialogType, GuiDialog keep)
    {
        if (_maxConcurrent <= 0) return;
        if (!_liveDialogs.TryGetValue(dialogType, out var list)) return;

        int guard = 0;
        while (CountLive(list) > _maxConcurrent && guard++ < 256)
        {
            GuiDialog? oldest = null;
            foreach (var wr in list)
                if (wr.TryGetTarget(out var d) && !ReferenceEquals(d, keep)) { oldest = d; break; }
            if (oldest == null) break;   // only 'keep' is left — nothing to trim

            try { oldest.TryClose(); }
            catch (Exception ex) { PatchLogger.Warn(nameof(EnforceConcurrencyCap), ex); }

            RemoveLiveDialog(oldest);    // idempotent if the postfix already did it
        }
    }

    public static void Dispose()
    {
        _diagCount      = 0;
        _store          = null;
        _capi           = null;
        _wrapDirection  = CascadeWrapDirection.Left;
        _maxConcurrent  = 0;
        _cascadeBlockDialogs = true;
        _liveDialogs.Clear();
        _typeAnchor.Clear();
        // _appliedOffset is a ConditionalWeakTable — no Clear(); entries
        // fall out with their dialog keys on GC.
    }
}

/// <summary>
/// Direction the spawn-style cascade column-wrap grows when the
/// screen's vertical budget for stacked siblings runs out.
///
/// <para><c>Left</c> (default) grows new columns toward screen-center,
/// which suits ultrawide displays where the saved anchor typically
/// sits toward screen-right — leftward wrap keeps cascaded dialogs
/// near the inventory rather than off the right edge.</para>
///
/// <para><c>Right</c> mirrors the behavior for setups where the
/// anchor lives on the left half of the screen.</para>
/// </summary>
public enum CascadeWrapDirection
{
    Left,
    Right,
}
