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

    /// <summary>Mod version — surfaces in the startup log for support triage.</summary>
    private const string Version = "0.2.0";

    private Harmony?     _harmony;
    private ShelfBridge? _bridge;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;

    public override void StartClientSide(ICoreClientAPI capi)
    {
        PatchLogger.Init(capi.Logger);
        PatchLogger.Info($"HudShelfEssentials {Version} starting.");

        _bridge = new ShelfBridge(capi);
        if (!_bridge.TryInit())
        {
            PatchLogger.Info(
                "HudShelf library not detected. Vanilla HUD elements will not be " +
                "draggable. Install HudShelf to activate this mod.");
            return;
        }

        HotbarPatches.Configure(_bridge);
        StatbarPatches.Configure(_bridge);
        BlockInfoPatches.Configure(_bridge);
        SanityGearPatches.Configure(_bridge);
        CoordsPatches.Configure(_bridge);
        MinimapPatches.Configure(_bridge);
        ChatPatches.Configure(_bridge);

        _harmony = new Harmony(HarmonyId);

        // Per-patch error isolation. Each patch's TryApply runs under its
        // own try/catch so one bad patch (e.g. a VS-side refactor that
        // breaks a single method signature) does not roll back the others
        // — the previous all-in-one try/catch with UnpatchAll in the
        // catch would silently disable EVERY working patch on a single
        // failure. UnpatchAll now only fires from Dispose.
        bool hitTesterOk = TryApply(nameof(HudShelfPatches),  () => HudShelfPatches.TryApply(_harmony));
        bool hotbarOk    = TryApply(nameof(HotbarPatches),    () => HotbarPatches.TryApply(_harmony));
        bool statbarOk   = TryApply(nameof(StatbarPatches),   () => StatbarPatches.TryApply(_harmony));
        bool blockInfoOk = TryApply(nameof(BlockInfoPatches), () => BlockInfoPatches.TryApply(_harmony));
        bool gearOk      = TryApply(nameof(SanityGearPatches), () => SanityGearPatches.TryApply(_harmony));
        bool coordsOk    = TryApply(nameof(CoordsPatches),    () => CoordsPatches.TryApply(_harmony));
        bool minimapOk   = TryApply(nameof(MinimapPatches),   () => MinimapPatches.TryApply(_harmony));
        bool chatOk      = TryApply(nameof(ChatPatches),      () => ChatPatches.TryApply(_harmony));

        if (hotbarOk || statbarOk || blockInfoOk || gearOk || coordsOk || minimapOk || chatOk)
        {
            var active = string.Join(", ",
                hotbarOk    ? "hotbar"      : null,
                statbarOk   ? "statbars"    : null,
                blockInfoOk ? "block-info"  : null,
                gearOk      ? "sanity-gear" : null,
                coordsOk    ? "coords"      : null,
                minimapOk   ? "minimap"     : null,
                chatOk      ? "chat"        : null)
                .Trim(' ', ',');
            var dragNote = hitTesterOk
                ? "with HitTester fallback"
                : "WITHOUT HitTester fallback — drag clicks may not register";
            PatchLogger.Info($"Active. Draggable elements: {active} ({dragNote}).");
        }
        else
        {
            PatchLogger.Info("No patches applied successfully — mod is inactive.");
        }
    }

    /// <summary>
    /// Run a single patch's TryApply under its own try/catch. A failure
    /// is logged and reported as a false return; it does NOT roll back
    /// any successful patches applied earlier in the sequence.
    /// </summary>
    private static bool TryApply(string name, Func<bool> apply)
    {
        try { return apply(); }
        catch (Exception ex)
        {
            PatchLogger.Warn($"{name}.TryApply", ex);
            return false;
        }
    }

    public override void Dispose()
    {
        try { SanityGearPatches.Dispose(); } catch { /* best-effort cleanup */ }
        try { CoordsPatches.Dispose();    } catch { /* best-effort cleanup */ }
        try { MinimapPatches.Dispose();   } catch { /* best-effort cleanup */ }
        try { ChatPatches.Dispose();      } catch { /* best-effort cleanup */ }
        try { _harmony?.UnpatchAll(HarmonyId); }
        catch { /* best-effort cleanup */ }
        _harmony = null;
        _bridge  = null;
    }
}
