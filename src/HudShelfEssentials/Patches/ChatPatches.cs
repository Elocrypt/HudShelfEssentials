using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using HudShelf.Essentials.Bridge;
using HudShelf.Essentials.Util;
using Vintagestory.API.Client;

namespace HudShelf.Essentials.Patches;

/// <summary>
/// Bridges <c>HudDialogChat</c> — the bottom-left chat panel (tabs +
/// scrolling message history + input box) — into HudShelf.
///
/// Architecture (multi-composer lockstep)
/// ======================================
///
/// Unlike every other HUD we've patched so far, chat is composed across
/// MULTIPLE composers that must move together:
///
///   * <c>Composers["chat"]</c> — the main frame: tabs at top, input box
///     at bottom, scrollbar on the right, background overlay. Anchored
///     at <c>LeftBottom</c> with <c>(DialogToScreenPadding, -bottomOffset)</c>.
///   * <c>Composers["chat-group-{groupId}"]</c> — one per chat group
///     (general, damagelog, infolog, serverinfo, plus one per player
///     group). Each holds the scrolling message history (rich text)
///     for that group. Anchored at <c>LeftBottom</c> with offset
///     <c>(DialogToScreenPadding, -(bottomOffset + chatInputHeight + 3·verPadding))</c>
///     — that's ~34 logical pixels above the main frame's bottom, so
///     the history sits above the input.
///
/// The user perceives these as ONE chat window. Only the active tab's
/// history composer is visible at a time, but they all share the same
/// screen position. To make the chat draggable through HudShelf, we
/// have to move all of them in lockstep — moving just the "chat" frame
/// would leave the history text behind at the vanilla bottom-left.
///
/// Per-composer delta capture (every Postfix, not cached)
/// ======================================================
///
/// <c>ComposeChatGuis</c> starts with <c>ClearComposers()</c> and
/// rebuilds every composer at vanilla positions. So our Postfix runs
/// at a clean state: all composers exist, all are at their vanilla
/// LeftBottom-anchored positions. We capture the deltas
/// <c>(historyComposer.absX - mainComposer.absX, historyComposer.absY - mainComposer.absY)</c>
/// at the START of the Postfix, BEFORE we apply any of our own writes,
/// so the relative positions are still vanilla.
///
/// We don't cache the deltas across Postfix calls — they technically
/// depend on GUI scale (via the <c>chatInputHeight + 3·verPadding</c>
/// constant times scale). The user can change scale or chat size mid-
/// session via <c>/chatsize</c>, which triggers a fresh ComposeChatGuis;
/// re-measuring each time costs essentially nothing and avoids a stale-
/// cache bug class.
///
/// <c>ComposeChatGuis</c> call sites (all hit our Postfix)
/// ======================================================
///
/// 6 call sites in the 1.22.0 decompile:
///   1. Constructor (initial compose on dialog construction)
///   2. <c>/chatc</c> command — manual recompose
///   3. <c>/chatsize</c> command — resize chat window
///   4. <c>HandlePlayerGroupPacket</c> — server announced a new/changed
///      player group, recompose to include per-group history composer
///   5-6. Two more in command handlers / event paths
///
/// All flow through a single private method (<c>ComposeChatGuis</c>),
/// so a single Postfix covers them all.
///
/// Anchor naming
/// =============
///
/// Vanilla uses <c>EnumDialogArea.LeftBottom</c>. HudShelf uses
/// <c>HudAnchor.BottomLeft</c> (HudShelf's enum is verticalHorizontal,
/// vanilla's is horizontalVertical — same corner, inverted word order,
/// same m16b trap we hit on coords). The mapping is confirmed in
/// <c>HudShelfExtensions.ToDialogArea</c>:
/// <c>BottomLeft → LeftBottom</c>.
///
/// Composer access
/// ===============
///
/// <c>SingleComposer</c> is null for HudDialogChat — it uses the
/// <c>Composers</c> dict. The <c>DlgComposers</c> type DOES support
/// the <c>this[string]</c> indexer (used safely in
/// <c>BlockInfoPatches.GetComposer</c>) AND <c>IEnumerable&lt;KVP&gt;</c>
/// (used safely in <c>BlockInfoPatches.SafeKeys</c>). So we can use
/// both patterns directly without the heavy reflection fallback from
/// <c>SanityGearPatches.LookupHotbarComposer</c>.
///
/// Why no <c>composer.Compose()</c> in the apply path
/// ==================================================
///
/// Same rationale as coords, statbars, and minimap: <c>CalcWorldBounds</c>
/// alone moves the bound; element rendering reads <c>renderX/Y</c> each
/// frame. The chat input + scrollbar + tabs + rich-text history all
/// follow via the parent chain. Calling <c>Compose()</c> would risk
/// blanking the input text the user is mid-typing (the
/// <c>GuiElementEditableTextBase</c> family caches state similar to
/// the statbar issue from the handoff).
/// </summary>
internal static class ChatPatches
{
    private const string MainComposerKey      = "chat";
    private const string HistoryKeyPrefix     = "chat-group-";

    private static ShelfBridge? _bridge;
    private static MethodInfo?  _composeMethod;

    // After a GUI scale change VS only recomposes the existing chat
    // composers, which breaks two things in vanilla:
    //  - GuiComposer.Compose sizes the static texture to max(old, new),
    //    so after a scale-down it stays at the larger size. The chat's
    //    background overlay is drawn taller than the dialog and was being
    //    clipped by the texture edge; with the oversized texture the
    //    overflow shows as a band under the input, so the input looks
    //    pushed up. It only grows, so it never recovers.
    //  - The history richtext gets a new logical height but the
    //    scrollbar keeps the old total and offset.
    // Rebuilding via vanilla's own ComposeChatGuis + UpdateText (what
    // /debug recomposechat does) creates fresh composers and fixes both.
    private static Action<object>? _composeChat;
    private static Action<object>? _updateText;
    private static double _layoutScale;

    private static readonly ConditionalWeakTable<GuiDialog, object> _handles = new();
    private const int  DiagLimit = 4;
    private static int _diagCount;

    // Each history composer's offset from the main composer, measured on
    // the vanilla layout in the latest ComposeChatGuis. ReapplyPosition
    // used to re-measure from the live bounds, but after a window resize
    // or fullscreen toggle VS can re-anchor the composers independently,
    // so the live delta was wrong and the history text drifted off the
    // left edge while the frame stayed put. Stored in logical (unscaled)
    // pixels: a GUI scale change repositions chat through HudShelf
    // without a fresh ComposeChatGuis, so screen-pixel deltas would be
    // at the old scale and split the history text from the frame.
    private static readonly Dictionary<string, (double Dx, double Dy)> _vanillaDeltas = new(StringComparer.Ordinal);

    /// <summary>One-shot guard for the Composers-key diagnostic dump.</summary>
    private static bool _composersDumped;

    public static void Configure(ShelfBridge bridge) => _bridge = bridge;

    public static bool TryApply(Harmony harmony)
    {
        var type = ResolveType();
        if (type == null)
        {
            PatchLogger.Info("Could not resolve HudDialogChat.");
            return false;
        }
        PatchLogger.Info($"Resolved chat type: {type.FullName}");

        _composeMethod = type.GetMethod(
            "ComposeChatGuis",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        if (_composeMethod == null)
        {
            PatchLogger.Info($"'{type.Name}': ComposeChatGuis not found.");
            return false;
        }

        _composeChat = HudShelf.Essentials.Util.FastAccess.Invoker(_composeMethod);
        _updateText = HudShelf.Essentials.Util.FastAccess.Invoker(type.GetMethod(
            "UpdateText",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
            null, Type.EmptyTypes, null));
        if (_updateText == null)
            PatchLogger.Info($"'{type.Name}': UpdateText not found; chat history won't resync after a GUI scale change.");

        var self = typeof(ChatPatches);
        harmony.Patch(_composeMethod, postfix: new HarmonyMethod(self, nameof(ComposeChatGuis_Postfix)));
        return true;
    }

    public static void ComposeChatGuis_Postfix(GuiDialog __instance)
    {
        if (_bridge is not { IsAvailable: true }) return;
        try
        {
            DumpComposerKeysOnce(__instance);

            var main = TryGetMain(__instance);
            if (main == null)
            {
                // Vanilla just ran ComposeChatGuis and the dict is missing
                // the "chat" key — that would be a fundamental change to
                // the chat dialog. Log loudly so a future VS update that
                // renames it shows up in the log instead of being a
                // silent "chat won't move" bug.
                PatchLogger.Info(
                    "Chat ComposeChatGuis_Postfix: Composers['chat'] missing after vanilla compose. " +
                    "Chat repositioning will not apply. Has the composer key changed in this VS version?");
                return;
            }

            // Enumerate history composers BEFORE we touch the main —
            // we need their vanilla absX/absY to compute the per-history
            // deltas, and once we apply our recipe to main, the visual
            // layout of the bounds tree will be in flux.
            var histories = SnapshotHistoryComposers(__instance);

            // Pre-state for the main composer is also pre-our-writes.
            // The deltas below are LeftBottom-anchored vanilla numbers
            // and they're STATIC across recomposes (depend only on
            // bottomOffset, chatInputHeight, verPadding — all const at
            // vanilla compose time), so we can use them safely.
            double mainVanillaAbsX = main.Bounds.absX;
            double mainVanillaAbsY = main.Bounds.absY;
            var deltas = new List<(GuiComposer composer, double dx, double dy)>(histories.Count);
            double s = CurrentScale();
            _layoutScale = s;
            _vanillaDeltas.Clear();
            foreach (var (key, history) in histories)
            {
                double dx = history.Bounds.absX - mainVanillaAbsX;
                double dy = history.Bounds.absY - mainVanillaAbsY;
                deltas.Add((history, dx, dy));
                _vanillaDeltas[key] = (dx / s, dy / s);
            }

            if (!EnsureRegistered(__instance, main))
                return;

            if (!_handles.TryGetValue(__instance, out var handle))
                return;

            // Apply target to main composer first — this is the
            // reference position for everything else.
            if (!_bridge.TryComputeAbsoluteTarget(handle, main.Bounds.OuterWidth, main.Bounds.OuterHeight,
                out double mainTargetX, out double mainTargetY))
            {
                return;
            }

            ApplyToBounds(main.Bounds, mainTargetX, mainTargetY);

            // Then move every history composer by the same delta it had
            // from main in the vanilla layout. Each history bound has
            // its own absMargin (since LeftBottom-anchored bounds with
            // different heights → different absMarginY), so we re-derive
            // fixedX/Y per composer using the standard recipe.
            foreach (var (composer, dx, dy) in deltas)
            {
                ApplyToBounds(composer.Bounds, mainTargetX + dx, mainTargetY + dy);
            }

            if (_diagCount < DiagLimit)
            {
                _diagCount++;
                PatchLogger.Debug(
                    $"DIAG chat postfix #{_diagCount}: " +
                    $"main vanilla=({mainVanillaAbsX:0},{mainVanillaAbsY:0}) → target=({mainTargetX:0},{mainTargetY:0}) " +
                    $"size={main.Bounds.OuterWidth:0}x{main.Bounds.OuterHeight:0} " +
                    $"histories={histories.Count} " +
                    $"first-history-delta=({(deltas.Count > 0 ? deltas[0].dx : 0):0.0},{(deltas.Count > 0 ? deltas[0].dy : 0):0.0})");
            }
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(ComposeChatGuis_Postfix), ex); }
    }

    private static bool EnsureRegistered(GuiDialog hud, GuiComposer main)
    {
        if (_handles.TryGetValue(hud, out _)) return true;
        if (_bridge is null) return false;

        var bounds   = main.Bounds;
        double screenW = main.Api.Render.FrameWidth;
        double screenH = main.Api.Render.FrameHeight;
        double w       = bounds.OuterWidth;
        double h       = bounds.OuterHeight;

        // Inverse of ShelfBridge.TryComputeAbsoluteTarget for BottomLeft
        // (HudShelf naming; vanilla's anchor is EnumDialogArea.LeftBottom):
        //   absX = 0      + offsetX − 0  ⇒  offsetX = absX
        //   absY = screenH + offsetY − h ⇒  offsetY = absY − screenH + h
        // At default chat size + 1.5× scale on a 3840×2100 screen, this
        // captures roughly (30, -150): small offsetX from the screen-edge
        // pad, small negative offsetY because the chat is just above the
        // screen bottom by `bottomOffset*scale`.
        double offsetX = bounds.renderX;
        double offsetY = bounds.renderY - screenH + h;

        var handle = _bridge.Register(
            id:                VanillaHudIds.Chat,
            dialog:            hud,
            defaultOffsetX:    offsetX,
            defaultOffsetY:    offsetY,
            getBounds:         () =>
            {
                var c = TryGetMain(hud);
                return (c?.Bounds.OuterWidth ?? 0, c?.Bounds.OuterHeight ?? 0);
            },
            onPositionChanged: _ => ReapplyPosition(hud),
            defaultAnchorName: "BottomLeft");

        if (handle == null) return false;
        _handles.Add(hud, handle);
        PatchLogger.Info(
            $"Registered chat HUD (id={VanillaHudIds.Chat}, " +
            $"vanilla offsets=({offsetX:0.0},{offsetY:0.0}), main-size={w:0}x{h:0}, " +
            $"screen={screenW:0}x{screenH:0}).");
        return true;
    }

    private static void ReapplyPosition(GuiDialog hud)
    {
        // When the user drops a drag in HudShelf edit mode, this callback
        // fires. We don't have the captured deltas from the latest
        // ComposeChatGuis here, but the relative layout of main vs.
        // history composers is static across recomposes (set entirely by
        // vanilla constants in ComposeChatGuis), so we can re-measure
        // them in-flight: each history bound's absMargin reflects its
        // LeftBottom-anchored position relative to screen, and the
        // delta computation works on absX even AFTER our previous
        // position write (because absX is just whatever the latest
        // CalcWorldBounds produced).
        try
        {
            if (_bridge is null) return;
            if (!_handles.TryGetValue(hud, out var handle)) return;

            var main = TryGetMain(hud);
            if (main == null) return;

            // After a GUI scale change this runs before VS recomposes chat,
            // so the cached size is still at the old scale. Recalculate
            // first; Alignment is None after our first write, so this only
            // refreshes size and absX/absY.
            main.Bounds.CalcWorldBounds();

            if (!_bridge.TryComputeAbsoluteTarget(handle, main.Bounds.OuterWidth, main.Bounds.OuterHeight,
                out double mainTargetX, out double mainTargetY)) return;

            double s = CurrentScale();
            var histories = SnapshotHistoryComposers(hud);
            // Prefer the deltas measured on the vanilla layout; fall back
            // to the live delta only for a composer added since then.
            double mainAbsX = main.Bounds.absX;
            double mainAbsY = main.Bounds.absY;
            var deltas = histories.Select(h =>
                _vanillaDeltas.TryGetValue(h.key, out var d)
                    ? (h.composer, dx: d.Dx * s, dy: d.Dy * s)
                    : (h.composer, dx: h.composer.Bounds.absX - mainAbsX, dy: h.composer.Bounds.absY - mainAbsY))
                .ToList();

            ApplyToBounds(main.Bounds, mainTargetX, mainTargetY);
            foreach (var (composer, dx, dy) in deltas)
            {
                ApplyToBounds(composer.Bounds, mainTargetX + dx, mainTargetY + dy);
            }

            // HudShelf calls this on a GUI scale change. Rebuild the chat
            // shortly after, outside the render pass (see _composeChat).
            if (_composeChat != null && _updateText != null && Math.Abs(s - _layoutScale) > 1e-6)
            {
                _layoutScale = s;
                main.Api.Event.RegisterCallback(_ => ResyncHistory(hud), 100, permittedWhilePaused: true);
            }
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(ReapplyPosition), ex); }
    }

    /// <summary>
    /// Standard recipe applied directly: sets <c>Alignment=None</c>,
    /// zeros <c>fixedOffsetX/Y</c>, writes <c>fixedX/Y</c> adjusted by
    /// <c>absMargin</c>, runs <c>CalcWorldBounds</c>. Reused per
    /// composer so each one uses its OWN <c>absMargin</c> (which
    /// differs per composer because their heights differ even with
    /// the same LeftBottom anchor).
    /// </summary>
    private static void ResyncHistory(GuiDialog hud)
    {
        try
        {
            // Keep a half-typed message across the rebuild.
            string? typed = TryGetMain(hud)?.GetChatInput("chatinput")?.GetText();

            _composeChat?.Invoke(hud);   // postfix re-applies the HudShelf position
            _updateText?.Invoke(hud);

            if (!string.IsNullOrEmpty(typed))
                TryGetMain(hud)?.GetChatInput("chatinput")?.SetValue(typed);
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(ResyncHistory), ex); }
    }

    private static double CurrentScale()
    {
        double s = Vintagestory.API.Config.RuntimeEnv.GUIScale;
        return s > 0 ? s : 1;
    }

    private static void ApplyToBounds(ElementBounds bounds, double targetAbsX, double targetAbsY)
    {
        // CalcWorldBounds scales fixedX by exactly GUIScale. The old
        // OuterWidth/fixedWidth ratio included padding and was stale
        // right after a scale change.
        double scale = CurrentScale();

        bounds.Alignment    = EnumDialogArea.None;
        bounds.fixedOffsetX = 0;
        bounds.fixedOffsetY = 0;
        bounds.fixedX       = (targetAbsX - bounds.absMarginX) / scale;
        bounds.fixedY       = (targetAbsY - bounds.absMarginY) / scale;
        bounds.CalcWorldBounds();
    }

    /// <summary>
    /// Returns the main "chat" composer or null. Uses <c>DlgComposers</c>'s
    /// string indexer wrapped in try/catch so a missing key returns null
    /// rather than throwing (the same defensive pattern as
    /// <c>BlockInfoPatches.GetComposer</c>).
    /// </summary>
    private static GuiComposer? TryGetMain(GuiDialog hud)
    {
        try { return hud.Composers?[MainComposerKey]; }
        catch { return null; }
    }

    /// <summary>
    /// Returns every <c>chat-group-*</c> composer in a stable list so
    /// callers can iterate without holding the dict's enumerator open
    /// (which would matter if vanilla mutated it mid-iteration — paranoid
    /// but cheap).
    /// </summary>
    private static List<(string key, GuiComposer composer)> SnapshotHistoryComposers(GuiDialog hud)
    {
        var result = new List<(string, GuiComposer)>();
        try
        {
            foreach (var kvp in hud.Composers)
            {
                if (kvp.Key != null && kvp.Value != null &&
                    kvp.Key.StartsWith(HistoryKeyPrefix, StringComparison.Ordinal))
                {
                    result.Add((kvp.Key, kvp.Value));
                }
            }
        }
        catch (Exception ex)
        {
            PatchLogger.Warn("SnapshotHistoryComposers", ex);
        }
        return result;
    }

    private static void DumpComposerKeysOnce(GuiDialog hud)
    {
        if (_composersDumped) return;
        _composersDumped = true;
        try
        {
            var keys = string.Join(", ", hud.Composers.Select(kvp => kvp.Key));
            PatchLogger.Debug($"Chat Composers keys: [{keys}]. SingleComposer={(hud.SingleComposer is null ? "null" : "ok")}.");
        }
        catch (Exception ex) { PatchLogger.Warn("DumpComposerKeysOnce(chat)", ex); }
    }

    public static void Dispose()
    {
        try { _handles.Clear(); } catch { /* best-effort cleanup */ }
        _vanillaDeltas.Clear();
        _composeChat     = null;
        _updateText      = null;
        _layoutScale     = 0;
        _diagCount       = 0;
        _composersDumped = false;
        _composeMethod   = null;
        _bridge          = null;
    }

    private static Type? ResolveType()
    {
        string[] candidates =
        [
            "Vintagestory.Client.NoObf.HudDialogChat",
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
