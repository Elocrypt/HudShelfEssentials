using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using HudShelf.Essentials.Bridge;
using HudShelf.Essentials.Util;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace HudShelf.Essentials.Patches;

/// <summary>
/// Makes the <em>temporal stability gear</em> (the cyan/red animated gear
/// that vanilla draws at bottom-centre over the hotbar) draggable through
/// HudShelf.
///
/// Why this is its own patch class
/// ===============================
///
/// The gear is NOT a <c>GuiElement</c> — it's rendered directly inside
/// <c>HudHotbar.renderGear()</c> via a custom shader
/// (<c>ShaderProgramGuigear</c>) and a <c>Matrixf</c>-built model-view
/// matrix. None of the composer/bounds infrastructure that the other
/// HUDs use applies. To make it move, we have to intercept the render
/// call itself and substitute the screen coordinates.
///
/// Strategy
/// ========
///
/// We Harmony-prefix <c>renderGear</c> with a method that returns
/// <c>false</c> (skipping vanilla) and reproduces the same matrix +
/// shader call sequence — but with the X/Y translate inputs replaced by
/// HudShelf's computed target position. Math derivation:
///
///   Vanilla mat ops:
///     Translate(centerX, y, -200) → Scale(gearW/2, gearH/2, 0)
///     → Translate(1, 1, 0)         → RotateZ(rot)
///
///   Vanilla puts gear visual centre at
///     (centerX + gearW/2, y + gearH/2)
///
///   For HudShelf TL <c>(targetX, targetY)</c> with reported size
///   (gearW, gearH), the gear centre should be
///     (targetX + gearW/2, targetY + gearH/2)
///
///   ⇒ centerX = targetX,  y = targetY.
///
/// The shader's <c>ShadeYPos</c> / <c>HotbarYPos</c> uniforms control
/// the vertical position of the stability fill threshold inside the
/// gear's quad. m15g pulls them from vanilla math directly:
///   <c>num3 = gearTL.Y + 0.55 × gearH</c>
///   <c>ShadeYPos = num3</c>,  <c>HotbarYPos = num3 + scaled(10)</c>
/// Substituting our hijacked <c>y → targetY</c> preserves the same
/// position of the threshold INSIDE the gear, so the shader sees its
/// inputs only translated, never inverted. (m15f set ShadeYPos to the
/// gear's bottom edge and produced an upside-down half-fill at full
/// stability.)
///
/// Reflection vs direct typing
/// ============================
///
/// We reference <c>Matrixf</c> (in <c>Vintagestory.API.MathTools</c>)
/// directly — it's part of the public API. But <c>ShaderProgramGuigear</c>
/// and the static class that exposes it live in VintagestoryLib and
/// their accessibility isn't guaranteed across versions. We reach them
/// via reflection, cache the accessors on first successful call, and
/// on any failure set a sticky <c>_renderFailed</c> flag that falls the
/// patch back to vanilla rendering for the rest of the session — never
/// crashing the frame.
///
/// m15f: the accessor that exposes the gear shader was previously
/// assumed to be a static <i>property</i> on a true CLR static class
/// (<c>abstract+sealed</c>). m15e logs proved that wrong: the type
/// lookup for <c>ShaderProgramGuigear</c> succeeded but no static
/// property of that type was ever found, so the cache stayed
/// incomplete and the patch fell back to vanilla. The actual shape
/// turned out to be <c>public static ShaderProgramGuigear Guigear</c>
/// — a static <i>field</i> — on
/// <c>Vintagestory.Client.NoObf.ShaderPrograms</c>. We now scan both
/// static properties and static fields, with no constraint on the
/// holder being a static class, and wrap whichever we find in a
/// <c>Func&lt;object?&gt;</c> so the render path doesn't have to care
/// which shape it is.
///
/// Hover-text tooltip
/// ==================
///
/// Vanilla bolts a "tempStabHoverText" <c>GuiElementHoverText</c> onto
/// the hotbar composer. It works fine when the gear and hotbar are
/// colocated, but is unreliable once the gear floats free of the
/// hotbar's dialog rect.
///
/// We tried two indirect approaches before settling on direct render:
///   m15g — relocate the hover element's child bounds to the gear's
///   screen rect and let the composer's auto-display path fire. Did
///   not work: composer mouse-routing early-outs on the dialog's
///   outer bounds before it iterates child elements.
///   m15h — drive visibility manually via SetAutoDisplay(false) +
///   SetVisible(on/off). Did not work either: an empty tooltip box
///   still appeared at the vanilla bounds5 position despite the
///   suppression calls, evidently because GuiElementHoverText
///   ignores or partly-ignores those flags when the element sits
///   outside its parent dialog's compact rect.
///
/// m15i: bypass GuiElementHoverText entirely. Render the tooltip
/// ourselves using the same pattern vanilla uses for
/// <c>GuiElementStatbar.ShowValueOnHover</c> (lines 301-306):
///   1. Bake a small text+background texture with
///      <c>api.Gui.TextTexture.GenOrUpdateTextTexture</c>, cached
///      across frames and refreshed only when the integer percent
///      changes.
///   2. Hit-test mouse position with <c>api.Input.MouseX/Y</c>
///      against the gear's screen rect (both in physical pixels —
///      same coordinate space, no scaling required).
///   3. When over the gear, <c>api.Render.RenderTexture</c> the
///      cached texture at <c>(mouseX+16, mouseY+texH-4)</c> with
///      zIndex 2000 (above other GUI).
///
/// As belt-and-braces we still call <c>SetAutoDisplay(false)</c> +
/// <c>SetVisible(false)</c> on the vanilla hover element each frame.
/// m15i logs proved those flags don't suppress the empty box on
/// their own — so m15j adds the actual fix: a Harmony prefix on
/// <c>GuiElementHoverText.RenderInteractiveElements</c> that returns
/// <c>false</c> for the tracked <c>tempStabHoverText</c> instance
/// only (reference equality), leaving all other hover-text elements
/// in the game unaffected.
///
/// Known limitations (intentional v1 scope)
/// ========================================
///
///  * <c>tempStabChangeVelocity</c> gear-rotation accumulator
///    (<c>gearPosition</c>) is read+written through reflection on every
///    frame. If the field disappears in a future VS version the patch
///    falls back to vanilla but loses the accumulation.
/// </summary>
internal static class SanityGearPatches
{
    private const string HotbarComposerKey = "hotbar";

    private static ShelfBridge? _bridge;
    private static readonly ConditionalWeakTable<HudElement, object> _handles = new();

    private const int  DiagLimit = 4;
    private static int _diagCount;
    private static int _hoverDiagCount;

    // ---- reflection cache ---------------------------------------------------

    private static bool _inspected;
    private static bool _renderFailed; // sticky: once true, fall back to vanilla forever this session

    private static FieldInfo?    _fldCapi;
    private static FieldInfo?    _fldGearTexture;
    private static FieldInfo?    _fldModelMat;
    private static FieldInfo?    _fldGearPosition;
    private static FieldInfo?    _fldDialogBounds;
    // Composers is a public *field* on GuiDialog, not a property, so we
    // try both — supports either VS internal layout.
    private static FieldInfo?    _fldComposers;
    private static PropertyInfo? _propComposers;

    // m15f: previously a PropertyInfo, now a Func<object?> so it can wrap
    // either a static property OR a static field — whichever VS happens
    // to expose. _shaderProgramsType + _guigearType are retained for
    // diagnostic logging and for binding the per-shader member accessors.
    private static Type?         _shaderProgramsType;
    private static Type?         _guigearType;
    private static Func<object?>? _getGuigear;

    private static MethodInfo?   _shaderUse;
    private static MethodInfo?   _shaderStop;
    private static PropertyInfo? _propTex2d2D;
    private static PropertyInfo? _propGearCounter;
    private static PropertyInfo? _propStabilityLevel;
    private static PropertyInfo? _propShadeYPos;
    private static PropertyInfo? _propGearHeight;
    private static PropertyInfo? _propHotbarYPos;
    private static PropertyInfo? _propProjectionMatrix;
    private static PropertyInfo? _propModelViewMatrix;

    // ---- custom tooltip (m15i) ---------------------------------------------
    //
    // We render our own stability-percentage tooltip in RenderGear_Prefix
    // instead of routing through GuiElementHoverText, because the latter
    // doesn't cooperate when its bounds are forced outside the parent
    // dialog's rect (m15g/m15h experiments). The texture is generated
    // once via Cairo (api.Gui.TextTexture.GenOrUpdateTextTexture) and
    // refreshed only when the integer percent changes.
    private static LoadedTexture? _percentTexture;
    private static int            _lastPercent = -1; // forces first regen
    private static bool           _tooltipRenderFailed; // sticky once tooltip render throws

    // m15j: the leftover GuiElementHoverText instance ("tempStabHoverText"
    // baked into the hotbar composer) wouldn't stay suppressed via
    // SetAutoDisplay(false) + SetVisible(false) every frame — m15i logs
    // confirmed an empty hover box still appeared at the vanilla bounds5
    // position. We Harmony-patch GuiElementHoverText's render method and
    // short-circuit it for this one instance via reference equality.
    // Other hover-text elements (iteminfoHover, modded ones, etc.) are
    // unaffected because the filter is per-instance.
    private static GuiElement? _suppressedHoverInstance;
    private static int         _suppressionFiredCount; // one-shot DIAG: confirms the prefix actually executes

    // m15k: m15j's broad Render*-method patches installed (9 methods) but
    // the suppression Prefix never fired even once — meaning the actual
    // hover-text render path doesn't go through any of those methods. So
    // we add a parallel attack: reflection-based clobber of likely
    // visibility/shown internal boolean fields on the hover element,
    // applied every frame. If the renderer reads any of these fields as
    // its "draw or not?" gate, our zero-write each frame keeps it off.
    //
    // _prefixDiagCount: logs the first few Prefix calls where __instance
    // is a GuiElementHoverText regardless of match — proves whether the
    // patched methods fire for hover instances at all.
    //
    // _hoverFieldClobbers: cached FieldInfos for boolean fields on the
    // hover element type and its bases whose names suggest visibility.
    // Populated once on first acquisition; written false every frame.
    //
    // _hoverInspectedDumped: one-shot guard for the surface-area dump.
    private static FieldInfo[]? _hoverFieldClobbers;
    private static bool         _hoverInspectedDumped;
    private static int          _prefixDiagCount;

    // m15l: one-shot guards for hover-suppression diagnostics. m15k
    // logs pinpointed the bug to "_suppressedHoverInstance never
    // assigned" with no visibility into why, because the suppression
    // block's catch was silent. These flags drive a single Info log
    // on first attempt (regardless of success) and a single Warn log
    // if the block throws.
    private static bool _hoverFirstAttemptLogged;
    private static bool _hoverSuppressErrLogged;

    public static void Configure(ShelfBridge bridge) => _bridge = bridge;

    public static bool TryApply(Harmony harmony)
    {
        var hudHotbarType = ResolveHotbarType();
        if (hudHotbarType == null)
        {
            PatchLogger.Info("Could not resolve HudHotbar — gear movability disabled.");
            return false;
        }

        var composeMethod = hudHotbarType.GetMethod(
            "ComposeGuis", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        var renderGearMethod = hudHotbarType.GetMethod(
            "renderGear", BindingFlags.Instance | BindingFlags.NonPublic);

        if (composeMethod == null || renderGearMethod == null)
        {
            PatchLogger.Info(
                $"HudHotbar method resolution failed: " +
                $"ComposeGuis={(composeMethod != null)}, " +
                $"renderGear={(renderGearMethod != null)}. Gear movability disabled.");
            return false;
        }

        // m15d fix: previously we also patched OnRenderGUI as a late-registration
        // safety net for the case where gearTexture isn't loaded by the time
        // ComposeGuis runs. But patching OnRenderGUI on derived types is fragile
        // (Harmony rejects inherited-method patches — see BlockInfoPatches notes).
        // Instead, the renderGear prefix does its own lazy-register check up-front:
        // if the gear isn't registered yet, it tries to register; if that fails
        // (texture still loading), it falls through to vanilla rendering for that
        // frame. Simpler and uses one less patch.
        var self = typeof(SanityGearPatches);
        harmony.Patch(composeMethod,   postfix: new HarmonyMethod(self, nameof(ComposeGuis_Postfix)));
        harmony.Patch(renderGearMethod, prefix: new HarmonyMethod(self, nameof(RenderGear_Prefix)));

        // m15j: patch GuiElementHoverText render to suppress the
        // tempStabHoverText empty-box that m15i suppression flags
        // failed to clear. Failure here is non-fatal — the rest of
        // the gear functionality still works, the user just sees the
        // empty box at the vanilla position until next iteration.
        try { ApplyHoverSuppressionPatch(harmony); }
        catch (Exception ex) { PatchLogger.Warn("Hover suppression patch", ex); }

        return true;
    }

    // ---- registration -------------------------------------------------------

    public static void ComposeGuis_Postfix(HudElement __instance)
    {
        if (_bridge is not { IsAvailable: true }) return;
        if (_handles.TryGetValue(__instance, out _)) return;
        try { TryEnsureRegistered(__instance); }
        catch (Exception ex) { PatchLogger.Warn(nameof(ComposeGuis_Postfix), ex); }
    }

    private static void TryEnsureRegistered(HudElement hud)
    {
        if (!InspectFields(hud.GetType())) return;

        var gearTexture = _fldGearTexture?.GetValue(hud) as LoadedTexture;
        if (gearTexture == null || gearTexture.Width == 0)
        {
            // Texture not loaded yet — bail; we'll re-try on the next
            // render-prefix invocation.
            return;
        }
        var capi = _fldCapi?.GetValue(hud) as ICoreClientAPI;
        if (capi == null) return;
        if (_bridge == null) return;

        // Capture vanilla pixel position of the gear's TL for the
        // registration default. Derivation:
        //   vanilla centerX = screenW/2 − gearW/2 − 1   (the "−1" puts the
        //   gear visually at screen-centre-minus-one; we treat it as TL.X)
        //   num3_van = screenH − dialogBounds.OuterHeight + scaled(15)
        //   vanilla y = num3_van − 0.55 × gearH         (gear TL.Y on screen)
        double gearW = gearTexture.Width;
        double gearH = gearTexture.Height;

        var dialogBounds = _fldDialogBounds?.GetValue(hud) as ElementBounds;
        double dialogH = dialogBounds?.OuterHeight ?? 0;
        double screenW = capi.Render.FrameWidth;
        double screenH = capi.Render.FrameHeight;
        double num3Van  = screenH - dialogH + GuiElement.scaled(15.0);
        double vanillaTL_X = screenW / 2.0 - gearW / 2.0 - 1.0;
        double vanillaTL_Y = num3Van - 0.55 * gearH;

        // Convert (vanilla TL → BottomCenter anchor + offsets).
        //   absX = screenW/2 + offsetX − gearW/2  ⇒  offsetX = absX − screenW/2 + gearW/2
        //   absY = screenH   + offsetY − gearH    ⇒  offsetY = absY − screenH   + gearH
        double offsetX = vanillaTL_X - screenW / 2.0 + gearW / 2.0;
        double offsetY = vanillaTL_Y - screenH       + gearH;

        var handle = _bridge.Register(
            id:                VanillaHudIds.SanityGear,
            dialog:            hud,
            defaultOffsetX:    offsetX,
            defaultOffsetY:    offsetY,
            getBounds:         () =>
            {
                // Re-read each call: gearTexture is mutable across the
                // lifetime (regenerated on settings changes / resizes).
                var t = _fldGearTexture?.GetValue(hud) as LoadedTexture;
                if (t == null || t.Width == 0) return (0, 0);
                return ((double)t.Width, (double)t.Height);
            },
            // No onPositionChanged work needed — the render-prefix reads
            // the current HudShelf position each frame, so changes take
            // effect immediately.
            onPositionChanged: _ => { /* re-read happens in RenderGear_Prefix */ },
            defaultAnchorName: "BottomCenter");

        if (handle == null) return;
        _handles.Add(hud, handle);
        PatchLogger.Info(
            $"Registered sanity gear (id={VanillaHudIds.SanityGear}, " +
            $"vanilla offsets=({offsetX:0.0},{offsetY:0.0}), size={gearW:0}x{gearH:0}).");
    }

    // ---- render override ----------------------------------------------------

    public static bool RenderGear_Prefix(object __instance, float deltaTime)
    {
        // Return-true = let vanilla run; return-false = skip vanilla.
        // All early-outs return true so the gear keeps rendering normally
        // until our path is fully validated for this instance.
        if (_renderFailed) return true;
        if (_bridge is not { IsAvailable: true }) return true;

        var hud = (HudElement)__instance;

        // Lazy-register safety net. ComposeGuis fires before the gear texture
        // is necessarily loaded — when it does, EnsureRegistered bails with
        // gearTexture.Width == 0. We retry here on the first few frames until
        // the texture is ready. After that this path becomes a cheap dictionary
        // hit on every render.
        if (!_handles.TryGetValue(hud, out var handle))
        {
            try { TryEnsureRegistered(hud); }
            catch (Exception ex) { PatchLogger.Warn("Gear lazy register", ex); }
            if (!_handles.TryGetValue(hud, out handle)) return true; // still not ready
        }

        if (!_inspected) return true; // shouldn't happen — registration runs InspectFields first

        try
        {
            var capi        = _fldCapi?.GetValue(hud) as ICoreClientAPI;
            var gearTexture = _fldGearTexture?.GetValue(hud) as LoadedTexture;
            var modelMat    = _fldModelMat?.GetValue(hud) as Matrixf;
            if (capi == null || gearTexture == null || modelMat == null) return true;

            double gearW = gearTexture.Width;
            double gearH = gearTexture.Height;
            if (gearW <= 0 || gearH <= 0) return true;

            if (!_bridge.TryComputeAbsoluteTarget(handle, gearW, gearH,
                                                  out var targetX, out var targetY))
            {
                return true;
            }

            // ---- read game state ----
            float stability = (float)capi.World.Player.Entity.WatchedAttributes.GetDouble("temporalStability");
            float stabVel   = (float)capi.World.Player.Entity.Attributes.GetDouble("tempStabChangeVelocity");

            // ---- custom tooltip rendering (vanilla statbar pattern) ----
            //
            // m15h tried to drive GuiElementHoverText visibility manually
            // (SetAutoDisplay(false) + SetVisible(true/false)). m15h log +
            // screenshot proved that doesn't work either: an empty hover
            // box still appeared at the vanilla bounds5 position despite
            // all three suppression calls (SetAutoDisplay+SetVisible+
            // bounds reposition). Strong evidence GuiElementHoverText
            // ignores or partly-ignores those flags when the element
            // sits outside its parent dialog's compact rect.
            //
            // m15i: stop fighting GuiElementHoverText. Render the
            // tooltip ourselves using the exact pattern vanilla uses
            // for statbar "show value on hover" (see GuiElementStatbar
            // lines 301-306): bake a small text texture with background
            // via api.Gui.TextTexture.GenOrUpdateTextTexture, hit-test
            // mouse against the gear rect with api.Input.MouseX/Y
            // (confirmed physical-pixel space — see GuiElementStatbar
            // line 301 which compares them against Bounds.PointInside),
            // and api.Render.RenderTexture at cursor offset when over.
            //
            // We still try to suppress the vanilla tempStabHoverText
            // each frame (SetAutoDisplay(false) + SetVisible(false))
            // as a belt-and-braces measure to keep the empty box from
            // appearing at the vanilla position. If that doesn't take
            // effect either we may need to Harmony-patch the hover
            // element directly, but our custom tooltip works regardless.
            try
            {
                object? composersValue =
                    _fldComposers  != null ? _fldComposers.GetValue(hud) :
                    _propComposers != null ? _propComposers.GetValue(hud) :
                    null;

                // m15l: vanilla's `Composers` may not implement non-
                // generic `System.Collections.IDictionary`. Modern
                // generic dictionaries (Dictionary<TK,TV>) do, but
                // custom collection types in VS API may not. m15k logs
                // confirmed our block silently bailed before
                // `_suppressedHoverInstance` got assigned even once,
                // so the cast was failing. Use a tolerant helper that
                // tries generic IDictionary<string,GuiComposer>, then
                // non-generic IDictionary, then reflective get_Item.
                GuiComposer? hotbarComposer = LookupHotbarComposer(composersValue);

                var hoverText = hotbarComposer?.GetHoverText("tempStabHoverText");

                // m15l: one-shot diagnostic so the next log tells us
                // EXACTLY which lookup step succeeded or failed. If we
                // bail without ever assigning _suppressedHoverInstance,
                // the m15k prefix-call diag will keep showing
                // suppressedRef.hashCode=(null) — exactly what we
                // observed. This log clarifies why.
                if (!_hoverFirstAttemptLogged)
                {
                    _hoverFirstAttemptLogged = true;
                    PatchLogger.Debug(
                        $"DIAG hover suppression first attempt: " +
                        $"composersValue={(composersValue?.GetType().FullName ?? "(null)")}, " +
                        $"hotbarComposer={(hotbarComposer != null ? "ok" : "(null)")}, " +
                        $"hoverText={(hoverText != null ? "ok hash=" + hoverText.GetHashCode() : "(null)")}");
                }

                if (hoverText != null)
                {
                    // m15j: track this specific instance so the Harmony
                    // render-prefix can short-circuit only this one.
                    // GuiElementHoverText : GuiElement — implicit upcast.
                    _suppressedHoverInstance = hoverText;

                    // Collect the visibility-suggestive boolean fields once,
                    // so the per-frame clobber below can blank them.
                    if (!_hoverInspectedDumped)
                    {
                        _hoverInspectedDumped = true;
                        try { _hoverFieldClobbers = CollectHoverFieldClobbers(hoverText); }
                        catch (Exception ex) { PatchLogger.Warn("Hover field collect", ex); }
                    }

                    // m15k: write false to every cached visibility-
                    // suggestive boolean field every frame. If any of
                    // them is the gate the renderer reads, this kills
                    // the empty box. If none are, no harm done.
                    if (_hoverFieldClobbers != null)
                    {
                        foreach (var f in _hoverFieldClobbers)
                        {
                            try { f.SetValue(hoverText, false); }
                            catch { /* ignore per-field */ }
                        }
                    }

                    // m15k: try to collapse the bounds to zero size
                    // too. m15g/h evidence suggested writes don't
                    // stick for relocation, but maybe size-zero is
                    // less aggressively re-asserted by layout code.
                    // No-op if it doesn't stick.
                    try
                    {
                        var b = hoverText.Bounds;
                        if (b != null)
                        {
                            b.fixedWidth  = 0;
                            b.fixedHeight = 0;
                            b.CalcWorldBounds();
                        }
                    }
                    catch { /* ignore */ }

                    // Belt-and-braces: keep the flag calls. They didn't
                    // suppress the empty box on their own in m15h/m15i,
                    // but they're cheap and might short-circuit some
                    // internal state we don't have visibility into.
                    hoverText.SetAutoDisplay(on: false);
                    hoverText.SetVisible(on: false);
                }
            }
            catch (Exception ex)
            {
                // m15l: one-shot exception log. Pre-m15l the catch was
                // silent, which is why m15k's failure was so hard to
                // pin down.
                if (!_hoverSuppressErrLogged)
                {
                    _hoverSuppressErrLogged = true;
                    PatchLogger.Warn("Hover suppression block threw (one-shot)", ex);
                }
            }

            // Manual hit-test in screen pixels. api.Input.MouseX/Y are
            // physical pixels — vanilla GuiElementStatbar.cs line 301
            // compares them directly against ElementBounds.PointInside
            // (which uses physical-pixel absX/absY), so we do the same
            // against the gear rect (targetX/Y, gearW/H are also in
            // physical pixels).
            int percent = (int)GameMath.Clamp(stability * 100f, 0f, 100f);
            int mouseX = capi.Input.MouseX;
            int mouseY = capi.Input.MouseY;
            bool mouseOverGear =
                mouseX >= targetX && mouseX < targetX + gearW &&
                mouseY >= targetY && mouseY < targetY + gearH;

            if (mouseOverGear)
            {
                try
                {
                    EnsurePercentTexture(capi, percent);
                    if (_percentTexture != null && _percentTexture.TextureId > 0)
                    {
                        // Position to right-below cursor, matching
                        // GuiElementStatbar's exact offset formula. zIndex
                        // 2000 keeps it above other GUI layers.
                        double posX = mouseX + 16;
                        double posY = mouseY + _percentTexture.Height - 4;
                        capi.Render.RenderTexture(
                            _percentTexture.TextureId, posX, posY,
                            _percentTexture.Width, _percentTexture.Height, 2000f);
                    }
                }
                catch (Exception ex)
                {
                    if (!_tooltipRenderFailed)
                    {
                        _tooltipRenderFailed = true;
                        PatchLogger.Warn("Custom gear tooltip render failed", ex);
                    }
                }

                if (_hoverDiagCount < 3)
                {
                    _hoverDiagCount++;
                    PatchLogger.Debug(
                        $"DIAG hover-over gear #{_hoverDiagCount}: " +
                        $"mouse=({mouseX},{mouseY}) " +
                        $"gearRect=({targetX:0},{targetY:0})-({targetX + gearW:0},{targetY + gearH:0}) " +
                        $"percent={percent}%");
                }
            }

            // ---- shader setup ----
            var prevShader = capi.Render.CurrentActiveShader;
            try { prevShader?.Stop(); } catch { /* ignore */ }

            // m15f: _getGuigear wraps either a static property OR a static
            // field on the holder class. Either way: call it, get back the
            // shader instance.
            var guigear = _getGuigear?.Invoke();
            if (guigear == null)
            {
                PatchLogger.Info("Could not access ShaderPrograms.Guigear — falling back to vanilla gear render for the session.");
                _renderFailed = true;
                try { prevShader?.Use(); } catch { /* ignore */ }
                return true;
            }
            _shaderUse?.Invoke(guigear, null);
            _propTex2d2D?.SetValue(guigear, gearTexture.TextureId);

            // ---- model matrix construction (HudShelf coords) ----
            //
            // See class remarks for math derivation. Translating to
            // (targetX, targetY) puts the gear's visual centre at
            // (targetX + gearW/2, targetY + gearH/2).
            modelMat.Set(capi.Render.CurrentModelviewMatrix);
            modelMat.Translate((float)targetX, (float)targetY, -200f);
            modelMat.Scale((float)gearW / 2f, (float)gearH / 2f, 0f);

            float secs = (float)capi.ElapsedMilliseconds / 1000f;
            modelMat.Translate(1f, 1f, 0f);

            // Same oscillation curve as vanilla — preserves the "wobble"
            // when stability is low.
            float wobble = (GameMath.Sin(secs / 50f) * 1f
                + (GameMath.Sin(secs / 5f) * 0.5f
                  + GameMath.Sin(secs)      * 3f
                  + GameMath.Sin(secs / 2f) * 1.5f) / 20f) / 2f;

            // gearPosition accumulator (vanilla mutates it conditionally).
            double gearPosition = Convert.ToDouble(_fldGearPosition!.GetValue(hud) ?? 0.0);
            if ((stability < 1f && stabVel > 0f) || (stability > 0f && stabVel < 0f))
            {
                gearPosition += stabVel;
            }
            _fldGearPosition.SetValue(hud, gearPosition);

            modelMat.RotateZ(wobble / 2f + (float)gearPosition + GlobalConstants.GuiGearRotJitter);

            // ---- shader uniforms ----
            //
            // m15g: shader uniform anchors derived from vanilla.
            //
            // Vanilla math:
            //   num3 = screenH − dialogBounds.OuterHeight + scaled(15)
            //   y    = num3 − 0.55 × gearH            ← y is gear TL.Y on screen
            //   ⇒ num3 = y + 0.55 × gearH
            //   ShadeYPos  = num3                      ≈ 55% down from gear TL
            //   HotbarYPos = num3 + scaled(10)         = ShadeYPos + scaled(10)
            //
            // The shader fills "above ShadeYPos" with the teal/grey blend
            // driven by StabilityLevel. With the gear hijacked to land at
            // (targetX, targetY), we must preserve the SAME relative
            // position of ShadeYPos within the gear, or the fill threshold
            // lands at the wrong vertical inside the gear — m15f set
            // ShadeYPos to the gear's BOTTOM edge, which made the fill
            // appear inverted (grey top, teal bottom at stability=1.0).
            //
            // Substituting y → targetY:
            //   ShadeYPos  = targetY + 0.55 × gearH
            //   HotbarYPos = ShadeYPos + scaled(10)
            //
            // HotbarYPos no longer corresponds to a real hotbar position
            // once the gear floats free, but its only effect is the fade
            // band 10 scaled px below ShadeYPos — keeping the same delta
            // preserves the same fade band relative to the gear.
            float shadeY = (float)(targetY + 0.55 * gearH);
            _propGearCounter?.    SetValue(guigear, secs);
            _propStabilityLevel?. SetValue(guigear, stability);
            _propShadeYPos?.      SetValue(guigear, shadeY);
            _propGearHeight?.     SetValue(guigear, gearTexture.Height);
            _propHotbarYPos?.     SetValue(guigear, shadeY + (float)GuiElement.scaled(10.0));
            _propProjectionMatrix?.SetValue(guigear, capi.Render.CurrentProjectionMatrix);
            _propModelViewMatrix?. SetValue(guigear, modelMat.Values);

            capi.Render.RenderMesh(capi.Gui.QuadMeshRef);

            _shaderStop?.Invoke(guigear, null);
            try { prevShader?.Use(); } catch { /* ignore */ }

            if (_diagCount < DiagLimit)
            {
                _diagCount++;
                PatchLogger.Debug(
                    $"DIAG gear render #{_diagCount}: target=({targetX:0},{targetY:0}) " +
                    $"gear={gearW:0}x{gearH:0} stability={stability:0.00}");
            }

            return false; // skip vanilla
        }
        catch (Exception ex)
        {
            // Any exception during our render → permanent fallback to
            // vanilla. We log the first failure and stay silent after.
            if (!_renderFailed)
            {
                _renderFailed = true;
                PatchLogger.Warn(
                    "Gear render override failed; falling back to vanilla render for the session.", ex);
            }
            return true;
        }
    }

    // ---- reflection inspection ----------------------------------------------

    private static bool InspectFields(Type hudHotbarType)
    {
        if (_inspected) return !_renderFailed;
        _inspected = true;

        try
        {
            const BindingFlags BFI = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

            _fldCapi         = FindField(hudHotbarType, "capi");
            _fldGearTexture  = hudHotbarType.GetField("gearTexture",  BFI);
            _fldModelMat     = hudHotbarType.GetField("modelMat",     BFI);
            _fldGearPosition = hudHotbarType.GetField("gearPosition", BFI);
            _fldDialogBounds = hudHotbarType.GetField("dialogBounds", BFI);

            // Composers may be a public field on GuiDialog, not a property.
            // Try field first (more likely), fall back to property.
            _fldComposers  = FindField(hudHotbarType, "Composers");
            if (_fldComposers == null)
                _propComposers = FindProperty(hudHotbarType, "Composers");

            // m15f: DiscoverShaderPrograms now resolves both the holder
            // class AND every guigear-member accessor (Use/Tex2d2D/etc.)
            // on the success path via BindGuigearMembers — no need for
            // a duplicate re-bind block here. Pre-m15f InspectFields
            // re-resolved those off _propGuigear.PropertyType, which is
            // gone now that we wrap the accessor in a Func<object?>.
            DiscoverShaderPrograms();

            // Sanity-check the must-haves. If any of these are missing the
            // VS internals have shifted enough that we should defer to
            // vanilla rather than render garbage.
            bool composersOk = _fldComposers != null || _propComposers != null;
            bool ok =
                _fldCapi          != null &&
                _fldGearTexture   != null &&
                _fldModelMat      != null &&
                _fldGearPosition  != null &&
                _fldDialogBounds  != null &&
                composersOk                &&
                _shaderProgramsType != null &&
                _getGuigear       != null &&
                _shaderUse        != null &&
                _propTex2d2D      != null &&
                _propModelViewMatrix != null;

            if (!ok)
            {
                _renderFailed = true;
                PatchLogger.Info(
                    $"Gear render reflection cache incomplete — falling back to vanilla. " +
                    $"capi={(_fldCapi != null)} gearTex={(_fldGearTexture != null)} " +
                    $"modelMat={(_fldModelMat != null)} gearPos={(_fldGearPosition != null)} " +
                    $"dialogBounds={(_fldDialogBounds != null)} ComposersField={(_fldComposers != null)} " +
                    $"ComposersProp={(_propComposers != null)} " +
                    $"ShaderPrograms={(_shaderProgramsType != null)} Guigear={(_getGuigear != null)} " +
                    $"Use={(_shaderUse != null)} Tex2d2D={(_propTex2d2D != null)} " +
                    $"ModelViewMatrix={(_propModelViewMatrix != null)}");
                return false;
            }

            PatchLogger.Info(
                $"Gear render reflection cache OK. " +
                $"ShaderPrograms type: {_shaderProgramsType!.FullName}, " +
                $"shader type: {_guigearType?.FullName ?? "(unknown)"}.");
            return true;
        }
        catch (Exception ex)
        {
            _renderFailed = true;
            PatchLogger.Warn("Gear reflection inspect failed", ex);
            return false;
        }
    }

    // ---- helpers ------------------------------------------------------------

    /// <summary>
    /// Allocate (first call) or refresh (when <paramref name="percent"/>
    /// changes) the cached stability-percentage tooltip texture. Uses
    /// <c>api.Gui.TextTexture.GenOrUpdateTextTexture</c> — the same
    /// helper vanilla <c>GuiElementStatbar.OnComposeTextElements</c>
    /// uses for its hover-value texture — with a matching background
    /// style (<c>DialogStrongBgColor</c>, padding 5, border 2) so the
    /// look is consistent with other VS tooltips.
    /// </summary>
    private static void EnsurePercentTexture(ICoreClientAPI capi, int percent)
    {
        _percentTexture ??= new LoadedTexture(capi);
        // Skip regen when the displayed value hasn't changed AND the
        // texture is already valid. TextureId == 0 means it hasn't
        // been generated yet on this LoadedTexture instance.
        if (percent == _lastPercent && _percentTexture.TextureId > 0) return;

        var font = CairoFont.WhiteSmallText().WithStroke(ColorUtil.BlackArgbDouble, 0.75);
        capi.Gui.TextTexture.GenOrUpdateTextTexture(
            percent + "%",
            font,
            ref _percentTexture,
            new TextBackground
            {
                FillColor   = GuiStyle.DialogStrongBgColor,
                Padding     = 5,
                BorderWidth = 2.0,
            });
        _lastPercent = percent;
    }

    /// <summary>
    /// Release the cached tooltip texture. Called from the mod system's
    /// Dispose so the GPU texture handle doesn't leak across mod reloads.
    /// Static state, so we only need one cleanup call.
    /// </summary>
    public static void Dispose()
    {
        try { _percentTexture?.Dispose(); }
        catch { /* best-effort cleanup */ }
        _percentTexture           = null;
        _lastPercent              = -1;
        _suppressedHoverInstance  = null;
        _suppressionFiredCount    = 0;
        _hoverFieldClobbers       = null;
        _hoverInspectedDumped     = false;
        _prefixDiagCount          = 0;
        _hoverFirstAttemptLogged  = false;
        _hoverSuppressErrLogged   = false;
    }

    /// <summary>
    /// Hook every <c>Render*</c> method that <c>GuiElementHoverText</c>
    /// might use to draw its tooltip box, so the prefix can short-circuit
    /// any of them for our specific suppressed instance.
    ///
    /// Why we patch every Render* method
    /// =================================
    ///
    /// m15j's first attempt patched only <c>RenderInteractiveElements</c>
    /// and the empty box still leaked in the user's screenshot. VS uses
    /// a multi-pass GUI render pipeline (<c>RenderInteractiveElements</c>,
    /// <c>RenderInteractiveElementsForegroundLayer</c>,
    /// <c>PostRenderInteractiveElements</c>, and similar), and hover
    /// text typically draws in a late/post pass so it floats over other
    /// elements. We can't tell from outside the API which pass actually
    /// emits the box, so we cast a wider net: patch every instance
    /// method whose name contains "Render" across this type's full
    /// hierarchy. The reference-equality filter in the prefix scopes
    /// each patch to our one tracked instance, so blanket patching is
    /// safe — every other <c>GuiElement</c> (including other hover-text
    /// instances like <c>iteminfoHover</c>) renders unchanged.
    ///
    /// Why walk up the hierarchy
    /// =========================
    ///
    /// Harmony rejects patching inherited methods through a derived
    /// type ("You can only patch implemented methods" — see
    /// BlockInfoPatches notes). We walk from <c>GuiElementHoverText</c>
    /// up through its base types (typically <c>GuiElement</c>), using
    /// <c>DeclaredOnly</c> at each level so each method is patched on
    /// the exact type that declared it. Inherited methods (not
    /// overridden on the derived type) get patched at their declaring
    /// base type — still effective because the reference-equality
    /// filter scopes the no-op to our instance.
    /// </summary>
    private static void ApplyHoverSuppressionPatch(Harmony harmony)
    {
        var hoverTextType = FindType("Vintagestory.API.Client.GuiElementHoverText");
        if (hoverTextType == null)
        {
            PatchLogger.Info(
                "Could not locate Vintagestory.API.Client.GuiElementHoverText — " +
                "empty-box suppression disabled.");
            return;
        }

        const BindingFlags BFI =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        var prefix = new HarmonyMethod(
            typeof(SanityGearPatches), nameof(HoverText_RenderInteractive_Prefix));

        int patchedCount = 0;
        Type? scan = hoverTextType;
        while (scan != null && scan != typeof(object))
        {
            MethodInfo[] methods;
            try { methods = scan.GetMethods(BFI); }
            catch { methods = Array.Empty<MethodInfo>(); }

            foreach (var m in methods)
            {
                // Match any method with "Render" in the name (e.g.
                // RenderInteractiveElements, RenderBoundsDebug,
                // RenderInteractiveElementsForegroundLayer,
                // PostRenderInteractiveElements). Exclude abstracts,
                // generic methods, and property accessors.
                if (!m.Name.Contains("Render", StringComparison.Ordinal)) continue;
                if (m.IsAbstract || m.IsGenericMethod || m.IsSpecialName) continue;

                try
                {
                    harmony.Patch(m, prefix: prefix);
                    patchedCount++;
                    PatchLogger.Info(
                        $"  Patched {m.DeclaringType?.Name}.{m.Name} for tempStabHoverText suppression.");
                }
                catch (Exception ex)
                {
                    // Harmony rejects some method shapes; log and continue.
                    // Worst case is that the empty box still leaks on the
                    // path we couldn't patch — visual nuisance only.
                    PatchLogger.Info(
                        $"  Skipped {m.DeclaringType?.Name}.{m.Name}: {ex.Message}");
                }
            }
            scan = scan.BaseType;
        }

        if (patchedCount == 0)
        {
            PatchLogger.Info(
                "No Render* methods patched on GuiElementHoverText hierarchy — " +
                "empty-box suppression inactive.");
        }
        else
        {
            PatchLogger.Info(
                $"tempStabHoverText suppression active across {patchedCount} render method(s).");
        }
    }

    /// <summary>
    /// Harmony prefix shared by every <c>Render*</c> method patched on
    /// the <c>GuiElementHoverText</c> hierarchy. Returns <c>false</c>
    /// (skip vanilla) iff <c>__instance</c> is reference-equal to the
    /// tracked <c>tempStabHoverText</c> instance. The first time we
    /// suppress, we log it so the log confirms the path actually
    /// executed (vs. just that the patch installed).
    ///
    /// m15k diagnostic: also log the first 5 calls where
    /// <c>__instance</c> is a <c>GuiElementHoverText</c> regardless of
    /// match. This tells us whether ANY patched render method ever runs
    /// for a hover-text element — if zero such lines appear, the
    /// renderer is taking a path we haven't intercepted and we need a
    /// different attack vector (composer-level, dialog-level, or
    /// reflection-based state mutation).
    /// </summary>
    public static bool HoverText_RenderInteractive_Prefix(
        GuiElement __instance, MethodBase __originalMethod)
    {
        bool suppress = _suppressedHoverInstance != null
                     && ReferenceEquals(__instance, _suppressedHoverInstance);
        if (suppress && _suppressionFiredCount < 1)
        {
            _suppressionFiredCount++;
            PatchLogger.Debug(
                "DIAG tempStabHoverText suppression prefix fired for the first time " +
                "— empty box should be gone.");
        }
        if (_prefixDiagCount < 5
            && __instance != null
            && __instance.GetType().Name == "GuiElementHoverText")
        {
            _prefixDiagCount++;
            PatchLogger.Debug(
                $"DIAG hover-prefix call #{_prefixDiagCount}: " +
                $"method={__originalMethod?.DeclaringType?.Name}.{__originalMethod?.Name} " +
                $"__instance.hashCode={__instance.GetHashCode()} " +
                $"suppressedRef.hashCode={_suppressedHoverInstance?.GetHashCode().ToString() ?? "(null)"} " +
                $"match={suppress}");
        }
        return !suppress;
    }

    /// <summary>
    /// Tolerant access to <c>HudHotbar.Composers["hotbar"]</c> for
    /// hover-element lookup. m15k logs showed our previous
    /// <c>is IDictionary composers</c> cast silently failing, leaving
    /// <c>_suppressedHoverInstance</c> permanently null. The vanilla
    /// <c>Composers</c> dictionary type isn't guaranteed to implement
    /// the legacy non-generic <c>System.Collections.IDictionary</c>
    /// across VS versions, so we try three shapes in order:
    /// generic <c>IDictionary&lt;string, GuiComposer&gt;</c>, then
    /// non-generic <c>IDictionary</c>, then reflective <c>get_Item</c>.
    /// First match wins. Returns <c>null</c> if every attempt misses —
    /// caller logs that case via the m15l first-attempt diagnostic.
    /// </summary>
    private static GuiComposer? LookupHotbarComposer(object? composersValue)
    {
        if (composersValue == null) return null;

        if (composersValue is IDictionary<string, GuiComposer> generic
            && generic.TryGetValue(HotbarComposerKey, out var c1))
        {
            return c1;
        }

        if (composersValue is IDictionary nonGeneric)
        {
            try
            {
                return nonGeneric[HotbarComposerKey] as GuiComposer;
            }
            catch { /* fall through to reflection */ }
        }

        // Reflective fallback: many custom dictionary types still
        // expose a string-keyed get_Item indexer even when they don't
        // implement the standard interfaces.
        var t = composersValue.GetType();
        var indexer = t.GetMethod(
            "get_Item",
            BindingFlags.Instance | BindingFlags.Public,
            null,
            new[] { typeof(string) },
            null);
        if (indexer != null)
        {
            try { return indexer.Invoke(composersValue, new object[] { HotbarComposerKey }) as GuiComposer; }
            catch { /* swallow; outer caller logs */ }
        }
        return null;
    }

    /// <summary>
    /// Walk the hover element's type hierarchy and return every boolean
    /// instance field whose name suggests it controls visibility/
    /// rendering. These get written <c>false</c> every frame in the
    /// suppression block. Aggressive but contained — only operates on
    /// our one tracked element.
    /// </summary>
    private static FieldInfo[] CollectHoverFieldClobbers(GuiElement hoverText)
    {
        const BindingFlags BF = BindingFlags.Instance | BindingFlags.Public
            | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var matches = new System.Collections.Generic.List<FieldInfo>();

        Type? scan = hoverText.GetType();
        while (scan != null && scan != typeof(object))
        {
            FieldInfo[] fields;
            try { fields = scan.GetFields(BF); }
            catch { fields = Array.Empty<FieldInfo>(); }

            foreach (var f in fields)
            {
                if (f.FieldType != typeof(bool)) continue;
                // ToLowerInvariant for case-insensitive name match. We
                // pick fields whose names suggest visibility OR rendering
                // permission. "enabled" deliberately excluded to avoid
                // disabling other behaviors (e.g. input handling).
                var lname = f.Name.ToLowerInvariant();
                bool match =
                    lname.Contains("shown")    || lname.Contains("show")    ||
                    lname.Contains("visible")  || lname.Contains("display") ||
                    lname.Contains("autodisp") || lname.Contains("isnow")   ||
                    lname.Contains("active")   || lname.Contains("render")  ||
                    lname.Contains("draw");
                if (match) matches.Add(f);
            }
            scan = scan.BaseType;
        }

        var arr = matches.ToArray();
        PatchLogger.Info(
            $"m15k clobber set: {arr.Length} bool field(s) — " +
            string.Join(", ", arr.Select(f => f.DeclaringType?.Name + "." + f.Name)));
        return arr;
    }

    /// <summary>
    /// Find <c>ShaderProgramGuigear</c> and a static accessor that exposes
    /// it, without hard-coding the namespace or the shape of the holder.
    ///
    /// Pass 1: walk every loaded assembly looking for a type literally
    /// named <c>ShaderProgramGuigear</c>.
    ///
    /// Pass 2: walk every loaded type and inspect its static members.
    /// Accept EITHER a static property OR a static field whose
    /// return/field type IS the gear shader type. First match wins.
    ///
    /// m15f rationale: pre-m15f we required the holder type to be a
    /// true CLR static class (<c>abstract+sealed</c>) and we only
    /// scanned static properties. m15e logs proved that combination
    /// missed: the type lookup succeeded but no static property of
    /// that type was found on any static class. The dominant
    /// hypothesis (matching common decompile shapes:
    /// <c>public static class ShaderPrograms { public static
    /// ShaderProgramGuigear Guigear; }</c>) is that <c>Guigear</c> is a
    /// static <i>field</i>. Dropping the abstract+sealed filter is also
    /// defensive against the holder being a regular instance class with
    /// static members — both are cheap to scan and the first match wins.
    /// </summary>
    private static void DiscoverShaderPrograms()
    {
        Type? guigearType = null;
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }
            catch { continue; }

            foreach (var t in types)
            {
                if (t?.Name == "ShaderProgramGuigear")
                {
                    guigearType = t;
                    break;
                }
            }
            if (guigearType != null) break;
        }

        if (guigearType == null)
        {
            PatchLogger.Info("Could not locate type 'ShaderProgramGuigear' in any loaded assembly.");
            return;
        }

        _guigearType = guigearType;

        // m15f: no IsClass/IsAbstract/IsSealed filter — see method
        // remarks. Just scan every type's static members and accept the
        // first that exposes the gear shader.
        const BindingFlags StaticAll =
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }
            catch { continue; }

            foreach (var t in types)
            {
                if (t == null) continue;

                // Try static properties first (the cleaner shape).
                foreach (var prop in t.GetProperties(StaticAll))
                {
                    if (prop.PropertyType != guigearType) continue;
                    if (!prop.CanRead) continue;
                    _shaderProgramsType = t;
                    var propCapture = prop; // closure-safety, although prop is already loop-scoped
                    _getGuigear = () => propCapture.GetValue(null);
                    PatchLogger.Info(
                        $"Located shader accessor: {t.FullName}.{prop.Name} (static property).");
                    BindGuigearMembers(guigearType);
                    return;
                }

                // Then static fields — this is the shape m15e missed.
                foreach (var fld in t.GetFields(StaticAll))
                {
                    if (fld.FieldType != guigearType) continue;
                    _shaderProgramsType = t;
                    var fldCapture = fld;
                    _getGuigear = () => fldCapture.GetValue(null);
                    PatchLogger.Info(
                        $"Located shader accessor: {t.FullName}.{fld.Name} (static field).");
                    BindGuigearMembers(guigearType);
                    return;
                }
            }
        }

        PatchLogger.Info(
            $"Located ShaderProgramGuigear type ({guigearType.FullName}) but no " +
            $"static property/field of that type found on any loaded class.");
    }

    /// <summary>
    /// Bind the per-instance members on <c>ShaderProgramGuigear</c> that
    /// the render override needs. Called from <c>DiscoverShaderPrograms</c>
    /// on its success path so the cache is fully populated in one place.
    /// </summary>
    private static void BindGuigearMembers(Type guigearType)
    {
        const BindingFlags BFI = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        _shaderUse  = guigearType.GetMethod("Use",  BindingFlags.Instance | BindingFlags.Public);
        _shaderStop = guigearType.GetMethod("Stop", BindingFlags.Instance | BindingFlags.Public);

        _propTex2d2D          = guigearType.GetProperty("Tex2d2D",          BFI);
        _propGearCounter      = guigearType.GetProperty("GearCounter",      BFI);
        _propStabilityLevel   = guigearType.GetProperty("StabilityLevel",   BFI);
        _propShadeYPos        = guigearType.GetProperty("ShadeYPos",        BFI);
        _propGearHeight       = guigearType.GetProperty("GearHeight",       BFI);
        _propHotbarYPos       = guigearType.GetProperty("HotbarYPos",       BFI);
        _propProjectionMatrix = guigearType.GetProperty("ProjectionMatrix", BFI);
        _propModelViewMatrix  = guigearType.GetProperty("ModelViewMatrix",  BFI);
    }

    private static FieldInfo? FindField(Type t, string name)
    {
        // Walk the inheritance chain — HudElement.capi lives in a base class.
        var cur = t;
        while (cur != null)
        {
            var f = cur.GetField(name,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (f != null) return f;
            cur = cur.BaseType;
        }
        return null;
    }

    private static PropertyInfo? FindProperty(Type t, string name)
    {
        var cur = t;
        while (cur != null)
        {
            var p = cur.GetProperty(name,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (p != null) return p;
            cur = cur.BaseType;
        }
        return null;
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

    private static Type? ResolveHotbarType()
    {
        string[] candidates =
        [
            "Vintagestory.Client.NoObf.HudHotbar",
            "Vintagestory.Client.NoObf.HudElementHotbar",
        ];
        foreach (var fqn in candidates)
        {
            var t = FindType(fqn);
            if (t != null) return t;
        }
        return null;
    }
}
