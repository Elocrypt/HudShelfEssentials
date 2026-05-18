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
/// </summary>
/// <remarks>
/// <para>
/// <b>Compose lifecycle.</b> Unlike <c>HudHotbar</c> and <c>HudStatbar</c>
/// which compose once when instantiated, this HUD's
/// <c>ComposeBlockInfoHud</c> runs in the constructor (empty title /
/// detail), every 500ms via a <c>RegisterGameTickListener</c>, on every
/// block-under-cursor change, and on the <c>BlockChanged</c> event when
/// the selected block is modified. An early guard inside that method
/// skips real recompose work when title + detail haven't changed, so
/// most invocations are cheap no-ops. Our Postfix runs after every
/// invocation regardless; the position re-apply is idempotent.
/// </para>
/// <para>
/// <b>Bounds reference.</b> The composer is reused across recomposes
/// via <c>composer.Clear(elementBounds4)</c>, but <c>elementBounds4</c>
/// is a fresh <c>ElementBounds</c> each call — so <c>composer.Bounds</c>
/// itself changes on every real recompose. We don't cache the bounds
/// reference; we re-read it every apply.
/// </para>
/// <para>
/// <b>Sizing.</b> The composer is <c>FitToChildren</c> on both axes, so
/// its OuterWidth/Height depend on the block name length and detail
/// line count. The <c>GetBounds</c> callback re-reads at call time so
/// HudShelf always sees the current size.
/// </para>
/// <para>
/// <b>Anchor.</b> Vanilla anchors this HUD at <c>CenterTop</c> with a
/// <c>GuiStyle.DialogToScreenPadding</c> drop. We register with
/// <c>TopCenter</c> as the default HudShelf anchor so captured
/// vanilla-offset values come out as small positive numbers rather
/// than large negatives.
/// </para>
/// <para>
/// <b>Why no OnRenderGUI safety-net patch.</b>
/// <c>HudElementBlockAndEntityInfo</c> doesn't override
/// <c>OnRenderGUI</c> — it inherits straight from <c>HudElement</c>.
/// Harmony refuses to patch the inherited method via the derived type
/// ("You can only patch implemented methods/constructors"). The safety
/// net would be redundant anyway: <c>ComposeBlockInfoHud</c> fires
/// every 500ms via Every500ms regardless of whether content changed,
/// so <c>EnsureRegistered</c> gets its chance within the first
/// half-second of gameplay.
/// </para>
/// </remarks>
internal static class BlockInfoPatches
{
    private const string ComposerKey = "blockinfohud";

    private static ShelfBridge? _bridge;
    private static MethodInfo?  _composeMethod;

    private static readonly ConditionalWeakTable<HudElement, object> _handles = new();
    private static bool _warnedNoComposer;
    private static bool _composersDumped;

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
                ApplyAndRecompose(composer, handle);
            }
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(ComposeBlockInfoHud_Postfix), ex); }
    }

    private static bool EnsureRegistered(HudElement hud, GuiComposer composer)
    {
        if (_handles.TryGetValue(hud, out _)) return true;
        if (_bridge is null) return false;

        // Capture the composer's CURRENT vanilla pixel position as the
        // default registration offset. Note: the constructor call to
        // ComposeBlockInfoHud builds an empty (size-near-zero) composer.
        // If our first registration fires from THAT call, the captured
        // offsets are for a tiny HUD and will be slightly off once content
        // arrives. The TopCenter anchor minimises visible jitter:
        // horizontally the HUD recenters as it grows, vertically the top
        // edge stays put (matching vanilla).
        var bounds   = composer.Bounds;
        double screenW = composer.Api.Render.FrameWidth;
        double w       = bounds.OuterWidth;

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
            $"vanilla offsets=({offsetX:0.0},{offsetY:0.0}), size={w:0}x{bounds.OuterHeight:0}).");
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
            ApplyAndRecompose(composer, handle);
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(ReapplyPosition), ex); }
    }

    private static void ApplyAndRecompose(GuiComposer composer, object handle)
    {
        if (_bridge is null) return;
        // No inner-vs-outer math here — block info doesn't use the
        // FlatCopy().FixedGrow() pattern. Standard recipe applies.
        _bridge.ApplyCurrentPosition(handle, composer.Bounds);

        // Block info repopulates title + detail strings every 500ms, so
        // a brief blank from recomposing heals within half a second.
        // Recomposing here ensures the FitToChildren sizing picks up any
        // new content immediately at the new position.
        composer.Composed = false;
        composer.Compose();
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
            PatchLogger.Info(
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
}
