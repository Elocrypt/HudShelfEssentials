using System;
using System.Linq;
using HarmonyLib;
using HudShelf.Essentials.Bridge;
using HudShelf.Essentials.Config;
using HudShelf.Essentials.HudUI;
using HudShelf.Essentials.Patches;
using HudShelf.Essentials.Persistence;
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
    private const string BuildTag = "v0.5.2";

    private Harmony?     _harmony;
    private ShelfBridge? _bridge;
    private DialogPositionStore? _dialogStore;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;

    public override void StartClientSide(ICoreClientAPI capi)
    {
        PatchLogger.Init(capi.Logger);
        PatchLogger.Info($"HudShelfEssentials build {BuildTag} starting.");

        var config = HudShelfEssentialsConfig.LoadOrCreate(capi);

        _bridge = new ShelfBridge(capi);
        if (!_bridge.TryInit())
        {
            PatchLogger.Info(
                "HudShelf library not detected. Vanilla HUD elements will not be " +
                "draggable. Install HudShelf to activate this mod.");
            return;
        }

        // HudUI replaces vanilla hotbar/statbar/block-info with libGUI
        // dialogs and unregisters the vanilla LoadedGuis entries on its
        // own startup. When it's present we patch its dialogs instead of
        // vanilla. Coords / sanity-gear / minimap / chat are unaffected
        // either way.
        bool hudUiActive = HudUIBridge.IsHudUiLoaded(capi) && HudUIBridge.TryInit(capi);
        if (hudUiActive)
        {
            PatchLogger.Info("HudUI detected — bridging HudUI dialogs in place of vanilla hotbar/statbar/block-info.");
        }
        else if (HudUIBridge.IsHudUiLoaded(capi))
        {
            // Loaded but bridge init failed. Fall back to vanilla rather
            // than ship nothing — visual overlap is possible.
            PatchLogger.Info(
                "HudUI is enabled but reflection bridge failed — falling back to vanilla patches. " +
                "There may be visual overlap; please report.");
        }

        if (!hudUiActive)
        {
            HotbarPatches.Configure(_bridge);
            StatbarPatches.Configure(_bridge);
            BlockInfoPatches.Configure(_bridge);
        }
        else
        {
            HudUIHotbarPatches.Configure(_bridge);
            HudUIBlockInfoPatches.Configure(_bridge);
            if (config.StandaloneBars)
            {
                HudUIStandaloneBarPatches.Configure(_bridge, capi);
                PatchLogger.Info("Config: StandaloneBars=true — HudUI edge bars will be split out of the cluster into individual draggables.");
            }
            else
            {
                PatchLogger.Info("Config: StandaloneBars=false — HudUI edge bars stay in the hotbar cluster.");
            }
        }
        SanityGearPatches.Configure(_bridge);
        CoordsPatches.Configure(_bridge);
        MinimapPatches.Configure(_bridge);
        ChatPatches.Configure(_bridge);
        // Docking follows the vanilla hotbar only; HudUI's hotbar is a
        // different dialog with its own patch.
        TrashSlotPatches.Configure(_bridge, config.TrashSlotFollowsHotbar && !hudUiActive);

        if (config.PersistDialogPositions)
        {
            _dialogStore = new DialogPositionStore(capi);
            DialogPositionPatches.Configure(
                _dialogStore, capi, config.CascadeWrapDirection,
                config.MaxConcurrentBlockDialogs, config.CascadeBlockDialogs);
            PatchLogger.Info(
                $"Config: PersistDialogPositions=true — moveable dialogs will remember their positions. " +
                $"CascadeBlockDialogs={config.CascadeBlockDialogs}, " +
                $"CascadeWrapDirection={config.CascadeWrapDirection}, " +
                $"MaxConcurrentBlockDialogs={(config.MaxConcurrentBlockDialogs > 0 ? config.MaxConcurrentBlockDialogs.ToString() : "unlimited")}.");
        }
        else
        {
            PatchLogger.Info("Config: PersistDialogPositions=false — moveable dialogs use vanilla defaults each open.");
        }

        _harmony = new Harmony(HarmonyId);

        // Per-patch error isolation. m15c shipped with one big try/catch
        // around the whole TryApply sequence, plus an UnpatchAll in the
        // catch — meaning a single failed patch (e.g. BlockInfo's
        // OnRenderGUI rejection in m15c) would silently disable EVERY
        // working patch from earlier in the sequence. That's how m15c
        // ended up looking 100% vanilla in-game despite hotbar+statbar
        // patches having succeeded. Each patch now gets its own try/catch
        // and a failure in one doesn't touch the others.
        bool hitTesterOk = TryApply(nameof(HudShelfPatches), () => HudShelfPatches.TryApply(_harmony));

        bool hotbarOk      = false;
        bool statbarOk     = false;
        bool blockInfoOk   = false;
        bool hudUiHotbarOk = false;
        bool hudUiBlockOk  = false;
        bool hudUiBarsOk   = false;

        if (!hudUiActive)
        {
            hotbarOk    = TryApply(nameof(HotbarPatches),    () => HotbarPatches.TryApply(_harmony));
            statbarOk   = TryApply(nameof(StatbarPatches),   () => StatbarPatches.TryApply(_harmony));
            blockInfoOk = TryApply(nameof(BlockInfoPatches), () => BlockInfoPatches.TryApply(_harmony));
        }
        else
        {
            hudUiHotbarOk = TryApply(nameof(HudUIHotbarPatches),       () => HudUIHotbarPatches.TryApply(_harmony));
            hudUiBlockOk  = TryApply(nameof(HudUIBlockInfoPatches),    () => HudUIBlockInfoPatches.TryApply(_harmony));

            if (config.StandaloneBars)
            {
                hudUiBarsOk = TryApply(nameof(HudUIStandaloneBarPatches),
                                       () => HudUIStandaloneBarPatches.TryApply(_harmony));

                // Once patches are in place, rehome the bars HudUI already
                // registered during its earlier StartClientSide. The AddBar
                // prefix handles any dynamic registrations that come later
                // (oxygen).
                if (hudUiBarsOk)
                {
                    try { HudUIStandaloneBarPatches.DoInitialRehome(); }
                    catch (Exception ex) { PatchLogger.Warn("HudUIStandaloneBarPatches.DoInitialRehome", ex); }
                }
            }
        }

        bool gearOk    = TryApply(nameof(SanityGearPatches), () => SanityGearPatches.TryApply(_harmony));
        bool coordsOk  = TryApply(nameof(CoordsPatches),     () => CoordsPatches.TryApply(_harmony));
        bool minimapOk = TryApply(nameof(MinimapPatches),    () => MinimapPatches.TryApply(_harmony));
        bool chatOk    = TryApply(nameof(ChatPatches),       () => ChatPatches.TryApply(_harmony));
        bool dialogPosOk = config.PersistDialogPositions
    && TryApply(nameof(DialogPositionPatches), () => DialogPositionPatches.TryApply(_harmony));

        // Optional third-party integration: only does anything when
        // RedSpecsTrashSlot is installed (TryApply resolves the type by
        // reflection and returns false cleanly when it's absent).
        bool trashSlotOk = TryApply(nameof(TrashSlotPatches), () => TrashSlotPatches.TryApply(_harmony));

        bool anyActive = hotbarOk || statbarOk || blockInfoOk
                      || hudUiHotbarOk || hudUiBlockOk || hudUiBarsOk
                      || gearOk || coordsOk || minimapOk || chatOk 
                      || dialogPosOk || trashSlotOk;

        if (anyActive)
        {
            var active = string.Join(", ", new[] {
                hotbarOk      ? "hotbar"           : null,
                statbarOk     ? "statbars"         : null,
                blockInfoOk   ? "block-info"       : null,
                hudUiHotbarOk ? "hudui-hotbar"     : null,
                hudUiBlockOk  ? "hudui-block-info" : null,
                hudUiBarsOk   ? "hudui-bars"       : null,
                gearOk        ? "sanity-gear"      : null,
                coordsOk      ? "coords"           : null,
                minimapOk     ? "minimap"          : null,
                chatOk        ? "chat"             : null,
                dialogPosOk   ? "dialog-positions" : null,
                trashSlotOk   ? "trash-slot"       : null,
            }.Where(n => n is not null));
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
        try { HotbarPatches.Dispose();              } catch { /* best-effort cleanup */ }
        try { StatbarPatches.Dispose();             } catch { /* best-effort cleanup */ }
        try { BlockInfoPatches.Dispose();           } catch { /* best-effort cleanup */ }
        try { HudShelfPatches.Dispose();            } catch { /* best-effort cleanup */ }
        try { SanityGearPatches.Dispose();          } catch { /* best-effort cleanup */ }
        try { CoordsPatches.Dispose();              } catch { /* best-effort cleanup */ }
        try { MinimapPatches.Dispose();             } catch { /* best-effort cleanup */ }
        try { ChatPatches.Dispose();                } catch { /* best-effort cleanup */ }
        try { HudUIHotbarPatches.Dispose();         } catch { /* best-effort cleanup */ }
        try { HudUIBlockInfoPatches.Dispose();      } catch { /* best-effort cleanup */ }
        try { HudUIStandaloneBarPatches.Dispose();  } catch { /* best-effort cleanup */ }
        try { HudUIBridge.Dispose();                } catch { /* best-effort cleanup */ }
        try { DialogPositionPatches.Dispose();      } catch { /* best-effort cleanup */ }
        try { TrashSlotPatches.Dispose();           } catch { /* best-effort cleanup */ }
        try { _harmony?.UnpatchAll(HarmonyId); }
        catch { /* best-effort cleanup */ }
        _harmony = null;
        _bridge  = null;
        _dialogStore = null;
    }
}
