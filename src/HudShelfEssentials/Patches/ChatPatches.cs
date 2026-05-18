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
/// </summary>
/// <remarks>
/// <para>
/// <b>Multi-composer lockstep.</b> Unlike every other vanilla HUD,
/// chat is composed across multiple composers that must move together:
/// <list type="bullet">
///   <item>
///     <c>Composers["chat"]</c> — the main frame: tabs at top, input
///     box at bottom, scrollbar on the right. Anchored at LeftBottom
///     with <c>(DialogToScreenPadding, -bottomOffset)</c>.
///   </item>
///   <item>
///     <c>Composers["chat-group-{groupId}"]</c> — one per chat group
///     (general, damagelog, infolog, serverinfo, plus one per player
///     group). Each holds the scrolling message history for that
///     group, sized to fit inside the main frame above the input box.
///   </item>
/// </list>
/// The user perceives these as one chat window. Only the active tab's
/// history is visible at a time, but all share the same screen
/// position. Moving just the main frame would leave the history text
/// stranded at the vanilla bottom-left, so we move every composer in
/// the dialog in lockstep.
/// </para>
/// <para>
/// <b>Per-Postfix delta capture.</b> <c>ComposeChatGuis</c> starts with
/// <c>ClearComposers()</c> and rebuilds every composer at its vanilla
/// position, so the brief moment between vanilla's rebuild and our
/// Postfix writes is a clean snapshot of the vanilla layout. We
/// capture <c>(history.absX − main.absX, history.absY − main.absY)</c>
/// at the top of every Postfix, before we touch anything. We don't
/// cache the deltas across recomposes — they technically depend on
/// GUI scale and on the user's <c>/chatsize</c> setting, and
/// re-measuring per Postfix is essentially free.
/// </para>
/// <para>
/// <b>Recompose triggers.</b> <c>ComposeChatGuis</c> is called from
/// the constructor, from <c>/chatc</c> and <c>/chatsize</c> commands,
/// and from server packets that announce player-group changes. All
/// flow through a single private method, so a single Postfix covers
/// every recompose.
/// </para>
/// <para>
/// <b>Anchor naming.</b> Vanilla uses <c>EnumDialogArea.LeftBottom</c>;
/// HudShelf uses <c>HudAnchor.BottomLeft</c>. Pass the HudShelf name
/// — same trap as TopRight vs RightTop on the coords HUD.
/// </para>
/// <para>
/// <b>Composer access.</b> <c>SingleComposer</c> is null for chat — it
/// uses the <c>Composers</c> dict. The <c>DlgComposers</c> type
/// supports both the string indexer and <c>IEnumerable&lt;KVP&gt;</c>,
/// so we use both directly without reflection.
/// </para>
/// <para>
/// <b>No composer.Compose() in the apply path.</b> Same rationale as
/// the other patches, plus an extra concern: the chat input box is a
/// <c>GuiElementEditableTextBase</c> family element. Recomposing while
/// the user is mid-typing risks blanking the buffer.
/// </para>
/// </remarks>
internal static class ChatPatches
{
    private const string MainComposerKey  = "chat";
    private const string HistoryKeyPrefix = "chat-group-";

    private static ShelfBridge? _bridge;
    private static MethodInfo?  _composeMethod;

    private static readonly ConditionalWeakTable<GuiDialog, object> _handles = new();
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
                // renames it shows up plainly.
                PatchLogger.Info(
                    "Chat ComposeChatGuis_Postfix: Composers['chat'] missing after vanilla compose. " +
                    "Chat repositioning will not apply. Has the composer key changed in this VS version?");
                return;
            }

            // Enumerate history composers BEFORE we touch the main — we
            // need their vanilla absX/Y to compute the per-history deltas,
            // and once we apply our recipe to main the bounds tree will
            // be in flux.
            var histories = SnapshotHistoryComposers(__instance);

            double mainVanillaAbsX = main.Bounds.absX;
            double mainVanillaAbsY = main.Bounds.absY;
            var deltas = new List<(GuiComposer composer, double dx, double dy)>(histories.Count);
            foreach (var (_, history) in histories)
            {
                deltas.Add((
                    history,
                    history.Bounds.absX - mainVanillaAbsX,
                    history.Bounds.absY - mainVanillaAbsY));
            }

            if (!EnsureRegistered(__instance, main))
                return;

            if (!_handles.TryGetValue(__instance, out var handle))
                return;

            // Apply target to the main composer first — this is the
            // reference position for everything else.
            if (!_bridge.TryComputeAbsoluteTarget(handle, main.Bounds.OuterWidth, main.Bounds.OuterHeight,
                out double mainTargetX, out double mainTargetY))
            {
                return;
            }

            ApplyToBounds(main.Bounds, mainTargetX, mainTargetY);

            // Then move every history composer by the same delta it had
            // from main in the vanilla layout. Each history bound has its
            // own absMargin, so we re-derive fixedX/Y per composer using
            // the standard recipe.
            foreach (var (composer, dx, dy) in deltas)
            {
                ApplyToBounds(composer.Bounds, mainTargetX + dx, mainTargetY + dy);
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
        // At default chat size + 1.5× scale on a 3840×2100 screen this
        // captures roughly (15, −150).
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
        // The HudShelf drag-callback path. The relative layout of main vs
        // history composers is static across recomposes, so we measure
        // deltas relative to main's CURRENT position (which is likely our
        // previous-applied position, not vanilla). That's fine — the
        // delta is layout-invariant.
        try
        {
            if (_bridge is null) return;
            if (!_handles.TryGetValue(hud, out var handle)) return;

            var main = TryGetMain(hud);
            if (main == null) return;

            if (!_bridge.TryComputeAbsoluteTarget(handle, main.Bounds.OuterWidth, main.Bounds.OuterHeight,
                out double mainTargetX, out double mainTargetY)) return;

            var histories = SnapshotHistoryComposers(hud);
            double mainAbsX = main.Bounds.absX;
            double mainAbsY = main.Bounds.absY;
            var deltas = histories.Select(h =>
                (h.composer, dx: h.composer.Bounds.absX - mainAbsX, dy: h.composer.Bounds.absY - mainAbsY)).ToList();

            ApplyToBounds(main.Bounds, mainTargetX, mainTargetY);
            foreach (var (composer, dx, dy) in deltas)
            {
                ApplyToBounds(composer.Bounds, mainTargetX + dx, mainTargetY + dy);
            }
        }
        catch (Exception ex) { PatchLogger.Warn(nameof(ReapplyPosition), ex); }
    }

    /// <summary>
    /// Standard recipe applied directly: sets <c>Alignment=None</c>,
    /// zeros <c>fixedOffsetX/Y</c>, writes <c>fixedX/Y</c> adjusted by
    /// <c>absMargin</c>, runs <c>CalcWorldBounds</c>. Reused per
    /// composer so each uses its own absMargin (which differs per
    /// composer because their heights differ even at the same anchor).
    /// </summary>
    private static void ApplyToBounds(ElementBounds bounds, double targetAbsX, double targetAbsY)
    {
        double scale = bounds.fixedWidth > 0
            ? bounds.OuterWidth / bounds.fixedWidth
            : Vintagestory.API.Config.RuntimeEnv.GUIScale;
        if (scale <= 0) scale = 1;

        bounds.Alignment    = EnumDialogArea.None;
        bounds.fixedOffsetX = 0;
        bounds.fixedOffsetY = 0;
        bounds.fixedX       = (targetAbsX - bounds.absMarginX) / scale;
        bounds.fixedY       = (targetAbsY - bounds.absMarginY) / scale;
        bounds.CalcWorldBounds();
    }

    private static GuiComposer? TryGetMain(GuiDialog hud)
    {
        try { return hud.Composers?[MainComposerKey]; }
        catch { return null; }
    }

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
            PatchLogger.Info($"Chat Composers keys: [{keys}]. SingleComposer={(hud.SingleComposer is null ? "null" : "ok")}.");
        }
        catch (Exception ex) { PatchLogger.Warn("DumpComposerKeysOnce(chat)", ex); }
    }

    public static void Dispose()
    {
        try { _handles.Clear(); } catch { /* best-effort cleanup */ }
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
