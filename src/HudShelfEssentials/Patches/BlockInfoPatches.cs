using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using HudShelf.Essentials.Bridge;
using HudShelf.Essentials.Util;
using Vintagestory.API.Client;

namespace HudShelf.Essentials.Patches;

/// <summary>
/// Bridges <c>HudElementBlockAndEntityInfo</c> — the title + details panel
/// that appears at the top-centre of the screen when the player looks at a
/// block or entity — into HudShelf.
///
/// Composition lifecycle (different from hotbar/statbar)
/// =====================================================
///
/// Unlike <c>HudHotbar</c> and <c>HudStatbar</c>, which compose once when
/// instantiated, this HUD's <c>ComposeBlockInfoHud</c> runs:
///   * once in the constructor (with empty title/detail),
///   * every 500 ms via a <c>RegisterGameTickListener</c>,
///   * on every block-under-cursor change,
///   * on a <c>BlockChanged</c> event when the selected block is modified.
///
/// Inside that method, an early guard <c>if (!(title == text) ||
/// !(detail == text2))</c> skips a real re-compose when content hasn't
/// changed — so most of those calls are cheap no-ops. Our postfix runs
/// after every invocation regardless; the position re-apply is
/// idempotent.
///
/// The composer is reused across recomposes via <c>composer.Clear(elementBounds4)</c>,
/// but <c>elementBounds4</c> is a fresh ElementBounds each call — so
/// <c>composer.Bounds</c> reference changes on every real recompose. We
/// don't cache the bounds reference; we re-read it every apply.
///
/// Sizing
/// ======
///
/// The composer is <c>FitToChildren</c> on both axes, so its OuterWidth/
/// OuterHeight depend on block name length and detail line count. Our
/// <c>GetBounds</c> callback re-reads at call time, so HudShelf always
/// sees the current size.
///
/// Anchor
/// ======
///
/// Vanilla anchors this HUD at <c>CenterTop</c> with a
/// <c>GuiStyle.DialogToScreenPadding</c> drop. We register with
/// <c>TopCenter</c> as the default HudShelf anchor so the captured
/// vanilla-offset values come out as small positive numbers (rather than
/// large negatives, which they would be if we used BottomCenter).
/// </summary>
internal static class BlockInfoPatches
{
    private const string ComposerKey = "blockinfohud";

    private static ShelfBridge? _bridge;
    private static MethodInfo?  _composeMethod;

    private static readonly ConditionalWeakTable<HudElement, object> _handles = new();
    private static bool _warnedNoComposer;
    private static bool _composersDumped;

    private const int  DiagLimit = 4;
    private static int _diagCount;

    public static void Configure(ShelfBridge bridge) => _bridge = bridge;

    public static bool TryApply(Harmony harmony)
    {
        var type = ResolveType();
        if (type == null)
        {
            PatchLogger.Info("Could not resolve HudElementBlockAndEntityInfo.");
            return false;
        }

        PatchLogger.Info($"Resolved block-info type: {type.FullName}");

        _composeMethod = type.GetMethod(
            "ComposeBlockInfoHud", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        if (_composeMethod == null)
        {
            PatchLogger.Info($"'{type.Name}': ComposeBlockInfoHud not found.");
            return false;
        }

        // m15c bugfix: we used to also patch OnRenderGUI as a late-registration
        // safety net, but HudElementBlockAndEntityInfo doesn't override
        // OnRenderGUI — it inherits straight from HudElement. Harmony refuses
        // to patch the inherited method via the derived type ("You can only
        // patch implemented methods/constructors"). That's fine because the
        // safety net is redundant here: ComposeBlockInfoHud fires every 500ms
        // via Every500ms regardless of whether content changed, so EnsureRegistered
        // will get its chance within the first half-second of gameplay.
        var self = typeof(BlockInfoPatches);
        harmony.Patch(_composeMethod, postfix: new HarmonyMethod(self, nameof(ComposeBlockInfoHud_Postfix)));
        return true;
    }

    public static void ComposeBlockInfoHud_Postfix(HudElement __instance)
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
                        $"BlockInfo Compose_Postfix: Composers['{ComposerKey}'] missing. " +
                        $"Available keys: [{SafeKeys(__instance)}].");
                }
                return;
            }

            if (EnsureRegistered(__instance, composer) &&
                _handles.TryGetValue(__instance, out var handle))
            {
                ApplyAndRecompose(composer, handle, callsite: "postfix");
            }
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(ComposeBlockInfoHud_Postfix), ex); }
    }

    private static bool EnsureRegistered(HudElement hud, GuiComposer composer)
    {
        if (_handles.TryGetValue(hud, out _)) return true;
        if (_bridge is null) return false;

        // Capture the composer's CURRENT vanilla pixel position as the
        // default registration offset. NOTE: the constructor call to
        // ComposeBlockInfoHud builds an empty (size-near-zero) composer.
        // If our first registration fires from THAT call, the captured
        // offsets are for a tiny HUD and will be slightly off once
        // content arrives. The TopCenter anchor minimises the visible
        // jitter: horizontally the HUD recenters as it grows, vertically
        // the top edge stays put (consistent with vanilla).
        var bounds   = composer.Bounds;
        double screenW = composer.Api.Render.FrameWidth;
        double screenH = composer.Api.Render.FrameHeight;
        double w       = bounds.OuterWidth;
        double h       = bounds.OuterHeight;

        // Inverse of TryComputeAbsoluteTarget for TopCenter:
        //   absX = screenW/2 + offsetX − hudW/2  ⇒  offsetX = absX − screenW/2 + hudW/2
        //   absY = 0         + offsetY − 0       ⇒  offsetY = absY
        double offsetX = bounds.renderX - screenW / 2.0 + w / 2.0;
        double offsetY = bounds.renderY;

        var handle = _bridge.Register(
            id:                VanillaHudIds.BlockInfo,
            dialog:            hud,
            defaultOffsetX:    offsetX,
            defaultOffsetY:    offsetY,
            getBounds:         () =>
            {
                var c = GetComposer(hud);
                return (c?.Bounds.OuterWidth ?? 0, c?.Bounds.OuterHeight ?? 0);
            },
            onPositionChanged: _ => ReapplyPosition(hud),
            defaultAnchorName: "TopCenter");

        if (handle == null) return false;
        _handles.Add(hud, handle);
        PatchLogger.Info(
            $"Registered block-info HUD (id={VanillaHudIds.BlockInfo}, " +
            $"vanilla offsets=({offsetX:0.0},{offsetY:0.0}), size={w:0}x{h:0}).");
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

    private static void ApplyAndRecompose(GuiComposer composer, object handle, string callsite)
    {
        if (_bridge is null) return;
        var bounds = composer.Bounds;

        double preAbsX  = bounds.absX;
        double preAbsY  = bounds.absY;
        double preMargX = bounds.absMarginX;
        double preMargY = bounds.absMarginY;

        // No inner-vs-outer math here — block info doesn't use
        // FlatCopy().FixedGrow(). Apply the proven recipe directly.
        bool applied = _bridge.ApplyCurrentPosition(handle, bounds);

        composer.Composed = false;
        composer.Compose();

        if (_diagCount < DiagLimit)
        {
            _diagCount++;
            PatchLogger.Debug(
                $"DIAG blockinfo {callsite} #{_diagCount}: applied={applied} " +
                $"pre absX/Y=({preAbsX:0},{preAbsY:0}) absMargin=({preMargX:0.0},{preMargY:0.0}) " +
                $"post absX/Y=({bounds.absX:0},{bounds.absY:0}) " +
                $"fixedX/Y=({bounds.fixedX:0.00},{bounds.fixedY:0.00}) " +
                $"Outer={bounds.OuterWidth:0}x{bounds.OuterHeight:0}");
        }
    }

    // ---- housekeeping ------------------------------------------------------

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
                $"BlockInfo Composers keys: [{SafeKeys(hud)}]. " +
                $"SingleComposer={(hud.SingleComposer is null ? "null" : "ok")}.");
        }
        catch (Exception ex) { PatchLogger.Warn("DumpComposerKeysOnce", ex); }
    }

    private static string SafeKeys(HudElement hud)
    {
        try { return string.Join(", ", hud.Composers.Select(kvp => kvp.Key)); }
        catch { return "<unreadable>"; }
    }

    private static Type? ResolveType()
    {
        string[] candidates =
        [
            "Vintagestory.Client.NoObf.HudElementBlockAndEntityInfo",
            "Vintagestory.Client.NoObf.HudBlockAndEntityInfo",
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
        _composeMethod    = null;
        _warnedNoComposer = false;
        _composersDumped  = false;
        _diagCount        = 0;
    }
}
