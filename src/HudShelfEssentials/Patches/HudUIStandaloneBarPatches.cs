using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using HudShelf.Essentials.Bridge;
using HudShelf.Essentials.HudUI;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace HudShelf.Essentials.Patches;

/// <summary>
/// Rehomes HudUI edge bars (health, saturation, oxygen, temporal
/// stability, thirst) from inside the HudHotbar cluster into individual
/// <c>HudStandaloneBar</c> dialogs, each independently draggable through
/// HudShelf. Requires HudUI 1.1.1+ which exposes
/// <c>EdgeBarController.AddStandaloneBar</c> and <c>TryGetBar</c>.
///
/// Two paths feed into the same rehome helper:
///
/// 1. <see cref="DoInitialRehome"/> runs once at <c>StartClientSide</c>
///    for bars HudUI registered before our patches loaded
///    (health, saturation, temporalStability, thirst).
///
/// 2. <see cref="AddBar_Prefix"/> intercepts future <c>AddBar</c> calls
///    for known ids. The oxygen bar is the only one HudUI adds lazily —
///    it's registered/removed inside <c>ReadOxygen</c> as the player
///    enters and leaves water — so without this prefix, oxygen would
///    still pop into the cluster instead of its own dialog.
///
/// Position application
/// --------------------
/// <c>HudStandaloneBar</c> doesn't override any per-frame positioning
/// method (unlike <c>HudHotbar.SetWindowPos</c>), so there's nothing
/// dialog-specific to postfix. We patch <c>GuiBase.OnRenderGUI</c>
/// globally with a type-gated postfix — the fast path on non-standalone
/// instances is one <c>ConditionalWeakTable</c> lookup.
/// </summary>
internal static class HudUIStandaloneBarPatches
{
    private static ShelfBridge?    _bridge;
    private static ICoreClientAPI? _capi;

    private static readonly ConditionalWeakTable<object, object> _handles = new();

    // Known HudUI bar ids. The dynamic oxygen bar appears/disappears as
    // the player enters/leaves water — the AddBar prefix handles it.
    private static readonly HashSet<string> _knownBarIds = new(StringComparer.Ordinal)
    {
        "health",
        "saturation",
        "oxygen",
        "temporalStability",
        "thirst",
    };

    // Default screen positions for each known bar. Sensible-enough
    // starting points; users will drag to taste and the positions
    // persist through HudShelf's JSON.
    private static readonly Dictionary<string, (string anchor, double dx, double dy)> _defaults =
        new(StringComparer.Ordinal)
    {
        ["health"]            = ("CenterLeft",   24, -60),
        ["oxygen"]            = ("CenterLeft",   24,  60),
        ["saturation"]        = ("CenterRight", -24, -60),
        ["temporalStability"] = ("CenterRight", -24,   0),
        ["thirst"]            = ("CenterRight", -24,  60),
    };

    private const int  DiagLimit = 8;
    private static int _diagCount;

    public static void Configure(ShelfBridge bridge, ICoreClientAPI capi)
    {
        _bridge = bridge;
        _capi   = capi;
    }

    public static bool TryApply(Harmony harmony)
    {
        if (!HudUIBridge.HasStandaloneBarApi)
        {
            PatchLogger.Info(
                "HudUIStandaloneBarPatches: standalone bar API unavailable — skipping. " +
                "Per-bar dragging requires HudUI 1.1.1+.");
            return false;
        }

        var addBar = HudUIBridge.AddBarMethod;
        var render = HudUIBridge.GuiBaseOnRenderGUI;
        if (addBar == null || render == null)
        {
            PatchLogger.Info("HudUIStandaloneBarPatches: required patch targets missing — skipping.");
            return false;
        }

        var self = typeof(HudUIStandaloneBarPatches);
        harmony.Patch(addBar,
            prefix: new HarmonyMethod(self, nameof(AddBar_Prefix)));
        harmony.Patch(render,
            postfix: new HarmonyMethod(self, nameof(OnRenderGUI_Postfix)));

        PatchLogger.Info(
            $"HudUIStandaloneBarPatches: patched EdgeBarController.AddBar (prefix) " +
            $"and GuiBase.OnRenderGUI (postfix).");
        return true;
    }

    /// <summary>
    /// Rehomes bars that HudUI already registered during its own
    /// StartClientSide. Called once after patches are applied.
    /// </summary>
    public static void DoInitialRehome()
    {
        if (!HudUIBridge.HasStandaloneBarApi || _capi is null) return;

        var controller = HudUIBridge.GetEdgeBarController();
        if (controller == null)
        {
            PatchLogger.Info("HudUIStandaloneBarPatches: EdgeBarController.Instance is null — nothing to rehome.");
            return;
        }

        int rehomed = 0;
        foreach (var (id, side, config) in HudUIBridge.EnumerateRegisteredBars(controller))
        {
            if (!_knownBarIds.Contains(id)) continue;

            if (Rehome(controller, id, side, config))
                rehomed++;
        }

        PatchLogger.Info($"HudUIStandaloneBarPatches: initial rehome pass complete ({rehomed} bar(s) moved to standalone).");
    }

    // -----------------------------------------------------------------
    // Harmony Prefix on EdgeBarController.AddBar
    //
    // Catches the dynamic oxygen bar and any other known id that gets
    // registered after our patches are in place. Unknown ids fall
    // through to vanilla AddBar so other mods adding bars aren't
    // disrupted.
    // -----------------------------------------------------------------
    public static bool AddBar_Prefix(object __instance, string id, object side, object config)
    {
        if (!_knownBarIds.Contains(id)) return true;
        if (_capi is null) return true;

        try
        {
            // If we've already rehomed this id (standalone dialog still
            // open), HudUI shouldn't be calling AddBar for it — but be
            // defensive in case of race conditions.
            if (HudUIBridge.HasBar(__instance, id)) return false;

            Rehome(__instance, id, side, config);
            return false; // skip the original AddBar
        }
        catch (Exception ex)
        {
            PatchLogger.Warn($"AddBar_Prefix({id})", ex);
            return true; // on failure, let HudUI add it to the cluster
        }
    }

    // -----------------------------------------------------------------
    // Harmony Postfix on GuiBase.OnRenderGUI
    //
    // Fast path: lookup in the CWT misses for any non-registered
    // dialog (which is every libGUI dialog except our HudStandaloneBar
    // instances), so the cost is one weak-table probe per frame per
    // GuiBase render.
    // -----------------------------------------------------------------
    public static void OnRenderGUI_Postfix(GuiDialog __instance)
    {
        if (_bridge is not { IsAvailable: true }) return;
        if (!_handles.TryGetValue(__instance, out var handle)) return;

        ApplyPosition(__instance, handle);
    }

    private static bool Rehome(object controller, string id, object side, object config)
    {
        if (_bridge is null || _capi is null) return false;

        try
        {
            // Take it out of the cluster (no-op if it wasn't there).
            HudUIBridge.RemoveBar(controller, id);

            if (!HudUIBridge.AddStandaloneBar(controller, id, config, _capi))
                return false;

            var dialog = HudUIBridge.FindStandaloneDialog(controller, id);
            if (dialog == null)
            {
                PatchLogger.Warn(
                    $"HudUIStandaloneBarPatches: rehomed '{id}' but standalone dialog was not " +
                    $"found in EdgeBarController._standaloneDialogs.",
                    new InvalidOperationException("Standalone dialog lookup failed after rehome."));
                return false;
            }

            RegisterWithShelf(dialog, id, side);
            return true;
        }
        catch (Exception ex)
        {
            PatchLogger.Warn($"Rehome({id})", ex);
            return false;
        }
    }

    private static void RegisterWithShelf(GuiDialog dialog, string id, object sideEnum)
    {
        if (_bridge is null) return;

        // Use the configured default if we have one, otherwise pick a
        // side-based default. Unknown bars fall back to a small offset
        // from the appropriate edge.
        string anchor;
        double dx, dy;
        if (_defaults.TryGetValue(id, out var d))
        {
            (anchor, dx, dy) = d;
        }
        else
        {
            bool left = HudUIBridge.IsLeftSide(sideEnum);
            anchor = left ? "CenterLeft" : "CenterRight";
            dx     = left ? 24.0         : -24.0;
            dy     = 0.0;
        }

        var handle = _bridge.Register(
            id:                $"hudui:bar:{id}",
            dialog:            dialog,
            defaultOffsetX:    dx,
            defaultOffsetY:    dy,
            getBounds:         () =>
            {
                var (lw, lh) = HudUIBridge.GetRootRenderSize(dialog);
                double scale = RuntimeEnv.GUIScale;
                if (scale <= 0) scale = 1.0;
                return (lw * scale, lh * scale);
            },
            onPositionChanged: _ => { /* OnRenderGUI postfix reapplies each frame */ },
            defaultAnchorName: anchor);

        if (handle == null)
        {
            PatchLogger.Warn(
                $"HudUIStandaloneBarPatches: ShelfBridge.Register returned null for '{id}'.",
                new InvalidOperationException("ShelfBridge.Register returned null."));
            return;
        }

        // Drop any previous handle for this dialog instance (e.g. an
        // oxygen bar that briefly closed and was just recreated).
        _handles.Remove(dialog);
        _handles.Add(dialog, handle);

        PatchLogger.Info(
            $"Rehomed HudUI bar '{id}' to standalone dialog " +
            $"(id=hudui:bar:{id}, anchor={anchor}, default offset=({dx:0.0},{dy:0.0})).");

        // Best-effort: apply the stored position immediately so we don't
        // flash at (0,0) for one frame while waiting for the OnRenderGUI
        // postfix. No-ops if layout hasn't completed yet.
        ApplyPosition(dialog, handle);
    }

    private static void ApplyPosition(GuiDialog dialog, object handle)
    {
        if (_bridge is null) return;

        var (w_log, h_log) = HudUIBridge.GetRootRenderSize(dialog);
        if (w_log <= 0 || h_log <= 0) return;

        double guiScale = RuntimeEnv.GUIScale;
        if (guiScale <= 0) guiScale = 1.0;

        if (!_bridge.TryComputeAbsoluteTarget(handle, w_log * guiScale, h_log * guiScale,
                                              out var absX, out var absY))
        {
            return;
        }

        float newX = (float)(absX / guiScale);
        float newY = (float)(absY / guiScale);

        bool ok = HudUIBridge.TrySetWindowPos(dialog, newX, newY);

        if (_diagCount < DiagLimit)
        {
            _diagCount++;
            PatchLogger.Debug(
                $"DIAG hudui:standalone-bar apply #{_diagCount}: ok={ok} " +
                $"size_log=({w_log:0},{h_log:0}) scale={guiScale:0.00} " +
                $"abs_raw=({absX:0},{absY:0}) → pos_log=({newX:0.0},{newY:0.0}).");
        }
    }

    public static void Dispose()
    {
        try { _handles.Clear(); } catch { /* best-effort cleanup */ }
        _diagCount = 0;
        _bridge    = null;
        _capi      = null;
    }
}
