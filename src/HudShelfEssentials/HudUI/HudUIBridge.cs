using System;
using System.Reflection;
using HudShelf.Essentials.Bridge;
using HudShelf.Essentials.Patches;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace HudShelf.Essentials.HudUI;

/// <summary>
/// Reflection-based shim for the HudUI mod (modid: <c>hudui</c>) and its
/// libGUI dialog base (modid: <c>gui</c>). Resolves types on first use
/// and returns false if anything is missing — patches that depend on it
/// should treat that as "integration unavailable" and skip cleanly.
///
/// Why reflection: HudUI's source isn't in our compile classpath, and
/// even if it were, referencing it directly would turn HudUI into a hard
/// dependency. Same pattern as <see cref="ShelfBridge"/>.
/// </summary>
internal static class HudUIBridge
{
    private const string HudUiModId  = "hudui";
    private const string LibGuiModId = "gui";

    // Resolved on first init.
    private static Type?         _guiBaseType;
    private static PropertyInfo? _windowPosProp;
    private static PropertyInfo? _windowSizeProp;
    private static PropertyInfo? _rootElementProp;
    private static PropertyInfo? _renderObjectProp;
    private static PropertyInfo? _sizeProp;
    private static FieldInfo?    _sizeXField;
    private static FieldInfo?    _sizeYField;

    public static Type? HudHotbarType    { get; private set; }
    public static Type? HudBlockInfoType { get; private set; }
    public static bool  IsAvailable      { get; private set; }

    public static bool IsHudUiLoaded(ICoreClientAPI capi)
        => capi.ModLoader.IsModEnabled(HudUiModId);

    public static bool IsLibGuiLoaded(ICoreClientAPI capi)
        => capi.ModLoader.IsModEnabled(LibGuiModId);

    public static bool TryInit(ICoreClientAPI capi)
    {
        if (IsAvailable) return true;

        try
        {
            if (!IsHudUiLoaded(capi))
            {
                PatchLogger.Info("HudUIBridge: 'hudui' mod not loaded — integration inactive.");
                return false;
            }

            _guiBaseType = FindType("Gui.GuiBase");
            if (_guiBaseType == null)
            {
                PatchLogger.Info("HudUIBridge: 'Gui.GuiBase' not found — libGUI may be missing or namespace renamed.");
                return false;
            }

            // WindowPos and WindowSize are protected. RootElement is public.
            _windowPosProp = _guiBaseType.GetProperty(
                "WindowPos",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            _windowSizeProp = _guiBaseType.GetProperty(
                "WindowSize",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            _rootElementProp = _guiBaseType.GetProperty(
                "RootElement",
                BindingFlags.Instance | BindingFlags.Public);

            if (_windowPosProp == null || _windowSizeProp == null || _rootElementProp == null)
            {
                PatchLogger.Info(
                    $"HudUIBridge: missing accessor on GuiBase — " +
                    $"WindowPos={_windowPosProp != null}, WindowSize={_windowSizeProp != null}, " +
                    $"RootElement={_rootElementProp != null}.");
                return false;
            }

            HudHotbarType    = FindType("HudUI.HudHotbar");
            HudBlockInfoType = FindType("HudUI.HudBlockInfo");
            if (HudHotbarType == null)
                PatchLogger.Info("HudUIBridge: 'HudUI.HudHotbar' not found — hotbar integration inactive.");
            if (HudBlockInfoType == null)
                PatchLogger.Info("HudUIBridge: 'HudUI.HudBlockInfo' not found — block-info integration inactive.");

            IsAvailable = HudHotbarType != null || HudBlockInfoType != null;
            if (IsAvailable)
            {
                PatchLogger.Info(
                    $"HudUIBridge: ready. hotbar={(HudHotbarType != null ? "OK" : "skip")}, " +
                    $"block-info={(HudBlockInfoType != null ? "OK" : "skip")}.");
            }
            return IsAvailable;
        }
        catch (Exception ex)
        {
            PatchLogger.Warn("HudUIBridge.TryInit", ex);
            return false;
        }
    }

    /// <summary>
    /// Writes <c>WindowPos</c> on a HudUI dialog instance. X / Y are in
    /// logical coordinates (already divided by <c>RuntimeEnv.GUIScale</c>),
    /// which is libGUI's native convention.
    /// </summary>
    public static bool TrySetWindowPos(object dialog, float x, float y)
    {
        if (_windowPosProp == null) return false;
        try
        {
            // OpenTK.Mathematics.Vector2 — built via reflection to avoid
            // taking a hard OpenTK dependency in patch code.
            var vec2Type = _windowPosProp.PropertyType;
            var ctor = vec2Type.GetConstructor(new[] { typeof(float), typeof(float) });
            if (ctor == null) return false;
            var value = ctor.Invoke(new object[] { x, y });
            _windowPosProp.SetValue(dialog, value);
            return true;
        }
        catch (Exception ex)
        {
            PatchLogger.Warn(nameof(TrySetWindowPos), ex);
            return false;
        }
    }

    /// <summary>
    /// Reads the rendered size of a HudUI dialog's root widget. Returns
    /// (0, 0) before the first layout pass — callers should skip the
    /// apply in that case and wait for the next frame.
    /// </summary>
    public static (double Width, double Height) GetRootRenderSize(object dialog)
    {
        try
        {
            var rootElement = _rootElementProp?.GetValue(dialog);
            if (rootElement == null) return (0, 0);

            _renderObjectProp ??= rootElement.GetType().GetProperty(
                "RenderObject",
                BindingFlags.Instance | BindingFlags.Public);
            var renderObject = _renderObjectProp?.GetValue(rootElement);
            if (renderObject == null) return (0, 0);

            _sizeProp ??= renderObject.GetType().GetProperty(
                "Size",
                BindingFlags.Instance | BindingFlags.Public);
            var sizeBoxed = _sizeProp?.GetValue(renderObject);
            if (sizeBoxed == null) return (0, 0);

            _sizeXField ??= sizeBoxed.GetType().GetField("X");
            _sizeYField ??= sizeBoxed.GetType().GetField("Y");
            if (_sizeXField == null || _sizeYField == null) return (0, 0);

            float w = (float)_sizeXField.GetValue(sizeBoxed)!;
            float h = (float)_sizeYField.GetValue(sizeBoxed)!;
            return (w, h);
        }
        catch (Exception ex)
        {
            PatchLogger.Warn(nameof(GetRootRenderSize), ex);
            return (0, 0);
        }
    }

    private static Type? FindType(string fullName)
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var t = asm.GetType(fullName, throwOnError: false);
            if (t != null) return t;
        }
        return null;
    }

    public static void Dispose()
    {
        IsAvailable       = false;
        HudHotbarType     = null;
        HudBlockInfoType  = null;
        _guiBaseType      = null;
        _windowPosProp    = null;
        _windowSizeProp   = null;
        _rootElementProp  = null;
        _renderObjectProp = null;
        _sizeProp         = null;
        _sizeXField       = null;
        _sizeYField       = null;
    }
}
