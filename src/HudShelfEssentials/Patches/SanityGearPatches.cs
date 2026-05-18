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
/// Makes the temporal stability gear — the cyan/red animated gear
/// vanilla draws at bottom-centre over the hotbar — draggable through
/// HudShelf.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this is its own patch class.</b> The gear is not a
/// <c>GuiElement</c>. It's rendered directly inside
/// <c>HudHotbar.renderGear()</c> via a custom shader
/// (<c>ShaderProgramGuigear</c>) and a <c>Matrixf</c>-built model-view
/// matrix. None of the composer/bounds infrastructure that the other
/// HUDs use applies. To make it move, we have to intercept the render
/// call itself and substitute the screen coordinates.
/// </para>
/// <para>
/// <b>Strategy.</b> We Harmony-prefix <c>renderGear</c> with a method
/// that returns <c>false</c> (skipping vanilla) and reproduces the
/// same matrix + shader call sequence — but with the X/Y translate
/// inputs replaced by HudShelf's computed target position. Math:
/// </para>
/// <code>
///   Vanilla mat ops:
///     Translate(centerX, y, -200) → Scale(gearW/2, gearH/2, 0)
///     → Translate(1, 1, 0)         → RotateZ(rot)
///
///   Vanilla puts gear visual centre at
///     (centerX + gearW/2, y + gearH/2)
///
///   For HudShelf TL (targetX, targetY) with reported size (gearW, gearH)
///   the gear centre should be (targetX + gearW/2, targetY + gearH/2),
///   so centerX = targetX and y = targetY.
/// </code>
/// <para>
/// <b>Shader uniforms.</b> The shader's <c>ShadeYPos</c> /
/// <c>HotbarYPos</c> uniforms control the vertical position of the
/// stability-fill threshold inside the gear's quad. We pull them from
/// vanilla math directly:
/// </para>
/// <code>
///   num3 = gearTL.Y + 0.55 × gearH
///   ShadeYPos = num3
///   HotbarYPos = num3 + scaled(10)
/// </code>
/// <para>
/// Substituting our hijacked <c>y → targetY</c> preserves the same
/// position of the threshold INSIDE the gear, so the shader sees its
/// inputs only translated, never inverted. (Setting <c>ShadeYPos</c>
/// to the gear's bottom edge instead produces an upside-down half-fill
/// at full stability — a regression mode we exited from early on.)
/// </para>
/// <para>
/// <b>Reflection vs direct typing.</b> We reference <c>Matrixf</c> (in
/// <c>Vintagestory.API.MathTools</c>) directly — it's part of the
/// public API. But <c>ShaderProgramGuigear</c> and the static class
/// that exposes it live in VintagestoryLib and their accessibility
/// isn't guaranteed across versions. We reach them via reflection,
/// cache the accessors on first successful call, and on any failure
/// set a sticky <c>_renderFailed</c> flag that falls the patch back to
/// vanilla rendering for the rest of the session — never crashing the
/// frame.
/// </para>
/// <para>
/// The shader accessor is exposed as a public static FIELD on
/// <c>Vintagestory.Client.NoObf.ShaderPrograms</c>
/// (<c>public static ShaderProgramGuigear Guigear</c>) — not a
/// property, and the holder is not a true CLR static class. We scan
/// both static properties and static fields with no constraint on the
/// holder being a static class, and wrap whichever we find in a
/// <c>Func&lt;object?&gt;</c> so the render path doesn't have to care
/// which shape it is.
/// </para>
/// <para>
/// <b>Hover-text tooltip.</b> Vanilla bolts a "tempStabHoverText"
/// <c>GuiElementHoverText</c> onto the hotbar composer. It works fine
/// when the gear and hotbar are colocated, but is unreliable once the
/// gear floats free of the hotbar's dialog rect — the composer's
/// mouse-routing early-outs on the dialog's outer bounds before it
/// iterates child elements, and the element's
/// <c>SetAutoDisplay(false)</c> + <c>SetVisible(false)</c> flags are
/// ignored or partly-ignored when the element sits outside its parent
/// dialog's compact rect, so an empty tooltip box still renders at
/// the vanilla position.
/// </para>
/// <para>
/// We bypass <c>GuiElementHoverText</c> entirely and render the
/// tooltip ourselves using the same pattern vanilla uses for
/// <c>GuiElementStatbar.ShowValueOnHover</c>:
/// </para>
/// <list type="number">
///   <item>
///     Bake a small text+background texture with
///     <c>api.Gui.TextTexture.GenOrUpdateTextTexture</c>, cached
///     across frames and refreshed only when the integer percent
///     changes.
///   </item>
///   <item>
///     Hit-test mouse position with <c>api.Input.MouseX/Y</c> against
///     the gear's screen rect (both in physical pixels — same
///     coordinate space, no scaling required).
///   </item>
///   <item>
///     When over the gear, <c>api.Render.RenderTexture</c> the cached
///     texture at <c>(mouseX+16, mouseY+texH−4)</c> with zIndex 2000
///     (above other GUI).
///   </item>
/// </list>
/// <para>
/// To suppress the leftover empty hover box at the vanilla position,
/// we Harmony-prefix every <c>Render*</c> method on the
/// <c>GuiElementHoverText</c> hierarchy and short-circuit them for
/// the tracked <c>tempStabHoverText</c> instance only (reference
/// equality). Other hover-text elements (iteminfoHover, modded ones)
/// are unaffected because the filter is per-instance. As
/// belt-and-braces we also clobber the element's visibility-named
/// boolean fields via reflection each frame, in case the renderer
/// reads any of them as a draw-or-not gate.
/// </para>
/// <para>
/// <b>Known limitations (intentional v1 scope):</b>
/// <c>tempStabChangeVelocity</c>'s gear-rotation accumulator
/// (<c>gearPosition</c>) is read+written through reflection on every
/// frame. If the field disappears in a future VS version the patch
/// falls back to vanilla but loses the accumulation.
/// </para>
/// </remarks>
internal static class SanityGearPatches
{
    private const string HotbarComposerKey = "hotbar";

    private static ShelfBridge? _bridge;
    private static readonly ConditionalWeakTable<HudElement, object> _handles = new();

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

    // The shader accessor. Resolved at TryApply via DiscoverShaderPrograms,
    // wraps either a static property or static field exposing
    // ShaderProgramGuigear (VS's layout exposes it as a static field, but
    // we accept either shape). _shaderProgramsType + _guigearType are
    // retained for diagnostic logging and for binding the per-shader
    // member accessors.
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

    // ---- custom tooltip ----------------------------------------------------
    //
    // We render our own stability-percentage tooltip in RenderGear_Prefix
    // instead of routing through GuiElementHoverText, because the latter
    // doesn't cooperate when its bounds are forced outside its parent
    // dialog's rect. The texture is generated once via Cairo
    // (api.Gui.TextTexture.GenOrUpdateTextTexture) and refreshed only
    // when the integer percent changes.
    private static LoadedTexture? _percentTexture;
    private static int            _lastPercent = -1; // forces first regen
    private static bool           _tooltipRenderFailed; // sticky once tooltip render throws

    // The leftover GuiElementHoverText instance ("tempStabHoverText"
    // baked into the hotbar composer) doesn't stay suppressed via
    // SetAutoDisplay(false) + SetVisible(false) — an empty hover box
    // still appears at the vanilla position once the gear is moved.
    // We Harmony-patch GuiElementHoverText's render methods and
    // short-circuit them for this one instance via reference equality.
    // Other hover-text elements (iteminfoHover, modded ones, etc.) are
    // unaffected because the filter is per-instance.
    private static GuiElement? _suppressedHoverInstance;
    private static int         _suppressionFiredCount; // one-shot DIAG: confirms the prefix actually executes

    // Belt-and-braces alongside the Harmony reference-filter prefix
    // above: reflection-based clobber of likely visibility/shown
    // internal boolean fields on the hover element, applied every
    // frame. If the renderer reads any of these fields as its
    // "draw or not?" gate, our zero-write each frame keeps it off.
    //
    // _hoverFieldClobbers: cached FieldInfos for boolean fields on the
    // hover element type and its bases whose names suggest visibility.
    // Populated once on first acquisition; written false every frame.
    //
    // _hoverInspectedDumped: one-shot guard for the surface-area dump.
    private static FieldInfo[]? _hoverFieldClobbers;
    private static bool         _hoverInspectedDumped;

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

        // We deliberately do NOT also patch OnRenderGUI as a late-
        // registration safety net for the case where gearTexture isn't
        // loaded by the time ComposeGuis runs: patching OnRenderGUI on
        // derived types is fragile (Harmony rejects inherited-method
        // patches via the derived type). Instead, the renderGear prefix
        // does its own lazy-register check up-front: if the gear isn't
        // registered yet, it tries to register; if that fails (texture
        // still loading) it falls through to vanilla rendering for that
        // frame. Simpler and uses one less patch.
        var self = typeof(SanityGearPatches);
        harmony.Patch(composeMethod,   postfix: new HarmonyMethod(self, nameof(ComposeGuis_Postfix)));
        harmony.Patch(renderGearMethod, prefix: new HarmonyMethod(self, nameof(RenderGear_Prefix)));

        // Patch GuiElementHoverText render methods to suppress the
        // tempStabHoverText empty-box that the in-element visibility
        // flags don't clear. Failure here is non-fatal — the rest of
        // the gear functionality still works, the user just sees the
        // empty box at the vanilla position.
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
            // GuiElementHoverText doesn't cooperate when its bounds are
            // forced outside its parent dialog's compact rect — even
            // with SetAutoDisplay(false) + SetVisible(false), an empty
            // hover box still renders at the vanilla position. So we
            // render the tooltip ourselves using the exact pattern
            // vanilla uses for statbar "show value on hover" (see
            // GuiElementStatbar around lines 301-306): bake a small
            // text texture with background via
            // api.Gui.TextTexture.GenOrUpdateTextTexture, hit-test
            // mouse against the gear rect with api.Input.MouseX/Y
            // (physical-pixel space, same as Bounds.PointInside), and
            // api.Render.RenderTexture at cursor offset when over.
            //
            // We still attempt the in-element flag suppression each
            // frame as a belt-and-braces measure; the dedicated render-
            // method Harmony prefix below does the actual heavy lifting.
            try
            {
                object? composersValue =
                    _fldComposers  != null ? _fldComposers.GetValue(hud) :
                    _propComposers != null ? _propComposers.GetValue(hud) :
                    null;

                // Vanilla's `Composers` may not implement non-generic
                // System.Collections.IDictionary. Modern generic
                // dictionaries (Dictionary<TK,TV>) do, but custom
                // collection types in VS API may not. Use a tolerant
                // helper that tries generic IDictionary<string,GuiComposer>,
                // then non-generic IDictionary, then reflective get_Item.
                GuiComposer? hotbarComposer = LookupHotbarComposer(composersValue);

                var hoverText = hotbarComposer?.GetHoverText("tempStabHoverText");

                if (hoverText != null)
                {
                    // Track this specific instance so the Harmony render-
                    // prefix can short-circuit only this one.
                    _suppressedHoverInstance = hoverText;

                    if (!_hoverInspectedDumped)
                    {
                        _hoverInspectedDumped = true;
                        try { _hoverFieldClobbers = CollectHoverFieldClobbers(hoverText); }
                        catch (Exception ex) { PatchLogger.Warn("Hover field collect", ex); }
                    }

                    // Write false to every cached visibility-suggestive
                    // boolean field every frame. If any of them is the
                    // gate the renderer reads, this kills the empty box.
                    if (_hoverFieldClobbers != null)
                    {
                        foreach (var f in _hoverFieldClobbers)
                        {
                            try { f.SetValue(hoverText, false); }
                            catch { /* ignore per-field */ }
                        }
                    }

                    // Collapse the bounds to zero size as well. Size-zero
                    // tends to be less aggressively re-asserted by layout
                    // code than position writes. No-op if it doesn't stick.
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

                    hoverText.SetAutoDisplay(on: false);
                    hoverText.SetVisible(on: false);
                }
            }
            catch (Exception ex)
            {
                PatchLogger.Warn("Hover suppression block", ex);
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
            }

            // ---- shader setup ----
            var prevShader = capi.Render.CurrentActiveShader;
            try { prevShader?.Stop(); } catch { /* ignore */ }

            // _getGuigear wraps either a static property or a static
            // field on the holder class. Either way: call it, get the
            // shader instance back.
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
            // Shader uniform anchors, derived from vanilla math.
            //
            // Vanilla:
            //   num3 = screenH − dialogBounds.OuterHeight + scaled(15)
            //   y    = num3 − 0.55 × gearH            ← y is gear TL.Y on screen
            //   ⇒ num3 = y + 0.55 × gearH
            //   ShadeYPos  = num3                      ≈ 55% down from gear TL
            //   HotbarYPos = num3 + scaled(10)         = ShadeYPos + scaled(10)
            //
            // The shader fills "above ShadeYPos" with the teal/grey
            // blend driven by StabilityLevel. With the gear hijacked
            // to land at (targetX, targetY), we must preserve the SAME
            // relative position of ShadeYPos within the gear — setting
            // it to the gear's bottom edge instead produces an inverted
            // half-fill at full stability.
            //
            // Substituting y → targetY:
            //   ShadeYPos  = targetY + 0.55 × gearH
            //   HotbarYPos = ShadeYPos + scaled(10)
            //
            // HotbarYPos no longer corresponds to a real hotbar position
            // once the gear floats free, but its only effect is the
            // fade band 10 scaled px below ShadeYPos — keeping the same
            // delta preserves the same fade band relative to the gear.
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

            // DiscoverShaderPrograms resolves both the holder class AND
            // every guigear-member accessor (Use/Tex2d2D/etc.) on the
            // success path via BindGuigearMembers — no need for a
            // duplicate re-bind block here.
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
    }

    /// <summary>
    /// Hook every <c>Render*</c> method that <c>GuiElementHoverText</c>
    /// might use to draw its tooltip box, so the prefix can short-circuit
    /// any of them for our specific suppressed instance.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why patch every Render* method.</b> Patching only
    /// <c>RenderInteractiveElements</c> isn't enough — VS uses a
    /// multi-pass GUI render pipeline
    /// (<c>RenderInteractiveElements</c>,
    /// <c>RenderInteractiveElementsForegroundLayer</c>,
    /// <c>PostRenderInteractiveElements</c>, and similar), and hover
    /// text typically draws in a late/post pass so it floats over
    /// other elements. We can't tell from outside the API which pass
    /// actually emits the box, so we cast a wider net: patch every
    /// instance method whose name contains "Render" across this
    /// type's full hierarchy. The reference-equality filter in the
    /// prefix scopes each patch to our one tracked instance, so
    /// blanket patching is safe — every other <c>GuiElement</c>
    /// (including other hover-text instances like
    /// <c>iteminfoHover</c>) renders unchanged.
    /// </para>
    /// <para>
    /// <b>Why walk up the hierarchy.</b> Harmony rejects patching
    /// inherited methods through a derived type. We walk from
    /// <c>GuiElementHoverText</c> up through its base types
    /// (typically <c>GuiElement</c>), using <c>DeclaredOnly</c> at
    /// each level so each method is patched on the exact type that
    /// declared it. Inherited methods (not overridden on the derived
    /// type) get patched at their declaring base type — still
    /// effective because the reference-equality filter scopes the
    /// no-op to our instance.
    /// </para>
    /// </remarks>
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
    /// </summary>
    public static bool HoverText_RenderInteractive_Prefix(
        GuiElement __instance, MethodBase __originalMethod)
    {
        bool suppress = _suppressedHoverInstance != null
                     && ReferenceEquals(__instance, _suppressedHoverInstance);
        if (suppress && _suppressionFiredCount < 1)
        {
            _suppressionFiredCount++;
            PatchLogger.Info(
                "tempStabHoverText suppression prefix fired — empty box should be gone.");
        }
        return !suppress;
    }

    /// <summary>
    /// Tolerant access to <c>HudHotbar.Composers["hotbar"]</c> for the
    /// hover-element lookup. The vanilla <c>Composers</c> dictionary
    /// type isn't guaranteed to implement the legacy non-generic
    /// <c>System.Collections.IDictionary</c> across VS versions, so we
    /// try three shapes in order: generic
    /// <c>IDictionary&lt;string, GuiComposer&gt;</c>, then non-generic
    /// <c>IDictionary</c>, then reflective <c>get_Item</c>. First
    /// match wins. Returns <c>null</c> if every attempt misses.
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
            $"Hover-element visibility-field clobber set: {arr.Length} bool field(s) — " +
            string.Join(", ", arr.Select(f => f.DeclaringType?.Name + "." + f.Name)));
        return arr;
    }

    /// <summary>
    /// Find <c>ShaderProgramGuigear</c> and a static accessor that
    /// exposes it, without hard-coding the namespace or the shape of
    /// the holder.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Pass 1:</b> walk every loaded assembly looking for a type
    /// literally named <c>ShaderProgramGuigear</c>.
    /// </para>
    /// <para>
    /// <b>Pass 2:</b> walk every loaded type and inspect its static
    /// members. Accept EITHER a static property OR a static field
    /// whose return/field type IS the gear shader type. First match
    /// wins.
    /// </para>
    /// <para>
    /// <b>Why the loose filter.</b> VS exposes the shader on a holder
    /// that looks like
    /// <c>public static class ShaderPrograms { public static
    /// ShaderProgramGuigear Guigear; }</c> — but the holder is a
    /// regular instance class with static members in CLR terms, not a
    /// true CLR static class (<c>abstract+sealed</c>), and
    /// <c>Guigear</c> is a static field, not a property. A
    /// previously-hardcoded "abstract+sealed holder + static property"
    /// filter rejected this entire shape. Scanning both kinds of
    /// member without filtering by holder modifiers is cheap and
    /// future-proof.
    /// </para>
    /// </remarks>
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

        // No IsClass/IsAbstract/IsSealed filter — see method remarks.
        // Just scan every type's static members and accept the first
        // that exposes the gear shader.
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

                // Then static fields — the shape VS actually uses.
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
