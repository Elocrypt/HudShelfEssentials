using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;

namespace HudShelf.Essentials.Patches;

/// <summary>
/// Harmony patches against HudShelf itself.
///
/// As of HudShelf 0.3.x, <c>HitTester.TryGetHudRect</c> reads
/// <c>Element.SingleComposer.Bounds</c> for hit-test coordinates. That works
/// for HUDs that store their composer at <c>Composers["single"]</c> (the
/// default key targeted by <c>GuiDialog.SingleComposer</c>), but vanilla HUDs
/// — <c>HudHotbar</c> with <c>Composers["hotbar"]</c>, <c>HudStatbar</c> with
/// <c>Composers["statbar"]</c>, etc. — leave <c>SingleComposer</c> null.
/// HudShelf's <c>EditModeRenderer</c> has a fallback path that computes the
/// rect from <c>CurrentPosition + GetBounds</c>, but <c>DragController</c>
/// does not — it calls <c>HitTester.Find</c> directly, so clicks on vanilla
/// HUDs silently miss.
///
/// This patch installs a postfix on <c>TryGetHudRect</c> that runs only when
/// the primary path failed, and re-derives the rect from
/// <c>RegisteredHud.CurrentPosition</c> plus <c>HudRegistration.GetBounds()</c>
/// — i.e., exactly what <c>EditModeRenderer</c> already does.
///
/// HudShelf 0.3.3 does this fallback itself, so the patch is only applied
/// to older HudShelf builds. That matters for performance as well: this
/// postfix runs on every hit test, which in edit mode is every HUD every
/// frame, and it reads through PropertyInfo and DynamicInvoke.
///
/// The patch is best-effort: if any required type or member can't be
/// resolved, the patch is skipped with a single log line. The rest of the
/// mod (registration, position application, persistence) continues to work;
/// only drag input is affected.
/// </summary>
internal static class HudShelfPatches
{
    // Cached reflection handles — resolved once during TryApply and reused
    // from the per-frame hit-test path.
    private static PropertyInfo? _registrationProp;     // RegisteredHud.Registration -> HudRegistration
    private static PropertyInfo? _currentPositionProp;  // RegisteredHud.CurrentPosition -> HudPosition
    private static PropertyInfo? _getBoundsProp;        // HudRegistration.GetBounds -> Func<(double,double)>
    private static PropertyInfo? _anchorProp;           // HudPosition.Anchor -> HudAnchor
    private static PropertyInfo? _offsetXProp;          // HudPosition.OffsetX -> double
    private static PropertyInfo? _offsetYProp;          // HudPosition.OffsetY -> double

    /// <summary>First HudShelf version with the native fallback.</summary>
    private static readonly Version NativeFallbackVersion = new(0, 3, 3);

    public static bool TryApply(Harmony harmony)
    {
        try
        {
            var hitTesterType        = ResolveType("HudShelf.Bounds.HitTester");

            var shelfVersion = hitTesterType?.Assembly.GetName().Version;
            if (shelfVersion != null && shelfVersion >= NativeFallbackVersion)
            {
                PatchLogger.Info(
                    $"HudShelf {shelfVersion} hit-tests multi-composer HUDs natively; " +
                    "HitTester patch not needed.");
                return true;
            }

            var registeredHudType    = ResolveType("HudShelf.Internal.RegisteredHud");
            var hudRegistrationType  = ResolveType("HudShelf.HudRegistration")
                                    ?? ResolveType("HudShelf.Api.HudRegistration");
            var hudPositionType      = ResolveType("HudShelf.HudPosition");

            if (hitTesterType == null || registeredHudType == null ||
                hudRegistrationType == null || hudPositionType == null)
            {
                PatchLogger.Info(
                    "HudShelf HitTester patch skipped — required types not all resolvable. " +
                    "Drag clicks on vanilla HUDs may not register. " +
                    $"HitTester={hitTesterType?.FullName ?? "MISSING"}, " +
                    $"RegisteredHud={registeredHudType?.FullName ?? "MISSING"}, " +
                    $"HudRegistration={hudRegistrationType?.FullName ?? "MISSING"}, " +
                    $"HudPosition={hudPositionType?.FullName ?? "MISSING"}.");
                return false;
            }

            var tryGetMethod = hitTesterType.GetMethod(
                "TryGetHudRect",
                BindingFlags.Public | BindingFlags.Static);

            if (tryGetMethod == null)
            {
                PatchLogger.Info(
                    $"HudShelf {hitTesterType.FullName}.TryGetHudRect not found. " +
                    "Drag clicks on vanilla HUDs may not register.");
                return false;
            }

            _registrationProp    = registeredHudType.GetProperty("Registration");
            _currentPositionProp = registeredHudType.GetProperty("CurrentPosition");
            _getBoundsProp       = hudRegistrationType.GetProperty("GetBounds");
            _anchorProp          = hudPositionType.GetProperty("Anchor");
            _offsetXProp         = hudPositionType.GetProperty("OffsetX");
            _offsetYProp         = hudPositionType.GetProperty("OffsetY");

            if (_registrationProp == null || _currentPositionProp == null ||
                _getBoundsProp    == null || _anchorProp          == null ||
                _offsetXProp      == null || _offsetYProp         == null)
            {
                PatchLogger.Info(
                    "HudShelf HitTester patch skipped — one or more expected properties not found. " +
                    $"Registration={(_registrationProp != null)}, " +
                    $"CurrentPosition={(_currentPositionProp != null)}, " +
                    $"GetBounds={(_getBoundsProp != null)}, " +
                    $"Anchor={(_anchorProp != null)}, " +
                    $"OffsetX={(_offsetXProp != null)}, " +
                    $"OffsetY={(_offsetYProp != null)}.");
                return false;
            }

            harmony.Patch(
                tryGetMethod,
                postfix: new HarmonyMethod(typeof(HudShelfPatches), nameof(TryGetHudRect_Postfix)));

            PatchLogger.Info(
                "Patched HudShelf HitTester.TryGetHudRect with anchor+offset fallback. " +
                "Drag clicks on vanilla HUDs should now register.");
            return true;
        }
        catch (Exception ex)
        {
            PatchLogger.Warn(nameof(TryApply), ex);
            return false;
        }
    }

    /// <summary>
    /// Postfix on HudShelf's <c>HitTester.TryGetHudRect</c>. Only runs the
    /// fallback path when the original returned false (i.e. when
    /// <c>SingleComposer.Bounds</c> was unavailable). Mirrors
    /// <c>EditModeRenderer</c>'s second branch so the rect we feed into
    /// <c>DragController.OnMouseDown</c> matches the rect the outline is
    /// drawn at.
    /// </summary>
    public static void TryGetHudRect_Postfix(
        object hud,
        double screenW, double screenH,
        ref double left, ref double top, ref double width, ref double height,
        ref bool __result)
    {
        if (__result) return; // primary path succeeded; leave its values alone.
        if (_registrationProp == null) return;

        try
        {
            var registration = _registrationProp.GetValue(hud);
            if (registration == null) return;

            // Call HudRegistration.GetBounds() to get (width, height).
            if (_getBoundsProp!.GetValue(registration) is not Delegate getBoundsDel) return;
            var size = getBoundsDel.DynamicInvoke();
            if (size == null) return;

            var (bw, bh) = ReadTupleDoubles(size);
            if (bw <= 0 || bh <= 0) return;

            // Read RegisteredHud.CurrentPosition (HudPosition struct).
            var pos = _currentPositionProp!.GetValue(hud);
            if (pos == null) return;

            var anchorName = _anchorProp!.GetValue(pos)?.ToString();
            var offsetX    = Convert.ToDouble(_offsetXProp!.GetValue(pos) ?? 0.0);
            var offsetY    = Convert.ToDouble(_offsetYProp!.GetValue(pos) ?? 0.0);

            var (anchorX, anchorY) = AnchorScreenPoint(anchorName, screenW, screenH);
            var (refX, refY)       = HudReferencePoint(anchorName, bw, bh);

            left   = anchorX + offsetX - refX;
            top    = anchorY + offsetY - refY;
            width  = bw;
            height = bh;
            __result = true;
        }
        catch
        {
            // Best-effort. Leave __result as false (original behavior).
        }
    }

    // ---- helpers -----------------------------------------------------------

    /// <summary>
    /// Extracts two doubles from a runtime <c>ValueTuple&lt;double, double&gt;</c>.
    /// Done by reflection because the patch is compiled against a generic
    /// <see cref="Delegate"/> rather than the concrete <c>Func</c> type.
    /// </summary>
    private static (double, double) ReadTupleDoubles(object tuple)
    {
        try
        {
            var t = tuple.GetType();
            var item1 = t.GetField("Item1")?.GetValue(tuple);
            var item2 = t.GetField("Item2")?.GetValue(tuple);
            return (Convert.ToDouble(item1 ?? 0.0), Convert.ToDouble(item2 ?? 0.0));
        }
        catch
        {
            return (0, 0);
        }
    }

    /// <summary>
    /// Screen-space point corresponding to a HudShelf anchor name. Mirrors
    /// <c>HudShelf.Bounds.SnapMath.AnchorScreenPoint</c>.
    /// </summary>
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

    /// <summary>
    /// The HUD's reference point relative to its own top-left corner. Mirrors
    /// <c>HudShelf.Bounds.SnapMath.HudReferencePoint</c>.
    /// </summary>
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

    private static Type? ResolveType(string fullName)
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
        _registrationProp    = null;
        _currentPositionProp = null;
        _getBoundsProp       = null;
        _anchorProp          = null;
        _offsetXProp         = null;
        _offsetYProp         = null;
    }
}
