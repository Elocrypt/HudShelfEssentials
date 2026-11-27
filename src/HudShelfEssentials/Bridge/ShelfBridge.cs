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

    // Per-frame position reader. Several patches call
    // TryComputeAbsoluteTarget every frame (sanity gear, HudUI bars), so
    // reading HudPosition goes through a compiled delegate instead of
    // PropertyInfo.GetValue + enum ToString, which boxed and allocated a
    // string per call. Built lazily from the handle's runtime type.
    private Func<object, (int Anchor, double OffsetX, double OffsetY)>? _readPosition;
    private string[]? _anchorNames;     // HudAnchor value -> name
    private bool      _readerBuildFailed;
    private bool      _applyWarnedOnce;

    // IRegisteredHud.MoveBy(dx, dy), HudShelf 0.3.3+. Null on older HudShelf.
    private Action<object, double, double>? _moveBy;
    private bool _moveByResolved;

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
            if (!TryReadPosition(handle, out var anchorName, out var offsetX, out var offsetY))
                return false;

            double screenW = _capi.Render.FrameWidth;
            double screenH = _capi.Render.FrameHeight;

            (absX, absY) = TopLeft(anchorName, offsetX, offsetY, hudW, hudH, screenW, screenH);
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
    /// Read a handle's current anchor name and offsets without allocating.
    /// </summary>
    public bool TryReadPosition(object? handle, out string? anchorName, out double offsetX, out double offsetY)
    {
        anchorName = null;
        offsetX = offsetY = 0;
        if (handle == null || !IsAvailable) return false;

        // Prefer the public interface so the compiled accessor never
        // touches HudShelf's internal RegisteredHud type.
        if (_readPosition == null &&
            !BuildPositionReader(FindType("HudShelf.IRegisteredHud") ?? handle.GetType()))
        {
            return false;
        }

        var (anchor, x, y) = _readPosition!(handle);
        anchorName = anchor >= 0 && anchor < _anchorNames!.Length ? _anchorNames[anchor] : null;
        offsetX = x;
        offsetY = y;
        return true;
    }

    /// <summary>
    /// Screen top-left of a HUD of size (<paramref name="hudW"/>, <paramref name="hudH"/>)
    /// at the given anchor and offsets. Mirrors <c>HudShelf.Bounds.SnapMath.TopLeft</c>.
    /// </summary>
    public static (double X, double Y) TopLeft(
        string? anchorName, double offsetX, double offsetY,
        double hudW, double hudH, double screenW, double screenH)
    {
        var (anchorX, anchorY) = AnchorScreenPoint(anchorName, screenW, screenH);
        var (refX, refY)       = HudReferencePoint(anchorName, hudW, hudH);
        return (anchorX + offsetX - refX, anchorY + offsetY - refY);
    }

    /// <summary>
    /// Move a registered HUD by a screen-pixel delta through HudShelf
    /// (clamped, persisted, delivered to its OnPositionChanged). False if
    /// the installed HudShelf predates <c>IRegisteredHud.MoveBy</c> (0.3.3).
    /// </summary>
    public bool TryMoveBy(object? handle, double dx, double dy)
    {
        if (handle == null || !IsAvailable) return false;

        if (!_moveByResolved)
        {
            _moveByResolved = true;
            try
            {
                var iface = FindType("HudShelf.IRegisteredHud");
                var method = iface?.GetMethod("MoveBy", new[] { typeof(double), typeof(double) });
                if (iface != null && method != null)
                {
                    var h  = Expression.Parameter(typeof(object), "h");
                    var x  = Expression.Parameter(typeof(double), "dx");
                    var y  = Expression.Parameter(typeof(double), "dy");
                    var call = Expression.Call(Expression.Convert(h, iface), method, x, y);
                    _moveBy = Expression.Lambda<Action<object, double, double>>(call, h, x, y).Compile();
                }
                else
                {
                    _capi.Logger.Notification(
                        "[HudShelfEssentials] Installed HudShelf has no IRegisteredHud.MoveBy (needs 0.3.3+); " +
                        "docked HUDs won't follow.");
                }
            }
            catch (Exception ex)
            {
                _capi.Logger.Warning("[HudShelfEssentials] Could not bind IRegisteredHud.MoveBy: {0}", ex.Message);
            }
        }

        if (_moveBy == null) return false;
        _moveBy(handle, dx, dy);
        return true;
    }

    /// <summary>
    /// Compile <c>h =&gt; ((int)h.CurrentPosition.Anchor, .OffsetX, .OffsetY)</c>
    /// for the handle type, and map anchor values to names once.
    /// </summary>
    private bool BuildPositionReader(Type handleType)
    {
        if (_readerBuildFailed) return false;

        try
        {
            var posProp = handleType.GetProperty("CurrentPosition")
                          ?? throw new MissingMemberException(handleType.FullName, "CurrentPosition");
            var posType = posProp.PropertyType;
            var anchorProp = posType.GetProperty("Anchor")
                             ?? throw new MissingMemberException(posType.FullName, "Anchor");
            var offXProp = posType.GetProperty("OffsetX")
                           ?? throw new MissingMemberException(posType.FullName, "OffsetX");
            var offYProp = posType.GetProperty("OffsetY")
                           ?? throw new MissingMemberException(posType.FullName, "OffsetY");

            var h   = Expression.Parameter(typeof(object), "h");
            var pos = Expression.Variable(posType, "pos");
            var ctor = typeof(ValueTuple<int, double, double>)
                .GetConstructor(new[] { typeof(int), typeof(double), typeof(double) })!;
            var body = Expression.Block(
                new[] { pos },
                Expression.Assign(pos, Expression.Property(Expression.Convert(h, handleType), posProp)),
                Expression.New(ctor,
                    Expression.Convert(Expression.Property(pos, anchorProp), typeof(int)),
                    Expression.Convert(Expression.Property(pos, offXProp), typeof(double)),
                    Expression.Convert(Expression.Property(pos, offYProp), typeof(double))));

            _readPosition = Expression
                .Lambda<Func<object, (int, double, double)>>(body, h)
                .Compile();

            var anchorType = anchorProp.PropertyType;
            var max = 0;
            foreach (var v in Enum.GetValues(anchorType)) max = Math.Max(max, Convert.ToInt32(v));
            _anchorNames = new string[max + 1];
            foreach (var v in Enum.GetValues(anchorType)) _anchorNames[Convert.ToInt32(v)] = v.ToString()!;

            return true;
        }
        catch (Exception ex)
        {
            _readerBuildFailed = true;
            _capi.Logger.Warning(
                "[HudShelfEssentials] Could not build HudPosition reader; positions will not apply: {0}", ex.Message);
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
