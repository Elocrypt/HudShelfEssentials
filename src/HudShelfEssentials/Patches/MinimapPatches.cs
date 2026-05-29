using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using HudShelf.Essentials.Bridge;
using HudShelf.Essentials.Util;
using Vintagestory.API.Client;

namespace HudShelf.Essentials.Patches;

/// <summary>
/// Bridges the vanilla minimap (HUD-mode of <c>GuiDialogWorldMap</c>,
/// shipped in <c>VSSurvivalMod</c>) into HudShelf.
///
/// Architecture
/// ============
///
/// <c>GuiDialogWorldMap</c> extends <c>GuiDialogGeneric</c> and uses
/// <c>SingleComposer</c> (NOT the <c>Composers</c> dict) — so we read
/// the composer directly, no <c>DlgComposers</c> tolerant lookup needed.
/// It holds two pre-built composers as fields: <c>fullDialog</c> (M-key
/// full-screen worldmap) and <c>hudDialog</c> (the minimap overlay).
/// On every open, vanilla's <c>OnGuiOpened</c> assigns
/// <c>SingleComposer = hudDialog</c> when <c>dialogType == HUD</c>, then
/// directly writes <c>Bounds.Alignment + fixedOffsetX + fixedOffsetY</c>
/// based on the <c>minimapHudPosition</c> setting (0-3 → one of four
/// corners), then calls <c>SingleComposer.ReCompose()</c>.
///
/// That <c>OnGuiOpened</c> write is the SOLE choke point for minimap
/// positioning in vanilla — there is no <c>Every250ms</c>-style loop
/// fighting us per tick. So we only need a single Postfix.
///
/// Why we patch <c>OnGuiOpened</c> and not the constructor
/// =======================================================
///
/// The constructor pre-composes both <c>fullDialog</c> and <c>hudDialog</c>
/// before the minimap is ever shown. We could capture defaults there,
/// but we'd have to dance around the fact that <c>SingleComposer</c>
/// isn't assigned yet. <c>OnGuiOpened</c> is cleaner: by the time it
/// returns, vanilla has assigned <c>SingleComposer</c>, written the
/// corner position, and called <c>ReCompose</c>. Our Postfix runs after
/// all that — <c>SingleComposer.Bounds.renderX/Y</c> reflects vanilla's
/// chosen corner, which is exactly the default we want to capture and
/// then override.
///
/// The F6+Shift hotkey override
/// ============================
///
/// Vanilla registers a <c>minimapposition</c> hotkey (default F6+Shift)
/// that cycles <c>minimapHudPosition</c> through 0..3 and re-invokes
/// <c>ToggleMap(HUD)</c> → <c>Open(HUD)</c> → <c>OnGuiOpened</c>. Each
/// re-open fires our Postfix again, which re-applies the HudShelf-
/// stored position. Net effect: the vanilla "cycle corner" hotkey is
/// effectively dead once a minimap is registered with HudShelf — the
/// user repositions through HudShelf edit mode instead.
///
/// This is the right tradeoff for v1 (HudShelf is the single source of
/// truth for HUD positioning), but it surprises anyone who's used to
/// the vanilla hotkey. We log a one-shot notice on first registration
/// so the change shows up plainly in the log instead of being a silent
/// "my hotkey broke" mystery.
///
/// Bounds layout
/// =============
///
/// HUD-mode bounds: <c>bgBounds = ElementBounds.Fill.WithFixedPadding(2)</c>
/// wrapping a 250×250 mapBounds. The <c>Fill + FitToChildren</c> pattern
/// means <c>fixedWidth == 0</c> at compose time — <see cref="ShelfBridge"/>'s
/// m15e fallback to <c>RuntimeEnv.GUIScale</c> handles this case
/// automatically (same situation as block-info and coords).
///
/// Why no <c>composer.ReCompose()</c> in the apply path
/// ====================================================
///
/// Vanilla calls <c>ReCompose()</c> after writing the corner position,
/// presumably to rebuild the visual cache at the new alignment. Our
/// path writes <c>Alignment=None + fixedX/Y</c> via
/// <see cref="ShelfBridge.ApplyCurrentPosition"/>, which only calls
/// <c>CalcWorldBounds</c>. Rendering reads <c>renderX/Y</c> each frame
/// via the parent chain (same as coords + statbars), so a pure
/// <c>CalcWorldBounds</c> moves the bound on the next frame.
///
/// The map's chunk-loading logic operates in WORLD coordinates (block
/// positions) — independent of where on-screen the minimap is drawn —
/// so position changes don't trigger chunk reloads. Safe to skip
/// <c>ReCompose</c>. If a future test shows visual lag, add it back
/// the same way <c>BlockInfoPatches</c> does for block-info.
///
/// Mod-interop note (AltMapIconRendererContinued)
/// ==============================================
///
/// That mod hooks into the minimap to render custom icons. It almost
/// certainly patches <c>GuiElementMap</c> or attaches a <c>MapLayer</c>,
/// not <c>GuiDialogWorldMap.OnGuiOpened</c> — but if it DOES patch
/// <c>OnGuiOpened</c>, our Postfix runs after theirs (Harmony orders
/// postfixes by priority; default order is install-time, but with our
/// per-patch try/catch isolation a conflict at most disables our patch,
/// not theirs).
/// </summary>
internal static class MinimapPatches
{
    private static ShelfBridge? _bridge;
    private static MethodInfo?  _onGuiOpenedMethod;

    private static readonly ConditionalWeakTable<GuiDialog, object> _handles = new();
    private const int  DiagLimit = 4;
    private static int _diagCount;

    /// <summary>One-shot guard so the hotkey-override notice fires once per session.</summary>
    private static bool _hotkeyNoteLogged;

    public static void Configure(ShelfBridge bridge) => _bridge = bridge;

    public static bool TryApply(Harmony harmony)
    {
        var type = ResolveType();
        if (type == null)
        {
            PatchLogger.Info(
                "Could not resolve GuiDialogWorldMap. Minimap repositioning unavailable. " +
                "If you don't have the survival pack loaded (vanilla creative-only worlds " +
                "without VSSurvivalMod), this is expected.");
            return false;
        }
        PatchLogger.Info($"Resolved minimap dialog type: {type.FullName}");

        // OnGuiOpened is declared on GuiDialogWorldMap (overrides the base).
        // DeclaredOnly so we patch THIS class's override, not the base —
        // Harmony rejects "patching inherited methods through derived
        // types" (handoff: m15c BlockInfo OnRenderGUI lesson).
        _onGuiOpenedMethod = type.GetMethod(
            "OnGuiOpened",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        if (_onGuiOpenedMethod == null)
        {
            PatchLogger.Info(
                $"'{type.Name}': OnGuiOpened not found as a declared override. " +
                "Minimap repositioning will NOT activate. Vanilla minimap behavior unchanged.");
            return false;
        }

        var self = typeof(MinimapPatches);
        harmony.Patch(_onGuiOpenedMethod, postfix: new HarmonyMethod(self, nameof(OnGuiOpened_Postfix)));
        return true;
    }

    public static void OnGuiOpened_Postfix(GuiDialog __instance)
    {
        if (_bridge is not { IsAvailable: true }) return;
        try
        {
            // Patch ONLY the HUD-mode minimap, not the full-screen worldmap.
            // The full worldmap is a CenterMiddle modal that the user opens
            // intentionally with M — repositioning that would be confusing
            // and out of scope. dialogType is set inside Open(type) before
            // TryOpen calls this method, so DialogType is reliable here.
            if (__instance.DialogType != EnumDialogType.HUD) return;

            var composer = __instance.SingleComposer;
            if (composer == null)
            {
                // Defensive: vanilla's OnGuiOpened assigns SingleComposer
                // to hudDialog at the top of the HUD branch (line 237 of
                // the 1.22.0 decompile). If it's null here, the dialog
                // pipeline broke upstream — log loudly so it's not a
                // silent failure (m15j/m15k lesson).
                PatchLogger.Info(
                    "Minimap OnGuiOpened_Postfix: SingleComposer is null after vanilla " +
                    "OnGuiOpened ran. Cannot register.");
                return;
            }

            if (EnsureRegistered(__instance, composer) &&
                _handles.TryGetValue(__instance, out var handle))
            {
                ApplyPosition(composer, handle, callsite: "ongui-opened");
            }
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(OnGuiOpened_Postfix), ex); }
    }

    private static bool EnsureRegistered(GuiDialog hud, GuiComposer composer)
    {
        if (_handles.TryGetValue(hud, out _)) return true;
        if (_bridge is null) return false;

        var bounds   = composer.Bounds;
        double screenW = composer.Api.Render.FrameWidth;
        double w       = bounds.OuterWidth;
        double h       = bounds.OuterHeight;

        // Inverse of ShelfBridge.TryComputeAbsoluteTarget for TopRight
        // (HudShelf's enum name; vanilla's anchor is EnumDialogArea.RightTop —
        // same corner, inverted word order — see CoordsPatches m16b notes):
        //   absX = screenW + offsetX − hudW  ⇒  offsetX = absX − screenW + hudW
        //   absY = 0       + offsetY − 0     ⇒  offsetY = absY
        // The captured offsets reflect WHICHEVER corner vanilla just applied
        // (per minimapHudPosition setting 0..3). If the user has the setting
        // at corner 2 (LeftBottom), our captured "TopRight" offsets will be
        // large/negative numbers — HudShelf still handles them correctly
        // since absolute screen target round-trips through the anchor math.
        double offsetX = bounds.renderX - screenW + w;
        double offsetY = bounds.renderY;

        var handle = _bridge.Register(
            id:                VanillaHudIds.Minimap,
            dialog:            hud,
            defaultOffsetX:    offsetX,
            defaultOffsetY:    offsetY,
            getBounds:         () =>
            {
                var c = hud.SingleComposer;
                return (c?.Bounds.OuterWidth ?? 0, c?.Bounds.OuterHeight ?? 0);
            },
            onPositionChanged: _ => ReapplyPosition(hud),
            defaultAnchorName: "TopRight");

        if (handle == null) return false;
        _handles.Add(hud, handle);
        PatchLogger.Info(
            $"Registered minimap HUD (id={VanillaHudIds.Minimap}, " +
            $"vanilla offsets=({offsetX:0.0},{offsetY:0.0}), size={w:0}x{h:0}).");

        if (!_hotkeyNoteLogged)
        {
            _hotkeyNoteLogged = true;
            PatchLogger.Info(
                "Note: with the minimap registered to HudShelf, the vanilla " +
                "F6+Shift 'cycle minimap corner' hotkey ('minimapposition') is " +
                "overridden — our Postfix re-applies the HudShelf-stored position " +
                "on every re-open. Use HudShelf edit mode (default Ctrl+F8) to " +
                "reposition the minimap.");
        }
        return true;
    }

    private static void ReapplyPosition(GuiDialog hud)
    {
        try
        {
            if (_bridge is null) return;
            if (!_handles.TryGetValue(hud, out var handle)) return;
            var composer = hud.SingleComposer;
            if (composer == null) return;
            // Skip when the minimap mode isn't active. HudShelf could in
            // principle fire onPositionChanged at any time; gating on
            // DialogType avoids touching the full-worldmap composer if
            // the user is in the middle of a mode switch.
            if (hud.DialogType != EnumDialogType.HUD) return;
            ApplyPosition(composer, handle, callsite: "drag-reapply");
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(ReapplyPosition), ex); }
    }

    private static void ApplyPosition(GuiComposer composer, object handle, string callsite)
    {
        if (_bridge is null) return;
        var bounds = composer.Bounds;

        // Capture pre-state for the DIAG log. Most useful: prove that
        // vanilla's OnGuiOpened wrote a non-trivial corner-alignment
        // setup (fixedOffsetX/Y come from GuiStyle.DialogToScreenPadding
        // with sign flips per corner) and that our CalcWorldBounds-based
        // Alignment=None recipe lands the bound where HudShelf wants it.
        double preAbsX     = bounds.absX;
        double preAbsY     = bounds.absY;
        double preMargX    = bounds.absMarginX;
        double preMargY    = bounds.absMarginY;
        double preFixedOX  = bounds.fixedOffsetX;
        double preFixedOY  = bounds.fixedOffsetY;

        bool applied = _bridge.ApplyCurrentPosition(handle, bounds);

        if (_diagCount < DiagLimit)
        {
            _diagCount++;
            PatchLogger.Debug(
                $"DIAG minimap {callsite} #{_diagCount}: applied={applied} " +
                $"pre absX/Y=({preAbsX:0},{preAbsY:0}) absMargin=({preMargX:0.0},{preMargY:0.0}) " +
                $"pre fixedOffsetX/Y=({preFixedOX:0.00},{preFixedOY:0.00}) " +
                $"post absX/Y=({bounds.absX:0},{bounds.absY:0}) " +
                $"fixedX/Y=({bounds.fixedX:0.00},{bounds.fixedY:0.00}) " +
                $"Outer={bounds.OuterWidth:0}x{bounds.OuterHeight:0}");
        }
    }

    /// <summary>Clears cached state so reloads don't dangle.</summary>
    public static void Dispose()
    {
        try { _handles.Clear(); } catch { /* best-effort cleanup */ }
        _diagCount         = 0;
        _onGuiOpenedMethod = null;
        _hotkeyNoteLogged  = false;
        _bridge            = null;
    }

    private static Type? ResolveType()
    {
        // GuiDialogWorldMap lives in VSSurvivalMod (Vintagestory.GameContent
        // namespace), not in the engine (Vintagestory.Client.NoObf). Walking
        // every loaded assembly is the right move — same pattern as
        // SanityGearPatches.DiscoverShaderPrograms.
        string[] candidates =
        [
            "Vintagestory.GameContent.GuiDialogWorldMap",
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
