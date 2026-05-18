using System;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Vintagestory.API.Client;
using Vintagestory.API.Config;

namespace HudShelf.Essentials.Bridge;

/// <summary>
/// Reflection-only bridge to the HudShelf library. We never reference
/// <c>hudshelf.dll</c> directly so the mod loads cleanly when HudShelf is absent.
/// </summary>
/// <remarks>
/// <para>
/// <b>Positioning recipe.</b> Despite their name, <c>absFixedX</c> and
/// <c>absFixedY</c> on <see cref="ElementBounds"/> are computed outputs
/// of <c>CalcWorldBounds</c>, not inputs — writes to them are silently
/// clobbered. The actual position inputs are <c>fixedX</c> /
/// <c>fixedY</c>, scaled by the GUI scale and added to a parent-derived
/// <c>absMargin</c>:
/// </para>
/// <code>
///   absFixedX = fixedX × guiScale
///   absFixedY = fixedY × guiScale
///   absX      = absMarginX + absFixedX
///   absY      = absMarginY + absFixedY
/// </code>
/// <para>
/// To land the bound's top-left at screen pixel <c>(targetX, targetY)</c>:
/// </para>
/// <code>
///   guiScale       = bounds.OuterWidth / bounds.fixedWidth
///   bounds.fixedX  = (targetX − bounds.absMarginX) / guiScale
///   bounds.fixedY  = (targetY − bounds.absMarginY) / guiScale
/// </code>
/// <para>
/// <c>absMarginX</c> / <c>absMarginY</c> are parent-derived anchor pixels.
/// For the vanilla hotbar (composer.Bounds.Alignment = CenterBottom on a
/// 3840×2100 frame with bound size 1275×150) absMargin sits at
/// (1282.5, 1950) — the bound's TL when anchored CenterBottom of screen.
/// Crucially, absMargin is sticky: it stays at that value even after we
/// set Alignment=None and through multiple CalcWorldBounds calls, so we
/// can rely on it as a stable reference.
/// </para>
/// <para>
/// <b>Inner content follows automatically.</b> Vanilla HUDs typically use
/// a two-bounds pattern: <c>composer.Bounds</c> is an outer FlatCopy
/// wrapping an inner dialogBounds that holds all the children (slot
/// grids, statbars, BG). <c>BeginChildElements(dialogBounds)</c>
/// reparents the inner onto the outer. So when we set fixedX/fixedY on
/// the outer and call CalcWorldBounds, the whole tree re-anchors against
/// the moved outer through the parent chain — the inner shifts to its
/// CenterBottom+(0,5)-of-outer position, slot grids and bars follow. No
/// need to touch the inner directly.
/// </para>
/// </remarks>
internal sealed class ShelfBridge
{
    private readonly ICoreClientAPI _capi;

    // Resolved once in TryInit, reused per registration.
    private object?     _shelfApi;
    private MethodInfo? _registerMethod;
    private Type?       _hudRegistrationType;
    private Type?       _hudAnchorType;

    // Cache of HudAnchor enum values keyed by name. Lazily populated by
    // GetAnchorOrFallback so callers can pick the right anchor per HUD
    // (e.g. TopCenter for the block-info dialog) without us having to
    // pre-parse every value.
    private readonly System.Collections.Generic.Dictionary<string, object> _anchorCache = new();
    private object?     _anchorBottomCenter;

    // Per-frame reflection cache for ApplyCurrentPosition.
    private PropertyInfo? _currentPositionProp;
    private bool          _hudPositionInspected;
    private PropertyInfo? _hudPosAnchor;
    private PropertyInfo? _hudPosOffsetX;
    private PropertyInfo? _hudPosOffsetY;
    private bool          _applyWarnedOnce;

    public bool IsAvailable { get; private set; }

    public ShelfBridge(ICoreClientAPI capi) { _capi = capi; }

    public bool TryInit()
    {
        try
        {
            var modSystemType = FindType("HudShelf.HudShelfModSystem")
                             ?? FindType("HudShelf.Core.HudShelfModSystem");
            if (modSystemType == null) return false;

            var modSystem = _capi.ModLoader.GetModSystem(modSystemType.FullName);
            if (modSystem == null) return false;

            var apiProp = modSystemType.GetProperty("Api", BindingFlags.Public | BindingFlags.Instance);
            _shelfApi = apiProp?.GetValue(modSystem);
            if (_shelfApi == null) return false;

            var apiType = _shelfApi.GetType();
            _hudRegistrationType = FindType("HudShelf.HudRegistration")
                                ?? FindType("HudShelf.Api.HudRegistration");
            _hudAnchorType       = FindType("HudShelf.HudAnchor")
                                ?? FindType("HudShelf.Api.HudAnchor");

            if (_hudRegistrationType == null || _hudAnchorType == null) return false;

            _registerMethod = apiType.GetMethod("Register", new[] { _hudRegistrationType });
            if (_registerMethod == null) return false;

            _anchorBottomCenter = Enum.Parse(_hudAnchorType, "BottomCenter");
            _anchorCache["BottomCenter"] = _anchorBottomCenter;

            IsAvailable = true;
            return true;
        }
        catch (Exception ex)
        {
            _capi.Logger.Warning("[HudShelfEssentials] Bridge init failed: {0}", ex.Message);
            IsAvailable = false;
            return false;
        }
    }

    public object? Register(
        string id,
        GuiDialog dialog,
        double defaultOffsetX,
        double defaultOffsetY,
        Func<(double width, double height)> getBounds,
        Action<object> onPositionChanged,
        string defaultAnchorName = "BottomCenter")
    {
        if (!IsAvailable) return null;

        if (!_propsLogged)
        {
            var names = string.Join(", ",
                _hudRegistrationType!.GetProperties().Select(p => $"{p.Name}:{p.PropertyType.Name}"));
            _capi.Logger.Notification(
                "[HudShelfEssentials] HudRegistration properties = {0}", names);
            _propsLogged = true;
        }

        try
        {
            var reg = Activator.CreateInstance(_hudRegistrationType!)!;
            var anchor = GetAnchorOrFallback(defaultAnchorName);

            SetPropOrWarn(reg, "Id",             id);
            SetPropOrWarn(reg, "Element",        dialog);
            SetPropOrWarn(reg, "DefaultAnchor",  anchor);
            SetPropOrWarn(reg, "DefaultOffsetX", defaultOffsetX);
            SetPropOrWarn(reg, "DefaultOffsetY", defaultOffsetY);
            SetPropOrWarn(reg, "DisplayName",    id);

            var getBoundsProp = _hudRegistrationType!.GetProperty("GetBounds");
            if (getBoundsProp != null)
            {
                try
                {
                    var del = BuildGetBoundsDelegate(getBoundsProp.PropertyType, getBounds);
                    getBoundsProp.SetValue(reg, del);
                }
                catch (Exception ex)
                {
                    _capi.Logger.Warning(
                        "[HudShelfEssentials] Set GetBounds failed (delegate type {0}): {1}",
                        getBoundsProp.PropertyType, ex.Message);
                }
            }

            var onChangedProp = _hudRegistrationType.GetProperty("OnPositionChanged");
            if (onChangedProp != null)
            {
                try
                {
                    var del = BuildPositionChangedDelegate(onChangedProp.PropertyType, onPositionChanged);
                    onChangedProp.SetValue(reg, del);
                }
                catch (Exception ex)
                {
                    _capi.Logger.Warning(
                        "[HudShelfEssentials] Set OnPositionChanged failed (delegate type {0}): {1}",
                        onChangedProp.PropertyType, ex.Message);
                }
            }

            var handle = _registerMethod!.Invoke(_shelfApi, new[] { reg });
            if (handle == null)
            {
                _capi.Logger.Warning(
                    "[HudShelfEssentials] Register('{0}') returned null — HudShelf rejected the registration.", id);
            }
            else
            {
                _capi.Logger.Notification(
                    "[HudShelfEssentials] Register('{0}') OK — handle type={1}", id, handle.GetType().FullName);
            }
            return handle;
        }
        catch (Exception ex)
        {
            _capi.Logger.Warning("[HudShelfEssentials] Register('{0}') threw: {1}", id, ex);
            return null;
        }
    }

    private static bool _propsLogged;

    /// <summary>
    /// Lazily resolves a <c>HudShelf.HudAnchor</c> enum value by name.
    /// Falls back to <c>BottomCenter</c> on a typo or if HudShelf added /
    /// renamed an enum value between versions, with a one-shot log warning
    /// for the unrecognised name. Cached results survive across calls.
    /// </summary>
    private object GetAnchorOrFallback(string anchorName)
    {
        if (_anchorCache.TryGetValue(anchorName, out var cached)) return cached;
        if (_hudAnchorType == null) return _anchorBottomCenter!;

        try
        {
            var parsed = Enum.Parse(_hudAnchorType, anchorName);
            _anchorCache[anchorName] = parsed;
            return parsed;
        }
        catch (Exception ex)
        {
            _capi.Logger.Warning(
                "[HudShelfEssentials] Unknown HudAnchor '{0}', falling back to BottomCenter: {1}",
                anchorName, ex.Message);
            // Cache the fallback so we don't log this on every call.
            _anchorCache[anchorName] = _anchorBottomCenter!;
            return _anchorBottomCenter!;
        }
    }

    private void SetPropOrWarn(object target, string name, object value)
    {
        var prop = target.GetType().GetProperty(name);
        if (prop == null)
        {
            _capi.Logger.Warning(
                "[HudShelfEssentials] HudRegistration.{0} not found — registration may be incomplete.", name);
            return;
        }

        try
        {
            if (value != null
                && !prop.PropertyType.IsInstanceOfType(value)
                && prop.PropertyType.IsPrimitive)
            {
                value = Convert.ChangeType(value, prop.PropertyType);
            }
            prop.SetValue(target, value);
        }
        catch (Exception ex)
        {
            _capi.Logger.Warning(
                "[HudShelfEssentials] Set HudRegistration.{0} = '{1}' ({2}) failed: {3}",
                name, value, value?.GetType().Name ?? "null", ex.Message);
        }
    }

    /// <summary>
    /// Computes the absolute screen-pixel target (top-left) for a HUD of
    /// the given size, given the handle's current anchor + offset. Does
    /// not apply anything — returns the coordinates so the caller can do
    /// what it wants with them.
    /// </summary>
    public bool TryComputeAbsoluteTarget(
        object? handle,
        double  hudW,
        double  hudH,
        out double absX,
        out double absY)
    {
        absX = 0;
        absY = 0;

        if (handle == null || !IsAvailable) return false;

        try
        {
            _currentPositionProp ??= handle.GetType().GetProperty("CurrentPosition");
            var currentPos = _currentPositionProp?.GetValue(handle);
            if (currentPos == null) return false;

            if (!_hudPositionInspected)
            {
                _hudPositionInspected = true;
                var posType = currentPos.GetType();
                var members = string.Join(", ",
                    posType.GetProperties().Select(p => $"{p.Name}:{p.PropertyType.Name}"));
                _capi.Logger.Notification(
                    "[HudShelfEssentials] HudPosition properties = {0}", members);

                _hudPosAnchor  = posType.GetProperty("Anchor");
                _hudPosOffsetX = posType.GetProperty("OffsetX");
                _hudPosOffsetY = posType.GetProperty("OffsetY");

                if (_hudPosAnchor == null || _hudPosOffsetX == null || _hudPosOffsetY == null)
                {
                    _capi.Logger.Warning(
                        "[HudShelfEssentials] HudPosition is missing one of Anchor/OffsetX/OffsetY — " +
                        "drag positions will not apply.");
                }
            }

            if (_hudPosAnchor == null || _hudPosOffsetX == null || _hudPosOffsetY == null)
                return false;

            var anchorName = _hudPosAnchor.GetValue(currentPos)?.ToString();
            var offsetX    = Convert.ToDouble(_hudPosOffsetX.GetValue(currentPos));
            var offsetY    = Convert.ToDouble(_hudPosOffsetY.GetValue(currentPos));

            double screenW = _capi.Render.FrameWidth;
            double screenH = _capi.Render.FrameHeight;

            var (anchorX, anchorY) = AnchorScreenPoint(anchorName, screenW, screenH);
            var (refX, refY)       = HudReferencePoint(anchorName, hudW, hudH);
            absX = anchorX + offsetX - refX;
            absY = anchorY + offsetY - refY;
            return true;
        }
        catch (Exception ex)
        {
            if (!_applyWarnedOnce)
            {
                _applyWarnedOnce = true;
                _capi.Logger.Warning(
                    "[HudShelfEssentials] TryComputeAbsoluteTarget failed: {0}", ex.Message);
            }
            return false;
        }
    }

    /// <summary>
    /// Applies HudShelf's current position to <paramref name="bounds"/>.
    /// Writes <c>fixedX</c> / <c>fixedY</c> (the actual position inputs)
    /// adjusted by <c>absMargin</c> so the bound's top-left lands at the
    /// computed screen pixel target. See the class remarks for why this
    /// is the right field set instead of the previously-attempted
    /// <c>absFixedX</c> / <c>absFixedY</c>.
    /// </summary>
    public bool ApplyCurrentPosition(object? handle, ElementBounds bounds)
    {
        if (handle == null || !IsAvailable) return false;

        if (!TryComputeAbsoluteTarget(handle, bounds.OuterWidth, bounds.OuterHeight,
                                      out var targetAbsX, out var targetAbsY))
        {
            return false;
        }

        // Derive GUI scale from the bound itself: OuterWidth is the
        // physical-pixel size, fixedWidth is the logical-pixel size. Their
        // ratio is the current scale factor. Survives any future change to
        // VS's GUI-scale API without code changes.
        //
        // Special case: FitToChildren composers (block-info, autosized
        // dialogs) have fixedWidth == 0 because their size is determined
        // by their children. Falling back to a literal 1.0 here produces
        // a ~7.5 physical-pixel drift between drag-drop location and
        // content position at the standard 1.5× scale, because
        // CalcWorldBounds will multiply by the *real* GUI scale anyway.
        // RuntimeEnv.GUIScale is the right fallback because it's exactly
        // what CalcWorldBounds reads internally.
        double guiScale;
        if (bounds.fixedWidth > 0)
        {
            guiScale = bounds.OuterWidth / bounds.fixedWidth;
        }
        else
        {
            guiScale = RuntimeEnv.GUIScale;
        }
        if (guiScale <= 0) guiScale = 1.0;

        double anchorAbsX = bounds.absMarginX;
        double anchorAbsY = bounds.absMarginY;

        // Inputs to CalcWorldBounds, all in logical units except where noted.
        bounds.Alignment    = EnumDialogArea.None;
        bounds.fixedOffsetX = 0;
        bounds.fixedOffsetY = 0;
        bounds.fixedX       = (targetAbsX - anchorAbsX) / guiScale;
        bounds.fixedY       = (targetAbsY - anchorAbsY) / guiScale;
        bounds.CalcWorldBounds();
        return true;
    }

    // ---- coordinate math (mirrors HudShelf.Bounds.SnapMath) ----------------

    private static (double X, double Y) AnchorScreenPoint(string? name, double sw, double sh)
    {
        double x = name switch
        {
            "TopLeft"    or "CenterLeft"   or "BottomLeft"   => 0.0,
            "TopCenter"  or "Center"       or "BottomCenter" => sw / 2.0,
            "TopRight"   or "CenterRight"  or "BottomRight"  => sw,
            _ => 0.0,
        };
        double y = name switch
        {
            "TopLeft"    or "TopCenter"    or "TopRight"     => 0.0,
            "CenterLeft" or "Center"       or "CenterRight"  => sh / 2.0,
            "BottomLeft" or "BottomCenter" or "BottomRight"  => sh,
            _ => 0.0,
        };
        return (x, y);
    }

    private static (double X, double Y) HudReferencePoint(string? name, double hw, double hh)
    {
        double x = name switch
        {
            "TopLeft"    or "CenterLeft"   or "BottomLeft"   => 0.0,
            "TopCenter"  or "Center"       or "BottomCenter" => hw / 2.0,
            "TopRight"   or "CenterRight"  or "BottomRight"  => hw,
            _ => 0.0,
        };
        double y = name switch
        {
            "TopLeft"    or "TopCenter"    or "TopRight"     => 0.0,
            "CenterLeft" or "Center"       or "CenterRight"  => hh / 2.0,
            "BottomLeft" or "BottomCenter" or "BottomRight"  => hh,
            _ => 0.0,
        };
        return (x, y);
    }

    // ---- delegate / type helpers -------------------------------------------

    private static Type? FindType(string fullName)
    {
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            var t = asm.GetType(fullName, throwOnError: false);
            if (t != null) return t;
        }
        return null;
    }

    private static Delegate BuildGetBoundsDelegate(Type delegateType, Func<(double, double)> source)
    {
        var method = source.Method;
        return Delegate.CreateDelegate(delegateType, source.Target, method);
    }

    private static Delegate BuildPositionChangedDelegate(Type delegateType, Action<object> source)
    {
        var invoke    = delegateType.GetMethod("Invoke")
                        ?? throw new InvalidOperationException(
                            $"Delegate type {delegateType} has no Invoke method.");
        var paramType = invoke.GetParameters()[0].ParameterType;

        var param = Expression.Parameter(paramType, "pos");
        var body  = Expression.Invoke(
            Expression.Constant(source),
            Expression.Convert(param, typeof(object)));
        var lambda = Expression.Lambda(delegateType, body, param);
        return lambda.Compile();
    }
}
