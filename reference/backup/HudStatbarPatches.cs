using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using HudShelf.Essentials.Bridge;
using HudShelf.Essentials.Util;
using Vintagestory.API.Client;

namespace HudShelf.Essentials.Patches;

/// <summary>
/// Bridges <c>HudStatbar</c> — health, oxygen, and saturation, composed as
/// one element — into HudShelf.
///
/// Same approach as <see cref="HotbarPatches"/>: apply position via
/// <see cref="ShelfBridge.ApplyCurrentPosition"/> (which writes
/// <c>fixedX</c> / <c>fixedY</c> with the <c>absMargin</c> adjustment),
/// force a full re-compose, let the parent chain propagate to children.
///
/// THE STATBAR-SPECIFIC GOTCHA: <see cref="ReapplyPosition"/> must NOT
/// re-invoke vanilla <c>ComposeGuis</c>. Vanilla
/// <c>HudStatbar.ComposeGuis</c> does
/// <c>Composers["statbar"] = capi.Gui.CreateCompo(...)</c> — fresh
/// <c>GuiElementStatbar</c> instances at <c>value=0</c>.
/// <c>HudStatbar.UpdateHealth</c>'s <c>if (lastHealth == currenthealth)
/// return;</c> cache then prevents repopulation, so the bars go dark on
/// every drag and stay dark until restart. The in-place apply path here
/// keeps the existing composer and the existing bar values.
///
/// Bar-class fact (verified against the VS 1.22 decompile, do not relearn):
/// there is <em>no</em> <c>GuiElementInvStatbar</c>. <c>AddInvStatbar</c>
/// just constructs a regular <c>GuiElementStatbar</c> with
/// <c>rightToLeft: true</c>. So all three bars (health / oxygen / saturation)
/// are the same class — they differ only in <c>rightToLeft</c> and parent
/// alignment (LeftTop vs RightTop).
/// </summary>
internal static class StatbarPatches
{
    private const string ComposerKey = "statbar";

    private static ShelfBridge? _bridge;
    private static MethodInfo?  _composeMethod;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<HudElement, object>
        _handles = new();

    private static bool _warnedNoComposer;
    private static bool _composersDumped;

    private const int  DiagLimit = 4;
    private static int _diagCount;

    public static void Configure(ShelfBridge bridge) => _bridge = bridge;

    public static bool TryApply(Harmony harmony)
    {
        var statbarType = ResolveStatbarType();
        if (statbarType == null)
        {
            PatchLogger.Info("Could not resolve the vanilla statbar type.");
            return false;
        }

        PatchLogger.Info($"Resolved statbar type: {statbarType.FullName}");

        _composeMethod = statbarType.GetMethod(
            "ComposeGuis", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        var renderMethod = statbarType.GetMethod(
            "OnRenderGUI", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        if (_composeMethod == null || renderMethod == null)
        {
            PatchLogger.Info($"'{statbarType.Name}': ComposeGuis or OnRenderGUI not found.");
            return false;
        }

        var self = typeof(StatbarPatches);
        harmony.Patch(_composeMethod, postfix: new HarmonyMethod(self, nameof(ComposeGuis_Postfix)));
        harmony.Patch(renderMethod,   prefix:  new HarmonyMethod(self, nameof(OnRenderGUI_Prefix)));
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
                        $"Statbar ComposeGuis_Postfix: Composers['{ComposerKey}'] missing. " +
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
            id: VanillaHudIds.Health,
            dialog: hud,
            defaultOffsetX: 0.0,
            defaultOffsetY: 0.0,
            getBounds: () =>
            {
                var c = GetComposer(hud);
                return (c?.Bounds.OuterWidth ?? 0, c?.Bounds.OuterHeight ?? 0);
            },
            onPositionChanged: _ => ReapplyPosition(hud));

        if (handle == null) return false;
        _handles.Add(hud, handle);
        PatchLogger.Info($"Registered vanilla statbars (id={VanillaHudIds.Health}).");
        return true;
    }

    /// <summary>
    /// Re-applies the current HudShelf position to the existing composer.
    /// CRITICAL: must NOT invoke vanilla <c>ComposeGuis</c>. See class
    /// remarks — that path is the source of the bar-blackout-on-drag bug.
    /// </summary>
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

    private static void ApplyAndRecompose(GuiComposer composer, object handle, string callsite)
    {
        if (_bridge is null) return;
        var bounds = composer.Bounds;

        double preAbsX  = bounds.absX;
        double preAbsY  = bounds.absY;
        double preMargX = bounds.absMarginX;
        double preMargY = bounds.absMarginY;

        bool applied = _bridge.ApplyCurrentPosition(handle, bounds);

        composer.Composed = false;
        composer.Compose();

        if (_diagCount < DiagLimit)
        {
            _diagCount++;
            PatchLogger.Info(
                $"DIAG statbar {callsite} #{_diagCount}: applied={applied} " +
                $"pre absX/Y=({preAbsX:0},{preAbsY:0}) absMargin=({preMargX:0.0},{preMargY:0.0}) " +
                $"post absX/Y=({bounds.absX:0},{bounds.absY:0}) " +
                $"fixedX/Y=({bounds.fixedX:0.00},{bounds.fixedY:0.00}) " +
                $"Outer={bounds.OuterWidth:0}x{bounds.OuterHeight:0}");

            // Per-bar dump for the saturation phantom-divider investigation.
            // If a bar's renderX/Y is at the new (dragged) position, its
            // baked barTexture dividers should render there. If it lags
            // behind, we've found the structural leak. Also logs lineInterval
            // + value/max so visible dash counts can be matched to a bar.
            DumpBarPositions(composer, callsite);
        }
    }

    // ---- per-bar diagnostic (m14a) -----------------------------------------
    //
    // Reads private GuiElementStatbar fields (lineInterval, value,
    // min/maxValue, rightToLeft) via reflection ONCE, then logs each bar's
    // bounds + computed dash count after every diagnostic-window apply.
    //
    // Purpose: figure out whether the phantom dashes the user sees near the
    // vanilla saturation position are a structural leak (saturation's bar
    // bounds not following the composer when health/oxygen do) or a
    // visibility artifact (the dividers always re-bake at the new position,
    // and the "phantoms" are actually something else at center-bottom).
    //
    // Reflection is opt-in and fully best-effort: any failure just logs '?'
    // for that field and keeps going. We never crash the diag itself.

    private static bool       _statbarFieldsInspected;
    private static FieldInfo? _fldLineInterval;
    private static FieldInfo? _fldValue;
    private static FieldInfo? _fldMaxValue;
    private static FieldInfo? _fldMinValue;
    private static FieldInfo? _fldRightToLeft;

    private static void InspectStatbarFields(Type t)
    {
        if (_statbarFieldsInspected) return;
        _statbarFieldsInspected = true;
        const BindingFlags BF = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        _fldLineInterval = t.GetField("lineInterval", BF);
        _fldValue        = t.GetField("value",        BF);
        _fldMaxValue     = t.GetField("maxValue",     BF);
        _fldMinValue     = t.GetField("minValue",     BF);
        _fldRightToLeft  = t.GetField("rightToLeft",  BF);
        PatchLogger.Info(
            $"Statbar reflection cache: " +
            $"lineInterval={(_fldLineInterval != null ? "ok" : "MISSING")}, " +
            $"value={(_fldValue != null ? "ok" : "MISSING")}, " +
            $"maxValue={(_fldMaxValue != null ? "ok" : "MISSING")}, " +
            $"minValue={(_fldMinValue != null ? "ok" : "MISSING")}, " +
            $"rightToLeft={(_fldRightToLeft != null ? "ok" : "MISSING")}.");
    }

    private static double? TryReadDouble(FieldInfo? f, object? obj)
    {
        if (f == null || obj == null) return null;
        try { return Convert.ToDouble(f.GetValue(obj)); }
        catch { return null; }
    }

    private static void DumpBarPositions(GuiComposer composer, string callsite)
    {
        try
        {
            var outer = composer.Bounds;
            PatchLogger.Info(
                $"  bars@{callsite} [outer]            " +
                $"renderXY=({outer.renderX:0},{outer.renderY:0}) " +
                $"absMargin=({outer.absMarginX:0.0},{outer.absMarginY:0.0}) " +
                $"Outer={outer.OuterWidth:0}x{outer.OuterHeight:0} " +
                $"Align={outer.Alignment}");

            // Find the inner dialogBounds (parent of the bars). We don't
            // have a direct accessor for it on the composer, so we recover
            // it by walking up one ParentBounds from any present bar.
            ElementBounds? inner = null;
            foreach (var probeKey in new[] { "healthstatbar", "oxygenstatbar", "saturationstatbar" })
            {
                try
                {
                    var probe = composer.GetStatbar(probeKey);
                    if (probe?.Bounds.ParentBounds != null)
                    {
                        inner = probe.Bounds.ParentBounds;
                        break;
                    }
                }
                catch { /* swallow — try the next key */ }
            }
            if (inner != null && !ReferenceEquals(inner, outer))
            {
                PatchLogger.Info(
                    $"  bars@{callsite} [inner]            " +
                    $"renderXY=({inner.renderX:0},{inner.renderY:0}) " +
                    $"absMargin=({inner.absMarginX:0.0},{inner.absMarginY:0.0}) " +
                    $"Outer={inner.OuterWidth:0}x{inner.OuterHeight:0} " +
                    $"Align={inner.Alignment}");
            }

            foreach (var key in new[] { "healthstatbar", "oxygenstatbar", "saturationstatbar" })
            {
                try
                {
                    var bar = composer.GetStatbar(key);
                    if (bar == null)
                    {
                        PatchLogger.Info($"  bars@{callsite} [{key,-17}] (not present)");
                        continue;
                    }

                    InspectStatbarFields(bar.GetType());

                    double? li  = TryReadDouble(_fldLineInterval, bar);
                    double? val = TryReadDouble(_fldValue, bar);
                    double? min = TryReadDouble(_fldMinValue, bar);
                    double? max = TryReadDouble(_fldMaxValue, bar);

                    bool rtl = _fldRightToLeft?.GetValue(bar) is bool b && b;

                    int? dashCount = null;
                    if (li.HasValue && min.HasValue && max.HasValue && li.Value > 0)
                    {
                        int num9 = Math.Min(50, (int)((max.Value - min.Value) / li.Value));
                        dashCount = Math.Max(0, num9 - 1); // loop runs i=1..num9-1
                    }

                    var bb = bar.Bounds;
                    PatchLogger.Info(
                        $"  bars@{callsite} [{key,-17}] type={bar.GetType().Name} rtl={(rtl ? "Y" : "N")} " +
                        $"renderXY=({bb.renderX:0},{bb.renderY:0}) " +
                        $"absMargin=({bb.absMarginX:0.0},{bb.absMarginY:0.0}) " +
                        $"Outer={bb.OuterWidth:0}x{bb.OuterHeight:0} " +
                        $"Inner={bb.InnerWidth:0}x{bb.InnerHeight:0} " +
                        $"Align={bb.Alignment} " +
                        $"val={(val?.ToString("0.0") ?? "?")}/{(max?.ToString("0.0") ?? "?")} " +
                        $"li={(li?.ToString("0.0") ?? "?")} " +
                        $"dashes={(dashCount?.ToString() ?? "?")}");
                }
                catch (Exception ex) { PatchLogger.Warn($"DumpBarPositions[{key}]", ex); }
            }
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(DumpBarPositions), ex); }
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
                $"Statbar Composers keys: [{SafeKeys(hud)}]. " +
                $"SingleComposer={(hud.SingleComposer is null ? "null" : "ok")}.");
        }
        catch (Exception ex) { PatchLogger.Warn("DumpComposerKeysOnce", ex); }
    }

    private static string SafeKeys(HudElement hud)
    {
        try { return string.Join(", ", hud.Composers.Select(kvp => kvp.Key)); }
        catch { return "<unreadable>"; }
    }

    private static Type? ResolveStatbarType()
    {
        string[] candidates =
        [
            "Vintagestory.Client.NoObf.HudStatbar",
            "Vintagestory.Client.NoObf.HudElementStatbar",
            "Vintagestory.Client.NoObf.HudStatBars",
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
