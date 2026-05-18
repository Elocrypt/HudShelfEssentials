using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;

namespace HudShelf.Essentials.Patches;

/// <summary>
/// Render-time diagnostic on <see cref="GuiElementStatbar"/> (the type that
/// backs health / oxygen / saturation bars). Logs the actual screen pixel
/// position used to blit textures, so we can compare it with the
/// "Bounds.renderXY at recompose time" values reported by
/// <see cref="StatbarPatches"/>' <c>DumpBarPositions</c>.
///
/// Why this exists (m14b)
/// ======================
///
/// The m14a per-bar dump showed each <c>GuiElementStatbar.Bounds.renderXY</c>
/// at the dragged outer position right after our recompose. But the user
/// still sees phantom dividers near the vanilla center-bottom anchor — i.e.
/// the saturation bar's <c>barTexture</c> (the only texture containing
/// dividers) is being blitted somewhere we don't expect.
///
/// Two hypotheses remain to be distinguished:
///   1. There is a SECOND <c>GuiElementStatbar</c> instance rendering at the
///      vanilla position (a duplicate composer or stray HUD).
///   2. There is ONE instance whose <c>Bounds.renderX/renderY</c> bounces
///      between dragged and vanilla across frames because something
///      downstream calls <c>CalcWorldBounds</c> with stale alignment state.
///
/// This patch distinguishes them: each render call is logged with
/// <c>instance.GetHashCode()</c> AND its current <c>renderX/Y</c>. If we
/// see two distinct hashes, it's hypothesis 1. If we see one hash bouncing
/// across positions, it's hypothesis 2.
///
/// Spam control
/// ============
///
/// <see cref="RenderInteractiveElements"/> runs every frame at 60+ FPS, so
/// we'd flood the log without throttling. We log at most
/// <see cref="MaxLogsPerInstance"/> times per instance, and only once per
/// new (rounded) position. So a stationary bar logs once, then is silent
/// until it moves to a new ~50px-bucketed position.
/// </summary>
internal static class GuiElementStatbarPatches
{
    private const int MaxLogsPerInstance = 10;
    private const int PositionBucketPx   = 50;

    private static readonly ConditionalWeakTable<GuiElementStatbar, InstanceState> _seen = new();

    public static bool TryApply(Harmony harmony)
    {
        var t = typeof(GuiElementStatbar);

        // Defensive: confirm we resolved the API's type at compile time. If a
        // decompile of GuiElementStatbar ends up in the compile path, the
        // compiler silently picks the local copy (CS0436) and this patch
        // targets the wrong MethodInfo — Harmony patches with no observable
        // effect. The csproj's Compile Remove rules should prevent this; the
        // log is the canary.
        var asmName = t.Assembly.GetName().Name;
        if (asmName != "VintagestoryAPI")
        {
            PatchLogger.Info(
                $"WARNING: GuiElementStatbar resolved to assembly '{asmName}', " +
                $"expected 'VintagestoryAPI'. A decompile is being compiled — " +
                $"check csproj Compile Remove rules. Render-time diag will not work.");
            return false;
        }

        var method = t.GetMethod(
            "RenderInteractiveElements",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        if (method == null)
        {
            PatchLogger.Info("GuiElementStatbar.RenderInteractiveElements not found — render-time diag disabled.");
            return false;
        }

        var prefix = new HarmonyMethod(typeof(GuiElementStatbarPatches),
                                       nameof(RenderInteractiveElements_Prefix));
        harmony.Patch(method, prefix: prefix);
        return true;
    }

    public static void RenderInteractiveElements_Prefix(GuiElementStatbar __instance)
    {
        try
        {
            // GetValue with factory ensures atomic "find-or-add" — Add alone
            // would throw if a key races in between calls.
            var state = _seen.GetValue(__instance, _ => new InstanceState());

            if (state.LogCount >= MaxLogsPerInstance) return;

            var b = __instance.Bounds;
            int xBucket = (int)Math.Round(b.renderX / PositionBucketPx);
            int yBucket = (int)Math.Round(b.renderY / PositionBucketPx);
            // Pack two ints into one long for the HashSet — cheaper than a
            // Tuple and keeps allocations off the render path.
            long bucketKey = ((long)xBucket << 32) | (uint)yBucket;

            if (!state.SeenBuckets.Add(bucketKey)) return;
            state.LogCount++;

            PatchLogger.Info(
                $"BarRender [id=#{__instance.GetHashCode():X8}] log {state.LogCount} " +
                $"renderXY=({b.renderX:0},{b.renderY:0}) " +
                $"Outer={b.OuterWidth:0}x{b.OuterHeight:0} " +
                $"absMargin=({b.absMarginX:0.0},{b.absMarginY:0.0}) " +
                $"Align={b.Alignment}");
        }
        catch (Exception ex)
        {
            // Render-path exceptions must be swallowed — better to lose a
            // diag line than to crash the frame.
            PatchLogger.Warn("BarRender prefix", ex);
        }
    }

    private sealed class InstanceState
    {
        public int            LogCount;
        public HashSet<long>  SeenBuckets = new();
    }
}
