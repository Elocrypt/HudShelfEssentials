using System;
using HudShelf.Essentials.Patches;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace HudShelf.Essentials.Config;

/// <summary>
/// User-facing client config for Hud Shelf: Essentials. Lives in
/// <c>ModConfig/hudshelfessentials.json</c> and is written on first run
/// with default values, so users can edit it without having to look up
/// what the available flags are.
///
/// Reloads only happen at <c>StartClientSide</c> — changes take effect
/// after a game restart.
/// </summary>
public sealed class HudShelfEssentialsConfig
{
    /// <summary>
    /// When true (default), HudUI's edge bars (health, saturation,
    /// oxygen, temporal stability, thirst) are split out of the
    /// HudHotbar cluster into individual <c>HudStandaloneBar</c>
    /// dialogs, each independently draggable through HudShelf.
    ///
    /// When false, bars stay inside the HudHotbar cluster and move as
    /// a unit when the cluster is dragged. Useful for players who
    /// prefer the original HudUI layout.
    ///
    /// Has no effect when HudUI is not installed or is older than 1.1.1.
    /// </summary>
    public bool StandaloneBars { get; set; } = true;

    /// <summary>
    /// When true (default), the mod installs the
    /// <see cref="Patches.DialogPositionPatches"/> Harmony patches so
    /// moveable dialogs (inventory, character sheet, chests, crafting
    /// tables, looted entities, etc.) remember where they were last
    /// positioned across sessions via
    /// <c>ModConfig/hudshelfessentials-dialogs.json</c>.
    ///
    /// When false, the patches are skipped entirely and dialogs use
    /// vanilla defaults each open. Useful for players who want the
    /// rest of Hud Shelf: Essentials (hotbar, statbars, coords, etc.)
    /// without the dialog-persistence layer.
    /// </summary>
    public bool PersistDialogPositions { get; set; } = true;

    /// <summary>
    /// When true (default), container dialogs — chests, crafting
    /// tables, looted creatures, and any other block-entity window — use
    /// the WoW-bag cascade: a shared per-type anchor, each new one
    /// stacked below the last, compacting on close.
    ///
    /// When false, those dialogs are left completely vanilla: they open
    /// where Vintage Story puts them, don't remember a position, and
    /// don't auto-arrange. Hotkey-toggleable dialogs (inventory,
    /// character sheet, etc.) still remember their positions either way —
    /// this flag only governs the block-dialog cascade.
    ///
    /// Note this is intentionally an all-or-nothing for spawn-style
    /// dialogs: keeping persistence but disabling the cascade would make
    /// every chest open on top of one saved anchor, which is worse than
    /// vanilla. To turn off persistence for everything (singletons
    /// included), use <see cref="PersistDialogPositions"/> instead.
    /// </summary>
    public bool CascadeBlockDialogs { get; set; } = true;

    /// <summary>
    /// Direction the spawn-style dialog cascade wraps when a column
    /// runs out of vertical room (chests, crafting tables, looted
    /// creature inventories).
    ///
    /// <c>Left</c> (default) suits ultrawide setups where the saved
    /// anchor typically lives toward screen-right — new columns grow
    /// toward the inventory rather than off the right edge.
    /// <c>Right</c> mirrors the behavior for anchors on the left.
    ///
    /// Has no effect when <see cref="CascadeBlockDialogs"/> is false.
    ///
    /// Stored as a string in JSON via <c>StringEnumConverter</c> so
    /// users can read and edit the field without consulting enum
    /// integer values.
    /// </summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public CascadeWrapDirection CascadeWrapDirection { get; set; } = CascadeWrapDirection.Left;

    /// <summary>
    /// Maximum number of container dialogs of one type (chests,
    /// crafting tables, looted creatures) allowed open at once.
    ///
    /// <c>0</c> (default) means unlimited: the cascade keeps packing and
    /// the viewport clamp keeps every dialog on-screen and clickable even
    /// when there's more dialog area than screen.
    ///
    /// When greater than 0, opening a dialog that would exceed the cap
    /// auto-closes the OLDEST open dialog of that type. Off by default
    /// because auto-closing a dialog the player explicitly opened is
    /// surprising; it's offered for players who'd rather bound the
    /// on-screen clutter. Negative values are treated as 0.
    /// </summary>
    public int MaxConcurrentBlockDialogs { get; set; } = 0;

    /// <summary>
    /// When true (default) and RedSpecsTrashSlot is installed, moving the
    /// hotbar moves the trash slot by the same amount so it stays docked
    /// next to it. The trash slot is still independently draggable.
    /// When false the trash slot only moves when dragged itself.
    ///
    /// Only applies to the vanilla hotbar; ignored when HudUI replaces it.
    /// </summary>
    public bool TrashSlotFollowsHotbar { get; set; } = true;

    // Lives in Essentials' own ModConfig subfolder so users can find our
    // files instead of scanning a flat directory of dozens of mod JSONs.
    // LegacyFileName is the pre-folder flat path, migrated on first run.
    private const string FileName       = "hudshelfessentials/hudshelfessentials.json";
    private const string LegacyFileName = "hudshelfessentials.json";

    /// <summary>
    /// Loads the config from disk, or creates a default one if missing
    /// or corrupted. Always writes the config back to disk after load
    /// so newly-introduced flags appear in the file on first run with
    /// the new version. Migrates the legacy <c>RehomeAllBars</c> key
    /// from v0.4.0-rc and earlier to the current <c>StandaloneBars</c>,
    /// and relocates a pre-folder flat <c>hudshelfessentials.json</c> into
    /// the <c>hudshelfessentials/</c> subfolder (deleting the stray flat
    /// file afterward).
    /// </summary>
    public static HudShelfEssentialsConfig LoadOrCreate(ICoreClientAPI capi)
    {
        HudShelfEssentialsConfig cfg;
        bool loadedFromLegacy = false;

        try
        {
            // Prefer the new folder path; fall back to the flat path so an
            // existing install keeps its settings through the move.
            var loaded = capi.LoadModConfig<HudShelfEssentialsConfig>(FileName);
            if (loaded == null)
            {
                loaded = capi.LoadModConfig<HudShelfEssentialsConfig>(LegacyFileName);
                if (loaded != null) loadedFromLegacy = true;
            }
            cfg = loaded ?? new HudShelfEssentialsConfig();

            // Pre-rename builds used a flag called RehomeAllBars with
            // identical semantics. If the raw JSON still has that key,
            // copy its value over so users who explicitly turned the
            // feature off don't silently get reset to the default. Read it
            // from whichever path the config actually came from.
            try
            {
                var raw = capi.LoadModConfig<JObject>(loadedFromLegacy ? LegacyFileName : FileName);
                if (raw != null
                    && raw.TryGetValue("RehomeAllBars", out var token)
                    && token.Type == JTokenType.Boolean)
                {
                    cfg.StandaloneBars = token.Value<bool>();
                    PatchLogger.Info(
                        $"Config: migrated legacy 'RehomeAllBars'={cfg.StandaloneBars} → 'StandaloneBars'.");
                }
            }
            catch (Exception ex)
            {
                PatchLogger.Warn("Legacy config migration failed (non-fatal)", ex);
            }
        }
        catch (Exception ex)
        {
            PatchLogger.Warn($"Config load failed for {FileName}, using defaults", ex);
            cfg = new HudShelfEssentialsConfig();
        }

        // Always write back to the new folder path — this both stamps in
        // any newly-introduced flags and completes the folder relocation.
        try { capi.StoreModConfig(cfg, FileName); }
        catch (Exception ex) { PatchLogger.Warn($"Config store failed for {FileName}", ex); }

        // Remove the stray flat file once its contents are safely in the
        // folder. Best-effort: a failure here is cosmetic, not fatal.
        if (loadedFromLegacy)
        {
            try
            {
                var legacyPath = System.IO.Path.Combine(
                    Vintagestory.API.Config.GamePaths.ModConfig, LegacyFileName);
                if (System.IO.File.Exists(legacyPath))
                {
                    System.IO.File.Delete(legacyPath);
                    PatchLogger.Info($"Config: relocated into hudshelfessentials/ and removed legacy {LegacyFileName}.");
                }
            }
            catch (Exception ex)
            {
                PatchLogger.Warn("Config: could not delete legacy config file (non-fatal)", ex);
            }
        }

        return cfg;
    }
}
