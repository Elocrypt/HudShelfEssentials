using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using HudShelf.Essentials.Bridge;
using HudShelf.Essentials.Util;
using Vintagestory.API.Client;

namespace HudShelf.Essentials.Patches;

/// <summary>
/// Bridges the vanilla minimap — the HUD-mode of
/// <c>Vintagestory.GameContent.GuiDialogWorldMap</c>, shipped in
/// VSSurvivalMod — into HudShelf.
/// </summary>
/// <remarks>
/// <para>
/// <b>Single choke point.</b> The dialog holds two pre-built composers
/// as fields (<c>fullDialog</c> for the M-key full-screen worldmap and
/// <c>hudDialog</c> for the minimap overlay). On every open, vanilla's
/// <c>OnGuiOpened</c> assigns <c>SingleComposer = hudDialog</c> when
/// <c>dialogType == HUD</c>, then directly writes
/// <c>Bounds.Alignment + fixedOffsetX/Y</c> based on the
/// <c>minimapHudPosition</c> setting (0-3 → one of four corners), then
/// calls <c>SingleComposer.ReCompose()</c>. That is the sole place
/// minimap positioning happens — there is no <c>Every250ms</c>-style
/// loop fighting us per tick. A single Postfix on <c>OnGuiOpened</c>
/// covers it.
/// </para>
/// <para>
/// <b>F6+Shift hotkey override.</b> Vanilla registers a
/// <c>minimapposition</c> hotkey (default F6+Shift) that cycles
/// <c>minimapHudPosition</c> through 0..3 and re-invokes
/// <c>ToggleMap(HUD)</c> → <c>Open(HUD)</c> → <c>OnGuiOpened</c>. Each
/// re-open fires our Postfix again, which re-applies the HudShelf-
/// stored position — so the vanilla "cycle corner" hotkey is
/// effectively dead once a minimap is registered. The user repositions
/// through HudShelf edit mode instead. We log a one-shot notice on
/// first registration so this surfaces plainly rather than being a
/// silent "my hotkey broke" mystery.
/// </para>
/// <para>
/// <b>Composer access.</b> <c>SingleComposer</c> is used directly here
/// (not the <c>Composers</c> dictionary) so we read it without any
/// reflection or tolerant-dict patterns.
/// </para>
/// <para>
/// <b>Bounds layout.</b> HUD-mode bounds:
/// <c>bgBounds = ElementBounds.Fill.WithFixedPadding(2)</c> wrapping a
/// 250×250 mapBounds. The Fill + FitToChildren combo means
/// <c>fixedWidth == 0</c> at compose time, which trips the
/// <see cref="ShelfBridge"/>'s <c>RuntimeEnv.GUIScale</c> fallback
/// automatically.
/// </para>
/// <para>
/// <b>No composer.ReCompose() in the apply path.</b> Vanilla calls
/// ReCompose after its own corner write, presumably to rebuild any
/// alignment-dependent visual cache. Our path uses
/// <c>Alignment=None + fixedX/Y</c> via
/// <see cref="ShelfBridge.ApplyCurrentPosition"/>, which only needs
/// <c>CalcWorldBounds</c> — rendering reads <c>renderX/Y</c> each frame
/// via the parent chain. The map's chunk-loading logic operates in
/// world coordinates (block positions), independent of where on-screen
/// the minimap is drawn, so position changes don't trigger chunk
/// reloads.
/// </para>
/// </remarks>
internal static class MinimapPatches
{
    private static ShelfBridge? _bridge;
    private static MethodInfo?  _onGuiOpenedMethod;

    private static readonly ConditionalWeakTable<GuiDialog, object> _handles = new();
    private static bool _hotkeyNoteLogged;

    public static void Configure(ShelfBridge bridge) => _bridge = bridge;

    public static bool TryApply(Harmony harmony)
    {
        var type = ResolveType();
        if (type == null)
        {
            PatchLogger.Info(
                "Could not resolve GuiDialogWorldMap. Minimap repositioning unavailable. " +
                "Expected on vanilla creative worlds that don't load VSSurvivalMod.");
            return false;
        }
        PatchLogger.Info($"Resolved minimap dialog type: {type.FullName}");

        // OnGuiOpened is the override on GuiDialogWorldMap. Use DeclaredOnly
        // — Harmony rejects patching inherited methods through derived
        // types ("You can only patch implemented methods/constructors").
        _onGuiOpenedMethod = type.GetMethod(
            "OnGuiOpened",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        if (_onGuiOpenedMethod == null)
        {
            PatchLogger.Info(
                $"'{type.Name}': OnGuiOpened not found as a declared override. " +
                "Minimap repositioning will not activate. Vanilla minimap behavior unchanged.");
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
            // Patch only the HUD-mode minimap. The full-screen worldmap is
            // a CenterMiddle modal that the user opens intentionally with
            // M — repositioning it would be surprising and is out of scope.
            // dialogType is set inside Open(type) before TryOpen calls
            // this method, so DialogType is reliable here.
            if (__instance.DialogType != EnumDialogType.HUD) return;

            var composer = __instance.SingleComposer;
            if (composer == null)
            {
                PatchLogger.Info(
                    "Minimap OnGuiOpened_Postfix: SingleComposer is null after vanilla " +
                    "OnGuiOpened ran. Cannot register.");
                return;
            }

            if (EnsureRegistered(__instance, composer) &&
                _handles.TryGetValue(__instance, out var handle))
            {
                ApplyPosition(composer, handle);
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
        // (HudShelf's enum name; vanilla's anchor is EnumDialogArea.RightTop).
        // The captured offsets reflect whichever corner vanilla just applied
        // (per minimapHudPosition setting 0..3). At 1.5× scale + default
        // DialogToScreenPadding the offsets come out around (−15, 15).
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
                "overridden — our Postfix re-applies the HudShelf-stored " +
                "position on every re-open. Use HudShelf edit mode (default " +
                "Ctrl+F8) to reposition the minimap.");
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
            if (hud.DialogType != EnumDialogType.HUD) return;
            ApplyPosition(composer, handle);
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(ReapplyPosition), ex); }
    }

    private static void ApplyPosition(GuiComposer composer, object handle)
    {
        if (_bridge is null) return;
        _bridge.ApplyCurrentPosition(handle, composer.Bounds);
    }

    public static void Dispose()
    {
        try { _handles.Clear(); } catch { /* best-effort cleanup */ }
        _onGuiOpenedMethod = null;
        _hotkeyNoteLogged  = false;
        _bridge            = null;
    }

    private static Type? ResolveType()
    {
        // GuiDialogWorldMap lives in VSSurvivalMod (Vintagestory.GameContent
        // namespace), not in the engine (Vintagestory.Client.NoObf). Walking
        // every loaded assembly is the right move.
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
