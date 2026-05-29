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
///
/// Composition lifecycle
/// =====================
///
/// Unlike <c>HudElementBlockAndEntityInfo</c>, this HUD composes EXACTLY
/// once — in <c>OnOwnPlayerDataReceived</c>. After that, only the dynamic
/// text inside the composer is updated each tick; the composer itself
/// and its bounds are reused for the entire session. So we patch the
/// one-shot compose method as a Postfix to capture vanilla defaults,
/// register with HudShelf, and apply any saved position.
///
/// Why <c>Every250ms</c> also needs a Postfix
/// ==========================================
///
/// Vanilla's <c>Every250ms</c> does two things every quarter-second:
///   1. Updates the dynamic text with current coordinates + facing.
///   2. Reads <c>GetDialogBoundsInArea(RightTop)</c> and unconditionally
///      writes <c>SingleComposer.Bounds.absOffsetY</c> — either to
///      <c>DialogToScreenPadding</c> (no other RightTop dialogs) or to
///      a stacking offset below the first other RightTop dialog (clock,
///      weather, minimap, etc.).
///
/// That direct <c>absOffsetY</c> write would clobber our position 4×/s.
/// A Prefix-return-false would lose the text update too — it's the same
/// method. Postfix is the clean hijack: vanilla writes its clobber and
/// the new text, then we call <see cref="ShelfBridge.ApplyCurrentPosition"/>
/// which sets <c>fixedOffsetY=0</c> and runs <c>CalcWorldBounds</c>;
/// that recomputes <c>absOffsetY</c> from the zeroed fixed-offset, so
/// our position wins. Net cost: one extra <c>CalcWorldBounds</c> per
/// 250ms — well under any perf threshold.
///
/// Anchor — naming trap
/// ====================
///
/// **Vanilla** uses <c>EnumDialogArea.RightTop</c> for this corner.
/// **HudShelf** uses <c>HudAnchor.TopRight</c>. Same screen anchor,
/// inverted word order. m16a shipped passing <c>"RightTop"</c> to
/// <see cref="ShelfBridge.Register"/>; the bridge's <c>Enum.Parse</c>
/// against <c>HudShelf.HudAnchor</c> failed, fell back to BottomCenter,
/// and on fresh worlds (no positions.json entry yet) the coord HUD
/// landed at bottom-center. We must pass <c>"TopRight"</c> here — the
/// existing successful registration in
/// <c>SanityGearPatches</c> is the canonical example.
///
/// Vanilla anchors at <c>EnumDialogArea.RightTop</c> with a
/// <c>DialogToScreenPadding</c> inset on both axes. We register with
/// <c>"TopRight"</c> so captured vanilla offsets come out as small
/// numbers (≈ <c>(-pad×scale, pad×scale)</c>) rather than large
/// negatives.
///
/// Composer access
/// ===============
///
/// Unlike hotbar/statbar/block-info, <c>SingleComposer</c> IS used for
/// the coordinates HUD (set inside <c>OnOwnPlayerDataReceived</c>):
/// <c>base.SingleComposer = capi.Gui.CreateCompo(...).Compose()</c>.
/// So we read it directly — no <c>Composers</c> dictionary lookup
/// needed, no tolerant-dict reflection from
/// <c>SanityGearPatches.LookupHotbarComposer</c> applies here.
///
/// Bounds layout
/// =============
///
/// Outer bounds = <c>ElementStdBounds.AutosizedMainDialog</c> →
/// <c>fixedWidth == 0</c> (FitToChildren). <see cref="ShelfBridge"/>'s
/// m15e fallback to <c>RuntimeEnv.GUIScale</c> handles this case
/// automatically.
///
/// Why no <c>composer.Compose()</c> in the apply path
/// ==================================================
///
/// <c>BlockInfoPatches</c> recomposes after applying position. That's
/// safe for block-info because <c>ComposeBlockInfoHud</c> repopulates
/// title + detail strings every 500ms regardless, so any momentarily-
/// blank slot heals within half a second.
///
/// Here the dynamic text is set ONLY by the <c>SetNewText</c> call
/// inside <c>Every250ms</c>. If we recomposed mid-tick we'd risk
/// blanking the text, and churning a texture four times per second.
/// <c>CalcWorldBounds</c> alone is enough to move the bound; element
/// rendering reads <c>renderX/Y</c> each frame via the parent chain.
/// </summary>
internal static class CoordsPatches
{
    private static ShelfBridge? _bridge;
    private static MethodInfo?  _composeMethod;
    private static MethodInfo?  _every250msMethod;

    private static readonly ConditionalWeakTable<HudElement, object> _handles = new();
    private const int  DiagLimit = 4;
    private static int _diagCount;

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

        // Every250ms is the auto-stacking method. Use DeclaredOnly because
        // the 1.22.0 decompile shows it's declared directly on
        // HudElementCoordinates — and to be defensive against the Harmony
        // "you can only patch implemented methods" rejection that bit us
        // on BlockInfo's inherited OnRenderGUI in m15c.
        _every250msMethod = type.GetMethod(
            "Every250ms",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        if (_every250msMethod == null)
        {
            // Non-fatal: registration still works, but vanilla's clobber
            // wins every 250ms until VS API restores the method or we
            // adapt. Log loudly so a future VS update that renames this
            // method shows up clearly in the log instead of as a silent
            // "coord HUD won't stay put" bug.
            PatchLogger.Info(
                $"'{type.Name}': Every250ms not found — auto-stacking clobber will NOT be defeated. " +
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
                // Defensive: vanilla's OnOwnPlayerDataReceived sets
                // SingleComposer inline before our Postfix runs, so this
                // branch SHOULDN'T fire — but log loudly if it does so
                // we're not chasing silent failures (m15j/m15k lesson).
                PatchLogger.Info(
                    "Coords OnOwnPlayerDataReceived_Postfix: SingleComposer is null. " +
                    "Cannot register — coords HUD may not be composed yet.");
                return;
            }

            if (EnsureRegistered(__instance, composer) &&
                _handles.TryGetValue(__instance, out var handle))
            {
                ApplyPosition(composer, handle, callsite: "compose-postfix");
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
            // is hidden — meaning the clobber didn't happen this tick, so
            // we have nothing to undo. Skip our work too.
            if (!__instance.IsOpened()) return;

            var composer = __instance.SingleComposer;
            if (composer == null) return;

            // Late-registration safety net: if our patch was applied AFTER
            // OnOwnPlayerDataReceived had already fired (e.g. mod-reload
            // mid-session, unusual init order), EnsureRegistered picks
            // the HUD up on the first Every250ms tick with IsOpened()==true.
            if (!_handles.TryGetValue(__instance, out var handle))
            {
                if (!EnsureRegistered(__instance, composer)) return;
                if (!_handles.TryGetValue(__instance, out handle)) return;
            }

            ApplyPosition(composer, handle, callsite: "tick-postfix");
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

        // Inverse of ShelfBridge.TryComputeAbsoluteTarget for TopRight
        // (HudShelf's enum name; vanilla's anchor is EnumDialogArea.RightTop —
        // same corner, inverted word order):
        //   absX = screenW + offsetX − hudW  ⇒  offsetX = absX − screenW + hudW
        //   absY = 0       + offsetY − 0     ⇒  offsetY = absY
        // At 1.5× scale + DialogToScreenPadding≈20, this typically yields
        // offsets around (−30, 30) — small numbers, easy to eyeball in the
        // saved positions.json file.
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
            ApplyPosition(composer, handle, callsite: "drag-reapply");
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(ReapplyPosition), ex); }
    }

    /// <summary>
    /// Position-only re-apply via <see cref="ShelfBridge.ApplyCurrentPosition"/>.
    /// See class remarks for why we deliberately do NOT call
    /// <c>composer.Compose()</c> here (would risk blanking the dynamic
    /// text, which only vanilla's <c>Every250ms</c> repopulates).
    /// </summary>
    private static void ApplyPosition(GuiComposer composer, object handle, string callsite)
    {
        if (_bridge is null) return;
        var bounds = composer.Bounds;

        // Capture pre-state for the DIAG log — most useful: prove that
        // vanilla's clobber wrote a non-zero absOffsetY while leaving
        // fixedOffsetY untouched, and that our CalcWorldBounds zeros it.
        double preAbsX    = bounds.absX;
        double preAbsY    = bounds.absY;
        double preMargX   = bounds.absMarginX;
        double preMargY   = bounds.absMarginY;
        double preOffsetY = bounds.absOffsetY;
        double preFixedOY = bounds.fixedOffsetY;

        bool applied = _bridge.ApplyCurrentPosition(handle, bounds);

        if (_diagCount < DiagLimit)
        {
            _diagCount++;
            PatchLogger.Debug(
                $"DIAG coords {callsite} #{_diagCount}: applied={applied} " +
                $"pre absX/Y=({preAbsX:0},{preAbsY:0}) absMargin=({preMargX:0.0},{preMargY:0.0}) " +
                $"pre absOffsetY={preOffsetY:0.0} fixedOffsetY={preFixedOY:0.00} " +
                $"post absX/Y=({bounds.absX:0},{bounds.absY:0}) " +
                $"fixedX/Y=({bounds.fixedX:0.00},{bounds.fixedY:0.00}) " +
                $"post absOffsetY={bounds.absOffsetY:0.0} " +
                $"Outer={bounds.OuterWidth:0}x{bounds.OuterHeight:0}");
        }
    }

    /// <summary>
    /// Clears cached state so reloads don't dangle. Called from
    /// modSystem.Dispose alongside SanityGearPatches.Dispose.
    /// </summary>
    public static void Dispose()
    {
        try { _handles.Clear(); } catch { /* best-effort cleanup */ }
        _diagCount        = 0;
        _composeMethod    = null;
        _every250msMethod = null;
        _bridge           = null;
    }

    private static Type? ResolveType()
    {
        // Only one known candidate — vanilla's decompile has the type
        // squarely at Vintagestory.Client.NoObf.HudElementCoordinates.
        // If a future VS version splits or renames it (HudElementGameTime
        // etc.), add candidates here.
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
