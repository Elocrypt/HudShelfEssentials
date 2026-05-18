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
/// Bridges <c>HudStatbar</c> — health, oxygen, and saturation — into
/// HudShelf as three independently-draggable HUDs.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why three handles, not one.</b> The vanilla composer is left
/// intact. <c>HudStatbar.ComposeGuis</c> still builds one composer at
/// <c>Composers["statbar"]</c> with all three bars inside — we don't
/// fight that, because re-invoking <c>ComposeGuis</c> would replace
/// the composer wholesale with fresh <c>GuiElementStatbar</c>
/// instances at <c>value=0</c>, and <c>UpdateHealth</c>'s
/// <c>lastHealth==current</c> cache would then prevent repopulation —
/// bars would go dark until game restart. Instead we register three
/// HudShelf handles per HudStatbar instance (one per bar) and
/// position each bar independently by writing to its own
/// <see cref="ElementBounds.fixedX"/> / <see cref="ElementBounds.fixedY"/>.
/// The outer <c>composer.Bounds</c> stays at its vanilla center-bottom
/// anchor; the inner dialogBounds stays put with it; bars move
/// relative to that fixed inner.
/// </para>
/// <para>
/// <b>Per-bar positioning.</b> For a bar whose
/// <see cref="ElementBounds.ParentBounds"/> is the inner dialogBounds,
/// the screen-pixel X position is
/// <c>bar.renderX = parent.renderX + bar.absMarginX + bar.fixedX × scale</c>
/// after setting <see cref="EnumDialogArea.None"/> on the bar.
/// <c>absMarginX</c> is sticky — it captures whatever the previous
/// alignment (LeftTop / RightTop) contributed, so the bar doesn't jump
/// when we change Alignment. To land the bar at a target screen pixel
/// <c>(tx, ty)</c>:
/// </para>
/// <code>
///   bar.fixedX = (tx − parent.renderX − bar.absMarginX) / scale
///   bar.fixedY = (ty − parent.renderY − bar.absMarginY) / scale
/// </code>
/// <para>
/// Same recipe as <see cref="ShelfBridge.ApplyCurrentPosition"/>, just
/// with the parent contribution added in. Position-only changes don't
/// need texture rebakes, so we call <c>bar.Bounds.CalcWorldBounds()</c>
/// directly — never <c>composer.Compose()</c>. This avoids per-drag
/// recompose cost and skips rebake-related side effects.
/// </para>
/// <para>
/// <b>Vanilla defaults.</b> On first registration, before we apply any
/// position, each bar's <c>renderX/renderY</c> already holds its
/// vanilla pixel position (HudStatbar.ComposeGuis ran just before our
/// postfix). We convert that to HudShelf's
/// <c>(BottomCenter, offsetX, offsetY)</c> form and pass it as the
/// registration's <c>DefaultOffsetX/Y</c>. A fresh user with no saved
/// positions sees the bars at the vanilla layout.
/// </para>
/// <para>
/// <b>Bar class.</b> There is no <c>GuiElementInvStatbar</c> in the
/// VS 1.22 API — <c>AddInvStatbar</c> just constructs a regular
/// <c>GuiElementStatbar</c> with <c>rightToLeft: true</c>. All three
/// bars are the same class.
/// </para>
/// </remarks>
internal static class StatbarPatches
{
    private const string ComposerKey       = "statbar";

    // Composer-internal keys for the three bars (set by HudStatbar.ComposeGuis
    // when it calls AddStatbar / AddInvStatbar).
    private const string CompKeyHealth     = "healthstatbar";
    private const string CompKeyOxygen     = "oxygenstatbar";
    private const string CompKeySaturation = "saturationstatbar";

    private static ShelfBridge? _bridge;
    private static MethodInfo?  _composeMethod;

    /// <summary>
    /// Three HudShelf handles per HudStatbar instance. Stored in a weak
    /// table so we don't keep the HudElement alive past its natural
    /// lifetime.
    /// </summary>
    private sealed record class BarHandles(object? Health, object? Oxygen, object? Saturation);

    private static readonly ConditionalWeakTable<HudElement, BarHandles> _handles = new();

    private static bool _warnedNoComposer;
    private static bool _composersDumped;

    public static void Configure(ShelfBridge bridge) => _bridge = bridge;

    public static bool TryApply(Harmony harmony)
    {
        var statbarType = ResolveStatbarType();
        if (statbarType == null)
        {
            PatchLogger.Info("Could not resolve the vanilla statbar type.");
            return false;
        }

        PatchLogger.Info($"Resolved statbar type: {statbarType.FullName}");

        _composeMethod = statbarType.GetMethod(
            "ComposeGuis", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        var renderMethod = statbarType.GetMethod(
            "OnRenderGUI", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        if (_composeMethod == null || renderMethod == null)
        {
            PatchLogger.Info($"'{statbarType.Name}': ComposeGuis or OnRenderGUI not found.");
            return false;
        }

        var self = typeof(StatbarPatches);
        harmony.Patch(_composeMethod, postfix: new HarmonyMethod(self, nameof(ComposeGuis_Postfix)));
        harmony.Patch(renderMethod,   prefix:  new HarmonyMethod(self, nameof(OnRenderGUI_Prefix)));
        return true;
    }

    public static void ComposeGuis_Postfix(HudElement __instance)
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
                        $"Statbar ComposeGuis_Postfix: Composers['{ComposerKey}'] missing. " +
                        $"Available keys: [{SafeKeys(__instance)}].");
                }
                return;
            }

            if (EnsureRegistered(__instance, composer))
            {
                ApplyAllBars(__instance, composer);
            }
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(ComposeGuis_Postfix), ex); }
    }

    public static void OnRenderGUI_Prefix(HudElement __instance)
    {
        // Late-registration safety net for the case where ComposeGuis
        // ran before our bridge was ready (rare but possible — e.g.
        // mod-load ordering races on first world join).
        if (_bridge is not { IsAvailable: true }) return;
        if (_handles.TryGetValue(__instance, out _)) return;

        try
        {
            var composer = GetComposer(__instance);
            if (composer == null) return;
            if (EnsureRegistered(__instance, composer))
                ApplyAllBars(__instance, composer);
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(OnRenderGUI_Prefix), ex); }
    }

    // ---- registration ------------------------------------------------------

    private static bool EnsureRegistered(HudElement hud, GuiComposer composer)
    {
        if (_handles.TryGetValue(hud, out _)) return true;
        if (_bridge is null) return false;

        // Register all three before applying any positions. Reading each
        // bar's renderX/renderY here captures the vanilla pixel position
        // (vanilla just composed; nothing else has touched the bounds).
        // That value becomes the registration's default offsets, so a
        // fresh user lands at the vanilla layout on first launch.
        var hHandle = RegisterBar(hud, composer, CompKeyHealth,     VanillaHudIds.HealthBar,     "Health Bar");
        var oHandle = RegisterBar(hud, composer, CompKeyOxygen,     VanillaHudIds.OxygenBar,     "Oxygen Bar");
        var sHandle = RegisterBar(hud, composer, CompKeySaturation, VanillaHudIds.SaturationBar, "Saturation Bar");

        _handles.Add(hud, new BarHandles(hHandle, oHandle, sHandle));

        var ok = hHandle != null || oHandle != null || sHandle != null;
        PatchLogger.Info(
            $"Registered statbars: " +
            $"health={(hHandle != null ? "ok" : "FAIL")}, " +
            $"oxygen={(oHandle != null ? "ok" : "FAIL")}, " +
            $"saturation={(sHandle != null ? "ok" : "FAIL")}.");
        return ok;
    }

    private static object? RegisterBar(
        HudElement   hud,
        GuiComposer  composer,
        string       compKey,
        string       hudShelfId,
        string       displayName)
    {
        if (_bridge is null) return null;

        var bar = composer.GetStatbar(compKey);
        if (bar == null)
        {
            PatchLogger.Info($"Statbar '{compKey}' not present in composer — registration skipped.");
            return null;
        }

        // Capture vanilla pixel position as the registration default.
        // Inverse of ShelfBridge.TryComputeAbsoluteTarget for BottomCenter:
        //   absX = screenW/2 + offsetX − barW/2  ⇒  offsetX = absX − screenW/2 + barW/2
        //   absY = screenH   + offsetY − barH    ⇒  offsetY = absY − screenH   + barH
        var bb        = bar.Bounds;
        double screenW = composer.Api.Render.FrameWidth;
        double screenH = composer.Api.Render.FrameHeight;
        double barW    = bb.OuterWidth;
        double barH    = bb.OuterHeight;
        double offsetX = bb.renderX - screenW / 2.0 + barW / 2.0;
        double offsetY = bb.renderY - screenH       + barH;

        var localKey = compKey;

        return _bridge.Register(
            id:               hudShelfId,
            dialog:           hud,
            defaultOffsetX:   offsetX,
            defaultOffsetY:   offsetY,
            getBounds:        () => GetBarSize(hud, localKey),
            onPositionChanged: _ => ReapplyBarPosition(hud, localKey));
    }

    private static (double width, double height) GetBarSize(HudElement hud, string compKey)
    {
        var composer = GetComposer(hud);
        var bar      = composer?.GetStatbar(compKey);
        if (bar == null) return (0, 0);
        return (bar.Bounds.OuterWidth, bar.Bounds.OuterHeight);
    }

    // ---- position apply ----------------------------------------------------

    /// <summary>
    /// Applies HudShelf's saved/default position to all three bars in
    /// sequence. Called once on initial compose and on the render-prefix
    /// late-registration safety net — NOT on every per-bar drag (that
    /// goes through <see cref="ReapplyBarPosition"/> for the dragged
    /// bar only).
    /// </summary>
    private static void ApplyAllBars(HudElement hud, GuiComposer composer)
    {
        if (!_handles.TryGetValue(hud, out var bundle)) return;

        ApplyBar(composer, CompKeyHealth,     bundle.Health);
        ApplyBar(composer, CompKeyOxygen,     bundle.Oxygen);
        ApplyBar(composer, CompKeySaturation, bundle.Saturation);
    }

    /// <summary>
    /// Reapply path for a single bar — invoked from HudShelf's
    /// <c>OnPositionChanged</c> callback when the user drags that one bar.
    /// </summary>
    private static void ReapplyBarPosition(HudElement hud, string compKey)
    {
        try
        {
            if (_bridge is null) return;
            if (!_handles.TryGetValue(hud, out var bundle)) return;

            var composer = GetComposer(hud);
            if (composer == null) return;

            var handle = compKey switch
            {
                CompKeyHealth     => bundle.Health,
                CompKeyOxygen     => bundle.Oxygen,
                CompKeySaturation => bundle.Saturation,
                _                 => null,
            };

            ApplyBar(composer, compKey, handle);
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(ReapplyBarPosition), ex); }
    }

    /// <summary>
    /// Core per-bar position math. See class remarks for the formula.
    /// </summary>
    private static void ApplyBar(GuiComposer composer, string compKey, object? handle)
    {
        if (_bridge is null || handle == null) return;

        var bar = composer.GetStatbar(compKey);
        if (bar == null) return;

        var bounds = bar.Bounds;
        if (!_bridge.TryComputeAbsoluteTarget(handle, bounds.OuterWidth, bounds.OuterHeight,
                                              out var targetX, out var targetY))
        {
            return;
        }

        // Parent contribution: the inner dialogBounds. If the bar somehow
        // has no parent (shouldn't happen in vanilla flow), degrade to a
        // top-level apply by treating parent.renderX/Y as zero.
        var parent       = bounds.ParentBounds;
        double parentRX  = parent?.renderX ?? 0.0;
        double parentRY  = parent?.renderY ?? 0.0;

        double scale = bounds.fixedWidth > 0
            ? bounds.OuterWidth / bounds.fixedWidth
            : 1.0;
        if (scale <= 0) scale = 1.0;

        // The absMargin-anchored recipe, with parent.renderX added in
        // because we're positioning a CHILD bound (not the outer).
        bounds.Alignment    = EnumDialogArea.None;
        bounds.fixedOffsetX = 0;
        bounds.fixedOffsetY = 0;
        bounds.fixedX       = (targetX - parentRX - bounds.absMarginX) / scale;
        bounds.fixedY       = (targetY - parentRY - bounds.absMarginY) / scale;
        bounds.CalcWorldBounds();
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
                $"Statbar Composers keys: [{SafeKeys(hud)}]. " +
                $"SingleComposer={(hud.SingleComposer is null ? "null" : "ok")}.");
        }
        catch (Exception ex) { PatchLogger.Warn("DumpComposerKeysOnce", ex); }
    }

    private static string SafeKeys(HudElement hud)
    {
        try { return string.Join(", ", hud.Composers.Select(kvp => kvp.Key)); }
        catch { return "<unreadable>"; }
    }

    private static Type? ResolveStatbarType()
    {
        string[] candidates =
        [
            "Vintagestory.Client.NoObf.HudStatbar",
            "Vintagestory.Client.NoObf.HudElementStatbar",
            "Vintagestory.Client.NoObf.HudStatBars",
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
