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
///     dialog opens directly below the previous one. When the next
///     slot would overflow the bottom edge of the screen, the WHOLE
///     column shifts upward so the new slot fits at the bottom (the
///     dialogs above visually slide up to make room). Only once a
///     column is full — i.e. it already holds the maximum slots that
///     fit in the screen height — does the next dialog wrap to a new
///     column, in the direction configured by
///     <c>HudShelfEssentialsConfig.CascadeWrapDirection</c> (leftward
///     by default, suited to ultrawide setups where the anchor lives
///     toward screen-right). The step height is derived per-open from
///     the composer's actual <c>OuterHeight</c> (logical pixels) so a
///     tall chest reserves more room per slot than a small block-
///     entity dialog.
///
///     Closing a dialog COMPACTS the column: the dialog is removed
///     from the type's ordered live list, every later dialog re-
///     indexes down one slot (slot 4 becomes slot 3, etc.), and the
///     whole set is re-laid — so the column relaxes back downward when
///     a slot frees up and never leaves a visual hole. Closing a
///     middle slot pulls everything below it up by one; closing a
///     dialog that had pushed the column up lets the rest settle.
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
    // Cascaded siblings flow vertically below the anchor (slot 0) and
    // wrap to a new column when the next slot would overflow the
    // screen's bottom edge. Step dimensions are derived per-open from
    // the composer's actual laid-out OuterWidth/OuterHeight (in
    // logical, pre-GUI-scale pixels) so the cascade matches the
    // dialog's true on-screen footprint; the Default* constants are
    // fallbacks only, used when bounds haven't been laid out yet.
    //
    // RowGap / ColumnGap add a small visual separation between
    // dialogs so adjacent title bars don't touch — 6/12 logical px
    // is enough to be visible at every reasonable GUI scale without
    // pushing the layout off-screen on small monitors.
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

    // Ordered list of currently-open spawn-style dialogs per dialog
    // type. Index in this list IS the cascade slot — slot 0 is the
    // anchor, higher indices cascade down/across. The list is kept
    // contiguous: closing a middle dialog removes it and everyone
    // after re-indexes (slot 4 becomes slot 3, etc.), so the column
    // compacts cleanly with no gaps, WoW-bag style. WeakReference
    // entries are purged lazily so a dialog GC'd without going through
    // TryClose doesn't leak or wedge a slot.
    private static readonly Dictionary<Type, List<WeakReference<GuiDialog>>> _liveDialogs = new();

    // The cascade offset (logical px) currently applied to each live
    // dialog's composer bounds, so re-layout can compute an exact
    // delta (desired − applied) instead of accumulating. Without this,
    // each re-layout would stack another full offset on top of the
    // previous one. ConditionalWeakTable keys are weak — entries fall
    // out if a dialog is GC'd without going through TryClose.
    private static readonly ConditionalWeakTable<GuiDialog, AppliedOffset> _appliedOffset = new();

    private sealed class AppliedOffset { public double DxLogical; public double DyLogical; }

    public static void Configure(
        DialogPositionStore  store,
        ICoreClientAPI       capi,
        CascadeWrapDirection wrapDirection = CascadeWrapDirection.Left)
    {
        _store          = store;
        _capi           = capi;
        _wrapDirection  = wrapDirection;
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
            double          maxLogicalH         = 0.0;
            double          maxLogicalW         = 0.0;
            double          minAnchorAbsXDevice = double.MaxValue;
            double          minAnchorAbsYDevice = double.MaxValue;
            ICoreClientAPI? capi                = null;

            foreach (var kv in composers)
            {
                var composerName = kv.Key;
                if (string.IsNullOrEmpty(composerName)) continue;
                var composer = kv.Value;
                if (composer == null) continue;

                capi ??= composer.Api;

                var entry = _store.Get(dialogKey, composerName);
                if (entry != null)
                {
                    ApplyEntry(composer.Bounds, entry);
                    restoredCount++;
                }

                // Effective scale recipe mirrors ChatPatches.ApplyToBounds:
                // OuterWidth/fixedWidth gives the live render scale, with
                // RuntimeEnv.GUIScale as the fallback when fixedWidth is 0.
                double scale = composer.Bounds.fixedWidth > 0
                    ? composer.Bounds.OuterWidth / composer.Bounds.fixedWidth
                    : Vintagestory.API.Config.RuntimeEnv.GUIScale;
                if (scale <= 0) scale = 1;

                double logicalH = composer.Bounds.OuterHeight > 0
                    ? composer.Bounds.OuterHeight / scale
                    : composer.Bounds.fixedHeight;
                double logicalW = composer.Bounds.OuterWidth > 0
                    ? composer.Bounds.OuterWidth / scale
                    : composer.Bounds.fixedWidth;

                if (logicalH > maxLogicalH) maxLogicalH = logicalH;
                if (logicalW > maxLogicalW) maxLogicalW = logicalW;

                // absX/absY are in device px (post-scale). Min across
                // composers gives the dialog's top-left edge — the
                // anchor point this freshly-opened dialog will cascade
                // from (it sits at the anchor until the layout pass
                // offsets it).
                if (composer.Bounds.absX < minAnchorAbsXDevice)
                    minAnchorAbsXDevice = composer.Bounds.absX;
                if (composer.Bounds.absY < minAnchorAbsYDevice)
                    minAnchorAbsYDevice = composer.Bounds.absY;
            }

            // Pass 2: cascade layout (spawn-style only). Register this
            // dialog at the end of its type's ordered live list, then
            // re-flow the whole set of open dialogs of this type into a
            // WoW-bag-style column — slot 0 at the anchor, each next
            // slot directly below, the column shifting upward when it
            // would overflow the bottom edge, wrapping to a new column
            // (in the configured direction) only once a column fills.
            // Singletons skip this entirely and stay where ApplyEntry
            // (or vanilla) put them.
            CascadePlacement placement      = default;
            int              slotIndex      = 0;
            double           dialogHLogical = maxLogicalH > 0 ? maxLogicalH : DefaultStepHeight;
            double           stepH          = dialogHLogical + RowGap;
            double           guiScale       = Vintagestory.API.Config.RuntimeEnv.GUIScale > 0
                ? Vintagestory.API.Config.RuntimeEnv.GUIScale
                : 1.0;

            if (isSpawnStyle)
            {
                double stepW = (maxLogicalW > 0 ? maxLogicalW : DefaultStepWidth) + ColumnGap;
                double frameHeightDevice = capi != null
                    ? capi.Render.FrameHeight
                    : DefaultStepHeight * 4 * guiScale;  // safe fallback ≈ 4 slots
                double screenHLogical = frameHeightDevice / guiScale;

                // Anchor = where ApplyEntry just placed THIS dialog
                // (or vanilla's default if no saved entry), before any
                // cascade offset. minAnchorAbs* captured it in pass 1.
                double anchorAbsX = minAnchorAbsXDevice < double.MaxValue ? minAnchorAbsXDevice : 0;
                double anchorAbsY = minAnchorAbsYDevice < double.MaxValue ? minAnchorAbsYDevice : 0;

                slotIndex = AppendLiveDialog(__instance);
                placement = ApplyColumnLayout(
                    __instance.GetType(), anchorAbsX, anchorAbsY,
                    guiScale, stepH, stepW, dialogHLogical, screenHLogical, __instance);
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
            Alignment    = bounds.Alignment.ToString(),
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
    private static void ApplyEntry(ElementBounds bounds, DialogPositionEntry entry)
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

        // Post-hoc absX/absY correction.
        //
        // Setting alignment + fixed* then calling CalcWorldBounds doesn't
        // reliably land the composer at the saved position: an internal
        // layout pass sometimes re-applies an alignment offset we can't see
        // through the public API. Rather than chase the cause, measure the
        // resulting absX/absY against the intended target and push
        // fixedOffsetX/Y to close the gap. Target is
        // scale × (saved.fixedX + saved.fixedOffsetX) — the intended
        // position for an alignment=None, zero-parent entry, which is what
        // our drag-time save produces. Only applied for alignment=None;
        // non-None saves are presumed to rely on the alignment math.
        if (bounds.Alignment == EnumDialogArea.None)
        {
            double scale = bounds.fixedWidth > 0
                ? bounds.OuterWidth / bounds.fixedWidth
                : Vintagestory.API.Config.RuntimeEnv.GUIScale;
            if (scale <= 0) scale = 1;

            double targetAbsX = scale * (entry.FixedX + entry.FixedOffsetX);
            double targetAbsY = scale * (entry.FixedY + entry.FixedOffsetY);
            double deltaX     = targetAbsX - bounds.absX;
            double deltaY     = targetAbsY - bounds.absY;

            if (Math.Abs(deltaX) > 0.5 || Math.Abs(deltaY) > 0.5)
            {
                bounds.fixedOffsetX += deltaX / scale;
                bounds.fixedOffsetY += deltaY / scale;
                bounds.CalcWorldBounds();
            }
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
            if (list.Count == 0) _liveDialogs.Remove(type);
        }
        return idx;
    }

    /// <summary>
    /// Re-flow all remaining live dialogs of a type after a close. Reads
    /// the anchor + step dimensions off the first remaining dialog and
    /// the saved store entry, then runs the column layout. Returns the
    /// number of live dialogs re-laid (for diagnostics).
    /// </summary>
    private static int RelayoutType(Type dialogType, string dialogKey)
    {
        if (!_liveDialogs.TryGetValue(dialogType, out var list) || list.Count == 0)
            return 0;

        // Find the first live dialog to read scale/step dims and anchor.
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
        double scale = bounds.fixedWidth > 0
            ? bounds.OuterWidth / bounds.fixedWidth
            : Vintagestory.API.Config.RuntimeEnv.GUIScale;
        if (scale <= 0) scale = 1;

        double dialogHLogical = bounds.OuterHeight > 0 ? bounds.OuterHeight / scale : bounds.fixedHeight;
        if (dialogHLogical <= 0) dialogHLogical = DefaultStepHeight;
        double dialogWLogical = bounds.OuterWidth > 0 ? bounds.OuterWidth / scale : bounds.fixedWidth;
        if (dialogWLogical <= 0) dialogWLogical = DefaultStepWidth;

        double stepH = dialogHLogical + RowGap;
        double stepW = dialogWLogical + ColumnGap;

        double guiScale = Vintagestory.API.Config.RuntimeEnv.GUIScale > 0
            ? Vintagestory.API.Config.RuntimeEnv.GUIScale
            : 1.0;
        double frameHeightDevice = firstComposer.Api != null
            ? firstComposer.Api.Render.FrameHeight
            : DefaultStepHeight * 4 * guiScale;
        double screenHLogical = frameHeightDevice / guiScale;

        // Anchor: prefer the saved entry (source of truth — the slot-0
        // close just wrote it). Fall back to the first live dialog's
        // current position minus its applied offset.
        double anchorAbsX, anchorAbsY;
        var entry = firstName != null ? _store?.Get(dialogKey, firstName) : null;
        if (entry != null)
        {
            anchorAbsX = entry.FixedX * scale;
            anchorAbsY = entry.FixedY * scale;
        }
        else
        {
            double appliedDx = 0, appliedDy = 0;
            if (_appliedOffset.TryGetValue(first, out var a)) { appliedDx = a.DxLogical; appliedDy = a.DyLogical; }
            anchorAbsX = bounds.absX - appliedDx * scale;
            anchorAbsY = bounds.absY - appliedDy * scale;
        }

        ApplyColumnLayout(dialogType, anchorAbsX, anchorAbsY,
                          guiScale, stepH, stepW, dialogHLogical, screenHLogical, null);
        return list.Count;
    }

    /// <summary>
    /// Re-lay-out every live spawn-style dialog of the given type into a
    /// WoW-bag-style column: slot 0 at the anchor, each subsequent slot
    /// directly below, the whole column shifting upward when it would
    /// overflow the bottom edge, and wrapping to a new column (in the
    /// configured direction) only once a column is full. Capacity per
    /// column is <c>floor((screenH − dialogH) / stepH) + 1</c> — the
    /// most slots that fit in the screen height, independent of where
    /// the anchor sits (the anchor only determines how much shift the
    /// column needs).
    ///
    /// Each dialog's target offset is computed from its index, and only
    /// the delta from its currently-applied offset (tracked in
    /// <see cref="_appliedOffset"/>) is applied — so repeated calls as
    /// dialogs open and close never accumulate error.
    ///
    /// Returns the placement computed for <paramref name="dialogOfInterest"/>
    /// (for diagnostics), or default if it isn't in the list.
    /// </summary>
    private static CascadePlacement ApplyColumnLayout(
        Type dialogType, double anchorAbsX, double anchorAbsY, double scale,
        double stepH, double stepW, double dialogHLogical, double screenHLogical,
        GuiDialog? dialogOfInterest)
    {
        var result = default(CascadePlacement);
        if (!_liveDialogs.TryGetValue(dialogType, out var list)) return result;

        list.RemoveAll(wr => !wr.TryGetTarget(out _));
        int total = list.Count;
        if (total == 0) return result;

        int capacity      = Math.Max(1, (int)Math.Floor((screenHLogical - dialogHLogical) / stepH) + 1);
        int directionSign = _wrapDirection == CascadeWrapDirection.Right ? 1 : -1;

        double anchorXLogical = anchorAbsX / scale;
        double anchorYLogical = anchorAbsY / scale;

        for (int idx = 0; idx < total; idx++)
        {
            if (!list[idx].TryGetTarget(out var dialog) || dialog.Composers == null) continue;

            int columnNumber     = idx / capacity;
            int positionInColumn = idx % capacity;
            int slotsInColumn    = Math.Min(capacity, total - columnNumber * capacity);

            // Shift this column up just enough that its bottom slot fits
            // on screen. Clamp so slot 0 never crosses the top edge — it
            // can't need to, since slotsInColumn <= capacity guarantees
            // the column fits in the screen height.
            double bottomNoShift = anchorYLogical + (slotsInColumn - 1) * stepH + dialogHLogical;
            double shift         = Math.Max(0, bottomNoShift - screenHLogical);
            shift                = Math.Min(shift, anchorYLogical);

            double desiredDx = directionSign * columnNumber * stepW;
            double desiredDy = positionInColumn * stepH - shift;

            if (!_appliedOffset.TryGetValue(dialog, out var applied))
            {
                applied = new AppliedOffset();
                _appliedOffset.Add(dialog, applied);
            }

            double deltaX = desiredDx - applied.DxLogical;
            double deltaY = desiredDy - applied.DyLogical;
            if (Math.Abs(deltaX) > 0.001 || Math.Abs(deltaY) > 0.001)
            {
                foreach (var kv in dialog.Composers)
                {
                    var composer = kv.Value;
                    if (composer?.Bounds == null) continue;
                    composer.Bounds.fixedOffsetX += deltaX;
                    composer.Bounds.fixedOffsetY += deltaY;
                    composer.Bounds.CalcWorldBounds();
                }
                applied.DxLogical = desiredDx;
                applied.DyLogical = desiredDy;
            }

            if (dialogOfInterest != null && ReferenceEquals(dialog, dialogOfInterest))
            {
                result = new CascadePlacement(columnNumber, positionInColumn,
                                              desiredDx, desiredDy, shift, capacity, slotsInColumn);
            }
        }

        return result;
    }

    public static void Dispose()
    {
        _diagCount      = 0;
        _store          = null;
        _capi           = null;
        _wrapDirection  = CascadeWrapDirection.Left;
        _liveDialogs.Clear();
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
