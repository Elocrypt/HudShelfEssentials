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
/// </summary>
/// <remarks>
/// <para>
/// <b>Composer access.</b> <c>SingleComposer</c> is hardcoded on
/// <c>GuiDialog</c> as <c>get => Composers["single"]; set => Composers["single"] = value;</c>.
/// <c>HudHotbar</c> stores its composer at <c>Composers["hotbar"]</c>,
/// so <c>SingleComposer</c> returns null. We reach the composer
/// directly via the indexer. HudShelf's <c>HitTester</c> is patched
/// separately in <see cref="HudShelfPatches"/> with an anchor+offset
/// fallback for the same reason.
/// </para>
/// <para>
/// <b>Outline-aligned positioning.</b> The hotbar composes its outer
/// at <c>dialogBounds.FlatCopy().FixedGrow(0, 20)</c>, making the
/// outer 20 logical px taller than the inner dialogBounds. The inner
/// is then <c>CenterBottom</c>-aligned within outer (with its own
/// <c>(0, 5)</c> alignment offset), so inner.TL ends up roughly 22.5
/// physical px below outer.TL at the standard 1.5× GUI scale. If we
/// reported outer size to HudShelf and targeted outer.TL with the
/// applied position, the outline would extend 22.5 px above the
/// visible slots and feel off when dragging.
/// </para>
/// <para>
/// Fix: report inner size in <c>GetBounds</c> so the outline matches
/// the rendered slot grid, and target inner.TL with the applied
/// position:
/// </para>
/// <code>
///   outer.TL = innerTarget − (inner.TL − outer.TL)
/// </code>
/// <para>
/// The <c>(inner.TL − outer.TL)</c> delta is determined entirely by
/// the composer's static layout (FixedGrow + alignment), so it stays
/// constant across drags but scales with the GUI-scale setting — we
/// re-read it every apply rather than caching.
/// </para>
/// <para>
/// <b>Recomposing during drag.</b> <see cref="ReapplyPosition"/> does
/// not re-invoke vanilla <c>ComposeGuis</c> — that would dispose the
/// existing composer and build fresh elements at default state. The
/// in-place apply path is the same as the initial postfix; we
/// <c>composer.Compose()</c> on the existing composer so its baked
/// dialog background re-renders at the new position.
/// </para>
/// </remarks>
internal static class HotbarPatches
{
    private const string ComposerKey = "hotbar";

    private static ShelfBridge? _bridge;
    private static MethodInfo?  _composeGuisMethod;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<HudElement, object>
        _handles = new();

    private static bool _warnedNoComposer;
    private static bool _composersDumped;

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
                ApplyAndRecompose(composer, handle);
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(ComposeGuis_Postfix), ex); }
    }

    public static void OnRenderGUI_Prefix(HudElement __instance)
    {
        // Late-registration safety net for the case where ComposeGuis
        // ran before our bridge was ready (rare but possible — e.g.
        // mod-load ordering races on first world join).
        if (_bridge is not { IsAvailable: true }) return;
        if (_handles.TryGetValue(__instance, out _)) return;

        try
        {
            var composer = GetComposer(__instance);
            if (composer == null) return;
            if (EnsureRegistered(__instance, composer) &&
                _handles.TryGetValue(__instance, out var handle))
                ApplyAndRecompose(composer, handle);
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(OnRenderGUI_Prefix), ex); }
    }

    private static bool EnsureRegistered(HudElement hud, GuiComposer composer)
    {
        if (_handles.TryGetValue(hud, out _)) return true;
        if (_bridge is null) return false;

        // Capture vanilla pixel position of the INNER dialogBounds.
        // ComposeGuis just ran, so inner.renderX/Y is at its vanilla
        // anchor — we convert that to HudShelf's
        // (BottomCenter, offsetX, offsetY) form so a fresh user with
        // no saved position lands the hotbar at vanilla.
        var inner = ResolveInner(composer);
        double defaultOffsetX = 0.0;
        double defaultOffsetY = 0.0;

        if (inner != null)
        {
            double screenW = composer.Api.Render.FrameWidth;
            double screenH = composer.Api.Render.FrameHeight;
            double innerW  = inner.OuterWidth;
            double innerH  = inner.OuterHeight;
            defaultOffsetX = inner.renderX - screenW / 2.0 + innerW / 2.0;
            defaultOffsetY = inner.renderY - screenH       + innerH;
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
            // Report INNER size (the slot grid's parent dialogBounds) so
            // the outline matches visible content. Fall back to outer if
            // inner can't be recovered yet (e.g. an unexpected compose
            // state) so HudShelf still gets a non-zero size.
            getBounds:        () =>
            {
                var c = GetComposer(hud);
                if (c == null) return (0, 0);
                var i = ResolveInner(c);
                if (i != null) return (i.OuterWidth, i.OuterHeight);
                return (c.Bounds.OuterWidth, c.Bounds.OuterHeight);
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
    /// level up from the hotbar slot grid's bounds. Vanilla wires the
    /// slot grid as a direct child of the dialogBounds via
    /// BeginChildElements, so the slot grid's ParentBounds is the inner.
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
            ApplyAndRecompose(composer, handle);
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(ReapplyPosition), ex); }
    }

    /// <summary>
    /// Applies HudShelf's position so that the inner dialogBounds (and
    /// its visible slot grid) lands at the target screen pixel. Outer
    /// composer.Bounds is set to <c>innerTarget − (inner.TL − outer.TL)</c>
    /// so the cascade through CalcWorldBounds deposits inner exactly
    /// where HudShelf wants.
    /// </summary>
    private static void ApplyAndRecompose(GuiComposer composer, object handle)
    {
        if (_bridge is null) return;

        var outer = composer.Bounds;
        var inner = ResolveInner(composer);

        if (inner == null)
        {
            // Degraded path: no inner means we can't outline-align. Fall
            // back to outer-targeted apply — the visible content will be
            // roughly 22.5 px below the outline.
            _bridge.ApplyCurrentPosition(handle, outer);
            composer.Composed = false;
            composer.Compose();
            return;
        }

        if (!_bridge.TryComputeAbsoluteTarget(handle, inner.OuterWidth, inner.OuterHeight,
                                              out var innerTargetX, out var innerTargetY))
        {
            return;
        }

        // The inner-vs-outer pixel delta is set by composer's static
        // layout (FixedGrow + alignment). Read fresh because it scales
        // with GUI scale, but it's invariant under outer's position — we
        // read it BEFORE moving outer.
        double deltaX = inner.renderX - outer.renderX;
        double deltaY = inner.renderY - outer.renderY;

        double outerTargetX = innerTargetX - deltaX;
        double outerTargetY = innerTargetY - deltaY;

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
        // children. The hotbar's outer has a baked dialog background
        // that needs to re-render at the new position — CalcWorldBounds
        // alone (the lighter-weight per-bar pattern from
        // StatbarPatches) is not sufficient because of those static
        // surfaces.
        composer.Composed = false;
        composer.Compose();
    }

    /// <summary>
    /// Returns the hotbar's actual composer. SingleComposer is
    /// hardcoded to <c>Composers["single"]</c> and will always be null
    /// for HudHotbar.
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
            PatchLogger.Info(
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
}
