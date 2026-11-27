using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using HudShelf.Essentials.Bridge;
using HudShelf.Essentials.Util;
using Vintagestory.API.Client;

namespace HudShelf.Essentials.Patches;

/// <summary>
/// Bridges <c>HudHotbar</c> (Vintagestory.Client.NoObf) into HudShelf.
///
/// IMPORTANT — <c>SingleComposer</c> is hardcoded in <c>GuiDialog</c>:
///
///   <code>
///   public GuiComposer SingleComposer
///   {
///       get { return Composers["single"]; }
///       set { Composers["single"] = value; }
///   }
///   </code>
///
///   <c>HudHotbar</c> stores its composer at <c>Composers["hotbar"]</c>, so
///   <c>SingleComposer</c> returns null. We reach the composer directly
///   via <c>Composers[ComposerKey]</c>. HudShelf's <c>HitTester</c> is
///   patched separately in <see cref="HudShelfPatches"/> with an
///   anchor+offset fallback for the same reason.
///
/// Outline-aligned positioning (m15b)
/// ==================================
///
/// The hotbar composes its outer at <c>dialogBounds.FlatCopy().FixedGrow(0, 20)</c>,
/// making the outer 20 logical px taller than the inner dialogBounds.
/// Inner is then <c>CenterBottom</c>-aligned within outer (with the inner's
/// own <c>(0, 5)</c> alignment offset), so inner.TL ends up
/// <em>22.5 physical px below</em> outer.TL at the standard 1.5× GUI
/// scale. If we set <c>GetBounds = outer.OuterSize</c> and apply
/// HudShelf's target to outer.TL — as we did pre-m15b — the outline
/// extends 22.5 px above the visible slots and feels off when dragging.
///
/// Fix: report inner size in <c>GetBounds</c> (so the outline matches the
/// rendered slot grid) and target inner.TL with the applied position:
///
///   <c>outer.TL = innerTarget − (inner.TL − outer.TL)</c>
///
/// The <c>(inner.TL − outer.TL)</c> delta is determined entirely by the
/// composer's static layout (FixedGrow + alignment), so it stays constant
/// across drags but scales with the GUI-scale setting — we re-read it
/// every apply rather than caching.
///
/// Recomposing during drag
/// =======================
///
/// <see cref="ReapplyPosition"/> does NOT re-invoke vanilla
/// <c>ComposeGuis</c> — which would dispose the existing composer and
/// build fresh elements at default state. Same in-place apply path as the
/// initial postfix. This matters more for the statbar (preserves bar
/// values) but we use the consistent approach here too.
///
/// Open follow-ups (intentionally NOT addressed in this version): none
/// remaining for the hotbar.
/// </summary>
internal static class HotbarPatches
{
    private const string ComposerKey = "hotbar";

    private static ShelfBridge? _bridge;
    private static MethodInfo?  _composeGuisMethod;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<HudElement, object>
        _handles = new();

    private static bool _warnedNoComposer;
    private static bool _composersDumped;

    // Light diagnostic — first few applies only, so the next log can
    // confirm the new math is reaching reasonable target values.
    private const int  DiagLimit = 4;
    private static int _diagCount;

    // Last applied HudShelf position, to turn a position change into a
    // screen-pixel delta for HUDs docked to the hotbar (trash slot).
    private static string? _lastAnchorName;
    private static double  _lastNormX, _lastNormY;   // offsets / GUI scale
    private static bool    _hasLastPosition;

    public static void Configure(ShelfBridge bridge) => _bridge = bridge;

    public static bool TryApply(Harmony harmony)
    {
        var hotbarType = ResolveHotbarType();
        if (hotbarType == null)
        {
            PatchLogger.Info("Could not resolve the vanilla hotbar type.");
            return false;
        }

        PatchLogger.Info($"Resolved hotbar type: {hotbarType.FullName}");

        _composeGuisMethod = hotbarType.GetMethod(
            "ComposeGuis", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        var renderMethod = hotbarType.GetMethod(
            "OnRenderGUI", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        if (_composeGuisMethod == null || renderMethod == null)
        {
            PatchLogger.Info($"'{hotbarType.Name}': ComposeGuis or OnRenderGUI not found.");
            return false;
        }

        var self = typeof(HotbarPatches);
        harmony.Patch(_composeGuisMethod, postfix: new HarmonyMethod(self, nameof(ComposeGuis_Postfix)));
        harmony.Patch(renderMethod,       prefix:  new HarmonyMethod(self, nameof(OnRenderGUI_Prefix)));
        return true;
    }

    public static void ComposeGuis_Postfix(HudElement __instance)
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
                        $"Hotbar ComposeGuis_Postfix: Composers['{ComposerKey}'] missing. " +
                        $"Available keys: [{SafeKeys(__instance)}].");
                }
                return;
            }

            EnsureRegistered(__instance, composer);

            if (_handles.TryGetValue(__instance, out var handle))
                ApplyAndRecompose(composer, handle, callsite: "postfix");
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(ComposeGuis_Postfix), ex); }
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

        // Capture vanilla pixel position of the INNER dialogBounds. ComposeGuis
        // just ran, so inner.renderX/Y is at its vanilla anchor — we convert
        // that to HudShelf's (BottomCenter, offsetX, offsetY) form so a fresh
        // user with no saved position lands the hotbar at vanilla. Same
        // technique used in StatbarPatches.RegisterBar.
        var inner = ResolveInner(composer);
        double defaultOffsetX = 0.0;
        double defaultOffsetY = 0.0;

        if (inner != null)
        {
            double screenW  = composer.Api.Render.FrameWidth;
            double screenH  = composer.Api.Render.FrameHeight;
            double innerW   = inner.OuterWidth;
            // The outer composer (dialogBounds.FlatCopy().FixedGrow(0, 20))
            // clips its children to its own bounds. The inner is shifted down
            // by WithFixedAlignmentOffset(0, 5), so inner.bottom extends 5
            // logical px (7.5 raw at ×1.5) below outer.bottom and is clipped.
            // Effective visible height = outer.OuterHeight − delta, where
            // delta = distance from outer.TL to inner.TL (37.5 raw at ×1.5,
            // constant for this layout regardless of dialog position).
            double deltaY   = inner.renderY  - composer.Bounds.renderY;
            double visibleH = composer.Bounds.OuterHeight - deltaY;
            defaultOffsetX  = inner.renderX - screenW / 2.0 + innerW / 2.0;
            defaultOffsetY  = inner.renderY - screenH       + visibleH;
        }
        else
        {
            PatchLogger.Info(
                "Hotbar EnsureRegistered: could not resolve inner dialogBounds via " +
                "GetSlotGrid('hotbargrid').ParentBounds. Defaults will be (0,0) — " +
                "fresh users may see the hotbar shifted from vanilla.");
        }

        var handle = _bridge.Register(
            id:               VanillaHudIds.Hotbar,
            dialog:           hud,
            defaultOffsetX:   defaultOffsetX,
            defaultOffsetY:   defaultOffsetY,
            // Report the clipped visible height, not inner.OuterHeight.
            // The outer clips the inner's bottom 5 logical px, so the
            // edit-mode outline must match the actual rendered extent.
            getBounds:        () =>
            {
                var c = GetComposer(hud);
                if (c == null) return (0, 0);
                var i = ResolveInner(c);
                if (i == null) return (c.Bounds.OuterWidth, c.Bounds.OuterHeight);
                double dY = i.renderY - c.Bounds.renderY;
                double vh = c.Bounds.OuterHeight - dY;
                return (i.OuterWidth, Math.Max(0, vh));
            },
            onPositionChanged: _ => ReapplyPosition(hud));

        if (handle == null) return false;
        _handles.Add(hud, handle);
        PatchLogger.Info(
            $"Registered vanilla hotbar (id={VanillaHudIds.Hotbar}, " +
            $"vanilla offsets=({defaultOffsetX:0.0},{defaultOffsetY:0.0})).");
        return true;
    }

    /// <summary>
    /// Recovers the inner dialogBounds from the composer by climbing one
    /// level up from the hotbar slot grid's bounds. Vanilla wires the slot
    /// grid as a direct child of the dialogBounds via BeginChildElements,
    /// so the slot grid's ParentBounds IS the inner.
    /// </summary>
    private static ElementBounds? ResolveInner(GuiComposer composer)
    {
        try { return composer.GetSlotGrid("hotbargrid")?.Bounds?.ParentBounds; }
        catch { return null; }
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

    /// <summary>
    /// Apply HudShelf's position so that the INNER dialogBounds (and its
    /// visible slot grid) lands at the target screen pixel. Outer
    /// composer.Bounds is set to <c>innerTarget − (inner.TL − outer.TL)</c>
    /// so that the cascade through <c>CalcWorldBounds</c> deposits inner
    /// exactly where we want.
    /// </summary>
    private static void ApplyAndRecompose(GuiComposer composer, object handle, string callsite)
    {
        if (_bridge is null) return;

        var outer = composer.Bounds;
        var inner = ResolveInner(composer);

        if (inner == null)
        {
            // Degraded path: no inner means we can't outline-align. Fall back
            // to the pre-m15b behaviour — apply target to outer.TL. The
            // visible content will be ~22.5 px below the outline, same as
            // before this build. Log so the regression is observable.
            if (_diagCount < DiagLimit)
            {
                _diagCount++;
                PatchLogger.Debug(
                    $"DIAG hotbar {callsite} #{_diagCount}: inner unavailable, " +
                    $"falling back to outer-targeted apply.");
            }
            _bridge.ApplyCurrentPosition(handle, outer);
            composer.Composed = false;
            composer.Compose();
            TrackMovement(composer, handle, outer.OuterWidth, outer.OuterHeight);
            return;
        }

        // Diagnostic snapshot of pre-state for log verification.
        double preOuterRX = outer.renderX;
        double preOuterRY = outer.renderY;
        double preInnerRX = inner.renderX;
        double preInnerRY = inner.renderY;
        double preMargX   = outer.absMarginX;
        double preMargY   = outer.absMarginY;

        // The inner-vs-outer pixel delta is set by composer's static layout
        // (FixedGrow + alignment). Read fresh because it scales with GUI
        // scale, but it's invariant under outer's position — we read it
        // BEFORE moving outer.
        double deltaX = inner.renderX - outer.renderX;
        double deltaY = inner.renderY - outer.renderY;

        // HudShelf's target is computed for the VISIBLE height (outer.OuterHeight
        // minus delta), which is exactly what getBounds reports. Using
        // inner.OuterHeight here while getBounds reports visibleH would cause
        // drift equal to the clipped gap (5 logical px / 7.5 raw at ×1.5).

        double visibleH = outer.OuterHeight - deltaY;
        if (!_bridge.TryComputeAbsoluteTarget(handle, inner.OuterWidth, visibleH,
                                              out var innerTargetX, out var innerTargetY))
        {
            return;
        }

        // Translate inner-target back to where outer needs to sit.
        double outerTargetX = innerTargetX - deltaX;
        double outerTargetY = innerTargetY - deltaY;

        // Then it's the proven outer-bound recipe (see ShelfBridge remarks).
        double scale = outer.fixedWidth > 0
            ? outer.OuterWidth / outer.fixedWidth
            : 1.0;
        if (scale <= 0) scale = 1.0;

        outer.Alignment    = EnumDialogArea.None;
        outer.fixedOffsetX = 0;
        outer.fixedOffsetY = 0;
        outer.fixedX       = (outerTargetX - outer.absMarginX) / scale;
        outer.fixedY       = (outerTargetY - outer.absMarginY) / scale;
        outer.CalcWorldBounds();

        // Force a full Compose pass so the cascade runs through all
        // children. The hotbar's outer has a baked dialog BG that needs to
        // re-render at the new position — bar.Bounds.CalcWorldBounds() alone
        // (the lighter-weight per-bar pattern from StatbarPatches) is not
        // sufficient here because of those static surfaces.
        composer.Composed = false;
        composer.Compose();

        TrackMovement(composer, handle, inner.OuterWidth, visibleH);

        if (_diagCount < DiagLimit)
        {
            _diagCount++;
            PatchLogger.Debug(
                $"DIAG hotbar {callsite} #{_diagCount}: " +
                $"innerTarget=({innerTargetX:0},{innerTargetY:0}) " +
                $"delta=({deltaX:0.0},{deltaY:0.0}) " +
                $"outerTarget=({outerTargetX:0},{outerTargetY:0}) " +
                $"preOuterR=({preOuterRX:0},{preOuterRY:0}) preInnerR=({preInnerRX:0},{preInnerRY:0}) " +
                $"absMargin=({preMargX:0.0},{preMargY:0.0}) " +
                $"postOuterR=({outer.renderX:0},{outer.renderY:0}) " +
                $"postInnerR=({inner.renderX:0},{inner.renderY:0})");
        }
    }

    /// <summary>
    /// Compare the hotbar's HudShelf position with the last one applied
    /// and pass the screen-pixel movement on to docked HUDs.
    /// </summary>
    /// <remarks>
    /// Offsets are kept divided by the GUI scale, so a scale change (which
    /// HudShelf applies to every HUD, the trash slot included) never reads
    /// as a hotbar move, whichever order the recompose and the conversion
    /// arrive in. Both positions are resolved at the current screen size,
    /// so a window resize isn't mistaken for a move either.
    /// </remarks>
    private static void TrackMovement(GuiComposer composer, object handle, double hudW, double hudH)
    {
        if (_bridge is null) return;
        if (!_bridge.TryReadPosition(handle, out var name, out var x, out var y)) return;

        double guiScale = Vintagestory.API.Config.RuntimeEnv.GUIScale;
        if (guiScale <= 0) guiScale = 1;
        double normX = x / guiScale;
        double normY = y / guiScale;

        if (_hasLastPosition &&
            (name != _lastAnchorName ||
             Math.Abs(normX - _lastNormX) > 0.01 ||
             Math.Abs(normY - _lastNormY) > 0.01))
        {
            double screenW = composer.Api.Render.FrameWidth;
            double screenH = composer.Api.Render.FrameHeight;
            var (oldX, oldY) = ShelfBridge.TopLeft(
                _lastAnchorName, _lastNormX * guiScale, _lastNormY * guiScale, hudW, hudH, screenW, screenH);
            var (newX, newY) = ShelfBridge.TopLeft(name, x, y, hudW, hudH, screenW, screenH);
            TrashSlotPatches.FollowHotbar(newX - oldX, newY - oldY);
        }

        _lastAnchorName  = name;
        _lastNormX       = normX;
        _lastNormY       = normY;
        _hasLastPosition = true;
    }

    /// <summary>
    /// Returns the hotbar's actual composer. <c>SingleComposer</c> is hardcoded
    /// to <c>Composers["single"]</c> and will always be null for HudHotbar.
    /// </summary>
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
            PatchLogger.Debug(
                $"Hotbar Composers keys: [{SafeKeys(hud)}]. " +
                $"SingleComposer={(hud.SingleComposer is null ? "null" : "ok")}.");
        }
        catch (Exception ex) { PatchLogger.Warn("DumpComposerKeysOnce", ex); }
    }

    private static string SafeKeys(HudElement hud)
    {
        try { return string.Join(", ", hud.Composers.Select(kvp => kvp.Key)); }
        catch { return "<unreadable>"; }
    }

    private static Type? ResolveHotbarType()
    {
        string[] candidates =
        [
            "Vintagestory.Client.NoObf.HudHotbar",
            "Vintagestory.Client.NoObf.HudElementHotbar",
            "Vintagestory.Client.NoObf.GuiDialogHotbar",
        ];

        foreach (var fqn in candidates)
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType(fqn, throwOnError: false);
                if (t != null) return t;
            }
        return null;
    }

    /// <summary>
    /// Release static state on unload. Without this the previous world's
    /// bridge (and through it the client API and world) stayed reachable
    /// after leaving a world until the next world started.
    /// </summary>
    public static void Dispose()
    {
        try { _handles.Clear(); } catch { /* best-effort cleanup */ }
        _bridge           = null;
        _composeGuisMethod = null;
        _warnedNoComposer = false;
        _composersDumped  = false;
        _diagCount        = 0;
        _lastAnchorName   = null;
        _hasLastPosition  = false;
    }
}
