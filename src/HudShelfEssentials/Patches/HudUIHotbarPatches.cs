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
/// Bridges HudUI's hotbar+edgebars cluster (<c>HudUI.HudHotbar</c>, a
/// <c>Gui.GuiBase</c> subclass) into HudShelf.
///
/// libGUI dialogs don't use <c>ElementBounds</c>. Each HudUI HUD drives
/// its own logical-coords <c>WindowPos</c> from a private method called
/// every render:
///
///   HudHotbar.OnRenderGUI:
///     SetWindowPos();            // re-centers each frame
///     base.OnRenderGUI(deltaTime);
///
/// Patching <c>OnRenderGUI</c> doesn't help — <c>SetWindowPos</c> runs
/// before the base render and the centering will overwrite our value.
/// Postfix on <c>SetWindowPos</c> is the clean hijack: vanilla math
/// runs, then we overwrite <c>WindowPos</c>. libGUI's <c>SyncHitBounds</c>
/// runs later in the same render, so drag clicks pick up the new
/// location.
///
/// HudUI puts the hotbar AND the edge bars inside one libGUI window
/// (<c>EdgeBarPanel</c> wraps the <c>HotbarWidget</c>), so moving
/// <c>WindowPos</c> moves the whole cluster as a unit. Per-bar
/// positioning would require either an upstream API change or rehoming
/// each bar in a separate dialog — see ROADMAP for the design notes.
/// </summary>
internal static class HudUIHotbarPatches
{
    private static ShelfBridge? _bridge;
    private static MethodInfo?  _setWindowPosMethod;

    private static readonly ConditionalWeakTable<object, object> _handles = new();

    private const int  DiagLimit = 4;
    private static int _diagCount;

    public static void Configure(ShelfBridge bridge) => _bridge = bridge;

    public static bool TryApply(Harmony harmony)
    {
        if (HudUIBridge.HudHotbarType == null)
        {
            PatchLogger.Info("HudUIHotbarPatches: HudHotbar type unavailable — skipping.");
            return false;
        }

        _setWindowPosMethod = HudUIBridge.HudHotbarType.GetMethod(
            "SetWindowPos",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        if (_setWindowPosMethod == null)
        {
            PatchLogger.Info(
                $"'{HudUIBridge.HudHotbarType.Name}': SetWindowPos not found. " +
                $"HudUI may have refactored its positioning — please report.");
            return false;
        }

        harmony.Patch(
            _setWindowPosMethod,
            postfix: new HarmonyMethod(typeof(HudUIHotbarPatches), nameof(SetWindowPos_Postfix)));

        PatchLogger.Info($"HudUIHotbarPatches: patched {HudUIBridge.HudHotbarType.FullName}.SetWindowPos.");
        return true;
    }

    public static void SetWindowPos_Postfix(GuiDialog __instance)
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
            PatchLogger.Warn(nameof(SetWindowPos_Postfix), ex);
        }
    }

    private static object? TryRegister(GuiDialog dialog)
    {
        if (_bridge is null) return null;

        // SetWindowPos runs immediately after the first layout in
        // OnShrinkWrapLayoutCompleted, so this should be valid on the
        // first frame after layout. If not, retry next frame.
        var (w_log, h_log) = HudUIBridge.GetRootRenderSize(dialog);
        if (w_log <= 0 || h_log <= 0) return null;

        double guiScale = RuntimeEnv.GUIScale;
        if (guiScale <= 0) guiScale = 1.0;

        // HudUI centers bottom with a 12-logical-pixel margin from the
        // bottom edge. Against a BottomCenter anchor that's (0, -12)
        // logical, or (0, -12 * guiScale) in raw pixels.
        double offsetX = 0.0;
        double offsetY = -12.0 * guiScale;

        var handle = _bridge.Register(
            id:                "hudui:hotbar",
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
            onPositionChanged: _ => { /* SetWindowPos postfix reapplies next frame */ },
            defaultAnchorName: "BottomCenter");

        if (handle == null) return null;
        _handles.Add(dialog, handle);

        PatchLogger.Info(
            $"Registered HudUI hotbar (id=hudui:hotbar, " +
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

        // Raw screen-pixel target → logical-pixel WindowPos.
        float newX = (float)(absX / guiScale);
        float newY = (float)(absY / guiScale);

        bool ok = HudUIBridge.TrySetWindowPos(dialog, newX, newY);

        if (_diagCount < DiagLimit)
        {
            _diagCount++;
            PatchLogger.Debug(
                $"DIAG hudui:hotbar apply #{_diagCount}: ok={ok} " +
                $"size_log=({w_log:0},{h_log:0}) scale={guiScale:0.00} " +
                $"abs_raw=({absX:0},{absY:0}) → pos_log=({newX:0.0},{newY:0.0}).");
        }
    }

    public static void Dispose()
    {
        try { _handles.Clear(); } catch { /* best-effort cleanup */ }
        _diagCount          = 0;
        _setWindowPosMethod = null;
        _bridge             = null;
    }
}
