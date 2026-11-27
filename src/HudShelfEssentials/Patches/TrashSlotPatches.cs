using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using HudShelf.Essentials.Bridge;
using HudShelf.Essentials.Util;
using Vintagestory.API.Client;

namespace HudShelf.Essentials.Patches;

/// <summary>
/// Bridges the third-party <c>RedSpecsTrashSlot.src.TrashSlotGui</c> HUD
/// element into HudShelf so its trash slot can be dragged and remembered.
///
/// Optional / third-party: everything is reflection-only against the FQN, so
/// when the mod is absent <see cref="TryApply"/> logs one line and returns.
///
/// Why we DON'T mutate the trash mod's bounds
/// ==========================================
///
/// The trash mod composes its root bounds as
/// <c>mHotbarComposer.Bounds.RightCopy(30.0)</c> (hotbar-sized) with a shaded
/// BG (<c>ElementBounds.Fill</c> + <c>FitToChildren</c>) wrapping a slot that
/// is pushed 30 logical px down. An earlier build tried to "normalize" those
/// bounds (zero the slot offset, shrink the outer). Numerically it worked, but
/// resizing a <c>Fill</c> parent while the child is <c>FitToChildren</c> threw
/// the BG off its anchor: the widget rendered ~one widget-size away from its
/// own bounds (the "squished from the top" look) and the edit outline no
/// longer sat on the widget. Lesson: leave the trash mod's layout untouched.
///
/// How this works instead
/// ======================
///
/// We never touch the trash mod's bounds. The slot grid is the one stable,
/// correctly-rendered element, so we:
///   * report a SYNTHESIZED square outline centered on the slot grid, sized to
///     the visible widget plus a small gap (<see cref="ComputeOutline"/>), and
///   * position by targeting the SLOT (move the outer so the slot lands at the
///     outline's centered target). The outer's size is irrelevant to this; we
///     only use the constant slot-within-outer delta.
///
/// This is the configuration that rendered correctly and gave a good outline.
/// The post-recompose DIAG line logs the outline center vs the ACTUAL slot
/// center so we can verify the widget really lands centered in the outline
/// (if those diverge, HudShelf's drag and the visible widget will too).
///
/// Notes
/// =====
///   * <c>ComposeGui</c> (singular) runs ONCE from the trash mod's
///     <c>ClientLevelFinalize</c> — we register/apply lazily from the
///     <c>OnRenderGUI</c> override (guarded to once) and re-apply on drag.
///   * The trashcan icon is hand-rendered at the slot's absX/absY; a full
///     <c>Composed = false; Compose()</c> cascades world bounds so it follows.
///   * Composer lives at <c>Composers["trashslot"]</c>; SingleComposer is null,
///     so drag clicks register via the generic fallback in HudShelfPatches.
/// </summary>
internal static class TrashSlotPatches
{
    private const string TrashSlotTypeName = "RedSpecsTrashSlot.src.TrashSlotGui";
    private const string ComposerKey       = "trashslot";
    private const string SlotGridKey        = "trashslotgrid";

    // Visible breathing room (logical px, scaled) beyond the widget on each
    // side, so the outline sits just outside the opaque frame. Cosmetic.
    private const double OutlineGapLogical = 6.0;

    private static ShelfBridge? _bridge;

    // Docking: when true, hotbar moves are applied to the trash slot too.
    private static bool _followHotbar;

    // The trash slot's HudShelf handle, for FollowHotbar. Cleared on Dispose.
    private static object? _handle;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<HudElement, object> _handles = new();

    private static bool _warnedNoComposer;
    private static bool _warnedNoSlot;
    private static bool _composersDumped;

    private const int  DiagLimit = 6;
    private static int _diagCount;

    public static void Configure(ShelfBridge bridge, bool followHotbar)
    {
        _bridge = bridge;
        _followHotbar = followHotbar;
    }

    /// <summary>
    /// Called by <see cref="HotbarPatches"/> when the vanilla hotbar moves.
    /// Moves the trash slot by the same screen-pixel delta so it stays
    /// docked. Goes through HudShelf, so the new position is clamped,
    /// saved, and re-applied like a drag.
    /// </summary>
    internal static void FollowHotbar(double dx, double dy)
    {
        if (!_followHotbar || _bridge is null || _handle is null) return;
        if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5) return;

        if (!_bridge.TryMoveBy(_handle, dx, dy))
        {
            // Older HudShelf: disable rather than retry every move.
            _followHotbar = false;
        }
    }

    public static bool TryApply(Harmony harmony)
    {
        var trashType = ResolveTrashSlotType();
        if (trashType == null)
        {
            PatchLogger.Info(
                $"RedSpecsTrashSlot not detected ('{TrashSlotTypeName}' unresolved) — " +
                "trash slot will not be draggable. This is normal if the mod isn't installed.");
            return false;
        }

        PatchLogger.Info($"Resolved trash-slot type: {trashType.FullName}");

        var composeMethod = trashType.GetMethod(
            "ComposeGui",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null, types: Type.EmptyTypes, modifiers: null);

        var renderMethod = trashType.GetMethod(
            "OnRenderGUI",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
            binder: null, types: new[] { typeof(float) }, modifiers: null);

        if (renderMethod == null)
        {
            PatchLogger.Info(
                $"'{trashType.Name}': OnRenderGUI(float) not found — trash slot patch inactive. " +
                $"(ComposeGui found={composeMethod != null}).");
            return false;
        }

        var self = typeof(TrashSlotPatches);
        if (composeMethod != null)
            harmony.Patch(composeMethod, postfix: new HarmonyMethod(self, nameof(ComposeGui_Postfix)));
        harmony.Patch(renderMethod, prefix: new HarmonyMethod(self, nameof(OnRenderGUI_Prefix)));
        return true;
    }

    public static void ComposeGui_Postfix(HudElement __instance)
    {
        if (_bridge is not { IsAvailable: true }) return;
        try
        {
            DumpComposerKeysOnce(__instance);
            var composer = GetComposer(__instance);
            if (composer == null)
            {
                if (!_warnedNoComposer)
                {
                    _warnedNoComposer = true;
                    PatchLogger.Info(
                        $"TrashSlot ComposeGui_Postfix: Composers['{ComposerKey}'] missing " +
                        $"(slot may compose later). Available keys: [{SafeKeys(__instance)}].");
                }
                return;
            }
            if (EnsureRegistered(__instance, composer) &&
                _handles.TryGetValue(__instance, out var handle))
                ApplyAndRecompose(composer, handle, callsite: "compose-postfix");
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(ComposeGui_Postfix), ex); }
    }

    public static void OnRenderGUI_Prefix(HudElement __instance)
    {
        if (_bridge is not { IsAvailable: true }) return;
        if (_handles.TryGetValue(__instance, out _)) return;
        try
        {
            var composer = GetComposer(__instance);
            if (composer == null) return;
            if (EnsureRegistered(__instance, composer) &&
                _handles.TryGetValue(__instance, out var handle))
                ApplyAndRecompose(composer, handle, callsite: "render-prefix");
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(OnRenderGUI_Prefix), ex); }
    }

    private static bool EnsureRegistered(HudElement hud, GuiComposer composer)
    {
        if (_handles.TryGetValue(hud, out _)) return true;
        if (_bridge is null) return false;

        double screenW = composer.Api.Render.FrameWidth;
        double screenH = composer.Api.Render.FrameHeight;

        double outlineX, outlineY, side;

        var slot = ResolveSlot(composer);
        if (slot != null)
        {
            var (s, mx, my) = ComputeOutline(slot);
            side     = s;
            outlineX = slot.renderX - mx;
            outlineY = slot.renderY - my;
        }
        else
        {
            if (!_warnedNoSlot)
            {
                _warnedNoSlot = true;
                PatchLogger.Info(
                    $"TrashSlot EnsureRegistered: slot grid unavailable via GetSlotGrid('{SlotGridKey}') — " +
                    "falling back to root composer bounds; outline may span the full hotbar width.");
            }
            var b = composer.Bounds;
            side     = Math.Max(b.OuterWidth, b.OuterHeight);
            outlineX = b.renderX;
            outlineY = b.renderY;
        }

        // BottomCenter inverse so a fresh user keeps the widget where it is.
        double defaultOffsetX = outlineX - screenW / 2.0 + side / 2.0;
        double defaultOffsetY = outlineY - screenH       + side;

        var handle = _bridge.Register(
            id:               IntegrationHudIds.TrashSlot,
            dialog:           hud,
            defaultOffsetX:   defaultOffsetX,
            defaultOffsetY:   defaultOffsetY,
            getBounds:        () =>
            {
                var c = GetComposer(hud);
                if (c == null) return (0, 0);
                var s = ResolveSlot(c);
                if (s == null) return (c.Bounds.OuterWidth, c.Bounds.OuterHeight);
                var (sd, _, _) = ComputeOutline(s);
                return (sd, sd);
            },
            onPositionChanged: _ => ReapplyPosition(hud),
            defaultAnchorName: "BottomCenter");

        if (handle == null) return false;
        _handles.Add(hud, handle);
        _handle = handle;
        PatchLogger.Info(
            $"Registered trash slot (id={IntegrationHudIds.TrashSlot}, " +
            $"outline side={side:0.0}, default offsets=({defaultOffsetX:0.0},{defaultOffsetY:0.0})).");
        return true;
    }

    private static void ReapplyPosition(HudElement hud)
    {
        try
        {
            if (_bridge is null) return;
            if (!_handles.TryGetValue(hud, out var handle)) return;
            var composer = GetComposer(hud);
            if (composer == null) return;
            ApplyAndRecompose(composer, handle, callsite: "reapply");
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(ReapplyPosition), ex); }
    }

    /// <summary>The slot grid bounds — the stable, correctly-rendered element.</summary>
    private static ElementBounds? ResolveSlot(GuiComposer composer)
    {
        try { return composer.GetSlotGrid(SlotGridKey)?.Bounds; }
        catch { return null; }
    }

    /// <summary>
    /// Synthesize the square outline wrapping the visible widget, centered on
    /// the slot grid. Returns (side, mx, my) device px: side = the square's
    /// side, (mx,my) = the slot's inset within it (outline.TL = slot.TL − (mx,my)).
    /// Uses the BG's stable WIDTH to reach the frame edge, never its unstable
    /// (headroom-inflated) height; the gap nudges the outline just outside the
    /// opaque frame so it's visible in edit mode.
    /// </summary>
    private static (double side, double mx, double my) ComputeOutline(ElementBounds slot)
    {
        double scale = slot.fixedWidth > 0 ? slot.OuterWidth / slot.fixedWidth : 1.0;
        if (scale <= 0) scale = 1.0;

        double gap = OutlineGapLogical * scale;

        double frameSpan = slot.OuterWidth;
        var bg = slot.ParentBounds;
        if (bg != null && bg.OuterWidth > frameSpan) frameSpan = bg.OuterWidth;

        double side = Math.Max(frameSpan, Math.Max(slot.OuterWidth, slot.OuterHeight)) + 2.0 * gap;

        double mx = (side - slot.OuterWidth)  / 2.0;
        double my = (side - slot.OuterHeight) / 2.0;
        return (side, mx, my);
    }

    /// <summary>
    /// Move the (untouched) outer composer so the slot lands centered in the
    /// outline at HudShelf's target, then full-recompose. We target the SLOT,
    /// not the outer, because the outer is hotbar-sized; we only use the
    /// constant slot-within-outer delta. Logs outline-center vs ACTUAL
    /// post-recompose slot-center to verify alignment.
    /// </summary>
    private static void ApplyAndRecompose(GuiComposer composer, object handle, string callsite)
    {
        if (_bridge is null) return;

        var outer = composer.Bounds;
        var slot  = ResolveSlot(composer);

        if (slot == null)
        {
            _bridge.ApplyCurrentPosition(handle, outer);
            composer.Composed = false;
            composer.Compose();
            return;
        }

        var (side, mx, my) = ComputeOutline(slot);

        if (!_bridge.TryComputeAbsoluteTarget(handle, side, side,
                                              out var outlineTargetX, out var outlineTargetY))
        {
            return;
        }

        double slotTargetX = outlineTargetX + mx;
        double slotTargetY = outlineTargetY + my;

        double deltaX = slot.renderX - outer.renderX;
        double deltaY = slot.renderY - outer.renderY;

        double outerTargetX = slotTargetX - deltaX;
        double outerTargetY = slotTargetY - deltaY;

        double scale = outer.fixedWidth > 0 ? outer.OuterWidth / outer.fixedWidth : 1.0;
        if (scale <= 0) scale = 1.0;

        outer.Alignment    = EnumDialogArea.None;
        outer.fixedOffsetX = 0;
        outer.fixedOffsetY = 0;
        outer.fixedX       = (outerTargetX - outer.absMarginX) / scale;
        outer.fixedY       = (outerTargetY - outer.absMarginY) / scale;
        outer.CalcWorldBounds();

        composer.Composed = false;
        composer.Compose();

        if (_diagCount < DiagLimit)
        {
            _diagCount++;
            // Alignment check: where the outline center is vs where the slot
            // center actually rendered. Should be ~(0,0) if the widget sits
            // centered in the outline (so HudShelf's outline == the widget).
            double outlineCx = outlineTargetX + side / 2.0;
            double outlineCy = outlineTargetY + side / 2.0;
            double slotCx    = slot.renderX + slot.OuterWidth  / 2.0;
            double slotCy    = slot.renderY + slot.OuterHeight / 2.0;
            PatchLogger.Info(
                $"DIAG trashslot {callsite} #{_diagCount}: side={side:0.0} inset=({mx:0.0},{my:0.0}) " +
                $"outlineTL=({outlineTargetX:0},{outlineTargetY:0}) " +
                $"slotTL=({slot.renderX:0},{slot.renderY:0}) " +
                $"centerErr=({slotCx - outlineCx:0.0},{slotCy - outlineCy:0.0}) " +
                $"[~0 means widget centered in outline].");
        }
    }

    private static GuiComposer? GetComposer(HudElement hud)
    {
        var sc = hud.SingleComposer;
        if (sc != null) return sc;
        try { return hud.Composers?[ComposerKey]; }
        catch { return null; }
    }

    private static void DumpComposerKeysOnce(HudElement hud)
    {
        if (_composersDumped) return;
        _composersDumped = true;
        try
        {
            PatchLogger.Info(
                $"TrashSlot Composers keys: [{SafeKeys(hud)}]. " +
                $"SingleComposer={(hud.SingleComposer is null ? "null" : "ok")}.");
        }
        catch (Exception ex) { PatchLogger.Warn("DumpComposerKeysOnce", ex); }
    }

    private static string SafeKeys(HudElement hud)
    {
        try { return string.Join(", ", hud.Composers.Select(kvp => kvp.Key)); }
        catch { return "<unreadable>"; }
    }

    private static Type? ResolveTrashSlotType()
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var t = asm.GetType(TrashSlotTypeName, throwOnError: false);
            if (t != null) return t;
        }
        return null;
    }

    public static void Dispose()
    {
        try { _handles.Clear(); } catch { /* best-effort cleanup */ }
        _bridge           = null;
        _handle           = null;
        _followHotbar     = false;
        _warnedNoComposer = false;
        _warnedNoSlot     = false;
        _composersDumped  = false;
        _diagCount        = 0;
    }
}
