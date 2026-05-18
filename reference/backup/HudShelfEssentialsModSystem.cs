using System;
using HarmonyLib;
using HudShelf.Essentials.Bridge;
using HudShelf.Essentials.Patches;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace HudShelf.Essentials;

/// <summary>
/// Entry point. Client-side only.
/// </summary>
public sealed class HudShelfEssentialsModSystem : ModSystem
{
    private const string HarmonyId = "hudshelfessentials.harmony";

    /// <summary>Build identifier — bump on every handoff so logs identify the build.</summary>
    private const string BuildTag = "dev-m14c-csprojfix";

    private Harmony?     _harmony;
    private ShelfBridge? _bridge;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;

    public override void StartClientSide(ICoreClientAPI capi)
    {
        PatchLogger.Init(capi.Logger);
        PatchLogger.Info($"=== HudShelfEssentials build {BuildTag} starting ===");

        _bridge = new ShelfBridge(capi);
        if (!_bridge.TryInit())
        {
            PatchLogger.Info(
                "HudShelf library not detected. Vanilla HUD elements will not be " +
                "draggable. Install HudShelf to activate this mod.");
            return;
        }

        try
        {
            HotbarPatches.Configure(_bridge);
            StatbarPatches.Configure(_bridge);

            _harmony = new Harmony(HarmonyId);

            var hitTesterOk = HudShelfPatches.TryApply(_harmony);
            var hotbarOk    = HotbarPatches.TryApply(_harmony);
            var statbarOk   = StatbarPatches.TryApply(_harmony);

            // m14b: render-time diagnostic on GuiElementStatbar to chase the
            // saturation phantom-divider lead. Soft-fail — diag absence
            // never blocks the normal patches.
            var barRenderDiagOk = GuiElementStatbarPatches.TryApply(_harmony);

            if (hotbarOk || statbarOk)
            {
                var active = string.Join(", ",
                    hotbarOk  ? "hotbar"   : null,
                    statbarOk ? "statbars" : null)
                    .Trim(' ', ',');
                var dragNote = hitTesterOk
                    ? "with HitTester fallback"
                    : "WITHOUT HitTester fallback — drag clicks may not register";
                var diagNote = barRenderDiagOk ? ", bar-render diag ON" : "";
                PatchLogger.Info($"Active. Draggable elements: {active} ({dragNote}{diagNote}).");
            }
        }
        catch (Exception ex)
        {
            PatchLogger.Warn("Startup", ex);
            _harmony?.UnpatchAll(HarmonyId);
            _harmony = null;
        }
    }

    public override void Dispose()
    {
        try { _harmony?.UnpatchAll(HarmonyId); }
        catch { /* best-effort cleanup */ }
        _harmony = null;
        _bridge  = null;
    }
}
