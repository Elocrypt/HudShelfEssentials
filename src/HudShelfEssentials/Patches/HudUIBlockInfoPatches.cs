using System;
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
/// Bridges HudUI's block-info HUD (<c>HudUI.HudBlockInfo</c>) into HudShelf.
/// Mirrors <see cref="HudUIHotbarPatches"/> — see that file for the
/// rationale. Differences here: we patch <c>UpdateScreenPos</c> instead
/// of <c>SetWindowPos</c>, and the vanilla default is a TopCenter anchor
/// with a <c>DialogToScreenPadding</c> Y offset.
///
/// The world-anchored <c>HudUI.HudWorldInteractionHelp</c> is intentionally
/// not bridged. Its position is computed from a projected 3D world point,
/// so letting the player drag it would either snap back immediately or
/// detach it from the in-world reference.
/// </summary>
internal static class HudUIBlockInfoPatches
{
    private static ShelfBridge? _bridge;
    private static MethodInfo?  _updateScreenPosMethod;

    private static readonly ConditionalWeakTable<object, object> _handles = new();

    private const int  DiagLimit = 4;
    private static int _diagCount;

    public static void Configure(ShelfBridge bridge) => _bridge = bridge;

    public static bool TryApply(Harmony harmony)
    {
        if (HudUIBridge.HudBlockInfoType == null)
        {
            PatchLogger.Info("HudUIBlockInfoPatches: HudBlockInfo type unavailable — skipping.");
            return false;
        }

        _updateScreenPosMethod = HudUIBridge.HudBlockInfoType.GetMethod(
            "UpdateScreenPos",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        if (_updateScreenPosMethod == null)
        {
            PatchLogger.Info(
                $"'{HudUIBridge.HudBlockInfoType.Name}': UpdateScreenPos not found. " +
                $"HudUI may have refactored its positioning — please report.");
            return false;
        }

        harmony.Patch(
            _updateScreenPosMethod,
            postfix: new HarmonyMethod(typeof(HudUIBlockInfoPatches), nameof(UpdateScreenPos_Postfix)));

        PatchLogger.Info($"HudUIBlockInfoPatches: patched {HudUIBridge.HudBlockInfoType.FullName}.UpdateScreenPos.");
        return true;
    }

    public static void UpdateScreenPos_Postfix(GuiDialog __instance)
    {
        if (_bridge is not { IsAvailable: true }) return;

        try
        {
            if (!_handles.TryGetValue(__instance, out var handle))
            {
                handle = TryRegister(__instance);
                if (handle == null) return;
            }

            ApplyPosition(__instance, handle);
        }
        catch (Exception ex)
        {
            PatchLogger.Warn(nameof(UpdateScreenPos_Postfix), ex);
        }
    }

    private static object? TryRegister(GuiDialog dialog)
    {
        if (_bridge is null) return null;

        var (w_log, h_log) = HudUIBridge.GetRootRenderSize(dialog);
        if (w_log <= 0 || h_log <= 0) return null;

        double guiScale = RuntimeEnv.GUIScale;
        if (guiScale <= 0) guiScale = 1.0;

        // HudUI centers top with a DialogToScreenPadding Y inset. Against
        // a TopCenter anchor that's (0, DialogToScreenPadding) logical, or
        // (0, DialogToScreenPadding * guiScale) in raw pixels.
        double offsetX = 0.0;
        double offsetY = (double)GuiStyle.DialogToScreenPadding * guiScale;

        var handle = _bridge.Register(
            id:                "hudui:blockinfo",
            dialog:            dialog,
            defaultOffsetX:    offsetX,
            defaultOffsetY:    offsetY,
            getBounds:         () =>
            {
                var (lw, lh) = HudUIBridge.GetRootRenderSize(dialog);
                double scale = RuntimeEnv.GUIScale;
                if (scale <= 0) scale = 1.0;
                return (lw * scale, lh * scale);
            },
            onPositionChanged: _ => { /* UpdateScreenPos postfix reapplies next frame */ },
            defaultAnchorName: "TopCenter");

        if (handle == null) return null;
        _handles.Add(dialog, handle);

        PatchLogger.Info(
            $"Registered HudUI block-info (id=hudui:blockinfo, " +
            $"vanilla offset=({offsetX:0.0},{offsetY:0.0}), " +
            $"size={w_log:0}x{h_log:0} logical, scale={guiScale:0.00}).");
        return handle;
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
                $"DIAG hudui:blockinfo apply #{_diagCount}: ok={ok} " +
                $"size_log=({w_log:0},{h_log:0}) scale={guiScale:0.00} " +
                $"abs_raw=({absX:0},{absY:0}) → pos_log=({newX:0.0},{newY:0.0}).");
        }
    }

    public static void Dispose()
    {
        try { _handles.Clear(); } catch { /* best-effort cleanup */ }
        _diagCount             = 0;
        _updateScreenPosMethod = null;
        _bridge                = null;
    }
}
