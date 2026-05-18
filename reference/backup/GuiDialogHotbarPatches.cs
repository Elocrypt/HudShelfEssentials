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
/// Positioning
/// ===========
///
/// Applied via <see cref="ShelfBridge.ApplyCurrentPosition"/>, which writes
/// <c>bounds.fixedX</c> / <c>bounds.fixedY</c> (the actual position inputs)
/// adjusted for the bound's parent-anchored <c>absMargin</c>. See the long
/// comment block in ShelfBridge for why this is the right approach instead
/// of the previously-attempted <c>absFixedX</c> / <c>absFixedY</c> writes
/// (those were silently overwritten by <c>CalcWorldBounds</c>).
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
/// Open follow-ups (intentionally NOT addressed in this version):
///
///   * Outline-vs-content alignment: GetBounds reports outer FlatCopy size
///     (1275×150 physical) but the rendered content (inner dialogBounds)
///     sits 22.5 physical px below the outer top. Drag-drop precision is
///     off by that amount. Fix candidate: GetBounds returns inner size,
///     and the apply target shifts by the inner-inside-outer delta.
///   * Separable statbars: <c>HudStatbar</c> composes health/oxygen/
///     saturation as siblings inside one composer; splitting them into
///     three independently-draggable HUDs is a bigger refactor.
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

        var handle = _bridge.Register(
            id: VanillaHudIds.Hotbar,
            dialog: hud,
            defaultOffsetX: 0.0,
            defaultOffsetY: 0.0,
            // Report OUTER size (the wrapper's physical dimensions).
            // Outline will be sized to the outer FlatCopy — slightly larger
            // than the visible inner content, but the position math is
            // consistent. Outline-vs-content alignment is a deliberate
            // follow-up issue.
            getBounds: () =>
            {
                var c = GetComposer(hud);
                return (c?.Bounds.OuterWidth ?? 0, c?.Bounds.OuterHeight ?? 0);
            },
            onPositionChanged: _ => ReapplyPosition(hud));

        if (handle == null) return false;
        _handles.Add(hud, handle);
        PatchLogger.Info($"Registered vanilla hotbar (id={VanillaHudIds.Hotbar}).");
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

    /// <summary>
    /// Apply HudShelf's position to <c>composer.Bounds</c> (the outer
    /// FlatCopy), then force a re-layout so the inner dialogBounds and
    /// its children move with it via the <c>CalcWorldBounds</c> chain.
    /// </summary>
    private static void ApplyAndRecompose(GuiComposer composer, object handle, string callsite)
    {
        if (_bridge is null) return;
        var bounds = composer.Bounds;

        // Diagnostic snapshot of pre-state for log verification.
        double preAbsX  = bounds.absX;
        double preAbsY  = bounds.absY;
        double preMargX = bounds.absMarginX;
        double preMargY = bounds.absMarginY;

        bool applied = _bridge.ApplyCurrentPosition(handle, bounds);

        // Force a full Compose pass: setting Composed=false mirrors the
        // pattern in GuiComposerManager.RecomposeAllDialogs and ensures
        // the layout cascade runs through all children. The parent-chain
        // CalcWorldBounds invocation alone may not be enough to refresh
        // Cairo-baked surfaces (dialog BG, etc).
        composer.Composed = false;
        composer.Compose();

        if (_diagCount < DiagLimit)
        {
            _diagCount++;
            PatchLogger.Info(
                $"DIAG hotbar {callsite} #{_diagCount}: applied={applied} " +
                $"pre absX/Y=({preAbsX:0},{preAbsY:0}) absMargin=({preMargX:0.0},{preMargY:0.0}) " +
                $"post absX/Y=({bounds.absX:0},{bounds.absY:0}) " +
                $"fixedX/Y=({bounds.fixedX:0.00},{bounds.fixedY:0.00}) " +
                $"Outer={bounds.OuterWidth:0}x{bounds.OuterHeight:0}");
        }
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
