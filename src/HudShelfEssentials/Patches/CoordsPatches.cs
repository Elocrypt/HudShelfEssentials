using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using HudShelf.Essentials.Bridge;
using HudShelf.Essentials.Util;
using Vintagestory.API.Client;

namespace HudShelf.Essentials.Patches;

/// <summary>
/// Bridges <c>HudElementCoordinates</c> — the X/Y/Z + facing display
/// anchored top-right by default — into HudShelf.
/// </summary>
/// <remarks>
/// <para>
/// <b>Lifecycle.</b> The HUD composes exactly once, in
/// <c>OnOwnPlayerDataReceived</c>; the composer is reused for the rest
/// of the session and only the dynamic text inside it is updated. We
/// patch that compose method with a Postfix to capture the vanilla
/// position, register the HUD with HudShelf, and apply any saved
/// position.
/// </para>
/// <para>
/// <b>Beating the auto-stacker.</b> Vanilla's <c>Every250ms</c> tick
/// does two things in the same method: updates the dynamic text with
/// current coordinates, AND unconditionally writes
/// <c>SingleComposer.Bounds.absOffsetY</c> to stack the coord HUD under
/// any other RightTop dialogs (clock, weather, minimap). A
/// Prefix-return-false would defeat the stacker but also kill the text
/// update. Instead we Postfix the same method: vanilla writes its
/// stacking offset and the new text, then we call
/// <see cref="ShelfBridge.ApplyCurrentPosition"/> which sets
/// <c>fixedOffsetY = 0</c> and runs <c>CalcWorldBounds</c>, recomputing
/// <c>absOffsetY</c> back to 0. One extra CalcWorldBounds per 250ms,
/// well under any perf budget.
/// </para>
/// <para>
/// <b>Anchor naming.</b> Vanilla uses <c>EnumDialogArea.RightTop</c>;
/// HudShelf uses <c>HudAnchor.TopRight</c>. Same corner, inverted word
/// order — pass the HudShelf name (<c>"TopRight"</c>) to the bridge.
/// </para>
/// <para>
/// <b>Composer access.</b> Unlike hotbar/statbar/block-info, this HUD
/// uses <c>SingleComposer</c> (set inline via
/// <c>base.SingleComposer = capi.Gui.CreateCompo(...).Compose()</c>),
/// so we read it directly — no Composers dictionary lookup.
/// </para>
/// <para>
/// <b>No composer.Compose() in the apply path.</b> The dynamic text is
/// set only by the <c>SetNewText</c> call inside <c>Every250ms</c>.
/// Recomposing mid-tick would risk blanking the text or churning a
/// texture four times per second. <c>CalcWorldBounds</c> alone is
/// enough — element rendering reads <c>renderX/Y</c> each frame via
/// the parent chain.
/// </para>
/// </remarks>
internal static class CoordsPatches
{
    private static ShelfBridge? _bridge;
    private static MethodInfo?  _composeMethod;
    private static MethodInfo?  _every250msMethod;

    private static readonly ConditionalWeakTable<HudElement, object> _handles = new();

    public static void Configure(ShelfBridge bridge) => _bridge = bridge;

    public static bool TryApply(Harmony harmony)
    {
        var type = ResolveType();
        if (type == null)
        {
            PatchLogger.Info("Could not resolve HudElementCoordinates.");
            return false;
        }
        PatchLogger.Info($"Resolved coords type: {type.FullName}");

        _composeMethod = type.GetMethod(
            "OnOwnPlayerDataReceived",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (_composeMethod == null)
        {
            PatchLogger.Info($"'{type.Name}': OnOwnPlayerDataReceived not found.");
            return false;
        }

        // Every250ms is declared directly on HudElementCoordinates. Use
        // DeclaredOnly because Harmony rejects patching inherited methods
        // through derived types.
        _every250msMethod = type.GetMethod(
            "Every250ms",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        if (_every250msMethod == null)
        {
            // Non-fatal: registration still works, but vanilla's auto-stack
            // will fight us every 250ms whenever another RightTop dialog
            // is also visible.
            PatchLogger.Info(
                $"'{type.Name}': Every250ms not found — auto-stacking clobber will not be defeated. " +
                "Coord HUD position may drift on each tick if other RightTop dialogs are present.");
        }

        var self = typeof(CoordsPatches);
        harmony.Patch(_composeMethod, postfix: new HarmonyMethod(self, nameof(OnOwnPlayerDataReceived_Postfix)));
        if (_every250msMethod != null)
        {
            harmony.Patch(_every250msMethod, postfix: new HarmonyMethod(self, nameof(Every250ms_Postfix)));
        }
        return true;
    }

    public static void OnOwnPlayerDataReceived_Postfix(HudElement __instance)
    {
        if (_bridge is not { IsAvailable: true }) return;
        try
        {
            var composer = __instance.SingleComposer;
            if (composer == null)
            {
                // Defensive: vanilla assigns SingleComposer inline before
                // our Postfix runs, so this branch should never fire.
                PatchLogger.Info(
                    "Coords OnOwnPlayerDataReceived_Postfix: SingleComposer is null. " +
                    "Cannot register — coords HUD may not be composed yet.");
                return;
            }

            if (EnsureRegistered(__instance, composer) &&
                _handles.TryGetValue(__instance, out var handle))
            {
                ApplyPosition(composer, handle);
            }
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(OnOwnPlayerDataReceived_Postfix), ex); }
    }

    public static void Every250ms_Postfix(HudElement __instance)
    {
        if (_bridge is not { IsAvailable: true }) return;
        try
        {
            // Vanilla early-returns at the top of Every250ms when the HUD
            // is hidden, so no clobber happens — nothing for us to undo.
            if (!__instance.IsOpened()) return;

            var composer = __instance.SingleComposer;
            if (composer == null) return;

            // Late-registration safety net: if our patch installed AFTER
            // OnOwnPlayerDataReceived already fired, EnsureRegistered
            // picks the HUD up on the first Every250ms tick.
            if (!_handles.TryGetValue(__instance, out var handle))
            {
                if (!EnsureRegistered(__instance, composer)) return;
                if (!_handles.TryGetValue(__instance, out handle)) return;
            }

            ApplyPosition(composer, handle);
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(Every250ms_Postfix), ex); }
    }

    private static bool EnsureRegistered(HudElement hud, GuiComposer composer)
    {
        if (_handles.TryGetValue(hud, out _)) return true;
        if (_bridge is null) return false;

        var bounds   = composer.Bounds;
        double screenW = composer.Api.Render.FrameWidth;
        double w       = bounds.OuterWidth;
        double h       = bounds.OuterHeight;

        // Inverse of ShelfBridge.TryComputeAbsoluteTarget for TopRight:
        //   absX = screenW + offsetX − hudW  ⇒  offsetX = absX − screenW + hudW
        //   absY = 0       + offsetY − 0     ⇒  offsetY = absY
        double offsetX = bounds.renderX - screenW + w;
        double offsetY = bounds.renderY;

        var handle = _bridge.Register(
            id:                VanillaHudIds.Coordinates,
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
            $"Registered coords HUD (id={VanillaHudIds.Coordinates}, " +
            $"vanilla offsets=({offsetX:0.0},{offsetY:0.0}), size={w:0}x{h:0}).");
        return true;
    }

    private static void ReapplyPosition(HudElement hud)
    {
        try
        {
            if (_bridge is null) return;
            if (!_handles.TryGetValue(hud, out var handle)) return;
            var composer = hud.SingleComposer;
            if (composer == null) return;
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
        _composeMethod    = null;
        _every250msMethod = null;
        _bridge           = null;
    }

    private static Type? ResolveType()
    {
        string[] candidates =
        [
            "Vintagestory.Client.NoObf.HudElementCoordinates",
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
