using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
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

    // Core libGUI / dialog types and accessors.
    private static Type?         _guiBaseType;
    private static PropertyInfo? _windowPosProp;
    private static PropertyInfo? _windowSizeProp;
    private static PropertyInfo? _rootElementProp;
    private static PropertyInfo? _renderObjectProp;
    private static PropertyInfo? _sizeProp;
    private static FieldInfo?    _sizeXField;
    private static FieldInfo?    _sizeYField;

    // Compiled per-frame accessors. The standalone-bar, hotbar and
    // block-info patches set WindowPos and read the root size every frame;
    // through reflection that was a GetConstructor, an object[] and a
    // boxed Vector2 per set, and four reflected reads plus a boxed size per
    // read. Built on first use; on any build failure the reflection path
    // below stays in use.
    private static Action<object, float, float>?   _setWindowPos;
    private static bool                            _setWindowPosBuilt;
    private static System.Func<object, (float, float)>?    _readRootSize;
    private static bool                            _readRootSizeBuilt;

    // EdgeBarController and friends (HudUI 1.1.1+).
    private static PropertyInfo? _instanceProp;
    private static MethodInfo?   _addBarMethod;
    private static MethodInfo?   _addStandaloneBarMethod;
    private static MethodInfo?   _removeBarMethod;
    private static MethodInfo?   _hasBarMethod;
    private static MethodInfo?   _tryGetBarMethod;
    private static FieldInfo?    _barsField;
    private static FieldInfo?    _standaloneDialogsField;
    private static object?       _sideLeftValue;
    private static object?       _sideRightValue;

    public static Type?      HudHotbarType         { get; private set; }
    public static Type?      HudBlockInfoType      { get; private set; }
    public static Type?      HudStandaloneBarType  { get; private set; }
    public static Type?      EdgeBarControllerType { get; private set; }
    public static Type?      EdgeBarConfigType     { get; private set; }
    public static Type?      EdgeBarSideType       { get; private set; }
    public static MethodInfo? GuiBaseOnRenderGUI   { get; private set; }
    public static MethodInfo? AddBarMethod         => _addBarMethod;
    public static bool       IsAvailable           { get; private set; }
    public static bool       HasStandaloneBarApi   { get; private set; }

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
            GuiBaseOnRenderGUI = _guiBaseType.GetMethod(
                "OnRenderGUI",
                BindingFlags.Instance | BindingFlags.Public,
                null,
                new[] { typeof(float) },
                null);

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

            ResolveEdgeBarApi();

            IsAvailable = HudHotbarType != null || HudBlockInfoType != null;
            if (IsAvailable)
            {
                PatchLogger.Info(
                    $"HudUIBridge: ready. hotbar={(HudHotbarType != null ? "OK" : "skip")}, " +
                    $"block-info={(HudBlockInfoType != null ? "OK" : "skip")}, " +
                    $"standalone-bars={(HasStandaloneBarApi ? "OK" : "skip")}.");
            }
            return IsAvailable;
        }
        catch (Exception ex)
        {
            PatchLogger.Warn("HudUIBridge.TryInit", ex);
            return false;
        }
    }

    private static void ResolveEdgeBarApi()
    {
        EdgeBarControllerType = FindType("HudUI.Widgets.EdgeBarController");
        EdgeBarConfigType     = FindType("HudUI.Widgets.EdgeBarConfig");
        EdgeBarSideType       = FindType("HudUI.Widgets.EdgeBarSide");
        HudStandaloneBarType  = FindType("HudUI.Widgets.HudStandaloneBar");

        if (EdgeBarControllerType == null || EdgeBarConfigType == null
            || EdgeBarSideType == null || HudStandaloneBarType == null
            || GuiBaseOnRenderGUI == null)
        {
            PatchLogger.Info(
                "HudUIBridge: standalone bar API unavailable (HudUI 1.1.1+ required for per-bar dragging). " +
                "Falling back to cluster-only mode.");
            return;
        }

        _instanceProp = EdgeBarControllerType.GetProperty(
            "Instance", BindingFlags.Public | BindingFlags.Static);

        _addBarMethod = EdgeBarControllerType.GetMethod(
            "AddBar",
            BindingFlags.Instance | BindingFlags.Public,
            null,
            new[] { typeof(string), EdgeBarSideType, EdgeBarConfigType, typeof(int?) },
            null);

        _addStandaloneBarMethod = EdgeBarControllerType.GetMethod(
            "AddStandaloneBar",
            BindingFlags.Instance | BindingFlags.Public,
            null,
            new[] { typeof(string), EdgeBarConfigType, typeof(ICoreClientAPI) },
            null);

        _removeBarMethod = EdgeBarControllerType.GetMethod(
            "RemoveBar",
            BindingFlags.Instance | BindingFlags.Public,
            null,
            new[] { typeof(string) },
            null);

        _hasBarMethod = EdgeBarControllerType.GetMethod(
            "HasBar",
            BindingFlags.Instance | BindingFlags.Public,
            null,
            new[] { typeof(string) },
            null);

        // TryGetBar has out parameters — look it up by name. There's only one.
        _tryGetBarMethod = EdgeBarControllerType.GetMethod(
            "TryGetBar",
            BindingFlags.Instance | BindingFlags.Public);

        _barsField              = AccessTools.Field(EdgeBarControllerType, "_bars");
        _standaloneDialogsField = AccessTools.Field(EdgeBarControllerType, "_standaloneDialogs");

        try
        {
            _sideLeftValue  = Enum.Parse(EdgeBarSideType, "Left");
            _sideRightValue = Enum.Parse(EdgeBarSideType, "Right");
        }
        catch (Exception ex)
        {
            PatchLogger.Warn("HudUIBridge.ResolveEdgeBarApi (Side enum)", ex);
        }

        HasStandaloneBarApi = _instanceProp != null
                           && _addBarMethod != null
                           && _addStandaloneBarMethod != null
                           && _removeBarMethod != null
                           && _hasBarMethod != null
                           && _tryGetBarMethod != null
                           && _barsField != null
                           && _standaloneDialogsField != null
                           && _sideLeftValue != null
                           && _sideRightValue != null;

        if (!HasStandaloneBarApi)
        {
            PatchLogger.Info(
                $"HudUIBridge: incomplete EdgeBarController surface — " +
                $"Instance={_instanceProp != null}, AddBar={_addBarMethod != null}, " +
                $"AddStandaloneBar={_addStandaloneBarMethod != null}, " +
                $"RemoveBar={_removeBarMethod != null}, HasBar={_hasBarMethod != null}, " +
                $"TryGetBar={_tryGetBarMethod != null}, _bars={_barsField != null}, " +
                $"_standaloneDialogs={_standaloneDialogsField != null}, " +
                $"Side.Left={_sideLeftValue != null}, Side.Right={_sideRightValue != null}.");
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
            if (!_setWindowPosBuilt)
            {
                _setWindowPosBuilt = true;
                _setWindowPos = BuildSetWindowPos(_windowPosProp);
            }
            if (_setWindowPos != null)
            {
                _setWindowPos(dialog, x, y);
                return true;
            }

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
            if (!_readRootSizeBuilt && _rootElementProp != null)
            {
                _readRootSizeBuilt = true;
                _readRootSize = BuildReadRootSize(_rootElementProp);
            }
            if (_readRootSize != null)
            {
                var (cw, ch) = _readRootSize(dialog);
                return (cw, ch);
            }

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

    /// <summary>
    /// <c>(d, x, y) =&gt; ((Dialog)d).WindowPos = new Vector2(x, y)</c>. Null if
    /// the property type has no (float, float) constructor or can't be set.
    /// </summary>
    private static Action<object, float, float>? BuildSetWindowPos(PropertyInfo prop)
    {
        try
        {
            if (prop.DeclaringType == null || !prop.CanWrite) return null;
            var ctor = prop.PropertyType.GetConstructor(new[] { typeof(float), typeof(float) });
            if (ctor == null) return null;

            var d = Expression.Parameter(typeof(object), "d");
            var x = Expression.Parameter(typeof(float), "x");
            var y = Expression.Parameter(typeof(float), "y");
            var body = Expression.Assign(
                Expression.Property(Expression.Convert(d, prop.DeclaringType), prop),
                Expression.New(ctor, x, y));
            return Expression.Lambda<Action<object, float, float>>(body, d, x, y).Compile();
        }
        catch (Exception ex)
        {
            PatchLogger.Warn(nameof(BuildSetWindowPos), ex);
            return null;
        }
    }

    /// <summary>
    /// <c>d =&gt; d.RootElement?.RenderObject?.Size</c> as <c>(X, Y)</c>, typed
    /// against the declared property types. Null when those declared types
    /// don't expose the members (e.g. they're only on subclasses), in which
    /// case the reflection path handles it.
    /// </summary>
    private static System.Func<object, (float, float)>? BuildReadRootSize(PropertyInfo rootProp)
    {
        try
        {
            if (rootProp.DeclaringType == null) return null;
            var renderObjectProp = rootProp.PropertyType.GetProperty("RenderObject", BindingFlags.Instance | BindingFlags.Public);
            if (renderObjectProp == null) return null;
            var sizeProp = renderObjectProp.PropertyType.GetProperty("Size", BindingFlags.Instance | BindingFlags.Public);
            if (sizeProp == null) return null;
            var xField = sizeProp.PropertyType.GetField("X");
            var yField = sizeProp.PropertyType.GetField("Y");
            if (xField == null || yField == null) return null;

            var d    = Expression.Parameter(typeof(object), "d");
            var root = Expression.Variable(rootProp.PropertyType, "root");
            var ro   = Expression.Variable(renderObjectProp.PropertyType, "ro");
            var size = Expression.Variable(sizeProp.PropertyType, "size");
            var ret  = Expression.Label(typeof((float, float)), "ret");
            var tupleCtor = typeof((float, float)).GetConstructor(new[] { typeof(float), typeof(float) })!;
            var zero = Expression.New(tupleCtor, Expression.Constant(0f), Expression.Constant(0f));

            Expression IfNullReturn(ParameterExpression v) =>
                v.Type.IsValueType
                    ? Expression.Empty()
                    : Expression.IfThen(Expression.Equal(v, Expression.Constant(null, v.Type)), Expression.Return(ret, zero));

            var body = Expression.Block(
                new[] { root, ro, size },
                Expression.Assign(root, Expression.Property(Expression.Convert(d, rootProp.DeclaringType), rootProp)),
                IfNullReturn(root),
                Expression.Assign(ro, Expression.Property(root, renderObjectProp)),
                IfNullReturn(ro),
                Expression.Assign(size, Expression.Property(ro, sizeProp)),
                Expression.Label(ret, Expression.New(tupleCtor,
                    Expression.Convert(Expression.Field(size, xField), typeof(float)),
                    Expression.Convert(Expression.Field(size, yField), typeof(float)))));

            return Expression.Lambda<System.Func<object, (float, float)>>(body, d).Compile();
        }
        catch (Exception ex)
        {
            PatchLogger.Warn(nameof(BuildReadRootSize), ex);
            return null;
        }
    }

    // ---- EdgeBarController helpers (HudUI 1.1.1+) -------------------------

    public static object? GetEdgeBarController()
        => _instanceProp?.GetValue(null);

    public static bool TryGetBar(object controller, string id,
                                 out object? side, out object? config)
    {
        side   = null;
        config = null;
        if (_tryGetBarMethod == null) return false;
        try
        {
            var args = new object?[] { id, null, null };
            var ok = (bool)_tryGetBarMethod.Invoke(controller, args)!;
            if (ok)
            {
                side   = args[1];
                config = args[2];
            }
            return ok;
        }
        catch (Exception ex)
        {
            PatchLogger.Warn(nameof(TryGetBar), ex);
            return false;
        }
    }

    public static bool HasBar(object controller, string id)
    {
        if (_hasBarMethod == null) return false;
        try { return (bool)_hasBarMethod.Invoke(controller, new object[] { id })!; }
        catch (Exception ex) { PatchLogger.Warn(nameof(HasBar), ex); return false; }
    }

    public static void RemoveBar(object controller, string id)
    {
        if (_removeBarMethod == null) return;
        try { _removeBarMethod.Invoke(controller, new object[] { id }); }
        catch (Exception ex) { PatchLogger.Warn(nameof(RemoveBar), ex); }
    }

    public static bool AddStandaloneBar(object controller, string id,
                                        object config, ICoreClientAPI capi)
    {
        if (_addStandaloneBarMethod == null) return false;
        try
        {
            _addStandaloneBarMethod.Invoke(controller, new object[] { id, config, capi });
            return true;
        }
        catch (Exception ex)
        {
            PatchLogger.Warn($"{nameof(AddStandaloneBar)}({id})", ex);
            return false;
        }
    }

    /// <summary>
    /// Enumerates a snapshot of the currently-registered (non-standalone)
    /// bars on the controller. Safe to call <c>RemoveBar</c> on each id
    /// during iteration since we copy the list first.
    /// </summary>
    public static IEnumerable<(string id, object side, object config)>
        EnumerateRegisteredBars(object controller)
    {
        if (_barsField == null) yield break;

        var listObj = _barsField.GetValue(controller) as IEnumerable;
        if (listObj == null) yield break;

        var copy = new List<object>();
        foreach (var item in listObj) if (item != null) copy.Add(item);

        foreach (var tuple in copy)
        {
            var t = tuple.GetType();
            var idField     = t.GetField("Item1");
            var sideField   = t.GetField("Item2");
            var configField = t.GetField("Item3");
            if (idField == null || sideField == null || configField == null) continue;

            var id     = idField.GetValue(tuple) as string;
            var side   = sideField.GetValue(tuple);
            var config = configField.GetValue(tuple);
            if (id == null || side == null || config == null) continue;

            yield return (id, side, config);
        }
    }

    /// <summary>
    /// Looks up the open <c>HudStandaloneBar</c> dialog for a given id.
    /// Returns null if no standalone bar with that id is currently open.
    /// </summary>
    public static GuiDialog? FindStandaloneDialog(object controller, string id)
    {
        if (_standaloneDialogsField == null) return null;

        var listObj = _standaloneDialogsField.GetValue(controller) as IEnumerable;
        if (listObj == null) return null;

        foreach (var tuple in listObj)
        {
            if (tuple == null) continue;
            var t = tuple.GetType();
            var idField     = t.GetField("Item1");
            var dialogField = t.GetField("Item2");
            if (idField == null || dialogField == null) continue;

            if (idField.GetValue(tuple) as string == id)
                return dialogField.GetValue(tuple) as GuiDialog;
        }
        return null;
    }

    public static bool IsLeftSide(object sideEnumValue)
        => _sideLeftValue != null && sideEnumValue.Equals(_sideLeftValue);

    public static void Dispose()
    {
        IsAvailable             = false;
        HasStandaloneBarApi     = false;
        HudHotbarType           = null;
        HudBlockInfoType        = null;
        HudStandaloneBarType    = null;
        EdgeBarControllerType   = null;
        EdgeBarConfigType       = null;
        EdgeBarSideType         = null;
        GuiBaseOnRenderGUI      = null;
        _guiBaseType            = null;
        _windowPosProp          = null;
        _windowSizeProp         = null;
        _setWindowPos           = null;
        _setWindowPosBuilt      = false;
        _readRootSize           = null;
        _readRootSizeBuilt      = false;
        _rootElementProp        = null;
        _renderObjectProp       = null;
        _sizeProp               = null;
        _sizeXField             = null;
        _sizeYField             = null;
        _instanceProp           = null;
        _addBarMethod           = null;
        _addStandaloneBarMethod = null;
        _removeBarMethod        = null;
        _hasBarMethod           = null;
        _tryGetBarMethod        = null;
        _barsField              = null;
        _standaloneDialogsField = null;
        _sideLeftValue          = null;
        _sideRightValue         = null;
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
}
